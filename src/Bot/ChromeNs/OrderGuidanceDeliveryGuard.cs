using Bot.ChatRecord;
using BotLib;
using Bot.ShopScope;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Bot.ChromeNs
{
    /// <summary>
    /// 千牛普通聊天消息中也可能包含 tid、status、count 等通用字段。
    /// 这些字段绝不能单独作为订单证据，否则任意买家文字都会被误判为下单事件。
    /// </summary>
    internal static class OrderMessageClassifier
    {
        private static readonly Regex LabeledOrderIdRegex = new Regex(
            "(?:订单号|订单编号|主订单号|子订单号|交易号)\\s*[:：#]?\\s*(\\d{8,})",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex StrongOrderIdKeyRegex = new Regex(
            "[\\\"'](?:orderid|bizorderid|mainorderid|suborderid|biztradeid|tradeid)[\\\"']\\s*:\\s*[\\\"']?(\\d{8,})",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex StrongSystemCueRegex = new Regex(
            "买家已下单|买家下单成功|订单创建成功|已成功下单|买家已付款|付款成功|支付成功|交易成功|等待买家付款|待卖家发货|卖家待发货|订单关闭|交易关闭|申请退款|退款中",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex StrongStatusCodeRegex = new Regex(
            "WAIT_BUYER_PAY|WAIT_SELLER_SEND_GOODS|TRADE_BUYER_SIGNED|TRADE_FINISHED|TRADE_CLOSED|REFUND",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex StrongItemFieldRegex = new Regex(
            "[\\\"'](?:itemtitle|auctiontitle|producttitle|goodstitle|itemname|productname)[\\\"']\\s*:",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex StrongSkuFieldRegex = new Regex(
            "[\\\"'](?:skuid|skutext|skuname|skupropertiesname|propertiesname|specification)[\\\"']\\s*:",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex StrongAmountFieldRegex = new Regex(
            "[\\\"'](?:paidamount|paidfee|actualfee|realpay|totalamount|totalfee|orderamount)[\\\"']\\s*:",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex StrongStatusFieldRegex = new Regex(
            "[\\\"'](?:tradestatus|orderstatus|paystatus|statustext)[\\\"']\\s*:",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static bool IsConfirmedOrderEvent(QNChatMessage message, string visibleText, out string reason)
        {
            reason = string.Empty;
            var text = (visibleText ?? string.Empty).Trim();
            var raw = Serialize(message);
            var combined = text + " " + raw;

            var labeledId = LabeledOrderIdRegex.IsMatch(combined);
            var strongKeyId = StrongOrderIdKeyRegex.IsMatch(raw);
            if (!labeledId && !strongKeyId)
            {
                reason = "缺少明确订单号字段；普通消息 tid 不作为订单号";
                return false;
            }

            var systemCue = StrongSystemCueRegex.IsMatch(combined) || StrongStatusCodeRegex.IsMatch(combined);
            var structureScore = 0;
            if (StrongItemFieldRegex.IsMatch(raw)
                || Regex.IsMatch(text, "(?:商品|宝贝)\\s*[:：]", RegexOptions.IgnoreCase)) structureScore++;
            if (StrongSkuFieldRegex.IsMatch(raw)
                || Regex.IsMatch(text, "(?:SKU|规格|属性)\\s*[:：]", RegexOptions.IgnoreCase)) structureScore++;
            if (StrongAmountFieldRegex.IsMatch(raw)
                || Regex.IsMatch(text, "(?:实付|合计|金额|订单总价)\\s*[:：]?\\s*[¥￥]?\\d", RegexOptions.IgnoreCase)) structureScore++;
            if (StrongStatusFieldRegex.IsMatch(raw)
                || Regex.IsMatch(text, "(?:订单状态|交易状态)\\s*[:：]", RegexOptions.IgnoreCase)) structureScore++;
            if (Regex.IsMatch(text, "\\d+\\s*件商品") && text.Contains("合计")) structureScore += 2;

            if (systemCue)
            {
                reason = "明确下单/付款系统事件";
                return true;
            }
            if (structureScore >= 2)
            {
                reason = "订单号与订单卡片结构同时成立";
                return true;
            }

            reason = "只有订单号或通用状态字段，没有下单/付款事件证据";
            return false;
        }

        public static bool IsConfirmedOrderEvent(QNChatMessage message, string visibleText)
        {
            string ignored;
            return IsConfirmedOrderEvent(message, visibleText, out ignored);
        }

        private static string Serialize(QNChatMessage message)
        {
            if (message == null) return string.Empty;
            try { return JObject.FromObject(message).ToString(Formatting.None); }
            catch { return string.Empty; }
        }
    }

    internal sealed class OrderGuidanceRecord
    {
        public string ShopKey { get; set; }
        public string Seller { get; set; }
        public string Buyer { get; set; }
        public string OrderId { get; set; }
        public DateTime EventTime { get; set; }
        public DateTime ObservedAt { get; set; }
        public OrderSnapshot Snapshot { get; set; }
        public DateTime? InitialDeliveredAt { get; set; }
        public string InitialDeliveredBy { get; set; }
        public DateTime? FollowUpDeliveredAt { get; set; }
        public string FollowUpDeliveredBy { get; set; }
        public string FollowUpTriggerHash { get; set; }
    }

    internal sealed class OrderGuidanceState
    {
        public int SchemaVersion { get; set; }
        public List<OrderGuidanceRecord> Records { get; set; }

        public OrderGuidanceState()
        {
            SchemaVersion = 2;
            Records = new List<OrderGuidanceRecord>();
        }
    }

    /// <summary>
    /// 同一订单的充值流程首次最多发送一次；无论由 Bot 还是人工客服发送都视为已经完成。
    /// 买家明确说“拍了 / 下单了 / 怎么充”等续问时，只允许额外补发一次。
    /// 同一账本同时保留最新已确认订单事实，供CommerceContext只读消费；发送幂等状态与订单事实更新彼此独立。
    /// </summary>
    internal static class OrderGuidanceDeliveryGuard
    {
        private static readonly object Sync = new object();
        private static OrderGuidanceState _state;

        private static readonly Regex NegativeFollowUpRegex = new Regex(
            "没下单|没有下单|未下单|还没下单|没付款|未付款|还没付款|没拍|还没拍|怎么下单|不能下单|无法下单",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex PositiveFollowUpRegex = new Regex(
            "^(?:我)?(?:已经|已)?(?:拍了|拍好了|拍完了|截图了|截好了|照片拍了|发图了|图片发了|下单了|付款了|付好了|买好了)$|^(?:请问)?(?:怎么充|怎么充值|如何充值|接下来怎么弄|下一步怎么弄|然后呢|下一步呢)[呀啊吗呢？?]*$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static void ObserveOrder(OrderSnapshot snapshot)
        {
            if (snapshot == null || string.IsNullOrWhiteSpace(snapshot.Seller)
                || string.IsNullOrWhiteSpace(snapshot.Buyer) || string.IsNullOrWhiteSpace(snapshot.OrderId)) return;
            var shopKey = ResolveShopKey(snapshot.Seller, snapshot.ShopKey);
            if (shopKey.Length == 0)
            {
                Log.Info("订单充值流程账本拒绝记录无法确认ShopKey的订单事实: seller=" + snapshot.Seller);
                return;
            }
            snapshot.ShopKey = shopKey;

            // Do not discard non-Created/Paid facts here. OrderPlacedAutoReplyService only sends on
            // Created/Paid, but the commerce context must still learn a later refund/close/shipped
            // status so an early paid snapshot cannot remain the semantic truth forever.
            using (var ledgerLease = CrossProcessAtomicStateFile.Acquire(GetPath(), "order-guidance-ledger", 5000))
            lock (Sync)
            {
                if (ledgerLease == null || !ledgerLease.Acquired)
                {
                    Log.ErrorWithMaxCount("订单账本跨进程锁不可用，未写入未确认订单事实", 10);
                    return;
                }
                _state = null; // Reload latest durable state under cross-process lock.
                if (!EnsureLoaded()) return;
                CleanupInternal();
                var record = FindInternal(shopKey, snapshot.Seller, snapshot.Buyer, snapshot.OrderId);
                if (record == null)
                {
                    record = NewRecord(snapshot);
                    _state.Records.Add(record);
                }
                else
                {
                    record.ObservedAt = DateTime.Now;
                    if (snapshot.EventTime > record.EventTime) record.EventTime = snapshot.EventTime;
                    if (record.Snapshot == null)
                        record.Snapshot = CloneSnapshot(snapshot);
                    else
                        MergeSnapshot(record.Snapshot, snapshot);
                }
                SaveInternal();
            }
        }

        public static bool IsExplicitBuyerFollowUp(string messageText)
        {
            var compact = Compact(messageText);
            if (compact.Length == 0 || compact.Length > 30) return false;
            if (NegativeFollowUpRegex.IsMatch(compact)) return false;
            return PositiveFollowUpRegex.IsMatch(compact);
        }

        /// <summary>
        /// Read-only projection of the latest strictly confirmed order for one seller/buyer.
        /// This is the supported query boundary for CommerceContext; callers receive a clone and
        /// therefore cannot mutate the order-guidance ledger or its delivery idempotency state.
        /// </summary>
        /// <summary>
        /// Returns recent confirmed orders as independent per-order snapshots. CommerceContext uses
        /// this projection to select the order relevant to the current question instead of blindly
        /// inheriting whichever order happened to be observed most recently.
        /// </summary>
        public static List<OrderSnapshot> GetRecentOrderSnapshots(string seller, string buyer, int maxCount = 8, string shopKey = null)
        {
            var result = new List<OrderSnapshot>();
            if (string.IsNullOrWhiteSpace(seller) || string.IsNullOrWhiteSpace(buyer)) return result;
            shopKey = ResolveShopKey(seller, shopKey);
            if (shopKey.Length == 0) return result;
            maxCount = Math.Max(1, Math.Min(20, maxCount));
            using (var ledgerLease = CrossProcessAtomicStateFile.Acquire(GetPath(), "order-guidance-ledger", 5000))
            lock (Sync)
            {
                if (ledgerLease == null || !ledgerLease.Acquired)
                    throw new IOException("订单账本跨进程锁不可用；禁止将读取失败视为没有订单");
                _state = null;
                if (!EnsureLoaded())
                    throw new IOException("订单账本无法读取；调用方必须按缺少可信订单证据处理");
                CleanupInternal();
                foreach (var record in _state.Records
                    .Where(x => x != null
                        && Same(x.ShopKey, shopKey)
                        && Same(x.Seller, seller)
                        && Same(x.Buyer, buyer)
                        && x.Snapshot != null
                        && x.ObservedAt >= DateTime.Now.AddDays(-7))
                    .OrderByDescending(x => x.EventTime)
                    .ThenByDescending(x => x.ObservedAt)
                    .Take(maxCount))
                {
                    var clone = CloneSnapshot(record.Snapshot);
                    if (clone != null) result.Add(clone);
                }
            }
            return result;
        }

        public static bool TryGetLatestOrderSnapshot(string seller, string buyer, out OrderSnapshot snapshot, string shopKey = null)
        {
            snapshot = null;
            if (string.IsNullOrWhiteSpace(seller) || string.IsNullOrWhiteSpace(buyer)) return false;
            shopKey = ResolveShopKey(seller, shopKey);
            if (shopKey.Length == 0) return false;
            using (var ledgerLease = CrossProcessAtomicStateFile.Acquire(GetPath(), "order-guidance-ledger", 5000))
            lock (Sync)
            {
                if (ledgerLease == null || !ledgerLease.Acquired) return false;
                _state = null;
                if (!EnsureLoaded()) return false;
                CleanupInternal();
                var record = FindLatestInternal(shopKey, seller, buyer);
                if (record == null || record.Snapshot == null) return false;
                snapshot = CloneSnapshot(record.Snapshot);
                return snapshot != null;
            }
        }

        public static bool CanCreateFollowUp(
            string seller,
            string buyer,
            string triggerText,
            out OrderSnapshot snapshot,
            out string reason,
            string shopKey = null)
        {
            snapshot = null;
            reason = string.Empty;
            if (!IsExplicitBuyerFollowUp(triggerText))
            {
                reason = "不是明确的充值流程续问";
                return false;
            }

            shopKey = ResolveShopKey(seller, shopKey);
            if (shopKey.Length == 0)
            {
                reason = "无法确认当前店铺身份，已阻止跨店创建充值流程续问";
                return false;
            }

            using (var ledgerLease = CrossProcessAtomicStateFile.Acquire(GetPath(), "order-guidance-ledger", 5000))
            lock (Sync)
            {
                if (ledgerLease == null || !ledgerLease.Acquired)
                {
                    reason = "订单账本跨进程锁不可用，已阻止自动补发";
                    return false;
                }
                _state = null;
                if (!EnsureLoaded())
                {
                    reason = "订单账本无法读取，已阻止自动补发";
                    return false;
                }
                CleanupInternal();
                if (HasLegacyRecord(seller, buyer, null))
                {
                    reason = "旧版订单记录缺少ShopKey，已阻止跨店补发充值流程";
                    return false;
                }
                var record = FindLatestInternal(shopKey, seller, buyer);
                if (record == null || record.Snapshot == null)
                {
                    reason = "该买家没有经过严格确认的近期订单";
                    return false;
                }
                if (IsGuidanceTerminal(record.Snapshot))
                {
                    reason = "该订单已经进入关闭/退款等终态，不再补发充值流程";
                    return false;
                }
                if (record.FollowUpDeliveredAt.HasValue)
                {
                    reason = "该订单已经补发过一次充值流程";
                    return false;
                }
                snapshot = CloneSnapshot(record.Snapshot);
                return true;
            }
        }

        public static bool ShouldSuppressBeforeSend(
            QN qn,
            OrderPlacedReplyPlan plan,
            string answer,
            out string reason)
        {
            reason = string.Empty;
            if (plan == null || string.IsNullOrWhiteSpace(plan.OrderId)) return false;
            if (string.IsNullOrWhiteSpace(plan.ShopKey))
            {
                reason = "订单回复计划缺少ShopKey，已阻止发送";
                return true;
            }

            using (var ledgerLease = CrossProcessAtomicStateFile.Acquire(GetPath(), "order-guidance-ledger", 5000))
            lock (Sync)
            {
                if (ledgerLease == null || !ledgerLease.Acquired)
                {
                    reason = "订单账本跨进程锁不可用，已阻止发送";
                    return true;
                }
                _state = null;
                if (!EnsureLoaded())
                {
                    reason = "订单账本无法读取，已阻止发送";
                    return true;
                }
                CleanupInternal();
                if (HasLegacyRecord(plan.Seller, plan.Buyer, plan.OrderId))
                {
                    reason = "旧版订单记录缺少ShopKey，已阻止跨店重复发送";
                    return true;
                }
                var record = FindInternal(plan.ShopKey, plan.Seller, plan.Buyer, plan.OrderId);
                if (record == null)
                {
                    record = NewRecord(plan.Snapshot, plan.Seller, plan.Buyer, plan.OrderId, plan.EventTime, plan.ShopKey);
                    _state.Records.Add(record);
                }

                if (IsGuidanceTerminal(record.Snapshot))
                {
                    reason = "订单已进入关闭/退款等终态，已阻止继续发送充值流程";
                    return true;
                }

                if (plan.IsBuyerFollowUp)
                {
                    if (record.FollowUpDeliveredAt.HasValue)
                    {
                        reason = "该订单已经按买家续问补发过一次充值流程";
                        return true;
                    }
                }
                else if (record.InitialDeliveredAt.HasValue)
                {
                    reason = "该订单的充值流程已经发送过一次（" + (record.InitialDeliveredBy ?? "已处理") + "）";
                    return true;
                }

                // The configured initial order preset may request a configured application's
                // account screen. A recent pre-order image can satisfy that request only when
                // the current shop's Visual Understanding rules identify the configured app.
                // Login state is intentionally irrelevant for identifying the app UI.
                if (!plan.IsBuyerFollowUp)
                {
                    string applicationName;
                    string visualEvidence;
                    if (RecentVisualContextService.TrySatisfyOrderPhotoRequirement(
                        plan.ShopKey,
                        plan.Seller,
                        plan.Buyer,
                        answer,
                        plan.EventTime,
                        out applicationName,
                        out visualEvidence))
                    {
                        MarkDeliveredInternal(record, plan, "下单前图片已满足确认要求");
                        SaveInternal();
                        var appLabel = string.IsNullOrWhiteSpace(applicationName) ? "目标应用" : applicationName;
                        reason = "买家下单前已发送可确认的" + appLabel + "界面图片，Bot不再重复索要照片";
                        Log.Info("下单充值流程发送已取消：近期图片已经满足已配置应用的界面确认要求。application="
                            + appLabel + ", seller=" + plan.Seller + ", buyer=" + plan.Buyer + ", orderId=" + plan.OrderId
                            + ", evidence=" + Short(visualEvidence, 160));
                        return true;
                    }
                }

                string matched;
                var since = plan.IsBuyerFollowUp
                    ? plan.TriggerTime.AddSeconds(-5)
                    : plan.EventTime.AddSeconds(-20);
                if (FindEquivalentSellerReply(plan.ShopKey, plan.Seller, plan.Buyer, answer, since, out matched))
                {
                    MarkDeliveredInternal(record, plan, "人工客服/已有卖家消息");
                    SaveInternal();
                    reason = "检测到客服已经发送相同充值流程，Bot不再重复发送";
                    Log.Info("下单充值流程发送已取消：检测到已有卖家同类消息。seller="
                        + plan.Seller + ", buyer=" + plan.Buyer + ", orderId=" + plan.OrderId
                        + ", matched=" + Short(matched, 120));
                    return true;
                }
                return false;
            }
        }

        public static void MarkDelivered(OrderPlacedReplyPlan plan, string deliveredBy)
        {
            if (plan == null || string.IsNullOrWhiteSpace(plan.OrderId)) return;
            using (var ledgerLease = CrossProcessAtomicStateFile.Acquire(GetPath(), "order-guidance-ledger", 5000))
            lock (Sync)
            {
                if (ledgerLease == null || !ledgerLease.Acquired)
                {
                    Log.ErrorWithMaxCount("订单发送完成后获取跨进程账本锁失败；不能确认去重状态已持久化", 10);
                    return;
                }
                _state = null;
                if (!EnsureLoaded())
                {
                    Log.ErrorWithMaxCount("订单发送成功后无法读取持久订单账本，保留原文件并等待恢复", 10);
                    return;
                }
                CleanupInternal();
                if (string.IsNullOrWhiteSpace(plan.ShopKey)) return;
                var record = FindInternal(plan.ShopKey, plan.Seller, plan.Buyer, plan.OrderId);
                if (record == null)
                {
                    record = NewRecord(plan.Snapshot, plan.Seller, plan.Buyer, plan.OrderId, plan.EventTime, plan.ShopKey);
                    _state.Records.Add(record);
                }
                MarkDeliveredInternal(record, plan, deliveredBy);
                SaveInternal();
            }
        }

        private static OrderGuidanceRecord NewRecord(OrderSnapshot snapshot)
        {
            return NewRecord(
                snapshot,
                snapshot == null ? string.Empty : snapshot.Seller,
                snapshot == null ? string.Empty : snapshot.Buyer,
                snapshot == null ? string.Empty : snapshot.OrderId,
                snapshot == null ? DateTime.Now : snapshot.EventTime,
                snapshot == null ? string.Empty : snapshot.ShopKey);
        }

        private static OrderGuidanceRecord NewRecord(
            OrderSnapshot snapshot,
            string seller,
            string buyer,
            string orderId,
            DateTime eventTime,
            string shopKey)
        {
            return new OrderGuidanceRecord
            {
                ShopKey = (shopKey ?? string.Empty).Trim(),
                Seller = (seller ?? string.Empty).Trim(),
                Buyer = (buyer ?? string.Empty).Trim(),
                OrderId = (orderId ?? string.Empty).Trim(),
                EventTime = eventTime,
                ObservedAt = DateTime.Now,
                Snapshot = CloneSnapshot(snapshot),
                InitialDeliveredBy = string.Empty,
                FollowUpDeliveredBy = string.Empty,
                FollowUpTriggerHash = string.Empty
            };
        }

        private static void MarkDeliveredInternal(OrderGuidanceRecord record, OrderPlacedReplyPlan plan, string source)
        {
            var now = DateTime.Now;
            source = string.IsNullOrWhiteSpace(source) ? "已发送" : source.Trim();
            if (plan.IsBuyerFollowUp)
            {
                record.FollowUpDeliveredAt = now;
                record.FollowUpDeliveredBy = source;
                record.FollowUpTriggerHash = Hash(Compact(plan.TriggerText));
                if (!record.InitialDeliveredAt.HasValue)
                {
                    record.InitialDeliveredAt = now;
                    record.InitialDeliveredBy = source + "（买家续问时发送）";
                }
            }
            else
            {
                record.InitialDeliveredAt = now;
                record.InitialDeliveredBy = source;
            }
            record.ObservedAt = now;
        }

        private static bool FindEquivalentSellerReply(
            string shopKey,
            string seller,
            string buyer,
            string expected,
            DateTime since,
            out string matched)
        {
            matched = string.Empty;
            var turns = ConversationContextStore.GetRecentTurns(seller, buyer, string.Empty, 24, shopKey);
            foreach (var turn in turns
                .Where(x => x != null && x.Role == "assistant" && !x.Withdrawn)
                .OrderByDescending(x => x.Timestamp))
            {
                if (turn.Timestamp != DateTime.MinValue && turn.Timestamp < since) continue;
                if (!EquivalentGuidance(turn.Text, expected)) continue;
                matched = turn.Text;
                return true;
            }
            return false;
        }

        internal static bool EquivalentGuidance(string left, string right)
        {
            var a = NormalizeGuidance(left);
            var b = NormalizeGuidance(right);
            if (a.Length == 0 || b.Length == 0) return false;
            if (a == b) return true;
            var min = Math.Min(a.Length, b.Length);
            var max = Math.Max(a.Length, b.Length);
            if (min >= 12 && (a.Contains(b) || b.Contains(a)) && min * 100 / max >= 65) return true;
            return HasGuidanceSignature(a) && HasGuidanceSignature(b);
        }

        private static bool HasGuidanceSignature(string value)
        {
            return (value.Contains("账号") || value.Contains("应用") || value.Contains("软件"))
                && (value.Contains("拍照") || value.Contains("截图") || value.Contains("发图"))
                && (value.Contains("确认") || value.Contains("支持") || value.Contains("使用"));
        }

        private static string NormalizeGuidance(string value)
        {
            value = (value ?? string.Empty)
                .Replace("[AI]", string.Empty)
                .Replace("【AI】", string.Empty)
                .Replace("亲", string.Empty)
                .ToLowerInvariant();
            return Regex.Replace(value, "[^a-z0-9\\u4e00-\\u9fff]", string.Empty);
        }

        private static string Compact(string value)
        {
            return Regex.Replace(
                (value ?? string.Empty).Trim(),
                "[\\s，。！!、；;：:‘’“”\\\"']+",
                string.Empty);
        }

        private static OrderGuidanceRecord FindLatestInternal(string shopKey, string seller, string buyer)
        {
            return _state.Records
                .Where(x => x != null
                    && Same(x.ShopKey, shopKey)
                    && Same(x.Seller, seller)
                    && Same(x.Buyer, buyer)
                    && x.ObservedAt >= DateTime.Now.AddDays(-7))
                .OrderByDescending(x => x.EventTime)
                .ThenByDescending(x => x.ObservedAt)
                .FirstOrDefault();
        }

        private static OrderGuidanceRecord FindInternal(string shopKey, string seller, string buyer, string orderId)
        {
            return _state.Records.FirstOrDefault(x => x != null
                && Same(x.ShopKey, shopKey)
                && Same(x.Seller, seller)
                && Same(x.Buyer, buyer)
                && string.Equals((x.OrderId ?? string.Empty).Trim(), (orderId ?? string.Empty).Trim(), StringComparison.Ordinal));
        }

        private static bool HasLegacyRecord(string seller, string buyer, string orderId)
        {
            return _state.Records.Any(x => x != null
                && string.IsNullOrWhiteSpace(x.ShopKey)
                && Same(x.Seller, seller)
                && Same(x.Buyer, buyer)
                && (string.IsNullOrWhiteSpace(orderId)
                    || string.Equals((x.OrderId ?? string.Empty).Trim(), (orderId ?? string.Empty).Trim(), StringComparison.Ordinal)));
        }

        private static string ResolveShopKey(string seller, string requestedShopKey)
        {
            seller = (seller ?? string.Empty).Trim();
            requestedShopKey = (requestedShopKey ?? string.Empty).Trim();
            if (seller.Length == 0) return string.Empty;

            var current = ShopSettingsScope.Current;
            ShopContext shop;
            try
            {
                if (requestedShopKey.Length > 0)
                    shop = ShopContextLocator.ResolveRuntimeByShopKey(requestedShopKey);
                else if (current != null)
                    shop = current;
                else
                    shop = ShopContextLocator.ResolveRuntimeBySellerNick(seller);
            }
            catch { return string.Empty; }

            if (shop == null || string.IsNullOrWhiteSpace(shop.ShopKey)
                || !Same(shop.SellerNick, seller)
                || (current != null && !Same(current.ShopKey, shop.ShopKey)))
                return string.Empty;
            return shop.ShopKey;
        }

        private static bool Same(string left, string right)
        {
            return string.Equals((left ?? string.Empty).Trim(), (right ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
        }

        private static bool EnsureLoaded()
        {
            if (_state != null) return true;
            try
            {
                var path = GetPath();
                var exists = false;
                try
                {
                    File.GetAttributes(path);
                    exists = true;
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }

                if (!exists)
                {
                    _state = new OrderGuidanceState();
                    return true;
                }

                string error;
                var raw = CrossProcessAtomicStateFile.ReadAllTextShared(path, 3, 30, out error);
                if (!string.IsNullOrWhiteSpace(error))
                    throw new IOException("读取订单账本失败：" + error);
                if (string.IsNullOrWhiteSpace(raw))
                    throw new InvalidDataException("订单账本文件存在但内容为空");

                var loaded = JsonConvert.DeserializeObject<OrderGuidanceState>(raw);
                if (loaded == null || (loaded.SchemaVersion != 1 && loaded.SchemaVersion != 2)
                    || loaded.Records == null)
                    throw new InvalidDataException("订单账本结构或版本无效；拒绝将其重置为空账本");
                if (loaded.SchemaVersion == 1) loaded.SchemaVersion = 2;
                _state = loaded;
                return true;
            }
            catch (Exception ex)
            {
                // A corrupt/unreadable ledger is not an empty ledger. Keep the durable file
                // untouched and make callers return no evidence / block a new send or follow-up.
                _state = null;
                Log.ErrorWithMaxCount("读取下单充值流程持久账本失败，已fail-closed且不会覆盖旧文件：" + ex.Message, 10);
                return false;
            }
        }

        private static void CleanupInternal()
        {
            var cutoff = DateTime.Now.AddDays(-30);
            _state.Records.RemoveAll(x => x == null || x.ObservedAt < cutoff);
            if (_state.Records.Count > 2000)
            {
                _state.Records = _state.Records.OrderByDescending(x => x.ObservedAt).Take(2000).ToList();
            }
        }

        private static bool SaveInternal()
        {
            try
            {
                var path = GetPath();
                _state.SchemaVersion = 2;
                var directory = Path.GetDirectoryName(path);
                if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
                string error;
                var saved = CrossProcessAtomicStateFile.WriteAllTextAtomic(
                    path,
                    JsonConvert.SerializeObject(_state, Formatting.Indented),
                    3,
                    50,
                    out error);
                if (saved) return true;

                // Drop the in-memory copy so the next operation must reload the last durable
                // version. The atomic writer preserves that file when the replacement fails.
                _state = null;
                Log.ErrorWithMaxCount("保存下单充值流程状态失败，已保留旧账本并暂停后续写入：" + error, 10);
                return false;
            }
            catch (Exception ex)
            {
                _state = null;
                Log.ErrorWithMaxCount("保存下单充值流程状态失败，已保留旧账本并暂停后续写入：" + ex.Message, 10);
                return false;
            }
        }

        private static string GetPath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "QianniuAiBot",
                "data",
                "order-guidance-delivery-state.json");
        }

        private static OrderSnapshot CloneSnapshot(OrderSnapshot source)
        {
            if (source == null) return null;
            return JsonConvert.DeserializeObject<OrderSnapshot>(JsonConvert.SerializeObject(source));
        }

        private static void MergeSnapshot(OrderSnapshot target, OrderSnapshot incoming)
        {
            if (target == null || incoming == null) return;
            if (string.IsNullOrWhiteSpace(target.ShopKey)) target.ShopKey = incoming.ShopKey;
            if (string.IsNullOrWhiteSpace(target.Buyer)) target.Buyer = incoming.Buyer;
            if (string.IsNullOrWhiteSpace(target.ItemId)) target.ItemId = incoming.ItemId;
            if (string.IsNullOrWhiteSpace(target.ItemTitle)) target.ItemTitle = incoming.ItemTitle;
            if (string.IsNullOrWhiteSpace(target.SkuId)) target.SkuId = incoming.SkuId;
            if (string.IsNullOrWhiteSpace(target.SkuText)) target.SkuText = incoming.SkuText;
            if (string.IsNullOrWhiteSpace(target.BuyerRemark)) target.BuyerRemark = incoming.BuyerRemark;
            if (target.Quantity <= 0) target.Quantity = incoming.Quantity;
            if (!target.TotalAmount.HasValue) target.TotalAmount = incoming.TotalAmount;
            if (!target.PaidAmount.HasValue) target.PaidAmount = incoming.PaidAmount;
            if (!target.CreatedAt.HasValue) target.CreatedAt = incoming.CreatedAt;
            if (!target.PaidAt.HasValue) target.PaidAt = incoming.PaidAt;
            if (string.IsNullOrWhiteSpace(target.ProductUrl)) target.ProductUrl = incoming.ProductUrl;
            if (string.IsNullOrWhiteSpace(target.ImageUrl)) target.ImageUrl = incoming.ImageUrl;
            if (string.IsNullOrWhiteSpace(target.RawCardHash)) target.RawCardHash = incoming.RawCardHash;

            var targetTime = target.EventTime == DateTime.MinValue ? target.DetectedAt : target.EventTime;
            var incomingTime = incoming.EventTime == DateTime.MinValue ? incoming.DetectedAt : incoming.EventTime;
            var targetTerminal = IsGuidanceTerminal(target);
            var incomingTerminal = IsGuidanceTerminal(incoming);
            var incomingMayAdvance = incomingTerminal || !targetTerminal;
            if (incomingMayAdvance && (incomingTerminal || targetTime == DateTime.MinValue || incomingTime >= targetTime))
            {
                if (!string.IsNullOrWhiteSpace(incoming.TradeStatus)) target.TradeStatus = incoming.TradeStatus;
                if (incoming.IsPaid.HasValue) target.IsPaid = incoming.IsPaid;
                if (!string.IsNullOrWhiteSpace(incoming.EventText)) target.EventText = incoming.EventText;
                if (!string.IsNullOrWhiteSpace(incoming.Source)) target.Source = incoming.Source;
                target.EventType = incoming.EventType;
                if (incomingTime != DateTime.MinValue) target.EventTime = incomingTime;
            }
            if (incoming.DetectedAt > target.DetectedAt) target.DetectedAt = incoming.DetectedAt;
        }

        private static bool IsGuidanceTerminal(OrderSnapshot snapshot)
        {
            if (snapshot == null) return false;
            if (snapshot.EventType == OrderEventType.Closed || snapshot.EventType == OrderEventType.RefundRequested)
                return true;
            var status = (snapshot.TradeStatus ?? string.Empty) + " " + (snapshot.EventText ?? string.Empty);
            return Regex.IsMatch(status, "申请退款|退款中|退货退款|仅退款|订单关闭|交易关闭|已关闭|已取消|TRADE_CLOSED|REFUND", RegexOptions.IgnoreCase);
        }

        private static string Hash(string value)
        {
            try
            {
                using (var sha = SHA256.Create())
                {
                    return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? string.Empty)))
                        .Replace("-", string.Empty)
                        .ToLowerInvariant();
                }
            }
            catch { return string.Empty; }
        }

        private static string Short(string value, int max)
        {
            value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return value.Length <= max ? value : value.Substring(0, max) + "...";
        }
    }
}
