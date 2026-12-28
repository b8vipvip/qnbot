using Bot.ShopScope;
using BotLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace Bot.ChromeNs
{
    /// <summary>
    /// Executes deterministic buyer replies before the burst/context merge window.
    /// Fixed replies never inspect or wait for AI endpoints. Off-hours is exclusive; explicit
    /// manual rules, local short replies and first-inquiry greetings follow in priority order.
    /// </summary>
    internal static class DeterministicAutoReplyService
    {
        private const string DefaultOffHoursReply =
            "亲，人工客服当前已下班，工作时间为每天 {工作时间}。您的问题已记录，请在上班时间联系或等待人工处理。";
        private const int OffHoursRepeatMinutes = 5;

        private sealed class KeyedGateEntry
        {
            public readonly object Sync = new object();
            public readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
            public int References;
        }

        private sealed class KeyedGateLease : IDisposable
        {
            private readonly ConcurrentDictionary<string, KeyedGateEntry> _entries;
            private readonly string _key;
            private KeyedGateEntry _entry;

            public KeyedGateLease(
                ConcurrentDictionary<string, KeyedGateEntry> entries,
                string key,
                KeyedGateEntry entry)
            {
                _entries = entries;
                _key = key;
                _entry = entry;
            }

            public void Dispose()
            {
                var entry = Interlocked.Exchange(ref _entry, null);
                if (entry == null) return;
                entry.Gate.Release();
                ReleaseGateReference(_entries, _key, entry);
            }
        }

        // Entries are retained only while a caller is holding or waiting for the
        // keyed gate. The final lease removes and disposes the exact entry.
        private static readonly ConcurrentDictionary<string, KeyedGateEntry> BuyerGates =
            new ConcurrentDictionary<string, KeyedGateEntry>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, KeyedGateEntry> OffHoursGates =
            new ConcurrentDictionary<string, KeyedGateEntry>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, DateTime> OffHoursDeliveredUntil =
            new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);
        private static long _lastOffHoursCleanupUtcTicks;

        private static KeyedGateEntry AddGateReference(
            ConcurrentDictionary<string, KeyedGateEntry> entries, string key)
        {
            while (true)
            {
                var entry = entries.GetOrAdd(key, _ => new KeyedGateEntry());
                lock (entry.Sync)
                {
                    KeyedGateEntry current;
                    if (!entries.TryGetValue(key, out current) || !ReferenceEquals(current, entry))
                        continue;
                    entry.References++;
                    return entry;
                }
            }
        }

        private static void ReleaseGateReference(
            ConcurrentDictionary<string, KeyedGateEntry> entries,
            string key,
            KeyedGateEntry entry)
        {
            lock (entry.Sync)
            {
                if (entry.References <= 0) return;
                entry.References--;
                if (entry.References != 0) return;

                ((ICollection<KeyValuePair<string, KeyedGateEntry>>)entries)
                    .Remove(new KeyValuePair<string, KeyedGateEntry>(key, entry));
                entry.Gate.Dispose();
            }
        }

        private static async Task<KeyedGateLease> AcquireKeyedGateAsync(
            ConcurrentDictionary<string, KeyedGateEntry> entries,
            string key,
            CancellationToken cancellationToken)
        {
            var entry = AddGateReference(entries, key);
            try
            {
                await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                return new KeyedGateLease(entries, key, entry);
            }
            catch
            {
                ReleaseGateReference(entries, key, entry);
                throw;
            }
        }

        private static async Task<KeyedGateLease> TryAcquireKeyedGateAsync(
            ConcurrentDictionary<string, KeyedGateEntry> entries,
            string key,
            int timeoutMilliseconds)
        {
            var entry = AddGateReference(entries, key);
            bool acquired;
            try
            {
                acquired = await entry.Gate.WaitAsync(timeoutMilliseconds).ConfigureAwait(false);
            }
            catch
            {
                ReleaseGateReference(entries, key, entry);
                throw;
            }
            if (!acquired)
            {
                ReleaseGateReference(entries, key, entry);
                return null;
            }
            return new KeyedGateLease(entries, key, entry);
        }

        private static void CleanupExpiredOffHoursDeliveredUntil()
        {
            // Sweep at most once per minute, but also clean up on the first message
            // after an idle period so sparse buyer traffic cannot retain expired keys.
            var nowUtcTicks = DateTime.UtcNow.Ticks;
            var previousTicks = Interlocked.Read(ref _lastOffHoursCleanupUtcTicks);
            if (nowUtcTicks - previousTicks < TimeSpan.FromMinutes(1).Ticks
                || Interlocked.CompareExchange(
                    ref _lastOffHoursCleanupUtcTicks, nowUtcTicks, previousTicks) != previousTicks)
                return;

            var now = DateTime.Now;
            var exactEntries = (ICollection<KeyValuePair<string, DateTime>>)OffHoursDeliveredUntil;
            foreach (var pair in OffHoursDeliveredUntil)
            {
                if (pair.Value <= now) exactEntries.Remove(pair);
            }
        }

        /// <summary>
        /// Returns true when the original buyer message should continue into the burst/context
        /// merge pipeline. Returns false when a higher-priority fixed rule owns this message.
        /// </summary>
        public static Task<bool> HandleBeforeMergeAsync(BuyerMessageBurstItem item)
        {
            return HandleBeforeMergeAsync(item, true);
        }

        /// <summary>
        /// allowLocalShortReply is false while another buyer message is still waiting in the same
        /// merge window. In that case a word such as “好的” must join the pending burst instead of
        /// prematurely consuming the buyer's previous unresolved question.
        /// </summary>
        public static async Task<bool> HandleBeforeMergeAsync(
            BuyerMessageBurstItem item,
            bool allowLocalShortReply)
        {
            CleanupExpiredOffHoursDeliveredUntil();
            try { Bot.Knowledge.LocalShortReplyUi.Initialize(); } catch { }

            if (item == null
                || string.IsNullOrWhiteSpace(item.SellerNick)
                || string.IsNullOrWhiteSpace(item.BuyerNick)
                || string.IsNullOrWhiteSpace(item.DisplayText)
                || !Params.Robot.CanUseRobotReal)
            {
                return true;
            }

            if (item.SafetyDecision != null && !item.SafetyDecision.ShouldCallAi)
            {
                return true;
            }
            if (item.VisionDecision != null && item.VisionDecision.Kind == VisionDecisionKind.Skip)
            {
                return true;
            }

            ShopContext shop = null;
            try { shop = ShopContextLocator.ResolveRuntimeByShopId(item.ShopKey); }
            catch { shop = null; }
            if (shop == null
                || !string.Equals((shop.SellerNick ?? string.Empty).Trim(),
                    (item.SellerNick ?? string.Empty).Trim(), StringComparison.Ordinal))
            {
                Log.ErrorWithMaxCount(
                    "固定回复前置缺少可验证的ShopKey店铺作用域，已阻断普通Knowledge/AI链路: shopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", item.ShopKey)
                    + ", seller=" + item.SellerNick + ", buyer=" + item.BuyerNick, 20);
                return false;
            }
            var key = Key(shop.ShopKey, item.SellerNick, item.BuyerNick);

            // Off-hours must be decided before the ordinary deterministic-rule gate. A slow or
            // failed mandatory send must never make a later message fail-open into Knowledge/AI.
            using (ShopSettingsScope.Enter(shop))
            {
                string offHoursReply;
                if (TryResolveOffHours(out offHoursReply))
                {
                    return await HandleOffHoursExclusiveAsync(item, key, offHoursReply).ConfigureAwait(false);
                }
            }

            KeyedGateLease gateLease = null;
            var sessionAgent = new BuyerSessionAgent();
            var generationToken = item.SessionGeneration > 0
                ? sessionAgent.GetCancellationToken(item.SellerNick, item.BuyerNick, item.SessionGeneration, item.ShopKey)
                : CancellationToken.None;
            try
            {
                gateLease = await AcquireKeyedGateAsync(BuyerGates, key, generationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Log.Info("固定规则串行等待期间generation已失效，禁止超时后放行AI链路: seller="
                    + item.SellerNick + ", buyer=" + item.BuyerNick
                    + ", generation=" + item.SessionGeneration);
                return false;
            }

            try
            {
                if (item.SessionGeneration > 0
                    && !sessionAgent.IsCurrent(item.SellerNick, item.BuyerNick, item.SessionGeneration, item.ShopKey))
                {
                    Log.Info("固定规则获得串行门时generation已失效，已消费该旧任务且不进入AI链路: seller="
                        + item.SellerNick + ", buyer=" + item.BuyerNick
                        + ", generation=" + item.SessionGeneration);
                    return false;
                }

                using (ShopSettingsScope.Enter(shop))
                {
                    return await HandleScopedBeforeMergeAsync(item, key, allowLocalShortReply).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                if (generationToken.IsCancellationRequested)
                {
                    Log.Info("固定规则执行期间generation已失效，禁止继续发送或进入AI链路: seller="
                        + item.SellerNick + ", buyer=" + item.BuyerNick
                        + ", generation=" + item.SessionGeneration);
                    return false;
                }
                throw;
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount(
                    "固定规则前置处理异常，继续普通消息链路: seller=" + item.SellerNick
                    + ", buyer=" + item.BuyerNick
                    + ", error=" + ex.Message,
                    20);
                return true;
            }
            finally
            {
                if (gateLease != null) gateLease.Dispose();
            }
        }

        private static async Task<bool> HandleOffHoursExclusiveAsync(
            BuyerMessageBurstItem item,
            string buyerKey,
            string resolvedReply)
        {
            var gateLease = await TryAcquireKeyedGateAsync(OffHoursGates, buyerKey, 1800)
                .ConfigureAwait(false);
            if (gateLease == null)
            {
                Log.ErrorWithMaxCount(
                    "下班独占串行门等待超时，已fail-closed阻止Knowledge/AI链路: seller="
                    + item.SellerNick + ", buyer=" + item.BuyerNick + ", waitMs=1800",
                    50);
                return false;
            }

            try
            {
                // Re-read the shop-scoped clock after serialization; a message waiting across the
                // work-start boundary should resume normal handling rather than send a stale notice.
                string currentReply;
                if (!TryResolveOffHours(out currentReply)) return true;
                if (string.IsNullOrWhiteSpace(currentReply)) currentReply = resolvedReply;

                DateTime until;
                if (OffHoursDeliveredUntil.TryGetValue(buyerKey, out until) && until > DateTime.Now)
                {
                    Log.Info("下班独占策略已消费买家消息，距离下一次下班提示不足5分钟，不进入其它回复链: seller="
                        + item.SellerNick + ", buyer=" + item.BuyerNick
                        + ", next=" + until.ToString("HH:mm:ss"));
                    return false;
                }

                var qn = QN.FindExistingByShopKey(ShopSettingsScope.Current == null
                    ? item.ShopKey
                    : ShopSettingsScope.Current.ShopKey);
                if (qn == null || qn.CDP == null || qn.CDP.IsShopIdentityRetired)
                {
                    Log.ErrorWithMaxCount(
                        "下班独占策略找不到当前ShopKey的活动客服/CDP实例，已fail-closed阻止Knowledge/AI链路: seller="
                        + item.SellerNick + ", buyer=" + item.BuyerNick,
                        20);
                    return false;
                }

                var ok = await SendFixedAsync(qn, item, currentReply, "下班自动回复").ConfigureAwait(false);
                if (ok)
                {
                    OffHoursDeliveredUntil[buyerKey] = DateTime.Now.AddMinutes(OffHoursRepeatMinutes);
                }
                else
                {
                    // Keep the policy exclusive even if transport fails. A short retry guard avoids
                    // a message storm repeatedly occupying the sender while still allowing recovery.
                    OffHoursDeliveredUntil[buyerKey] = DateTime.Now.AddSeconds(15);
                }
                return false;
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount(
                    "下班独占策略异常，已fail-closed阻止Knowledge/AI链路: seller="
                    + item.SellerNick + ", buyer=" + item.BuyerNick + ", error=" + ex.Message,
                    20);
                return false;
            }
            finally
            {
                gateLease.Dispose();
            }
        }

        private static async Task<bool> HandleScopedBeforeMergeAsync(
            BuyerMessageBurstItem item,
            string buyerKey,
            bool allowLocalShortReply)
        {
            if (!Params.Robot.GetIsAutoReply()) return true;

            var qn = QN.FindExistingByShopKey(ShopSettingsScope.Current == null
                ? item.ShopKey
                : ShopSettingsScope.Current.ShopKey);
            if (qn == null || qn.CDP == null || qn.CDP.IsShopIdentityRetired)
            {
                Log.ErrorWithMaxCount(
                    "固定规则前置未发送：找不到当前ShopKey的活动客服/CDP实例，已阻断普通AI链路。seller=" + item.SellerNick
                    + ", buyer=" + item.BuyerNick,
                    20);
                return false;
            }

            var question = (item.DisplayText ?? string.Empty).Trim();

            // Defense in depth for a work-hours boundary crossed after the pre-check: off-hours
            // still outranks first inquiry/local rules and consumes the message exclusively.
            string offHoursReply;
            if (TryResolveOffHours(out offHoursReply))
            {
                FirstInquiryFixedReplyService.ReleaseReservation(
                    item.SellerNick, item.BuyerNick, "下班自动回复优先", item.ShopKey, onlyUnclaimed: true);
                DateTime until;
                if (!OffHoursDeliveredUntil.TryGetValue(buyerKey, out until) || until <= DateTime.Now)
                {
                    var offHoursOk = await SendFixedAsync(qn, item, offHoursReply, "下班自动回复").ConfigureAwait(false);
                    OffHoursDeliveredUntil[buyerKey] = offHoursOk
                        ? DateTime.Now.AddMinutes(OffHoursRepeatMinutes)
                        : DateTime.Now.AddSeconds(15);
                }
                return false;
            }

            var manualDecision = BotFeatureStore.EvaluateAutoReplyRule(question);
            if (manualDecision != null && manualDecision.Matched)
            {
                FirstInquiryFixedReplyService.ReleaseReservation(
                    item.SellerNick, item.BuyerNick,
                    "命中风险关键词自动处理规则，首条咨询固定回复让位于统一自动答复链路", item.ShopKey, onlyUnclaimed: true);
                Log.Info("固定规则前置命中风险关键词自动处理规则，跳过短语直答和首条咨询回复，交由Knowledge V2/AI自动答复链路处理: seller="
                    + item.SellerNick + ", buyer=" + item.BuyerNick);
                return true;
            }

            if (allowLocalShortReply)
            {
                string localAnswer;
                string matchedPhrase;
                if (LocalShortReplyService.TryResolve(
                    item.SellerNick,
                    question,
                    out localAnswer,
                    out matchedPhrase))
                {
                    FirstInquiryFixedReplyService.ReleaseReservation(
                        item.SellerNick, item.BuyerNick, "短语直答规则优先", item.ShopKey, onlyUnclaimed: true);
                    var localOk = await SendFixedAsync(
                        qn,
                        item,
                        localAnswer,
                        "短语直答").ConfigureAwait(false);
                    Log.Info("短语直答精确命中: seller=" + item.SellerNick
                        + ", buyer=" + item.BuyerNick
                        + ", phrase=" + matchedPhrase
                        + ", success=" + localOk
                        + ", aiCalled=false");
                    return false;
                }
            }

            // A fixed first-inquiry reply is only a greeting prelude. Substantive
            // questions bypass it and continue into Knowledge V2 / AI answer generation.
            var isGreetingOnly = ParallelReplyRelevanceGate.IsGreetingOnly(question);
            if (!isGreetingOnly)
            {
                FirstInquiryFixedReplyService.ReleaseReservation(
                    item.SellerNick, item.BuyerNick,
                    "实质性买家问题优先进入Knowledge V2/AI问答，跳过首条咨询欢迎语",
                    item.ShopKey, onlyUnclaimed: true);
                Log.Info("旧确定性路径首条咨询固定回复跳过实质性问题，继续正常知识检索与AI答复: seller="
                    + item.SellerNick + ", buyer=" + item.BuyerNick);
            }
            string firstReply = string.Empty;
            var firstReserved = isGreetingOnly && FirstInquiryFixedReplyService.TryResolve(
                item.SellerNick,
                item.BuyerNick,
                question,
                out firstReply,
                item.ShopKey);
            if (firstReserved)
            {
                var firstOk = await SendFixedAsync(
                    qn,
                    item,
                    firstReply,
                    "首条咨询固定回复",
                    FirstInquiryFixedReplyService.GetDelaySeconds(item.SellerNick, item.ShopKey)).ConfigureAwait(false);
                if (firstOk)
                {
                    FirstInquiryFixedReplyService.MarkDelivered(
                        item.SellerNick,
                        item.BuyerNick,
                        item.ShopKey);
                }
                else
                {
                    var firstSendIndeterminate = qn.Rpa != null && qn.Rpa.LastSendWasIndeterminate;
                    if (firstSendIndeterminate)
                    {
                        Log.Error("旧确定性路径首条咨询发送结果不确定，保留首条资格占位等待回显核验: seller="
                            + item.SellerNick + ", buyer=" + item.BuyerNick);
                    }
                    else
                    {
                        FirstInquiryFixedReplyService.ReleaseReservation(
                            item.SellerNick,
                            item.BuyerNick,
                            qn.Rpa == null
                                ? "首条咨询固定回复发送失败"
                                : qn.Rpa.GetSendFailureReason(),
                            item.ShopKey);
                    }
                    return false;
                }
            }

            return true;
        }

        private static async Task<bool> SendFixedAsync(
            QN qn,
            BuyerMessageBurstItem item,
            string answer,
            string source,
            int delaySeconds = 0)
        {
            var sourceClient = qn == null ? null : qn.CDP;
            var sourceSessionId = sourceClient == null ? string.Empty : sourceClient.SessionId;
            var sourceServer = MyWebSocketServer.WSocketSvrInst;
            if (qn == null || item == null || sourceClient == null
                || sourceClient.IsInvalidated || sourceClient.IsShopIdentityRetired
                || string.IsNullOrWhiteSpace(item.ShopKey)
                || !string.Equals(sourceClient.ShopKey, item.ShopKey, StringComparison.Ordinal)
                || sourceSessionId.Length == 0 || sourceServer == null
                || !sourceServer.IsAuthoritativeShopSession(item.ShopKey, sourceSessionId)) return false;
            answer = FixedAutoReplyVariantService.Select(source, answer);
            answer = BotOutboundMessageFormatter.EnsureAiMarker((answer ?? string.Empty).Trim());
            if (string.IsNullOrWhiteSpace(answer))
            {
                Log.ErrorWithMaxCount(source + "内容为空，未发送。", 20);
                return false;
            }

            var sessionAgent = new BuyerSessionAgent();
            var generationToken = item.SessionGeneration > 0
                ? sessionAgent.GetCancellationToken(item.SellerNick, item.BuyerNick, item.SessionGeneration, item.ShopKey)
                : CancellationToken.None;
            if (item.SessionGeneration > 0
                && !sessionAgent.IsCurrent(item.SellerNick, item.BuyerNick, item.SessionGeneration, item.ShopKey))
            {
                Log.Info(source + "生成结果到达时generation已失效，禁止记录Ready和真实发送: seller="
                    + item.SellerNick + ", buyer=" + item.BuyerNick
                    + ", generation=" + item.SessionGeneration);
                return false;
            }

            var detectedAt = item.ReceivedAt == DateTime.MinValue ? DateTime.Now : item.ReceivedAt;
            var sendSucceeded = false;
            var sendCancelled = false;
            var sendFailureReason = string.Empty;
            var ctl = ResponseProgressTracker.BeginAnswer(
                item.SellerNick,
                item.BuyerNick,
                item.DisplayText,
                detectedAt,
                item.ShopKey);
            try
            {
                KnowledgeLearningService.RegisterAnswerSource(
                    item.SellerNick,
                    item.BuyerNick,
                    item.DisplayText,
                    answer,
                    source);
                ctl = ResponseProgressTracker.SetAnswerReady(
                    item.SellerNick,
                    item.BuyerNick,
                    item.DisplayText,
                    answer,
                    source,
                    detectedAt,
                    DateTime.Now,
                    item.ShopKey);
                BotRuntimeStats.RecordDisplayedAnswer(true);
                Log.Info(
                    source + "在消息合并前命中，不等待合并窗口、不检查AI接口: seller="
                    + item.SellerNick + ", buyer=" + item.BuyerNick);

                var boundedDelay = Math.Max(0, Math.Min(300, delaySeconds));
                if (boundedDelay > 0)
                {
                    Log.Info(source + "等待独立发送延迟: seller=" + item.SellerNick
                        + ", buyer=" + item.BuyerNick + ", delaySeconds=" + boundedDelay);
                    await Task.Delay(TimeSpan.FromSeconds(boundedDelay), generationToken).ConfigureAwait(false);
                    if (!Params.Robot.CanUseRobotReal || !Params.Robot.GetIsAutoReply())
                    {
                        if (ctl != null) ctl.SetSendResult(false, "未发送：延迟期间Bot开关关闭");
                        sendCancelled = true;
                        return false;
                    }
                    ShopContext verifiedShop;
                    try { verifiedShop = ShopContextLocator.ResolveRuntimeBySeller(qn); }
                    catch { verifiedShop = null; }
                    var currentClient = qn.CDP;
                    var currentServer = MyWebSocketServer.WSocketSvrInst;
                    if (verifiedShop == null
                        || !string.Equals(verifiedShop.ShopKey, item.ShopKey, StringComparison.Ordinal)
                        || !string.Equals(verifiedShop.SellerNick, item.SellerNick, StringComparison.Ordinal)
                        || currentClient == null || !ReferenceEquals(currentClient, sourceClient)
                        || currentClient.IsInvalidated || currentClient.IsShopIdentityRetired
                        || !string.Equals(currentClient.ShopKey, item.ShopKey, StringComparison.Ordinal)
                        || !string.Equals(currentClient.SessionId, sourceSessionId, StringComparison.Ordinal)
                        || !ReferenceEquals(qn.CDP, currentClient)
                        || currentServer == null
                        || !currentServer.IsAuthoritativeShopSession(item.ShopKey, sourceSessionId))
                    {
                        if (ctl != null) ctl.SetSendResult(false, "未发送：延迟期间原店铺ShopKey/CDP身份已变化");
                        sendCancelled = true;
                        Log.ErrorWithMaxCount(source + "延迟后店铺身份复核失败，已阻止跨店发送: shopRef="
                            + MyWebSocketServer.DiagnosticRef("shop", item.ShopKey)
                            + ", seller=" + item.SellerNick + ", buyer=" + item.BuyerNick, 20);
                        return false;
                    }
                }
                if (item.SessionGeneration > 0
                    && !sessionAgent.IsCurrent(item.SellerNick, item.BuyerNick, item.SessionGeneration, item.ShopKey))
                {
                    if (ctl != null) ctl.SetSendResult(false, "generation已失效，禁止发送迟到固定回复");
                    sendCancelled = true;
                    Log.Info(source + "进入真实发送前generation已失效，已阻止迟到回复: seller="
                        + item.SellerNick + ", buyer=" + item.BuyerNick
                        + ", generation=" + item.SessionGeneration);
                    return false;
                }

                // Human replies do not cancel the buyer generation, so a delayed fixed
                // reply must re-check the live conversation immediately before every send.
                Func<bool> preSendGuard = () =>
                {
                    if (!Params.Robot.CanUseRobotReal || !Params.Robot.GetIsAutoReply())
                    {
                        Log.Info(source + "固定回复发送前检测到Bot开关已关闭，取消发送");
                        return false;
                    }
                    string relevanceReason;
                    var shouldSend = ParallelReplyRelevanceGate.ShouldSend(
                        item.SellerNick,
                        item.BuyerNick,
                        item.DisplayText,
                        detectedAt,
                        out relevanceReason,
                        false,
                        item.ShopKey);
                    if (!shouldSend)
                        Log.Info(source + "固定回复最终发送门禁阻止旧答案: seller="
                            + item.SellerNick + ", buyer=" + item.BuyerNick
                            + ", reason=" + relevanceReason);
                    return shouldSend;
                };
                var ok = await qn.SendTextWithRetryAsync(
                    item.BuyerNick, answer, 3, generationToken, preSendGuard).ConfigureAwait(false);
                sendSucceeded = ok;
                sendCancelled = !ok && qn.Rpa != null && qn.Rpa.LastSendWasCancelled;
                sendFailureReason = ok
                    ? string.Empty
                    : qn.Rpa == null
                        ? "发送器不可用，未能确认实际送达状态"
                        : qn.Rpa.GetSendFailureReason();
                if (ok)
                {
                    ReplyDeduplicationService.RememberDelivered(
                        item.SellerNick,
                        item.BuyerNick,
                        answer,
                        item.ShopKey);
                }
                else if (item.SessionGeneration > 0)
                {
                    sessionAgent.TryTransition(
                        item.SellerNick,
                        item.BuyerNick,
                        item.SessionGeneration,
                        BuyerSessionAgentState.Failed,
                        "fixed_reply_send_failed",
                        item.ShopKey);
                }
                if (ctl != null)
                {
                    ctl.SetSendResult(
                        ok,
                        ok
                            ? "已发送（" + source + "，先于消息合并，未调用AI）"
                            : "发送失败：" + sendFailureReason);
                }
                Log.Info(
                    source + "前置真实发送完成: seller=" + item.SellerNick
                    + ", buyer=" + item.BuyerNick + ", success=" + ok);
                return ok;
            }
            catch (OperationCanceledException)
            {
                sendCancelled = qn.Rpa == null || !qn.Rpa.LastSendWasIndeterminate;
                if (qn.Rpa != null && qn.Rpa.LastSendWasIndeterminate)
                    sendFailureReason = qn.Rpa.GetSendFailureReason();
                if (ctl != null) ctl.SetSendResult(false, sendCancelled
                    ? "generation已失效，固定回复发送已取消"
                    : "发送结果不确定，等待回显核验：" + sendFailureReason);
                Log.Info(source + "等待发送资源/会话确认期间generation失效，已在后续UI副作用前取消: seller="
                    + item.SellerNick + ", buyer=" + item.BuyerNick
                    + ", generation=" + item.SessionGeneration);
                return false;
            }
            catch (Exception ex)
            {
                sendFailureReason = ex.Message;
                if (item.SessionGeneration > 0)
                {
                    sessionAgent.TryTransition(
                        item.SellerNick,
                        item.BuyerNick,
                        item.SessionGeneration,
                        BuyerSessionAgentState.Failed,
                        "fixed_reply_send_exception",
                        item.ShopKey);
                }
                if (ctl != null) ctl.SetSendResult(false, "发送失败：" + ex.Message);
                Log.ErrorWithMaxCount(
                    source + "前置发送异常: seller=" + item.SellerNick
                    + ", buyer=" + item.BuyerNick + ", error=" + ex.Message,
                    20);
                return false;
            }
            finally
            {
                if (sendCancelled)
                    ResponseProgressTracker.Cancel(
                        item.SellerNick, item.BuyerNick, "确定性固定回复发送前会话门禁取消", item.ShopKey);
                else if (sendSucceeded)
                    ResponseProgressTracker.Complete(item.SellerNick, item.BuyerNick, item.ShopKey);
                else
                    ResponseProgressTracker.Fail(
                        item.SellerNick, item.BuyerNick,
                        source + "答案已生成，但实际发送未确认：" + (string.IsNullOrWhiteSpace(sendFailureReason)
                            ? "发送失败或发送结果不确定"
                            : sendFailureReason), item.ShopKey);
            }
        }

        public static async Task<bool> TryHandleAsync(
            BuyerMessageBurst burst,
            BuyerMessageBurstLease lease)
        {
            if (burst == null || burst.Items == null || burst.Items.Count < 1) return false;
            var item = burst.Items[0];
            return !await HandleBeforeMergeAsync(item).ConfigureAwait(false);
        }

        private static bool TryResolveOffHours(out string answer)
        {
            answer = string.Empty;
            var cfg = BotFeatureStore.GetAutoReplyRules();
            if (cfg == null || !cfg.EnableWorkHours) return false;

            TimeSpan start;
            TimeSpan end;
            if (!TryParseClock(cfg.WorkStartTime, out start)
                || !TryParseClock(cfg.WorkEndTime, out end))
            {
                Log.ErrorWithMaxCount(
                    "下班自动回复工作时间配置无效，已停止固定回复以避免伪造09:00-18:00。 workStart="
                    + (cfg.WorkStartTime ?? string.Empty)
                    + ", workEnd=" + (cfg.WorkEndTime ?? string.Empty),
                    20);
                return false;
            }
            if (IsInsideWorkHours(DateTime.Now.TimeOfDay, start, end)) return false;

            var template = string.IsNullOrWhiteSpace(cfg.OffHoursFixedText)
                ? DefaultOffHoursReply
                : cfg.OffHoursFixedText.Trim();
            var workHours = FormatClock(start) + "-" + FormatClock(end);
            answer = template.Replace("{工作时间}", workHours);
            return !string.IsNullOrWhiteSpace(answer);
        }

        private static bool TryParseClock(string value, out TimeSpan time)
        {
            time = TimeSpan.Zero;
            value = (value ?? string.Empty).Trim();
            DateTime parsed;
            if (!DateTime.TryParseExact(
                value,
                new[] { "H:mm", "HH:mm" },
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out parsed))
            {
                return false;
            }
            time = parsed.TimeOfDay;
            return true;
        }

        private static bool IsInsideWorkHours(TimeSpan now, TimeSpan start, TimeSpan end)
        {
            if (start == end) return true;
            if (start < end) return now >= start && now < end;
            return now >= start || now < end;
        }

        private static string FormatClock(TimeSpan value)
        {
            return ((int)value.TotalHours).ToString("00") + ":" + value.Minutes.ToString("00");
        }

        private static string Key(string shopKey, string seller, string buyer)
        {
            return (shopKey ?? string.Empty).Trim()
                + "#" + (seller ?? string.Empty).Trim().ToLowerInvariant()
                + "#" + (buyer ?? string.Empty).Trim().ToLowerInvariant();
        }
    }

    /// <summary>
    /// Bounded, per-shop cache for optional paraphrases. Buyer replies always have
    /// a deterministic original-text fallback. There is deliberately NO periodic
    /// timer: an unchanged failed prompt must not generate AI bills while idle.
    /// </summary>
    internal static class FixedAutoReplyVariantService
    {
        private const int MaxAttemptsPerVersion = 3;
        private const int CacheFormat = 2;
        private sealed class VariantSnapshot
        {
            public int Version { get; set; }
            public int Attempts { get; set; }
            public DateTime NextRetryUtc { get; set; }
            public string[] Variants { get; set; }
        }

        private sealed class VariantEntry
        {
            public readonly object Gate = new object();
            public ShopContext Shop;
            public string Source;
            public string Canonical;
            public string CachePath;
            public int Attempts;
            public DateTime NextRetryUtc;
            public string[] Variants;
            public int Compiling;
        }

        private static readonly ShopScopedPathProvider Paths = new ShopScopedPathProvider();
        private static readonly ConcurrentDictionary<string, VariantEntry> Entries =
            new ConcurrentDictionary<string, VariantEntry>(StringComparer.Ordinal);
        // Business values and curly-brace placeholders must never be rewritten by AI.
        private static readonly Regex StableTokenRegex =
            new Regex(@"https?://\S+|\{[^{}\r\n]{1,80}\}|\[\[T\d+\]\]|\d+(?:[\d\.:/\-]*\d)?",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex PlaceholderRegex =
            new Regex(@"\[\[T\d+\]\]", RegexOptions.Compiled);

        public static string Select(string source, string configuredText)
        {
            var text = BotOutboundMessageFormatter.StripAiMarker(configuredText ?? string.Empty).Trim();
            if (text.Length == 0) return text;
            // Order messages may contain live order numbers, payment states and
            // other facts. Never rewrite or delay an authoritative order action.
            if (string.Equals(source, "订单固定预设", StringComparison.Ordinal)) return text;
            var shop = ShopSettingsScope.Current;
            if (shop == null) return text; // Never borrow another shop's endpoint.
            var entry = GetEntry(shop, source, text);
            if (entry == null) return text;
            EnsureCompilation(entry, true);
            var variants = entry.Variants;
            if (variants == null || variants.Length != 10) return text;
            var selected = variants[(Guid.NewGuid().GetHashCode() & int.MaxValue) % variants.Length];
            Dictionary<string, string> tokens;
            Canonicalize(text, out tokens);
            return RestoreTokens(selected, tokens);
        }

        public static void Warmup(string source, string configuredText)
        {
            var text = BotOutboundMessageFormatter.StripAiMarker(configuredText ?? string.Empty).Trim();
            if (text.Length == 0 || string.Equals(source, "订单固定预设", StringComparison.Ordinal)) return;
            var shop = ShopSettingsScope.Current;
            if (shop == null) return;
            var entry = GetEntry(shop, source, text);
            // Warmup is allowed only once for this content version. It never
            // retries an unchanged failed configuration during background sync.
            if (entry != null) EnsureCompilation(entry, false);
        }

        private static VariantEntry GetEntry(ShopContext shop, string source, string text)
        {
            var normalizedSource = (source ?? "固定自动回复").Trim();
            var contentId = shop.ShopKey + "\n" + normalizedSource + "\n" + text;
            string hash;
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(contentId));
                hash = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
            }
            try
            {
                var cacheFile = Path.Combine(Paths.GetCacheRoot(shop),
                    "fixed-reply-variants-" + hash + ".json");
                return Entries.GetOrAdd(hash, _ =>
                {
                    Dictionary<string, string> tokens;
                    var entry = new VariantEntry
                    {
                        Shop = shop,
                        Source = normalizedSource,
                        Canonical = Canonicalize(text, out tokens),
                        CachePath = cacheFile,
                        NextRetryUtc = DateTime.MinValue
                    };
                    LoadSnapshot(entry);
                    return entry;
                });
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("固定回复同义缓存不可用，保留原话术: " + ex.GetType().Name, 10);
                return null;
            }
        }

        private static void LoadSnapshot(VariantEntry entry)
        {
            try
            {
                if (!File.Exists(entry.CachePath)) return;
                var snapshot = JsonConvert.DeserializeObject<VariantSnapshot>(
                    File.ReadAllText(entry.CachePath, Encoding.UTF8));
                if (snapshot == null || snapshot.Version != CacheFormat) return;
                entry.Attempts = Math.Min(MaxAttemptsPerVersion, Math.Max(0, snapshot.Attempts));
                entry.NextRetryUtc = snapshot.NextRetryUtc;
                if (IsSafeVariantSet(entry.Canonical, snapshot.Variants, entry.Source))
                    entry.Variants = snapshot.Variants;
                else if (snapshot.Variants != null)
                    entry.Attempts = MaxAttemptsPerVersion; // Corrupted cache: fail closed.
            }
            catch (Exception ex)
            {
                entry.Attempts = MaxAttemptsPerVersion; // Do not re-bill on unreadable state.
                Log.ErrorWithMaxCount("固定回复同义缓存读取失败，保持原话术: " + ex.GetType().Name, 10);
            }
        }

        private static void SaveSnapshot(VariantEntry entry)
        {
            var snapshot = new VariantSnapshot
            {
                Version = CacheFormat,
                Attempts = entry.Attempts,
                NextRetryUtc = entry.NextRetryUtc,
                Variants = entry.Variants
            };
            // Atomic replace prevents restart between an AI request and the
            // corresponding attempt count from resetting the retry budget.
            var temp = entry.CachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonConvert.SerializeObject(snapshot), Encoding.UTF8);
                if (File.Exists(entry.CachePath))
                    File.Replace(temp, entry.CachePath, null);
                else
                    File.Move(temp, entry.CachePath);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }

        private static DateTime NextRetryTimeUtc(int attempt)
        {
            if (attempt >= MaxAttemptsPerVersion) return DateTime.MaxValue;
            return DateTime.UtcNow.AddMinutes(attempt == 1 ? 5 : 30);
        }

        private static void EnsureCompilation(VariantEntry entry, bool allowRetry)
        {
            if (entry == null) return;
            lock (entry.Gate)
            {
                if (entry.Variants != null || entry.Attempts >= MaxAttemptsPerVersion
                    || entry.NextRetryUtc > DateTime.UtcNow
                    || (!allowRetry && entry.Attempts > 0))
                    return;
                if (Interlocked.CompareExchange(ref entry.Compiling, 1, 0) != 0) return;
                // Persist the attempt BEFORE entering the network call. Restarts
                // therefore never cause unlimited charges for the same content.
                entry.Attempts++;
                entry.NextRetryUtc = NextRetryTimeUtc(entry.Attempts);
                try { SaveSnapshot(entry); }
                catch (Exception ex)
                {
                    entry.Attempts = MaxAttemptsPerVersion;
                    Interlocked.Exchange(ref entry.Compiling, 0);
                    Log.ErrorWithMaxCount("无法保存固定话术编译预算，取消AI调用: "
                        + ex.GetType().Name, 10);
                    return;
                }
            }

            Task.Run(() =>
            {
                try
                {
                    using (ShopSettingsScope.Enter(entry.Shop))
                    {
                        var messages = new JArray
                        {
                            new JObject
                            {
                                ["role"] = "system",
                                ["content"] =
                                    "你负责淘宝客服固定话术的安全同义改写。保持下班状态、事实、承诺、业务含义和所有占位符完全一致；"
                                    + "不得变更工作时间、链接、订单状态、付款、退款或支持结论。"
                                    + "只返回JSON数组，严格包含10条非空、互不重复的字符串；"
                                    + "每条必须包含全部[[T数字]]占位符且每个只出现一次。不满足要求请不要编造。"
                            },
                            new JObject
                            {
                                ["role"] = "user",
                                ["content"] = "来源：" + entry.Source + "\n原文：" + entry.Canonical
                            }
                        };
                        var result = MyOpenAI.CallStructuredChat(
                            messages, 1400, 0.5, 18, CancellationToken.None, true);
                        if (result == null || !result.Success || string.IsNullOrWhiteSpace(result.Answer))
                            throw new InvalidOperationException(result == null ? "AI接口无返回" : result.Error);
                        var array = JArray.Parse(result.Answer.Trim());
                        if (array.Count != 10 || array.Any(x => x.Type != JTokenType.String))
                            throw new InvalidOperationException("AI同义编译结果不是10条唯一文本");
                        var list = array.Values<string>()
                            .Select(x => (x ?? string.Empty).Trim())
                            .ToArray();
                        if (!IsSafeVariantSet(entry.Canonical, list, entry.Source))
                            throw new InvalidOperationException("AI同义编译结果不是10条唯一文本或未通过占位符/业务安全校验");
                        lock (entry.Gate)
                        {
                            entry.Variants = list;
                            entry.NextRetryUtc = DateTime.MaxValue;
                            SaveSnapshot(entry);
                        }
                        Log.Info("固定自动回复同义编译完成: source=" + entry.Source
                            + ", variants=10, canonicalChars=" + entry.Canonical.Length);
                    }
                }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount(
                        "固定自动回复同义编译失败，保留原文；仅在后续真实回复触发且达到退避时间时有限重试: source="
                        + entry.Source + ", attempt=" + entry.Attempts + "/" + MaxAttemptsPerVersion
                        + ", error=" + ex.GetType().Name + ": " + ex.Message, 30);
                }
                finally
                {
                    Interlocked.Exchange(ref entry.Compiling, 0);
                }
            });
        }

        private static bool IsSafeVariantSet(string canonical, string[] variants, string source)
        {
            if (variants == null || variants.Length != 10
                || variants.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 2000)
                || variants.Distinct(StringComparer.Ordinal).Count() != 10)
                return false;
            // Exact multiplicity check, not merely Contains: a model must not
            // drop, duplicate, invent or mangle any protected business token.
            var placeholders = PlaceholderRegex.Matches(canonical)
                .Cast<Match>().Select(x => x.Value).ToArray();
            var expected = placeholders.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            foreach (var variant in variants)
            {
                var found = PlaceholderRegex.Matches(variant)
                    .Cast<Match>().Select(x => x.Value)
                    .OrderBy(x => x, StringComparer.Ordinal).ToArray();
                if (!expected.SequenceEqual(found, StringComparer.Ordinal))
                    return false;
                if (variant.Contains("[[T") && Regex.Matches(variant, @"\[\[T").Count != found.Length)
                    return false;
                if (canonical.Contains("不支持") && !variant.Contains("不支持")) return false;
                if (canonical.Contains("已付款") && !variant.Contains("已付款")) return false;
                if (canonical.Contains("未付款") && !variant.Contains("未付款")) return false;
                if (string.Equals(source, "下班自动回复", StringComparison.Ordinal)
                    && (variant.Contains("已上班") || variant.Contains("正在上班")
                        || !(variant.Contains("下班") || variant.Contains("休息")
                             || variant.Contains("非工作时间") || variant.Contains("非营业时间"))))
                    return false;
            }
            return true;
        }

        private static string Canonicalize(string text, out Dictionary<string, string> tokens)
        {
            var stableTokens = new Dictionary<string, string>(StringComparer.Ordinal);
            var index = 0;
            var canonical = StableTokenRegex.Replace(text, match =>
            {
                var key = "[[T" + index++ + "]]";
                stableTokens[key] = match.Value;
                return key;
            });
            tokens = stableTokens;
            return canonical;
        }

        private static string RestoreTokens(string variant, Dictionary<string, string> tokens)
        {
            var result = variant ?? string.Empty;
            foreach (var pair in tokens) result = result.Replace(pair.Key, pair.Value);
            return result.Trim();
        }
    }

    internal sealed class LocalShortReplyEntry
    {
        public string Id { get; set; }
        public bool Enabled { get; set; }
        public string Category { get; set; }
        public string Phrases { get; set; }
        public string Reply { get; set; }
        public string UpdatedAt { get; set; }
    }

    internal static class LocalShortReplyService
    {
        internal const string ConfigFileName = "local-short-replies.json";
        // One-time additive migration: existing installations retain their
        // customized/disabled rules; never re-add greetings after an operator
        // subsequently deletes them.
        private const string GreetingMigrationSuffix = ".greeting-v1";
        private const int MaxNormalizedPhraseLength = 24;
        private static readonly object Sync = new object();
        private static readonly ShopScopedPathProvider Paths = new ShopScopedPathProvider();
        private static readonly Dictionary<string, CacheState> Cache =
            new Dictionary<string, CacheState>(StringComparer.OrdinalIgnoreCase);
        private static readonly Regex CollapsedWhitespace = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly Regex TrailingSafePunctuation =
            new Regex(@"[。！!，,、~～\.]+$", RegexOptions.Compiled);

        private sealed class CacheState
        {
            public long LastWriteTicks;
            public List<LocalShortReplyEntry> Entries;
        }

        public static bool TryResolve(
            string seller,
            string buyerText,
            out string reply,
            out string matchedPhrase,
            bool previewOnly = false)
        {
            reply = string.Empty;
            matchedPhrase = string.Empty;
            var normalized = NormalizePhrase(buyerText);
            if (normalized.Length == 0 || normalized.Length > MaxNormalizedPhraseLength) return false;

            try
            {
                var shop = ShopContextLocator.ResolveCurrentOrBySellerNick(seller);
                var entries = Load(shop, previewOnly);
                foreach (var entry in entries)
                {
                    if (entry == null || !entry.Enabled || string.IsNullOrWhiteSpace(entry.Reply)) continue;
                    foreach (var phrase in SplitPhrases(entry.Phrases))
                    {
                        if (!string.Equals(NormalizePhrase(phrase), normalized, StringComparison.Ordinal)) continue;
                        reply = BotFeatureStore.ApplyOutputPolicy(entry.Reply.Trim());
                        matchedPhrase = phrase.Trim();
                        return !string.IsNullOrWhiteSpace(reply);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("读取短语直答失败，继续普通消息链路: seller="
                    + (seller ?? string.Empty) + ", error=" + ex.Message, 20);
            }
            return false;
        }

        public static List<LocalShortReplyEntry> LoadForCurrentUi()
        {
            var shop = ShopSettingsScope.Current ?? ShopContextLocator.ResolveCurrentForUi();
            return Load(shop);
        }

        public static void SaveForCurrentUi(IEnumerable<LocalShortReplyEntry> entries)
        {
            var shop = ShopSettingsScope.Current ?? ShopContextLocator.ResolveCurrentForUi();
            Save(shop, entries, true);
        }

        public static void RestoreDefaultsForCurrentUi()
        {
            SaveForCurrentUi(CreateDefaults());
        }

        // V2 navigation must never use the globally selected ShopKey when
        // the knowledge center is explicitly opened for another seller.
        public static List<LocalShortReplyEntry> LoadForSellerUi(string seller)
        {
            return Load(ShopContextLocator.ResolveCurrentOrBySellerNick(seller));
        }

        public static void SaveForSellerUi(string seller, IEnumerable<LocalShortReplyEntry> entries,
            IEnumerable<LocalShortReplyEntry> expectedCatalog = null)
        {
            Save(ShopContextLocator.ResolveCurrentOrBySellerNick(seller), entries, true, expectedCatalog);
        }

        public static void RestoreDefaultsForSellerUi(string seller)
        {
            SaveForSellerUi(seller, CreateDefaults());
        }

        public static List<LocalShortReplyEntry> CreateDefaults()
        {
            var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            return new List<LocalShortReplyEntry>
            {
                Make("default-confirm", "确认/接受",
                    "好|好的|好呀|好啊|好哒|好嘞|好呢|好哦|行|行的|行吧|可以|可以的|没问题|没问题的|成|成的|OK|ok|Okay|okay|okk|嗯|嗯嗯|恩|恩恩|哦|哦哦|噢|嗯好|嗯好的|哦好|哦好的",
                    "好的。", now),
                Make("default-received", "收到/知悉",
                    "收到|收到了|收到啦|收到哈|知道了|知道啦|晓得了|明白|明白了|了解|了解了|清楚了|记住了|我知道了|我明白了",
                    "好的。", now),
                Make("default-affirmative", "肯定确认",
                    "是|是的|对|对的|对啊|对哦|没错|没错的|就是|就是的",
                    "好的。", now),
                Make("default-greeting", "问候/在线",
                    "你好|您好|你好呀|你好啊|亲你好|哈喽|hello|hi|在么|在吗|在不在|有人吗|请问在吗|请问在么|客服在吗|客服在么|亲在吗|亲在么|亲亲在吗|亲亲在么|哈喽在吗|哈喽在么",
                    "您好，在的，请问有什么可以帮您？", now),
                Make("default-thanks", "感谢",
                    "谢谢|谢谢你|谢谢亲|谢啦|谢了|多谢|感谢|感谢你|辛苦了|辛苦啦|麻烦你了|麻烦了|有劳了",
                    "不客气。", now),
                Make("default-confirm-thanks", "确认并感谢",
                    "好的谢谢|好的谢谢你|好谢谢|行谢谢|可以谢谢|知道了谢谢|明白了谢谢|收到谢谢|谢谢啦|谢谢哈|谢谢啊",
                    "不客气。", now),
                Make("default-solved", "已解决/完成",
                    "好了|已经好了|弄好了|搞定了|解决了|已解决|可以了|能用了|正常了|恢复了|没事了|成功了|已经成功了",
                    "好的，解决了就行。", now),
                Make("default-wait", "稍等/正在操作",
                    "稍等|稍等一下|等一下|等下|等会|等一会|等一会儿|我看看|我看下|我看一下|我试试|我试一下|我操作一下|我操作下|我去试试|我先试试|我弄一下|我弄下|我处理一下",
                    "好的，您先操作，有问题再告诉我。", now),
                Make("default-later", "稍后处理",
                    "晚点弄|晚点试|一会儿试|我晚点试试|等会试|等会儿试|过会试|稍后试试|我稍后试试|晚点联系|稍后联系",
                    "好的，您先忙，有需要再联系我们。", now),
                Make("default-no-need", "暂不需要",
                    "不用了|不用啦|不需要了|暂时不用|暂时不用了|先不用|先不用了|算了|不麻烦了|先这样|这样就行|这样可以了",
                    "好的。", now),
                Make("default-apology", "道歉回应",
                    "不好意思|不好意思啊|不好意思哈|抱歉|抱歉啊|对不起|对不住",
                    "没关系。", now),
                Make("default-praise", "表扬/认可",
                    "很好|挺好的|不错|真不错|可以的很|服务很好|服务不错|你真好|太好了|太棒了",
                    "谢谢认可。", now),
                Make("default-bye", "告别",
                    "再见|拜拜|拜|回见|下次再聊|下次联系|回头联系|有需要再找你|有需要再联系|先这样吧",
                    "好的，有需要再联系我们。", now),
                Make("default-night", "晚安",
                    "晚安|晚安啦|早点休息|休息吧",
                    "晚安，有需要再联系我们。", now),
                Make("default-laugh", "轻松回应",
                    "哈哈|哈哈哈|嘿嘿|嘻嘻",
                    "哈哈，好的。", now)
            };
        }

        internal static List<string> SplitPhrases(string value)
        {
            return (value ?? string.Empty)
                .Split(new[] { '|', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        internal static string NormalizePhrase(string value)
        {
            value = (value ?? string.Empty).Normalize(NormalizationForm.FormKC).Trim().ToLowerInvariant();
            value = CollapsedWhitespace.Replace(value, string.Empty);
            value = TrailingSafePunctuation.Replace(value, string.Empty).Trim();
            return value;
        }

        private static LocalShortReplyEntry Make(
            string id,
            string category,
            string phrases,
            string reply,
            string updatedAt)
        {
            return new LocalShortReplyEntry
            {
                Id = id,
                Enabled = true,
                Category = category,
                Phrases = phrases,
                Reply = reply,
                UpdatedAt = updatedAt
            };
        }

        private static List<LocalShortReplyEntry> Load(ShopContext shop, bool previewOnly = false)
        {
            if (shop == null) throw new ArgumentNullException("shop");
            var path = Paths.GetConfigPath(shop, ConfigFileName);
            lock (Sync)
            {
                if (!File.Exists(path))
                {
                    var defaults = CreateDefaults();
                    if (!previewOnly) SaveLocked(path, defaults, false);
                    return Clone(defaults);
                }

                var ticks = File.GetLastWriteTimeUtc(path).Ticks;
                CacheState cached;
                if (Cache.TryGetValue(path, out cached)
                    && cached != null
                    && cached.LastWriteTicks == ticks
                    && cached.Entries != null
                    && File.Exists(path + GreetingMigrationSuffix))
                {
                    return Clone(cached.Entries);
                }

                List<LocalShortReplyEntry> entries;
                try
                {
                    entries = JsonConvert.DeserializeObject<List<LocalShortReplyEntry>>(
                        File.ReadAllText(path, Encoding.UTF8));
                    if (entries == null) throw new InvalidOperationException("短语直答配置不是有效的规则列表。");
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("短语直答配置损坏，已停止使用该配置：" + ex.Message, ex);
                }
                entries = NormalizeEntries(entries, false);
                var markerPath = path + GreetingMigrationSuffix;
                if (!File.Exists(markerPath))
                {
                    var greetings = CreateDefaults().First(x => x.Id == "default-greeting");
                    var alreadyCovered = entries.Any(x => x.Id == greetings.Id
                        || SplitPhrases(x.Phrases).Any(p => string.Equals(
                            NormalizePhrase(p), "你好", StringComparison.Ordinal)
                            || string.Equals(NormalizePhrase(p), "在吗", StringComparison.Ordinal)));
                    if (!alreadyCovered)
                    {
                        entries.Add(greetings);
                        if (!previewOnly)
                        {
                            SaveLocked(path, entries, false);
                            ticks = File.GetLastWriteTimeUtc(path).Ticks;
                        }
                    }
                    // Non-fatal marker write; the rule's stable ID also prevents
                    // repeated additions if the marker write is interrupted.
                    if (previewOnly) return Clone(entries);
                    try { File.WriteAllText(markerPath, "1", Encoding.UTF8); }
                    catch (Exception ex) { Log.Info("短语直答问候迁移标记写入失败：" + ex.Message); }
                }
                Cache[path] = new CacheState { LastWriteTicks = ticks, Entries = Clone(entries) };
                return Clone(entries);
            }
        }

        private static void Save(
            ShopContext shop,
            IEnumerable<LocalShortReplyEntry> entries,
            bool failOnDuplicate,
            IEnumerable<LocalShortReplyEntry> expectedCatalog = null)
        {
            if (shop == null) throw new ArgumentNullException("shop");
            var path = Paths.GetConfigPath(shop, ConfigFileName);
            var normalized = NormalizeEntries(entries, failOnDuplicate);
            lock (Sync)
            {
                if (expectedCatalog != null && !string.Equals(
                    JsonConvert.SerializeObject(expectedCatalog),
                    JsonConvert.SerializeObject(Load(shop)), StringComparison.Ordinal))
                    throw new InvalidOperationException("短语直答已被其他窗口修改，请刷新后再操作。");
                SaveLocked(path, normalized, failOnDuplicate);
            }
        }

        private static void SaveLocked(
            string path,
            IEnumerable<LocalShortReplyEntry> entries,
            bool failOnDuplicate)
        {
            var normalized = NormalizeEntries(entries, failOnDuplicate);
            var json = JsonConvert.SerializeObject(normalized, Formatting.Indented);
            string error;
            if (!CrossProcessAtomicStateFile.WriteAllTextAtomic(path, json, 3, 50, out error))
                throw new IOException("短语直答规则原子保存失败：" + error);

            var ticks = File.GetLastWriteTimeUtc(path).Ticks;
            Cache[path] = new CacheState { LastWriteTicks = ticks, Entries = Clone(normalized) };
        }

        private static List<LocalShortReplyEntry> NormalizeEntries(
            IEnumerable<LocalShortReplyEntry> entries,
            bool failOnDuplicate)
        {
            var result = new List<LocalShortReplyEntry>();
            var seen = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var raw in entries ?? new LocalShortReplyEntry[0])
            {
                if (raw == null) continue;
                var phrases = new List<string>();
                foreach (var phrase in SplitPhrases(raw.Phrases))
                {
                    var normalized = NormalizePhrase(phrase);
                    if (normalized.Length == 0 || normalized.Length > MaxNormalizedPhraseLength) continue;
                    string owner;
                    if (seen.TryGetValue(normalized, out owner))
                    {
                        if (failOnDuplicate)
                            throw new InvalidOperationException("短语直答触发词重复：“" + phrase + "”同时存在于“" + owner + "”等规则中。请保留一处。 ");
                        continue;
                    }
                    seen[normalized] = string.IsNullOrWhiteSpace(raw.Category) ? "未分类" : raw.Category.Trim();
                    phrases.Add(phrase.Trim());
                }
                if (phrases.Count == 0 || string.IsNullOrWhiteSpace(raw.Reply)) continue;
                result.Add(new LocalShortReplyEntry
                {
                    Id = string.IsNullOrWhiteSpace(raw.Id) ? Guid.NewGuid().ToString("N") : raw.Id.Trim(),
                    Enabled = raw.Enabled,
                    Category = string.IsNullOrWhiteSpace(raw.Category) ? "通用" : raw.Category.Trim(),
                    Phrases = string.Join("|", phrases),
                    Reply = raw.Reply.Trim(),
                    UpdatedAt = string.IsNullOrWhiteSpace(raw.UpdatedAt)
                        ? DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                        : raw.UpdatedAt.Trim()
                });
            }
            return result;
        }

        internal static LocalShortReplyEntry Clone(LocalShortReplyEntry entry)
        {
            if (entry == null) return null;
            return new LocalShortReplyEntry
            {
                Id = entry.Id,
                Enabled = entry.Enabled,
                Category = entry.Category,
                Phrases = entry.Phrases,
                Reply = entry.Reply,
                UpdatedAt = entry.UpdatedAt
            };
        }

        private static List<LocalShortReplyEntry> Clone(IEnumerable<LocalShortReplyEntry> entries)
        {
            return (entries ?? new LocalShortReplyEntry[0]).Select(Clone).Where(x => x != null).ToList();
        }
    }
}

namespace Bot.Knowledge
{
    internal static class LocalShortReplyUi
    {
        // Compatibility shim for older runtime callers. The legacy tab injection into
        // KnowledgeCenterWindow was removed; KnowledgeCenterV2Shell now owns navigation
        // and hosts the phrase direct-answer manager under Knowledge Management.
        public static void Initialize()
        {
        }
    }

    internal sealed class LocalShortReplyManagerControl : UserControl
    {
        private readonly ObservableCollection<Bot.ChromeNs.LocalShortReplyEntry> _view =
            new ObservableCollection<Bot.ChromeNs.LocalShortReplyEntry>();
        private List<Bot.ChromeNs.LocalShortReplyEntry> _all =
            new List<Bot.ChromeNs.LocalShortReplyEntry>();
        private readonly TextBox _search = new TextBox();
        private readonly DataGrid _grid = new DataGrid();
        private readonly TextBlock _status = new TextBlock();
        private readonly string _seller;
        private readonly string _shopKey;
        private string _loadError = "短语直答尚未成功读取。";
        private List<Bot.ChromeNs.LocalShortReplyEntry> _baseline;
        private Button _operationButton;
        private MenuItem _editItem;
        private MenuItem _toggleItem;
        private MenuItem _deleteItem;
        private string _selectedId = string.Empty;
        private string _appliedQuery = string.Empty;

        public LocalShortReplyManagerControl(string seller, string shopKey)
        {
            _seller = (seller ?? string.Empty).Trim();
            _shopKey = (shopKey ?? string.Empty).Trim();
            Build();
            Loaded += delegate { RefreshData(); };
        }

        private void Build()
        {
            var root = new DockPanel { Margin = new Thickness(12), LastChildFill = true };
            KnowledgeV2ControlStyle.ApplyWorkspaceResources(root.Resources);
            Content = root;

            var intro = new TextBlock
            {
                Text = "管理无需调用 AI 的短语直答，例如简短确认、感谢和收尾回复。仅做完整短语精确匹配；例如“好的”会命中，“好的怎么充值”不会命中。规则按当前店铺独立保存，与商品链接固定话术及知识库答案分开。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(91, 102, 121)),
                Margin = new Thickness(0, 0, 0, 10)
            };
            DockPanel.SetDock(intro, Dock.Top);
            root.Children.Add(intro);

            var tools = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            DockPanel.SetDock(tools, Dock.Top);
            root.Children.Add(tools);

            _search.Width = 210;
            _search.Height = 32;
            _search.ToolTip = "输入分类、触发短语或回复内容，点击搜索或按 Enter 应用";
            KnowledgeV2ControlStyle.ApplyTextBox(_search);
            _search.TextChanged += delegate { UpdateSearchState(); };
            _search.KeyDown += delegate(object sender, System.Windows.Input.KeyEventArgs args)
            {
                if (args.Key != System.Windows.Input.Key.Enter) return;
                args.Handled = true;
                Search();
            };
            tools.Children.Add(_search);
            AddButton(tools, "搜索", 68, delegate { Search(); });
            AddButton(tools, "新增", 76, delegate { AddNew(); });

            _operationButton = KnowledgeV2ControlStyle.Button("操作", 76);
            _operationButton.ToolTip = "编辑、启用/停用、删除及导入导出等维护操作";
            ConfigureOperationMenu(_operationButton);
            tools.Children.Add(_operationButton);

            _status.Margin = new Thickness(0, 8, 0, 0);
            _status.Foreground = new SolidColorBrush(Color.FromRgb(91, 102, 121));
            _status.FontSize = 11;
            DockPanel.SetDock(_status, Dock.Bottom);
            root.Children.Add(_status);

            _grid.AutoGenerateColumns = false;
            _grid.CanUserAddRows = false;
            _grid.IsReadOnly = true;
            _grid.SelectionMode = DataGridSelectionMode.Single;
            _grid.ItemsSource = _view;
            _grid.HeadersVisibility = DataGridHeadersVisibility.Column;
            _grid.MouseDoubleClick += delegate { EditSelected(); };
            _grid.SelectionChanged += delegate
            {
                var selected = _grid.SelectedItem as Bot.ChromeNs.LocalShortReplyEntry;
                _selectedId = selected == null ? string.Empty : selected.Id ?? string.Empty;
                UpdateSelectionActions();
            };
            _grid.Columns.Add(new DataGridCheckBoxColumn
            {
                Header = "启用",
                Binding = new Binding("Enabled"),
                Width = 55,
                IsReadOnly = true
            });
            _grid.Columns.Add(new DataGridTextColumn
            {
                Header = "分类",
                Binding = new Binding("Category"),
                Width = 110,
                IsReadOnly = true
            });
            _grid.Columns.Add(new DataGridTextColumn
            {
                Header = "精确触发短语（| 分隔）",
                Binding = new Binding("Phrases"),
                Width = new DataGridLength(2, DataGridLengthUnitType.Star),
                IsReadOnly = true
            });
            _grid.Columns.Add(new DataGridTextColumn
            {
                Header = "直接回复",
                Binding = new Binding("Reply"),
                Width = new DataGridLength(1.2, DataGridLengthUnitType.Star),
                IsReadOnly = true
            });
            root.Children.Add(_grid);
            UpdateSelectionActions();
        }

        private static Button AddButton(Panel panel, string text, double width, Action handler)
        {
            var button = KnowledgeV2ControlStyle.Button(text, width);
            button.Click += delegate { if (handler != null) handler(); };
            panel.Children.Add(button);
            return button;
        }

        private void ConfigureOperationMenu(Button operation)
        {
            var menu = new ContextMenu();
            _editItem = new MenuItem { Header = "编辑所选" };
            _editItem.Click += delegate { EditSelected(); };
            _toggleItem = new MenuItem { Header = "启用/停用所选" };
            _toggleItem.Click += delegate { ToggleSelected(); };
            _deleteItem = new MenuItem { Header = "删除所选" };
            _deleteItem.Click += delegate { DeleteSelected(); };
            menu.Items.Add(_editItem);
            menu.Items.Add(_toggleItem);
            menu.Items.Add(_deleteItem);
            menu.Items.Add(new Separator());

            var restore = new MenuItem { Header = "恢复默认模板" };
            restore.Click += delegate { RestoreDefaults(); };
            var import = new MenuItem { Header = "导入 JSON…" };
            import.Click += delegate { ImportJson(); };
            var export = new MenuItem { Header = "导出 JSON…" };
            export.Click += delegate { ExportJson(); };
            menu.Items.Add(restore);
            menu.Items.Add(import);
            menu.Items.Add(export);

            operation.ContextMenu = menu;
            operation.Click += delegate
            {
                UpdateSelectionActions();
                menu.PlacementTarget = operation;
                menu.IsOpen = true;
            };
        }

        private bool IsSearchPending()
        {
            return !string.Equals(
                (_search.Text ?? string.Empty).Trim(),
                _appliedQuery,
                StringComparison.OrdinalIgnoreCase);
        }

        private void UpdateSearchState()
        {
            if (IsSearchPending())
            {
                _status.Text = "搜索条件已修改，点击“搜索”或按 Enter 应用；应用前暂停对当前列表记录的修改。";
                UpdateSelectionActions();
                return;
            }

            // Restoring the applied query also restores the current count/status summary.
            ApplyFilter();
        }

        private void UpdateSelectionActions()
        {
            var selected = _grid == null ? null : _grid.SelectedItem as Bot.ChromeNs.LocalShortReplyEntry;
            var canMutate = selected != null && !IsSearchPending() && _baseline != null;
            if (_editItem != null) _editItem.IsEnabled = canMutate;
            if (_toggleItem != null)
            {
                _toggleItem.IsEnabled = canMutate;
                _toggleItem.Header = selected == null
                    ? "启用/停用所选"
                    : selected.Enabled ? "停用所选" : "启用所选";
            }
            if (_deleteItem != null) _deleteItem.IsEnabled = canMutate;
            if (_operationButton != null)
                _operationButton.ToolTip = selected == null
                    ? "可导入、导出或恢复默认模板；选择一条记录后可编辑、启停或删除"
                    : "当前选择：" + (string.IsNullOrWhiteSpace(selected.Category) ? "未分类规则" : selected.Category)
                        + (IsSearchPending() ? "；请先应用新的搜索条件" : "；可编辑、启停或删除");
        }

        private void Search()
        {
            _appliedQuery = (_search.Text ?? string.Empty).Trim();
            ApplyFilter(string.Empty);
        }

        private void RefreshData(string preferredId = null)
        {
            var keepId = preferredId ?? _selectedId;
            try
            {
                var shop = KnowledgeCenterV2Context.RequireExactShop(_seller, _shopKey);
                using (ShopSettingsScope.Enter(shop))
                    _all = Bot.ChromeNs.LocalShortReplyService.LoadForSellerUi(_seller);
                _baseline = _all.Select(x => Bot.ChromeNs.LocalShortReplyService.Clone(x)).ToList();
                _loadError = string.Empty;
                ApplyFilter(keepId);
            }
            catch (Exception ex)
            {
                _baseline = null;
                _loadError = "读取短语直答失败，已暂停普通修改：" + ex.Message;
                _all = new List<Bot.ChromeNs.LocalShortReplyEntry>();
                ApplyFilter(string.Empty);
            }
        }

        private void ApplyFilter(string preferredId = null)
        {
            var keepId = preferredId ?? (_grid.SelectedItem as Bot.ChromeNs.LocalShortReplyEntry)?.Id ?? _selectedId;
            var query = _appliedQuery;
            _view.Clear();
            foreach (var entry in _all.Where(x => Match(x, query))) _view.Add(entry);

            var selected = string.IsNullOrWhiteSpace(keepId)
                ? null : _view.FirstOrDefault(x => string.Equals(x.Id, keepId, StringComparison.Ordinal));
            _grid.SelectedItem = selected;
            _selectedId = selected == null ? string.Empty : selected.Id ?? string.Empty;
            UpdateSelectionActions();

            var phraseCount = _all.Sum(x => Bot.ChromeNs.LocalShortReplyService.SplitPhrases(x.Phrases).Count);
            var enabledCount = _all.Count(x => x != null && x.Enabled);
            _status.Text = _baseline == null ? _loadError : "共 " + _all.Count + " 组（启用 " + enabledCount + " 组）、"
                + phraseCount + " 个精确触发短语；当前显示 " + _view.Count
                + " 组。命中后直接走现有可靠发送链，不调用 AI，也不会进入知识学习。";
            UpdateSelectionActions();
        }

        private static bool Match(Bot.ChromeNs.LocalShortReplyEntry entry, string query)
        {
            if (entry == null) return false;
            if (string.IsNullOrWhiteSpace(query)) return true;
            return ((entry.Category ?? string.Empty) + " " + (entry.Phrases ?? string.Empty) + " " + (entry.Reply ?? string.Empty))
                .IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private bool EnsureCatalogLoaded()
        {
            if (_baseline != null) return true;
            _status.Text = _loadError;
            return false;
        }

        private void AddNew()
        {
            if (!EnsureCatalogLoaded()) return;
            var item = new Bot.ChromeNs.LocalShortReplyEntry
            {
                Id = Guid.NewGuid().ToString("N"),
                Enabled = true,
                Category = "通用",
                Phrases = string.Empty,
                Reply = "好的。",
                UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            };
            if (!OpenEditor(item)) return;
            _all.Add(item);
            SaveAndRefresh(item.Id);
        }

        private void EditSelected()
        {
            if (!EnsureCatalogLoaded()) return;
            if (IsSearchPending())
            {
                _status.Text = "搜索条件尚未应用，请先点击“搜索”或按 Enter，再执行当前记录操作。";
                return;
            }
            var selected = _grid.SelectedItem as Bot.ChromeNs.LocalShortReplyEntry;
            if (selected == null) return;
            var edited = Bot.ChromeNs.LocalShortReplyService.Clone(selected);
            if (!OpenEditor(edited)) return;
            var index = _all.FindIndex(x => x != null && string.Equals(x.Id, selected.Id, StringComparison.Ordinal));
            if (index < 0) return;
            _all[index] = edited;
            SaveAndRefresh(edited.Id);
        }

        private bool OpenEditor(Bot.ChromeNs.LocalShortReplyEntry item)
        {
            var window = new LocalShortReplyEditWindow(item) { Owner = Window.GetWindow(this) };
            return window.ShowDialog() == true;
        }

        private void ToggleSelected()
        {
            if (!EnsureCatalogLoaded()) return;
            if (IsSearchPending())
            {
                _status.Text = "搜索条件尚未应用，请先点击“搜索”或按 Enter，再执行当前记录操作。";
                return;
            }
            var selected = _grid.SelectedItem as Bot.ChromeNs.LocalShortReplyEntry;
            if (selected == null) return;
            var selectedId = selected.Id;
            selected.Enabled = !selected.Enabled;
            selected.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            SaveAndRefresh(selectedId);
        }

        private void DeleteSelected()
        {
            if (!EnsureCatalogLoaded()) return;
            if (IsSearchPending())
            {
                _status.Text = "搜索条件尚未应用，请先点击“搜索”或按 Enter，再执行当前记录操作。";
                return;
            }
            var selected = _grid.SelectedItem as Bot.ChromeNs.LocalShortReplyEntry;
            if (selected == null) return;
            if (MessageBox.Show(
                Window.GetWindow(this),
                "确定删除所选短语直答规则吗？",
                "短语直答",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _all.RemoveAll(x => x != null && string.Equals(x.Id, selected.Id, StringComparison.Ordinal));
            SaveAndRefresh(string.Empty);
        }

        private void RestoreDefaults()
        {
            if (MessageBox.Show(
                Window.GetWindow(this),
                "恢复默认模板会覆盖当前店铺的全部短语直答规则，但不会修改普通知识库。是否继续？",
                "恢复默认短语直答模板",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try
            {
                var shop = KnowledgeCenterV2Context.RequireExactShop(_seller, _shopKey);
                using (ShopSettingsScope.Enter(shop))
                    Bot.ChromeNs.LocalShortReplyService.RestoreDefaultsForSellerUi(_seller);
                RefreshData(string.Empty);
            }
            catch (Exception ex)
            {
                MessageBox.Show("恢复默认模板失败：" + ex.Message, "短语直答", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ImportJson()
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "导入短语直答",
                Filter = "JSON文件 (*.json)|*.json|所有文件 (*.*)|*.*"
            };
            if (dialog.ShowDialog() != true) return;
            try
            {
                var list = JsonConvert.DeserializeObject<List<Bot.ChromeNs.LocalShortReplyEntry>>(
                    File.ReadAllText(dialog.FileName, Encoding.UTF8));
                if (list == null) throw new InvalidOperationException("JSON中没有短语直答数据。");
                if (MessageBox.Show(
                    Window.GetWindow(this),
                    "导入将覆盖当前店铺的短语直答规则。是否继续？",
                    "导入短语直答",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                var shop = KnowledgeCenterV2Context.RequireExactShop(_seller, _shopKey);
                using (ShopSettingsScope.Enter(shop))
                    Bot.ChromeNs.LocalShortReplyService.SaveForSellerUi(_seller, list);
                RefreshData(string.Empty);
            }
            catch (Exception ex)
            {
                MessageBox.Show("导入失败：" + ex.Message, "短语直答", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ExportJson()
        {
            if (!EnsureCatalogLoaded()) return;
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出短语直答",
                FileName = "local-short-replies.json",
                Filter = "JSON文件 (*.json)|*.json"
            };
            if (dialog.ShowDialog() != true) return;
            try
            {
                File.WriteAllText(
                    dialog.FileName,
                    JsonConvert.SerializeObject(_all, Formatting.Indented),
                    new UTF8Encoding(false));
                _status.Text = "已导出：" + dialog.FileName;
            }
            catch (Exception ex)
            {
                MessageBox.Show("导出失败：" + ex.Message, "短语直答", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void SaveAndRefresh(string preferredId = null)
        {
            if (!EnsureCatalogLoaded()) return;
            var keepId = preferredId ?? _selectedId;
            try
            {
                var shop = KnowledgeCenterV2Context.RequireExactShop(_seller, _shopKey);
                using (ShopSettingsScope.Enter(shop))
                    Bot.ChromeNs.LocalShortReplyService.SaveForSellerUi(_seller, _all, _baseline);
                RefreshData(keepId);
            }
            catch (Exception ex)
            {
                MessageBox.Show("保存短语直答失败：" + ex.Message, "短语直答", MessageBoxButton.OK, MessageBoxImage.Error);
                RefreshData(keepId);
            }
        }
    }

    internal sealed class LocalShortReplyEditWindow : Window
    {
        private readonly Bot.ChromeNs.LocalShortReplyEntry _entry;
        private readonly CheckBox _enabled = new CheckBox();
        private readonly TextBox _category = new TextBox();
        private readonly TextBox _phrases = new TextBox();
        private readonly TextBox _reply = new TextBox();

        public LocalShortReplyEditWindow(Bot.ChromeNs.LocalShortReplyEntry entry)
        {
            if (entry == null) throw new ArgumentNullException("entry");
            _entry = entry;
            Title = "编辑短语直答";
            Width = 620;
            Height = 500;
            MinWidth = 560;
            MinHeight = 420;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.CanResize;
            Background = new SolidColorBrush(Color.FromRgb(248, 250, 253));
            Build();
        }

        private void Build()
        {
            var root = new DockPanel { Margin = new Thickness(16), LastChildFill = true };
            KnowledgeV2ControlStyle.ApplyWorkspaceResources(root.Resources);
            Content = root;

            var buttons = new WrapPanel
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 12, 0, 0)
            };
            DockPanel.SetDock(buttons, Dock.Bottom);
            root.Children.Add(buttons);
            var cancel = KnowledgeV2ControlStyle.Button("取消", 80);
            cancel.Margin = new Thickness(8, 0, 0, 0);
            cancel.Click += delegate { DialogResult = false; };
            var save = KnowledgeV2ControlStyle.Button("保存", 80);
            save.Margin = new Thickness(8, 0, 0, 0);
            save.Click += delegate { Save(); };
            buttons.Children.Add(cancel);
            buttons.Children.Add(save);

            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var body = new StackPanel();
            scroll.Content = body;
            root.Children.Add(scroll);

            _enabled.Content = "启用这组短语直答";
            _enabled.IsChecked = _entry.Enabled;
            _enabled.Margin = new Thickness(0, 0, 0, 10);
            body.Children.Add(_enabled);

            body.Children.Add(Label("分类"));
            _category.Text = _entry.Category ?? string.Empty;
            _category.Height = 32;
            KnowledgeV2ControlStyle.ApplyTextBox(_category);
            body.Children.Add(_category);

            body.Children.Add(Label("精确触发短语（使用 | 分隔多个说法）"));
            _phrases.Text = _entry.Phrases ?? string.Empty;
            _phrases.AcceptsReturn = true;
            _phrases.TextWrapping = TextWrapping.Wrap;
            _phrases.MinHeight = 110;
            _phrases.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            KnowledgeV2ControlStyle.ApplyTextBox(_phrases);
            body.Children.Add(_phrases);
            body.Children.Add(new TextBlock
            {
                Text = "仅完整短语匹配；会忽略大小写、空格以及末尾的句号/感叹号等安全标点，但不会去掉问号，也不会做包含或模糊匹配。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(112, 124, 141)),
                FontSize = 11,
                Margin = new Thickness(0, 5, 0, 10)
            });

            body.Children.Add(Label("直接回复内容"));
            _reply.Text = _entry.Reply ?? string.Empty;
            _reply.AcceptsReturn = true;
            _reply.TextWrapping = TextWrapping.Wrap;
            _reply.MinHeight = 90;
            _reply.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            KnowledgeV2ControlStyle.ApplyTextBox(_reply);
            body.Children.Add(_reply);
        }

        private static TextBlock Label(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(45, 59, 78)),
                Margin = new Thickness(0, 10, 0, 5)
            };
        }

        private void Save()
        {
            if (Bot.ChromeNs.LocalShortReplyService.SplitPhrases(_phrases.Text).Count == 0)
            {
                MessageBox.Show(this, "至少填写一个触发短语。", "短语直答", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (string.IsNullOrWhiteSpace(_reply.Text))
            {
                MessageBox.Show(this, "直接回复内容不能为空。", "短语直答", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _entry.Enabled = _enabled.IsChecked == true;
            _entry.Category = string.IsNullOrWhiteSpace(_category.Text) ? "通用" : _category.Text.Trim();
            _entry.Phrases = string.Join("|", Bot.ChromeNs.LocalShortReplyService.SplitPhrases(_phrases.Text));
            _entry.Reply = _reply.Text.Trim();
            _entry.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            DialogResult = true;
        }
    }

}