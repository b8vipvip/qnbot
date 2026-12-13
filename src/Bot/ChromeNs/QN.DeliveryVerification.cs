using Bot.ChatRecord;
using BotLib;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Bot.ChromeNs
{
    internal enum RemoteSellerEchoVerification
    {
        Delivered = 1,
        Absent = 2,
        Unavailable = 3
    }

    // A qualified history row, not itself a receipt claim or a cross-transport alias mapping.
    internal sealed class RemoteSellerEchoReceipt
    {
        internal readonly string ShopKey;
        internal readonly string ConversationId;
        internal readonly string TransportMessageId;
        internal readonly DateTime SourceTime;

        internal RemoteSellerEchoReceipt(string shopKey, string conversationId,
            string transportMessageId, DateTime sourceTime)
        {
            ShopKey = shopKey;
            ConversationId = conversationId;
            TransportMessageId = transportMessageId;
            SourceTime = sourceTime;
        }
    }

    public partial class QN
    {
        private const int RemoteOrderHistoryPageSize = 100;

        internal async Task<RemoteSellerEchoVerification> VerifySellerEchoInRemoteHistoryAsync(
            string seller,
            string buyer,
            string expectedText,
            string shopKey,
            DateTime notBefore,
            bool requirePostAttemptSourceTime = false,
            Action<RemoteSellerEchoReceipt> inspectReceipt = null)
        {
            seller = (seller ?? string.Empty).Trim();
            buyer = BuyerIdentityAliasService.ResolveInternalNick(seller, buyer);
            expectedText = NormalizeDeliveryText(expectedText);
            shopKey = (shopKey ?? string.Empty).Trim();
            var client = CDP;
            var server = MyWebSocketServer.WSocketSvrInst;
            if (seller.Length == 0 || buyer.Length == 0 || expectedText.Length == 0
                || !IsRemoteEchoSessionCurrent(client, server, shopKey))
                return RemoteSellerEchoVerification.Unavailable;

            try
            {
                var response = await client.GetCurrentConversationID().ConfigureAwait(false);
                if (!IsRemoteEchoSessionCurrent(client, server, shopKey))
                    return RemoteSellerEchoVerification.Unavailable;
                var current = response == null ? null : response.Result;
                if (current == null
                    || !BuyerIdentityAliasService.AreEquivalent(seller, current.Nick, buyer)
                    || string.IsNullOrWhiteSpace(current.Ccode))
                {
                    Log.Info("订单送达远端核验不可用：当前会话不是目标买家。seller=" + seller
                        + ", buyer=" + buyer);
                    return RemoteSellerEchoVerification.Unavailable;
                }

                var ccode = current.Ccode.Trim();
                var history = await client.Invoke<JObject>("im.singlemsg.GetRemoteHisMsg", new
                {
                    cid = new { ccode = ccode, type = 1 },
                    // A 40-message buyer burst can push the just-submitted seller echo
                    // out of a 30-row window before order delivery verification reads it.
                    count = RemoteOrderHistoryPageSize,
                    gohistory = 1,
                    msgid = "-1",
                    msgtime = "-1"
                }).ConfigureAwait(false);
                // A replaced/retired session's result cannot prove delivery or authorize a retry.
                if (!IsRemoteEchoSessionCurrent(client, server, shopKey))
                    return RemoteSellerEchoVerification.Unavailable;
                var result = EvaluateRemoteSellerEcho(history, seller, expectedText, ccode,
                    notBefore, requirePostAttemptSourceTime);
                if (!IsRemoteEchoSessionCurrent(client, server, shopKey))
                    return RemoteSellerEchoVerification.Unavailable;
                // Legacy Delivered is a compatibility classification, not a receipt.
                // Claiming code must explicitly receive a qualified row and bind it
                // to the captured physical attempt separately.
                if (inspectReceipt != null && requirePostAttemptSourceTime
                    && result == RemoteSellerEchoVerification.Delivered)
                {
                    var receipt = SelectScopedRemoteSellerReceipt(history, shopKey, seller,
                        expectedText, ccode, notBefore);
                    if (!IsRemoteEchoSessionCurrent(client, server, shopKey))
                        return RemoteSellerEchoVerification.Unavailable;
                    if (receipt != null) inspectReceipt(receipt);
                }
                return result;
            }
            catch (Exception ex)
            {
                Log.Info("订单送达远端核验失败，禁止盲目重发: seller=" + seller
                    + ", buyer=" + buyer + ", error=" + SafeDeliveryError(ex.Message));
                return RemoteSellerEchoVerification.Unavailable;
            }
        }

        private bool IsRemoteEchoSessionCurrent(CDPClient client, MyWebSocketServer server, string shopKey)
        {
            return client != null && server != null && !string.IsNullOrWhiteSpace(shopKey)
                && ReferenceEquals(CDP, client) && ReferenceEquals(MyWebSocketServer.WSocketSvrInst, server)
                && !client.IsInvalidated && !client.IsShopIdentityRetired
                && string.Equals(client.ShopKey, shopKey, StringComparison.Ordinal)
                && server.IsAuthoritativeShopSession(shopKey, client.SessionId);
        }

        private static RemoteSellerEchoVerification EvaluateRemoteSellerEcho(JObject history,
            string seller, string expectedText, string expectedConversation, DateTime notBefore,
            bool requirePostAttemptSourceTime)
        {
            // Only an explicit message array can establish that no matching echo is present.
            // An incomplete response is uncertainty, not permission to resend.
            var messageArray = (history?["result"] as JObject)?["msgs"] as JArray;
            if (messageArray == null)
                return RemoteSellerEchoVerification.Unavailable;
            var messages = messageArray.ToObject<List<QNChatMessage>>();
            if (messages == null)
                return RemoteSellerEchoVerification.Unavailable;
            var threshold = notBefore.AddSeconds(-4);
            // A response from the pinned client can still contain a row from a
            // different conversation. Treat such a result as inconclusive unless
            // an explicitly in-scope row proves delivery on its own. Older
            // payloads omitting cid remain compatible when nothing contradicts
            // the scope of the query.
            var conflictingConversation = requirePostAttemptSourceTime && messages.Any(message =>
            {
                var rowConversation = message?.cid?.ccode;
                return !string.IsNullOrWhiteSpace(rowConversation)
                    && !string.Equals(rowConversation.Trim(), expectedConversation, StringComparison.Ordinal);
            });
            var uncertainMatch = conflictingConversation;
            foreach (var message in messages.Where(x => x != null))
            {
                if (conflictingConversation
                    && !string.Equals(message.cid?.ccode?.Trim(), expectedConversation, StringComparison.Ordinal))
                    continue;
                if (message.fromid == null || !EquivalentSellerNick(message.fromid.nick, seller)) continue;
                // The pre-send check is a read-only existence query for an earlier
                // preset segment. Keep its historical lookback separate from retry proof.
                if (!requirePostAttemptSourceTime)
                {
                    var sort = IncomingMessageSafety.GetSortValue(message);
                    if (sort > 0 && sort < threshold.Ticks) continue;
                }
                var rawText = ExtractDeliveryText(message);
                if (!BotMessageSuffixService.IsBotAuthoredEcho(rawText)) continue;
                var actual = NormalizeDeliveryText(
                    BotMessageSuffixService.StripConfiguredSuffixAndTransportMarker(rawText));
                if (actual.Length == 0 || !string.Equals(actual, expectedText, StringComparison.Ordinal))
                    continue;
                if (!requirePostAttemptSourceTime)
                    return RemoteSellerEchoVerification.Delivered;

                DateTime sourceTime;
                DateTime sourceUpperBound;
                if (!IncomingMessageSafety.TryGetMessageTime(message, out sourceTime)
                    || !IncomingMessageSafety.TryGetMessageTimeUpperBound(message, out sourceUpperBound))
                {
                    uncertainMatch = true;
                    continue;
                }
                if (sourceUpperBound < threshold) continue;
                if (sourceTime >= notBefore) return RemoteSellerEchoVerification.Delivered;

                // The old lookback allowed this echo to confirm a later attempt.
                // This record alone proves neither delivery nor that a retry is safe.
                uncertainMatch = true;
            }
            // A placeholder means part of the response is missing. It can hide an
            // echo, so only a fully represented history can authorize a retry.
            if (requirePostAttemptSourceTime && (HasIncompleteHistoryRows(messageArray)
                || RemoteHistoryMayHaveMoreRows(history, messageArray.Count)))
                return RemoteSellerEchoVerification.Unavailable;
            return uncertainMatch ? RemoteSellerEchoVerification.Unavailable : RemoteSellerEchoVerification.Absent;
        }

        private static RemoteSellerEchoReceipt SelectScopedRemoteSellerReceipt(JObject history,
            string shopKey, string seller, string expectedText, string expectedConversation, DateTime notBefore)
        {
            var messageArray = (history?["result"] as JObject)?["msgs"] as JArray;
            if (messageArray == null || string.IsNullOrWhiteSpace(shopKey)
                || string.IsNullOrWhiteSpace(expectedConversation)) return null;
            if (HasIncompleteHistoryRows(messageArray)) return null;
            if (RemoteHistoryMayHaveMoreRows(history, messageArray.Count)) return null;
            var messages = messageArray.ToObject<List<QNChatMessage>>();
            if (messages == null) return null;

            RemoteSellerEchoReceipt selected = null;
            var threshold = notBefore.AddSeconds(-4);
            foreach (var message in messages)
            {
                if (message?.fromid == null || !EquivalentSellerNick(message.fromid.nick, seller)) continue;
                var rowConversation = message.cid?.ccode?.Trim();
                if (!string.IsNullOrEmpty(rowConversation)
                    && !string.Equals(rowConversation, expectedConversation, StringComparison.Ordinal))
                    continue;
                var rawText = ExtractDeliveryText(message);
                if (!BotMessageSuffixService.IsBotAuthoredEcho(rawText)
                    || !string.Equals(NormalizeDeliveryText(
                        BotMessageSuffixService.StripConfiguredSuffixAndTransportMarker(rawText)),
                        expectedText, StringComparison.Ordinal))
                    continue;

                DateTime sourceTime;
                DateTime sourceUpperBound;
                if (!IncomingMessageSafety.TryGetMessageTime(message, out sourceTime)
                    || !IncomingMessageSafety.TryGetMessageTimeUpperBound(message, out sourceUpperBound))
                    return null;
                if (sourceUpperBound < threshold) continue;
                // A matching row in the uncertainty window, or one that only inherits
                // the query's conversation, must not select an exclusive receipt owner.
                if (sourceTime < notBefore || !string.Equals(rowConversation, expectedConversation, StringComparison.Ordinal))
                    return null;

                // Use the returned mcode ID only. Never substitute clientId, a generated
                // key, a timestamp, or ww_msgid (which may be a different namespace).
                var messageId = message.mcode?.messageId;
                if (string.IsNullOrWhiteSpace(messageId) || messageId.Length > 1024
                    || !string.Equals(messageId, messageId.Trim(), StringComparison.Ordinal)
                    || messageId.IndexOf('\0') >= 0 || messageId == "0" || messageId == "-1")
                    return null;
                if (selected != null && (!string.Equals(selected.TransportMessageId, messageId, StringComparison.Ordinal)
                    || selected.SourceTime != sourceTime))
                    return null;
                if (selected == null)
                    selected = new RemoteSellerEchoReceipt(shopKey, expectedConversation, messageId, sourceTime);
            }
            if (selected == null) return null;
            // The first pass finds rows that match the intended send. Inspect all
            // occurrences of that ID as well: filtering by body/seller first could
            // otherwise conceal a conflicting representation of the same receipt.
            foreach (var message in messages)
            {
                if (!string.Equals(message?.mcode?.messageId, selected.TransportMessageId, StringComparison.Ordinal))
                    continue;
                var rowConversation = message.cid?.ccode?.Trim();
                if (!string.IsNullOrEmpty(rowConversation)
                    && !string.Equals(rowConversation, expectedConversation, StringComparison.Ordinal))
                    continue; // An explicit foreign conversation has its own namespace.

                var rawText = ExtractDeliveryText(message);
                if (!string.Equals(rowConversation, expectedConversation, StringComparison.Ordinal)
                    || message.fromid == null || !EquivalentSellerNick(message.fromid.nick, seller)
                    || !BotMessageSuffixService.IsBotAuthoredEcho(rawText)
                    || !string.Equals(NormalizeDeliveryText(
                        BotMessageSuffixService.StripConfiguredSuffixAndTransportMarker(rawText)),
                        expectedText, StringComparison.Ordinal)
                    || !IncomingMessageSafety.TryGetMessageTime(message, out var sourceTime)
                    || sourceTime != selected.SourceTime)
                    return null;
            }
            return selected;
        }

        private static bool RemoteHistoryMayHaveMoreRows(JObject history, int rowCount)
        {
            var hasMore = (history?["result"] as JObject)?["hasMore"];
            // Old clients may omit pagination metadata. A short page retains
            // compatibility, but a page that hit the limit cannot prove absence.
            if (hasMore == null) return rowCount >= RemoteOrderHistoryPageSize;
            if (hasMore.Type == JTokenType.Boolean) return hasMore.Value<bool>();
            if (hasMore.Type != JTokenType.Integer && hasMore.Type != JTokenType.String)
                return true;
            var flag = hasMore.ToString().Trim();
            bool boolean;
            if (bool.TryParse(flag, out boolean)) return boolean;
            // Only a recognized explicit server-end flag proves this page ends.
            return flag != "0";
        }

        private static bool HasIncompleteHistoryRows(JArray messageArray)
        {
            // An explicit empty array is valid. A null, scalar or empty object
            // inside a non-empty array is not evidence of an actual message.
            return messageArray.Any(row => !(row is JObject message) || !message.HasValues);
        }

        private static string ExtractDeliveryText(QNChatMessage message)
        {
            if (message == null) return string.Empty;
            if (message.originalData != null && !string.IsNullOrWhiteSpace(message.originalData.text))
                return message.originalData.text;
            return message.summary ?? string.Empty;
        }

        private static bool EquivalentSellerNick(string candidate, string seller)
        {
            return string.Equals(NormalizeTaobaoIdentity(candidate), NormalizeTaobaoIdentity(seller), StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeTaobaoIdentity(string value)
        {
            value = (value ?? string.Empty).Trim();
            if (value.StartsWith("cntaobao", StringComparison.OrdinalIgnoreCase))
                value = value.Substring("cntaobao".Length);
            return value;
        }

        private static string NormalizeDeliveryText(string value)
        {
            value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            value = Regex.Replace(value, @"\s+", " ");
            value = Regex.Replace(value, @"\s*\[A\]\s*$", string.Empty, RegexOptions.IgnoreCase);
            return value.Trim();
        }

        private static string SafeDeliveryError(string value)
        {
            value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return value.Length <= 180 ? value : value.Substring(0, 180) + "...";
        }
    }
}
