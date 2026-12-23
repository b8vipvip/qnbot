using Bot.ShopScope;
using BotLib;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Bot
{
    public partial class App
    {
        private readonly object _receptionWorkflowRuntimeBootstrap =
            ChromeNs.ReceptionWorkflowRuntimeService.InitializeForApp();
    }
}

namespace Bot.ChromeNs
{
    internal sealed class ReceptionWorkflowDecision
    {
        public string ShopKey { get; set; }
        public string Seller { get; set; }
        public string Buyer { get; set; }
        public string Question { get; set; }
        public string FlowId { get; set; }
        public int FlowVersion { get; set; }
        public long CatalogRevision { get; set; }
        public string State { get; set; }
        public string NextState { get; set; }
        public string Action { get; set; }
        public string ReplyText { get; set; }
        public string SourceKey { get; set; }
        public string OrderFingerprint { get; set; }
        public string VisualEvidenceMessageKey { get; set; }
        public string AccountEvidenceMessageKey { get; set; }
        public bool NextStateTerminal { get; set; }
        public bool SuppressReply { get; set; }
        public bool RequiresSend { get; set; }
        public string Reason { get; set; }
    }

    /// <summary>
    /// ShopKey-scoped runtime for autonomous Reception Agent workflows.
    /// It never sends directly: reply decisions are returned to the existing canonical
    /// text/vision pipelines, which retain generation, takeover, relevance, dedup and send gates.
    /// Runtime state and anomaly counters are durable so restart does not reset buyer progress.
    /// </summary>
    internal static class ReceptionWorkflowRuntimeService
    {
        private const string RuntimeSchema = "qnbot.reception-workflow-runtime.v1";
        private const int MaxRuntimeRecords = 5000;
        private const int MaxFaultRecords = 500;
        private const int AutoRollbackFailureThreshold = 3;
        private static readonly TimeSpan FaultWindow = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan PendingDeliveryUncertainAfter = TimeSpan.FromMinutes(2);
        private static readonly ConcurrentDictionary<string, CatalogIndex> CatalogCache =
            new ConcurrentDictionary<string, CatalogIndex>(StringComparer.Ordinal);
        private const int MaxCatalogCacheShops = 24;
        private const long CatalogCacheIdleTicks = 30L * TimeSpan.TicksPerMinute;
        private static readonly object CatalogCacheGate = new object();
        private static readonly ConcurrentDictionary<string, byte> RollbackRetryWorkers =
            new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        private static readonly ShopScopedPathProvider Paths = new ShopScopedPathProvider();
        private static readonly ShopProfileStore Profiles = new ShopProfileStore(Paths);
        private static Timer _rollbackRecoveryTimer;
        private static int _initialized;

        private sealed class CatalogIndex
        {
            public long Revision;
            public long LastAccessUtcTicks;
            public List<JObject> Flows;
        }

        public static object InitializeForApp()
        {
            if (Interlocked.Exchange(ref _initialized, 1) == 0)
            {
                // Rollback retries are persisted, so recovery must not depend on a new
                // buyer message arriving after a process restart.
                _rollbackRecoveryTimer = new Timer(
                    _ =>
                    {
                        try { QueuePendingRollbackRecovery(); }
                        finally { TrimCatalogCache(null); }
                    },
                    null,
                    TimeSpan.FromSeconds(15),
                    TimeSpan.FromMinutes(1));
                Log.Info("Reception Agent 持久化回滚恢复扫描已启动。");
            }
            return new object();
        }

        private static void QueuePendingRollbackRecovery()
        {
            IList<ShopProfile> profiles;
            try { profiles = Profiles.GetAll(); }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Reception Agent启动回滚恢复读取店铺配置失败：" + ex.Message, 10);
                return;
            }
            foreach (var profile in profiles ?? new List<ShopProfile>())
            {
                if (profile == null) continue;
                ShopContext shop;
                try { shop = profile.ToContext(); }
                catch { continue; }
                if (shop == null || string.IsNullOrWhiteSpace(shop.ShopKey)) continue;
                try
                {
                    var pending = new List<Tuple<string, long>>();
                    var path = RuntimePath(shop);
                    using (var lease = CrossProcessAtomicStateFile.Acquire(path, "ReceptionWorkflowRuntime", 3000))
                    {
                        if (lease == null || !lease.Acquired) continue;
                        var document = ReadDocument(path);
                        var faults = document["faults"] as JArray;
                        foreach (var fault in (faults ?? new JArray()).OfType<JObject>().Where(IsPendingRollback))
                        {
                            var flowId = Convert.ToString(fault["flow_id"]);
                            var revision = fault.Value<long?>("catalog_revision") ?? 0;
                            if (!string.IsNullOrWhiteSpace(flowId) && revision > 0)
                                pending.Add(Tuple.Create(flowId, revision));
                        }
                    }
                    foreach (var item in pending)
                        EnsureRollbackRetryScheduled(shop.SellerNick, shop.ShopKey, item.Item1, item.Item2);
                }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("Reception Agent启动回滚恢复扫描失败：shopRef="
                        + MyWebSocketServer.DiagnosticRef("shop", shop.ShopKey) + ", " + ex.Message, 10);
                }
            }
        }

        private static bool IsPendingRollback(JObject item)
        {
            return item != null
                && item.Value<bool?>("quarantined") == true
                && item.Value<bool?>("rollback_pending") != false
                && item.Value<bool?>("rollback_completed") != true
                && item.Value<bool?>("rollback_superseded") != true;
        }

        private static string Digest(string value)
        {
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(value ?? string.Empty)))
                    .Replace("-", string.Empty).ToLowerInvariant();
        }

        private static string FingerprintOrders(IEnumerable<OrderSnapshot> orders)
        {
            var ids = (orders ?? Enumerable.Empty<OrderSnapshot>())
                .Where(x => x != null && !string.IsNullOrWhiteSpace(x.OrderId))
                .Select(x => x.OrderId + "|" + x.ItemId + "|" + x.SkuId + "|"
                    + x.Quantity.ToString(CultureInfo.InvariantCulture) + "|" + x.EventType
                    + "|" + (x.TradeStatus ?? string.Empty) + "|"
                    + (x.IsPaid.HasValue ? (x.IsPaid.Value ? "1" : "0") : "?"))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal);
            return Digest(string.Join("|", ids));
        }

        private static List<OrderSnapshot> LoadRecentNonterminalOrders(
            string seller, string buyer, string shopKey)
        {
            return OrderGuidanceDeliveryGuard.GetRecentOrderSnapshots(seller, buyer, 12, shopKey)
                .Where(x => x != null
                    && string.Equals(x.ShopKey, shopKey, StringComparison.Ordinal)
                    && string.Equals(x.Seller, seller, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.Buyer, buyer, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(x.OrderId)
                    && x.EventTime >= DateTime.Now.AddDays(-7))
                .GroupBy(x => x.OrderId, StringComparer.Ordinal)
                .Select(g => g.OrderByDescending(x => x.EventTime).First())
                .Where(x => (x.EventType == OrderEventType.Created || x.EventType == OrderEventType.Paid)
                    && !System.Text.RegularExpressions.Regex.IsMatch(
                        x.TradeStatus ?? string.Empty, @"关闭|退款|CLOSED|REFUND|CANCEL",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                .ToList();
        }

        private static List<OrderSnapshot> LoadRecentOrderSnapshots(
            string seller, string buyer, string shopKey)
        {
            return OrderGuidanceDeliveryGuard.GetRecentOrderSnapshots(seller, buyer, 20, shopKey)
                .Where(x => x != null
                    && string.Equals(x.ShopKey, shopKey, StringComparison.Ordinal)
                    && string.Equals(x.Seller, seller, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.Buyer, buyer, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(x.OrderId))
                .GroupBy(x => x.OrderId, StringComparer.Ordinal)
                .Select(g => g.OrderByDescending(x => x.EventTime).First())
                .ToList();
        }

        private static bool FlowRequiresOrderScope(JObject flow)
        {
            if (flow == null) return false;
            var products = (flow["product_ids"] as JArray ?? new JArray()).Values<string>()
                .Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            var skus = (flow["sku_ids"] as JArray ?? new JArray()).Values<string>()
                .Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            if (products.Count > 0 || skus.Count > 0) return true;
            return (flow["steps"] as JArray ?? new JArray()).OfType<JObject>().Any(step =>
                (step["required_evidence"] as JArray ?? new JArray())
                    .Any(x => string.Equals(Convert.ToString(x), "order_snapshot", StringComparison.Ordinal)));
        }

        private static List<OrderSnapshot> MatchFlowOrders(
            JObject flow, IEnumerable<OrderSnapshot> orders)
        {
            var products = (flow == null ? new JArray() : flow["product_ids"] as JArray ?? new JArray())
                .Values<string>().Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            var skus = (flow == null ? new JArray() : flow["sku_ids"] as JArray ?? new JArray())
                .Values<string>().Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            if (products.Count == 0 && skus.Count == 0 && !FlowRequiresOrderScope(flow))
                return new List<OrderSnapshot>();
            return (orders ?? Enumerable.Empty<OrderSnapshot>())
                .Where(x => x != null
                    && (products.Count == 0 || products.Contains(x.ItemId, StringComparer.Ordinal))
                    && (skus.Count == 0 || skus.Contains(x.SkuId, StringComparer.Ordinal)))
                .ToList();
        }

        private static string RuntimePath(ShopContext shop)
        {
            if (shop == null || string.IsNullOrWhiteSpace(shop.ShopKey) || !shop.HasStableSellerId)
                throw new InvalidOperationException("Reception Agent runtime requires a stable ShopKey");
            using (ShopSettingsScope.Enter(shop))
            {
                var directory = Path.GetDirectoryName(BusinessPolicyProfileService.GetUserPath());
                if (string.IsNullOrWhiteSpace(directory))
                    throw new InvalidOperationException("Reception Agent runtime directory is unavailable");
                return Path.Combine(directory, "reception-workflow-runtime.json");
            }
        }

        private static ShopContext ResolveShop(string seller, string shopKey)
        {
            seller = (seller ?? string.Empty).Trim();
            shopKey = (shopKey ?? string.Empty).Trim();
            if (shopKey.Length == 0) throw new InvalidOperationException("ShopKey is required");
            var shop = ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
            if (shop == null || !string.Equals(shop.ShopKey, shopKey, StringComparison.Ordinal)
                || !shop.HasStableSellerId
                || (seller.Length > 0 && !string.Equals(shop.SellerNick, seller, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Seller/ShopKey mismatch");
            return shop;
        }

        private static JObject EmptyDocument()
        {
            return new JObject
            {
                ["schema"] = RuntimeSchema,
                ["records"] = new JArray(),
                ["faults"] = new JArray(),
                ["updated_at_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
            };
        }

        private static JObject ReadDocument(string path)
        {
            string error;
            var raw = CrossProcessAtomicStateFile.ReadAllTextShared(path, 3, 30, out error);
            if (!string.IsNullOrWhiteSpace(error)) throw new IOException(error);
            if (string.IsNullOrWhiteSpace(raw)) return EmptyDocument();
            var document = JObject.Parse(raw);
            if (!string.Equals(Convert.ToString(document["schema"]), RuntimeSchema, StringComparison.Ordinal)
                || !(document["records"] is JArray) || !(document["faults"] is JArray))
                throw new InvalidDataException("Reception Agent runtime state schema is invalid");
            return document;
        }

        private static void WriteDocument(string path, JObject document)
        {
            document["updated_at_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            var records = document["records"] as JArray ?? new JArray();
            var faults = document["faults"] as JArray ?? new JArray();
            var cutoff = DateTime.UtcNow.AddDays(-30).Ticks;
            // Pending sends and uncertain deliveries are at-most-once safety barriers.
            // Never age them out or evict them merely because another 5,000 buyers became
            // active; otherwise a late duplicate event could send the same workflow reply again.
            bool IsProtectedRecord(JObject item)
            {
                return !string.IsNullOrWhiteSpace(Convert.ToString(item["pending_source_key"]))
                    || item.Value<bool?>("delivery_uncertain") == true;
            }
            var protectedRecords = records.OfType<JObject>().Where(IsProtectedRecord).ToList();
            var recentRecords = records.OfType<JObject>()
                .Where(x => !IsProtectedRecord(x)
                    && (x.Value<long?>("updated_utc_ticks") ?? 0) >= cutoff)
                .OrderByDescending(x => x.Value<long?>("updated_utc_ticks") ?? 0)
                .Take(Math.Max(0, MaxRuntimeRecords - protectedRecords.Count));
            if (protectedRecords.Count > MaxRuntimeRecords)
                Log.ErrorWithMaxCount("Reception Agent未决发送安全屏障超过常规记录容量；保留全部屏障，不驱逐任何未决状态。", 10);
            document["records"] = new JArray(protectedRecords.Concat(recentRecords)
                .OrderByDescending(x => x.Value<long?>("updated_utc_ticks") ?? 0));

            // A quarantined flow with rollback_pending (including legacy quarantined rows
            // where the field is absent) must survive arbitrarily long outages and retries.
            // Only completed/superseded rollback records may age out with ordinary diagnostics.
            var pendingRollbacks = faults.OfType<JObject>().Where(IsPendingRollback).ToList();
            var recentFaults = faults.OfType<JObject>()
                .Where(x => !IsPendingRollback(x)
                    && (x.Value<long?>("last_failure_utc_ticks") ?? 0) >= cutoff)
                .OrderByDescending(x => x.Value<long?>("last_failure_utc_ticks") ?? 0)
                .Take(Math.Max(0, MaxFaultRecords - pendingRollbacks.Count));
            if (pendingRollbacks.Count > MaxFaultRecords)
                Log.ErrorWithMaxCount("Reception Agent待回滚隔离记录超过常规故障记录容量；保留全部待回滚记录。", 10);
            document["faults"] = new JArray(pendingRollbacks.Concat(recentFaults)
                .OrderByDescending(x => x.Value<long?>("last_failure_utc_ticks") ?? 0));
            string error;
            if (!CrossProcessAtomicStateFile.WriteAllTextAtomic(
                path, document.ToString(), 3, 50, out error))
                throw new IOException("Reception Agent runtime state write failed: " + error);
        }

        private static T Mutate<T>(ShopContext shop, Func<JObject, T> action)
        {
            var path = RuntimePath(shop);
            var directory = Path.GetDirectoryName(path);
            if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
            using (var lease = CrossProcessAtomicStateFile.Acquire(path, "ReceptionWorkflowRuntime", 3000))
            {
                if (lease == null || !lease.Acquired)
                    throw new IOException("Reception Agent runtime lock unavailable");
                var document = ReadDocument(path);
                var result = action(document);
                WriteDocument(path, document);
                return result;
            }
        }

        private static CatalogIndex LoadCatalog(string seller, string shopKey)
        {
            var raw = ReceptionWorkflowCatalogService.GetActiveJson(seller, shopKey);
            var document = JObject.Parse(raw);
            var revision = document.Value<long>("catalog_revision");
            CatalogIndex cached;
            if (CatalogCache.TryGetValue(shopKey, out cached) && cached != null && cached.Revision == revision)
                return TouchCatalog(cached);

            var flows = (document["flows"] as JArray ?? new JArray())
                .OfType<JObject>().Select(x => (JObject)x.DeepClone()).ToList();
            var updated = new CatalogIndex
            {
                Revision = revision,
                LastAccessUtcTicks = DateTime.UtcNow.Ticks,
                Flows = flows
            };
            CatalogCache.AddOrUpdate(shopKey, updated, (_, __) => updated);
            TrimCatalogCache(shopKey);
            return updated;
        }

        private static CatalogIndex TouchCatalog(CatalogIndex catalog)
        {
            if (catalog != null)
                Interlocked.Exchange(ref catalog.LastAccessUtcTicks, DateTime.UtcNow.Ticks);
            return catalog;
        }

        // Catalog entries are immutable after publication. Removing an entry only
        // drops the cache's reference; an in-flight decision can safely finish with
        // the snapshot it already holds. Exact key/value removal protects a newer
        // revision from a concurrent idle-cache sweep.
        private static void TrimCatalogCache(string protectedShopKey)
        {
            try
            {
                lock (CatalogCacheGate)
                {
                    var now = DateTime.UtcNow.Ticks;
                    var entries = CatalogCache.ToArray();
                    var count = entries.Length;
                    foreach (var pair in entries
                        .OrderBy(x => Interlocked.Read(ref x.Value.LastAccessUtcTicks))
                        .ThenBy(x => x.Key, StringComparer.Ordinal))
                    {
                        if (string.Equals(pair.Key, protectedShopKey, StringComparison.Ordinal))
                            continue;
                        var lastAccess = Interlocked.Read(ref pair.Value.LastAccessUtcTicks);
                        if (count <= MaxCatalogCacheShops
                            && lastAccess > 0
                            && now - lastAccess < CatalogCacheIdleTicks)
                            continue;
                        if (((ICollection<KeyValuePair<string, CatalogIndex>>)CatalogCache).Remove(pair))
                            count--;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Reception Agent目录索引缓存回收失败：" + ex.GetType().Name, 10);
            }
        }

        internal static void InvalidateShop(string shopKey)
        {
            shopKey = (shopKey ?? string.Empty).Trim();
            if (shopKey.Length == 0) return;
            CatalogIndex ignored;
            CatalogCache.TryRemove(shopKey, out ignored);
        }

        internal static ReceptionWorkflowDecision EvaluateText(BuyerMessageBurst burst)
        {
            if (burst == null) return null;
            var messageKey = string.Join("|", burst.Items
                .Where(x => x != null && !string.IsNullOrWhiteSpace(x.MessageKey))
                .Select(x => x.MessageKey).Distinct(StringComparer.Ordinal));
            return Evaluate(
                burst.SellerNick, burst.BuyerNick, burst.ShopKey, burst.CombinedQuestion,
                messageKey, false, string.Empty);
        }

        internal static ReceptionWorkflowDecision EvaluateVision(
            BuyerMessageBurst burst, string messageKey, string visualSummary, bool withdrawn)
        {
            if (burst == null) return null;
            return Evaluate(
                burst.SellerNick, burst.BuyerNick, burst.ShopKey, burst.CombinedQuestion,
                messageKey, !withdrawn, withdrawn ? string.Empty : visualSummary);
        }

        internal static ReceptionWorkflowDecision EvaluateOrderEvent(
            OrderSnapshot snapshot, DateTime acceptedAt)
        {
            if (snapshot == null || string.IsNullOrWhiteSpace(snapshot.Seller)
                || string.IsNullOrWhiteSpace(snapshot.Buyer) || string.IsNullOrWhiteSpace(snapshot.OrderId)
                || string.IsNullOrWhiteSpace(snapshot.ShopKey)) return null;
            try
            {
                if (snapshot.EventTime == DateTime.MinValue)
                    snapshot.EventTime = acceptedAt == DateTime.MinValue ? DateTime.Now : acceptedAt;
                if (snapshot.EventTime.Kind == DateTimeKind.Utc)
                    snapshot.EventTime = snapshot.EventTime.ToLocalTime();
                var shop = ResolveShop(snapshot.Seller, snapshot.ShopKey);
                if (shop == null || !string.Equals(shop.ShopKey, snapshot.ShopKey, StringComparison.Ordinal))
                    throw new InvalidOperationException("订单事件ShopKey无法再次验证");
                using (ShopSettingsScope.Enter(shop))
                    OrderGuidanceDeliveryGuard.ObserveOrder(snapshot);
                var eventKey = "order-event|" + Digest(snapshot.ShopKey + "|" + snapshot.Seller + "|"
                    + snapshot.Buyer + "|" + snapshot.OrderId + "|" + snapshot.EventType + "|"
                    + snapshot.EventTime.Ticks + "|" + (snapshot.RawCardHash ?? string.Empty));
                return Evaluate(snapshot.Seller, snapshot.Buyer, snapshot.ShopKey,
                    string.Empty, eventKey, false, string.Empty, true);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Reception Agent订单事件重新评估失败；未触发客户消息发送，交由持久事件消费者重试：" + ex.Message, 10);
                throw;
            }
        }

        private static bool ContainsAny(string text, IEnumerable<string> keywords)
        {
            text = (text ?? string.Empty).Trim();
            var values = (keywords ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            return values.Count == 0 || values.Any(x =>
                text.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static bool HasHumanCorrectionEvidence(JObject flow)
        {
            var source = flow == null ? null : flow["source_evidence"] as JArray;
            return source != null && source.OfType<JObject>().Any(x =>
                string.Equals(Convert.ToString(x["kind"]), "manual_correction", StringComparison.Ordinal));
        }

        private static bool HasRequiredEvidence(
            JArray required,
            bool hasBuyerMessage,
            bool hasImage,
            bool hasVision,
            bool hasAccountEvidence,
            bool hasOrder,
            bool hasManualCorrection)
        {
            foreach (var token in required ?? new JArray())
            {
                var kind = Convert.ToString(token);
                var present = kind == "buyer_message" ? hasBuyerMessage
                    : kind == "image_message" ? hasImage
                    : kind == "vision_observation" ? hasVision
                    : kind == "account_evidence" ? hasAccountEvidence
                    : kind == "order_snapshot" ? hasOrder
                    : kind == "manual_correction" ? hasManualCorrection
                    : false;
                if (!present) return false;
            }
            return true;
        }

        private static string InitialState(JObject flow)
        {
            var configured = Convert.ToString(flow["initial_state"]);
            if (!string.IsNullOrWhiteSpace(configured)) return configured;
            var steps = flow["steps"] as JArray;
            var first = steps == null ? null : steps.OfType<JObject>().FirstOrDefault();
            return first == null ? string.Empty : Convert.ToString(first["state"]);
        }

        private static JObject FindRecord(JArray records, string buyerKey, string flowId)
        {
            return (records ?? new JArray()).OfType<JObject>().FirstOrDefault(x =>
                string.Equals(Convert.ToString(x["buyer_key"]), buyerKey, StringComparison.Ordinal)
                && string.Equals(Convert.ToString(x["flow_id"]), flowId, StringComparison.Ordinal));
        }

        private static bool QueueHandoff(
            ShopContext shop, string seller, string buyer, string question, string shopKey, string flowId)
        {
            if (shop == null) return false;
            try
            {
                using (ShopSettingsScope.Enter(shop))
                    return HandoffNotificationService.QueueReceptionWorkflowHandoff(
                        seller, buyer, question, shopKey, flowId);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Reception Agent转人工通知入队失败：" + ex.Message, 5);
                return false;
            }
        }

        private static ReceptionWorkflowDecision Suppressed(
            string seller, string buyer, string shopKey, string flowId, int flowVersion,
            long revision, string state, string nextState, string action, string sourceKey, string reason)
        {
            return new ReceptionWorkflowDecision
            {
                Seller = seller, Buyer = buyer, ShopKey = shopKey, FlowId = flowId,
                FlowVersion = flowVersion, CatalogRevision = revision,
                State = state, NextState = nextState, Action = action,
                SourceKey = sourceKey, SuppressReply = true, RequiresSend = false, Reason = reason
            };
        }

        private static ReceptionWorkflowDecision Evaluate(
            string seller, string buyer, string shopKey, string question,
            string messageKey, bool isImage, string visualSummary, bool orderEventTrigger = false)
        {
            seller = (seller ?? string.Empty).Trim();
            buyer = (buyer ?? string.Empty).Trim();
            shopKey = (shopKey ?? string.Empty).Trim();
            question = (question ?? string.Empty).Trim();
            if (seller.Length == 0 || buyer.Length == 0 || shopKey.Length == 0) return null;

            var sourceMaterial = string.IsNullOrWhiteSpace(messageKey)
                ? DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture)
                : messageKey;
            var sourceKey = Digest(shopKey + "|" + sourceMaterial
                + "|" + Digest(question) + "|" + (isImage ? "image" : "text"));
            var buyerKey = Digest(shopKey + "|" + seller + "|" + buyer);

            ShopContext shop = null;
            CatalogIndex catalog;
            var orders = new List<OrderSnapshot>();
            try
            {
                shop = ResolveShop(seller, shopKey);
                using (ShopSettingsScope.Enter(shop))
                    catalog = LoadCatalog(seller, shopKey);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Reception Agent运行时无法确认本店策略或流程目录：" + ex.Message, 10);
                if (shop == null) return null;
                var queued = QueueHandoff(shop, seller, buyer, question, shopKey, "runtime-bootstrap-error");
                return Suppressed(seller, buyer, shopKey, "runtime-bootstrap-error", 1,
                    0, string.Empty, string.Empty, queued ? "HANDOFF" : "WAIT", sourceKey,
                    queued
                        ? "已启用接待流程，但本店流程目录暂时不可用；已阻止普通AI绕过流程并通知人工"
                        : "已启用接待流程，但本店流程目录暂时不可用；已阻止普通AI绕过流程，等待人工处理");
            }
            if (catalog != null && catalog.Flows != null
                && (orderEventTrigger || catalog.Flows.Any(FlowRequiresOrderScope)))
            {
                try
                {
                    using (ShopSettingsScope.Enter(shop))
                        orders = orderEventTrigger
                            ? LoadRecentOrderSnapshots(seller, buyer, shopKey)
                            : LoadRecentNonterminalOrders(seller, buyer, shopKey);
                }
                catch (Exception ex)
                {
                    // Order-ledger failure must fail closed only for order-scoped flows. A
                    // general consultation flow has no dependency on the order ledger.
                    Log.ErrorWithMaxCount("Reception Agent读取订单证据失败；本轮仅暂停订单依赖流程，普通咨询流程继续：" + ex.Message, 10);
                    if (orderEventTrigger) throw;
                }
            }
            if (catalog == null || catalog.Flows == null || catalog.Flows.Count == 0)
                return null;
            // General consultation workflows are not tied to an order or product. Only flows
            // that explicitly declare product/SKU scope or order_snapshot evidence require a
            // matching recent order; an empty order ledger must not disable ordinary reception.
            var matchingFlows = catalog.Flows.Where(flow =>
                !FlowRequiresOrderScope(flow) || MatchFlowOrders(flow, orders).Count > 0).ToList();
            if (matchingFlows.Count == 0) return null;

            // Read the visual ledger before taking the cross-process state lock. SQLite I/O
            // must not extend the buyer/flow transaction lock or stall other shop conversations.
            List<VisualKnowledgeObservationEntity> recentVisual;
            try { recentVisual = RecentVisualContextService.GetRecentWorkflowEvidence(shopKey, seller, buyer, 8); }
            catch (Exception ex)
            {
                recentVisual = new List<VisualKnowledgeObservationEntity>();
                Log.ErrorWithMaxCount("Reception Agent运行时读取视觉证据失败，本轮按缺少图片证据处理：" + ex.Message, 5);
            }

            var needsAccountEvidence = matchingFlows.Any(flow =>
                (flow["steps"] as JArray ?? new JArray()).OfType<JObject>().Any(step =>
                    (step["required_evidence"] as JArray ?? new JArray())
                        .Any(x => Convert.ToString(x) == "account_evidence")));
            AccountVisualEvidence accountEvidence = null;
            if (needsAccountEvidence)
            {
                try
                {
                    RecentVisualContextService.TryGetRecentAccountEvidence(
                        shopKey, seller, buyer, out accountEvidence);
                }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("Reception Agent读取账号图片证据失败，本轮按缺少账号证据处理：" + ex.Message, 5);
                }
            }
            var accountEvidenceMessageKey = accountEvidence == null
                ? string.Empty : (accountEvidence.MessageKey ?? string.Empty);
            var hasAccountEvidence = !string.IsNullOrWhiteSpace(accountEvidenceMessageKey);

            try
            {
                var decision = Mutate(shop, document =>
                {
                    var records = document["records"] as JArray;
                    var progressedFlows = new List<JObject>();
                    var triggeredFlows = new List<JObject>();
                    foreach (var candidate in matchingFlows)
                    {
                        var candidateId = Convert.ToString(candidate["flow_id"]);
                        var candidateSteps = candidate["steps"] as JArray ?? new JArray();
                        var candidateInitial = InitialState(candidate);
                        if (candidateSteps.Count == 0 || string.IsNullOrWhiteSpace(candidateInitial)) continue;
                        var candidateRecord = FindRecord(records, buyerKey, candidateId);
                        var candidateState = candidateRecord == null
                            ? candidateInitial : Convert.ToString(candidateRecord["current_state"]);
                        var candidateStep = candidateSteps.OfType<JObject>().FirstOrDefault(x =>
                            string.Equals(Convert.ToString(x["state"]), candidateState, StringComparison.Ordinal));
                        var terminalOrderChanged = false;
                        if (candidateStep != null && candidateStep.Value<bool?>("terminal") == true)
                        {
                            var candidateOrders = MatchFlowOrders(candidate, orders);
                            var currentFingerprint = FingerprintOrders(candidateOrders);
                            var completedAt = candidateRecord == null
                                ? 0 : candidateRecord.Value<long?>("completed_utc_ticks") ?? 0;
                            var completedFingerprint = candidateRecord == null
                                ? string.Empty : Convert.ToString(candidateRecord["completed_order_fingerprint"]);
                            terminalOrderChanged = !string.Equals(
                                completedFingerprint, currentFingerprint, StringComparison.Ordinal);
                            var canReenter = candidateRecord == null || completedAt <= 0
                                || DateTime.UtcNow.Ticks - completedAt >= TimeSpan.FromHours(24).Ticks
                                || terminalOrderChanged;
                            if (!canReenter) continue;
                            candidateState = candidateInitial;
                            candidateStep = candidateSteps.OfType<JObject>().FirstOrDefault(x =>
                                string.Equals(Convert.ToString(x["state"]), candidateInitial, StringComparison.Ordinal));
                        }
                        if (candidateRecord != null
                            && (!string.Equals(candidateState, candidateInitial, StringComparison.Ordinal)
                                || !string.IsNullOrWhiteSpace(Convert.ToString(candidateRecord["pending_source_key"]))
                                || candidateRecord.Value<bool?>("delivery_uncertain") == true))
                        {
                            // An order event may advance only an order-scoped workflow. It must
                            // not wake an unrelated general consultation merely because that
                            // buyer has an in-progress state record.
                            if (!orderEventTrigger || FlowRequiresOrderScope(candidate))
                                progressedFlows.Add(candidate);
                            continue;
                        }
                        var candidateKeywords = (candidateStep == null
                                ? new JArray()
                                : candidateStep["trigger_keywords"] as JArray ?? new JArray())
                            .Values<string>().ToList();
                        if (candidateKeywords.Count == 0)
                            candidateKeywords = (candidate["trigger_keywords"] as JArray ?? new JArray())
                                .Values<string>().ToList();
                        var candidateRequired = candidateStep == null
                            ? new JArray() : candidateStep["required_evidence"] as JArray ?? new JArray();
                        var candidateTimeout = Math.Max(1, Math.Min(10080,
                            candidateStep == null ? 60 : candidateStep.Value<int?>("timeout_minutes") ?? 60));
                        var hasRecentImage = recentVisual != null && recentVisual.Any(x =>
                            x != null && x.ObservedAtTicks >= DateTime.Now.AddMinutes(-candidateTimeout).Ticks);
                        var imageTrigger = (isImage || hasRecentImage)
                            && candidateRequired.Any(x => Convert.ToString(x) == "image_message"
                                || Convert.ToString(x) == "vision_observation");
                        var accountTrigger = hasAccountEvidence
                            && candidateRequired.Any(x => Convert.ToString(x) == "account_evidence");
                        if ((candidateKeywords.Count > 0 && ContainsAny(question, candidateKeywords))
                            || imageTrigger || accountTrigger || terminalOrderChanged
                            || (orderEventTrigger && FlowRequiresOrderScope(candidate)
                                && MatchFlowOrders(candidate, orders).Count > 0))
                            triggeredFlows.Add(candidate);
                    }

                    List<JObject> selectedFlows;
                    if (progressedFlows.Count == 1)
                        selectedFlows = progressedFlows;
                    else if (progressedFlows.Count > 1)
                    {
                        var queued = false;
                        try
                        {
                            using (ShopSettingsScope.Enter(shop))
                                queued = HandoffNotificationService.QueueReceptionWorkflowHandoff(
                                    seller, buyer, question, shopKey, "ambiguous-active-flows");
                        }
                        catch { queued = false; }
                        return Suppressed(seller, buyer, shopKey, "ambiguous", 1,
                            catalog.Revision, string.Empty, string.Empty,
                            queued ? "HANDOFF" : "WAIT", sourceKey,
                            "同一买家存在多个已推进的接待流程，已停止自动选择以避免跨流程串线");
                    }
                    else if (triggeredFlows.Count == 1)
                        selectedFlows = triggeredFlows;
                    else if (triggeredFlows.Count > 1)
                    {
                        var queued = false;
                        try
                        {
                            using (ShopSettingsScope.Enter(shop))
                                queued = HandoffNotificationService.QueueReceptionWorkflowHandoff(
                                    seller, buyer, question, shopKey, "ambiguous-trigger-flows");
                        }
                        catch { queued = false; }
                        return Suppressed(seller, buyer, shopKey, "ambiguous", 1,
                            catalog.Revision, string.Empty, string.Empty,
                            queued ? "HANDOFF" : "WAIT", sourceKey,
                            "当前消息同时匹配多个接待流程，已停止自动选择以避免错误执行");
                    }
                    else return null;

                    foreach (var flow in selectedFlows)
                    {
                        var flowId = Convert.ToString(flow["flow_id"]);
                        var flowVersion = flow.Value<int?>("flow_version") ?? 1;
                        var steps = flow["steps"] as JArray;
                        if (steps == null || steps.Count == 0) continue;
                        var initial = InitialState(flow);
                        if (string.IsNullOrWhiteSpace(initial)) continue;

                        var record = FindRecord(records, buyerKey, flowId);
                        var currentState = record == null ? initial : Convert.ToString(record["current_state"]);
                        var savedVersion = record == null ? flowVersion : record.Value<int?>("flow_version") ?? 0;
                        var matchingOrders = MatchFlowOrders(flow, orders);
                        var orderFingerprint = FingerprintOrders(matchingOrders);
                        var faults = document["faults"] as JArray;
                        var faultKey = flowId + "|" + catalog.Revision.ToString(CultureInfo.InvariantCulture);
                        var quarantinedFault = faults.OfType<JObject>().FirstOrDefault(x =>
                            string.Equals(Convert.ToString(x["key"]), faultKey, StringComparison.Ordinal)
                            && x.Value<bool?>("quarantined") == true);
                        if (quarantinedFault != null)
                        {
                            // A previous rollback attempt may have failed because the file lock,
                            // backup file or process was temporarily unavailable. Quarantine stops
                            // sends, but it must not permanently suppress recovery retries.
                            EnsureRollbackRetryScheduled(seller, shopKey, flowId, catalog.Revision);
                            QueueHandoff(shop, seller, buyer, question, shopKey, flowId);
                            return Suppressed(seller, buyer, shopKey, flowId, flowVersion,
                                catalog.Revision, currentState, currentState, "HANDOFF", sourceKey,
                                "当前流程版本已隔离，等待修复或回滚，不再自动执行");
                        }

                        var deliveryUncertain = record != null && record.Value<bool?>("delivery_uncertain") == true;
                        if (deliveryUncertain)
                        {
                            QueueHandoff(shop, seller, buyer, question, shopKey, flowId);
                            return Suppressed(seller, buyer, shopKey, flowId, flowVersion,
                                catalog.Revision, currentState, currentState, "HANDOFF", sourceKey,
                                "上一条流程回复发送结果不确定，已停止自动重发并等待人工确认");
                        }

                        var pendingSourceKey = record == null ? string.Empty : Convert.ToString(record["pending_source_key"]);
                        if (!string.IsNullOrWhiteSpace(pendingSourceKey))
                        {
                            var pendingStarted = record.Value<long?>("pending_started_utc_ticks") ?? 0;
                            var pendingAge = pendingStarted <= 0
                                ? PendingDeliveryUncertainAfter
                                : TimeSpan.FromTicks(Math.Max(0, DateTime.UtcNow.Ticks - pendingStarted));
                            if (pendingAge >= PendingDeliveryUncertainAfter)
                            {
                                record["delivery_uncertain"] = true;
                                record["pending_source_key"] = string.Empty;
                                record["pending_started_utc_ticks"] = 0;
                                record["updated_utc_ticks"] = DateTime.UtcNow.Ticks;
                                QueueHandoff(shop, seller, buyer, question, shopKey, flowId);
                                return Suppressed(seller, buyer, shopKey, flowId, flowVersion,
                                    catalog.Revision, currentState, currentState, "HANDOFF", sourceKey,
                                    "检测到重启或超时遗留的待发送流程，交由人工确认，禁止重复发送");
                            }
                            return Suppressed(seller, buyer, shopKey, flowId, flowVersion,
                                catalog.Revision, currentState, currentState, "WAIT", sourceKey,
                                "上一条流程回复仍在发送或等待提交，本轮暂缓避免并发重复");
                        }

                        if (record != null
                            && string.Equals(Convert.ToString(record["last_source_key"]), sourceKey, StringComparison.Ordinal))
                            return Suppressed(seller, buyer, shopKey, flowId, flowVersion,
                                catalog.Revision, currentState, currentState, "WAIT", sourceKey,
                                "同一来源消息已处理，防止流程重复执行");

                        // Automatic repair: after a new flow version or an invalid persisted state,
                        // reset only this buyer+flow cursor to the first valid state.
                        if (savedVersion != flowVersion
                            || !steps.OfType<JObject>().Any(x => string.Equals(
                                Convert.ToString(x["state"]), currentState, StringComparison.Ordinal)))
                        {
                            currentState = initial;
                            if (record == null)
                            {
                                record = new JObject { ["buyer_key"] = buyerKey, ["flow_id"] = flowId };
                                records.Add(record);
                            }
                            record["flow_version"] = flowVersion;
                            record["current_state"] = currentState;
                            record["last_source_key"] = string.Empty;
                            record["pending_source_key"] = string.Empty;
                            record["pending_started_utc_ticks"] = 0;
                            record["delivery_uncertain"] = false;
                            record["completed_utc_ticks"] = 0;
                            record["completed_order_fingerprint"] = string.Empty;
                            record["state_entered_utc_ticks"] = DateTime.UtcNow.Ticks;
                            record["updated_utc_ticks"] = DateTime.UtcNow.Ticks;
                        }

                        var step = steps.OfType<JObject>().FirstOrDefault(x =>
                            string.Equals(Convert.ToString(x["state"]), currentState, StringComparison.Ordinal));
                        if (step == null) continue;

                        var stateEnteredTicks = record == null
                            ? 0 : record.Value<long?>("state_entered_utc_ticks") ?? record.Value<long?>("updated_utc_ticks") ?? 0;
                        var timeoutMinutes = Math.Max(1, Math.Min(10080, step.Value<int?>("timeout_minutes") ?? 60));
                        if (record != null && stateEnteredTicks > 0
                            && DateTime.UtcNow.Ticks - stateEnteredTicks > TimeSpan.FromMinutes(timeoutMinutes).Ticks)
                        {
                            currentState = initial;
                            record["current_state"] = initial;
                            record["last_source_key"] = string.Empty;
                            record["pending_source_key"] = string.Empty;
                            record["pending_started_utc_ticks"] = 0;
                            record["delivery_uncertain"] = false;
                            record["completed_utc_ticks"] = 0;
                            record["completed_order_fingerprint"] = string.Empty;
                            record["state_entered_utc_ticks"] = DateTime.UtcNow.Ticks;
                            record["updated_utc_ticks"] = DateTime.UtcNow.Ticks;
                            step = steps.OfType<JObject>().FirstOrDefault(x =>
                                string.Equals(Convert.ToString(x["state"]), currentState, StringComparison.Ordinal));
                            if (step == null) continue;
                        }

                        if (step.Value<bool?>("terminal") == true)
                        {
                            var completedAt = record == null ? 0 : record.Value<long?>("completed_utc_ticks") ?? 0;
                            var previousOrderFingerprint = record == null
                                ? string.Empty : Convert.ToString(record["completed_order_fingerprint"]);
                            var canReenter = record == null || completedAt <= 0
                                || DateTime.UtcNow.Ticks - completedAt >= TimeSpan.FromHours(24).Ticks
                                || !string.Equals(previousOrderFingerprint, orderFingerprint, StringComparison.Ordinal);
                            if (!canReenter)
                            {
                                record["last_source_key"] = sourceKey;
                                record["updated_utc_ticks"] = DateTime.UtcNow.Ticks;
                                return null;
                            }

                            currentState = initial;
                            if (record == null)
                            {
                                record = new JObject { ["buyer_key"] = buyerKey, ["flow_id"] = flowId };
                                records.Add(record);
                            }
                            record["flow_version"] = flowVersion;
                            record["current_state"] = initial;
                            record["last_source_key"] = string.Empty;
                            record["completed_utc_ticks"] = 0;
                            record["completed_order_fingerprint"] = string.Empty;
                            record["state_entered_utc_ticks"] = DateTime.UtcNow.Ticks;
                            step = steps.OfType<JObject>().FirstOrDefault(x =>
                                string.Equals(Convert.ToString(x["state"]), initial, StringComparison.Ordinal));
                            if (step != null)
                                timeoutMinutes = Math.Max(1, Math.Min(10080, step.Value<int?>("timeout_minutes") ?? 60));
                            if (step == null || step.Value<bool?>("terminal") == true)
                            {
                                record["current_state"] = initial;
                                record["last_source_key"] = sourceKey;
                                record["completed_utc_ticks"] = DateTime.UtcNow.Ticks;
                                record["completed_order_fingerprint"] = orderFingerprint;
                                record["updated_utc_ticks"] = DateTime.UtcNow.Ticks;
                                return null;
                            }
                        }

                        var keywords = (step["trigger_keywords"] as JArray ?? new JArray()).Values<string>().ToList();
                        var required = step["required_evidence"] as JArray ?? new JArray();
                        // An image-only buyer event is still a real buyer message.
                        // Otherwise a buyer who answers ASK_EVIDENCE by uploading only an
                        // image can never satisfy a required buyer_message + image proof set.
                        var hasBuyer = question.Length > 0
                            || (isImage && !string.IsNullOrWhiteSpace(messageKey));
                        var hasOrder = matchingOrders.Count > 0;
                        var visualCutoffTicks = DateTime.Now.AddMinutes(-timeoutMinutes).Ticks;
                        var recentVisualEvidence = (recentVisual ?? new List<VisualKnowledgeObservationEntity>())
                            .Where(x => x != null && x.ObservedAtTicks >= visualCutoffTicks)
                            .OrderByDescending(x => x.ObservedAtTicks)
                            .FirstOrDefault();
                        // A new image event must be paired with its own successful visual
                        // summary. A prior image may satisfy a later text follow-up, but must
                        // never be relabeled as the visual analysis of this new image.
                        var hasRecentVisual = !isImage && recentVisualEvidence != null;
                        var hasCurrentVisual = isImage && !string.IsNullOrWhiteSpace(visualSummary) && !string.IsNullOrWhiteSpace(messageKey);
                        var visualEvidenceMessageKey = hasCurrentVisual
                            ? messageKey
                            : (!isImage && recentVisualEvidence != null
                                ? recentVisualEvidence.MessageKey : string.Empty);
                        var hasImage = isImage && !string.IsNullOrWhiteSpace(messageKey);
                        var hasVision = hasCurrentVisual || hasRecentVisual;
                        var hasManual = HasHumanCorrectionEvidence(flow);
                        var evidenceReady = HasRequiredEvidence(
                            required, hasBuyer, hasImage, hasVision, hasAccountEvidence, hasOrder, hasManual);
                        var initialState = string.Equals(currentState, initial, StringComparison.Ordinal);
                        var action = Convert.ToString(step["action"]);
                        if (keywords.Count > 0 && !ContainsAny(question, keywords)
                            && !(hasImage && required.Any(x => Convert.ToString(x) == "image_message"))
                            && !(isImage && action == "ASK_EVIDENCE"))
                            continue;

                        var nextState = Convert.ToString(step["next_state"]);
                        var reply = ReplyTranscriptSanitizer.Sanitize(Convert.ToString(step["reply_template"]));

                        // Advance only when every evidence requirement for this ASK_EVIDENCE
                        // step is actually satisfied. An arbitrary image is not verified account
                        // evidence, and an image alone must not skip a required vision/order proof.
                        if (evidenceReady && action == "ASK_EVIDENCE")
                        {
                            var nextStep = steps.OfType<JObject>().FirstOrDefault(x =>
                                string.Equals(Convert.ToString(x["state"]), nextState, StringComparison.Ordinal));
                            if (nextStep != null)
                            {
                                currentState = nextState;
                                step = nextStep;
                                required = step["required_evidence"] as JArray ?? new JArray();
                                action = Convert.ToString(step["action"]);
                                nextState = Convert.ToString(step["next_state"]);
                                reply = ReplyTranscriptSanitizer.Sanitize(Convert.ToString(step["reply_template"]));
                                timeoutMinutes = Math.Max(1, Math.Min(10080, step.Value<int?>("timeout_minutes") ?? 60));
                                visualCutoffTicks = DateTime.Now.AddMinutes(-timeoutMinutes).Ticks;
                                recentVisualEvidence = (recentVisual ?? new List<VisualKnowledgeObservationEntity>())
                                    .Where(x => x != null && x.ObservedAtTicks >= visualCutoffTicks)
                                    .OrderByDescending(x => x.ObservedAtTicks)
                                    .FirstOrDefault();
                                hasRecentVisual = !isImage && recentVisualEvidence != null;
                                hasCurrentVisual = isImage && !string.IsNullOrWhiteSpace(visualSummary) && !string.IsNullOrWhiteSpace(messageKey);
                                visualEvidenceMessageKey = hasCurrentVisual
                                    ? messageKey
                                    : (!isImage && recentVisualEvidence != null
                                        ? recentVisualEvidence.MessageKey : string.Empty);
                                hasImage = isImage && !string.IsNullOrWhiteSpace(messageKey);
                                hasVision = hasCurrentVisual || hasRecentVisual;
                                evidenceReady = HasRequiredEvidence(
                                    required, hasBuyer, hasImage, hasVision, hasAccountEvidence, hasOrder, hasManual);
                            }
                        }
                        if (step.Value<bool?>("terminal") == true)
                        {
                            if (record == null)
                            {
                                record = new JObject { ["buyer_key"] = buyerKey, ["flow_id"] = flowId };
                                records.Add(record);
                            }
                            record["flow_version"] = flowVersion;
                            record["current_state"] = currentState;
                            record["last_source_key"] = sourceKey;
                            record["pending_source_key"] = string.Empty;
                            record["pending_started_utc_ticks"] = 0;
                            record["delivery_uncertain"] = false;
                            record["completed_utc_ticks"] = DateTime.UtcNow.Ticks;
                            record["completed_order_fingerprint"] = orderFingerprint;
                            record["state_entered_utc_ticks"] = DateTime.UtcNow.Ticks;
                            record["updated_utc_ticks"] = DateTime.UtcNow.Ticks;
                            return null;
                        }

                        if (action == "READ_ONLY_TOOL")
                            action = "HANDOFF";

                        if (action == "REPLY" || action == "REPLY_REVIEWED")
                        {
                            if (!hasManual || !required.Any(x => Convert.ToString(x) == "manual_correction"))
                                return Suppressed(seller, buyer, shopKey, flowId, flowVersion,
                                    catalog.Revision, currentState, currentState, "HANDOFF", sourceKey,
                                    "runtime_failure:reply_step_missing_human_evidence");
                            if (reply.Length == 0)
                                return Suppressed(seller, buyer, shopKey, flowId, flowVersion,
                                    catalog.Revision, currentState, currentState, "HANDOFF", sourceKey,
                                    "runtime_failure:missing_reply_template");
                            action = "REPLY_REVIEWED";
                        }

                        if (orderEventTrigger && (action == "ASK_EVIDENCE" || action == "REPLY_REVIEWED"))
                        {
                            if (record == null)
                            {
                                record = new JObject { ["buyer_key"] = buyerKey, ["flow_id"] = flowId };
                                records.Add(record);
                            }
                            var eventStateChanged = !string.Equals(
                                Convert.ToString(record["current_state"]), currentState, StringComparison.Ordinal);
                            record["flow_version"] = flowVersion;
                            record["current_state"] = currentState;
                            record["last_source_key"] = sourceKey;
                            record["pending_source_key"] = string.Empty;
                            record["pending_started_utc_ticks"] = 0;
                            record["delivery_uncertain"] = false;
                            if (eventStateChanged || (record.Value<long?>("state_entered_utc_ticks") ?? 0) <= 0)
                                record["state_entered_utc_ticks"] = DateTime.UtcNow.Ticks;
                            record["updated_utc_ticks"] = DateTime.UtcNow.Ticks;
                            return Suppressed(seller, buyer, shopKey, flowId, flowVersion,
                                catalog.Revision, currentState, currentState, "WAIT", sourceKey,
                                "订单状态已主动重新评估；客户回复等待下一条买家消息进入统一发送链路");
                        }

                        if (action != "WAIT" && action != "HANDOFF"
                            && action != "ASK_EVIDENCE" && action != "REPLY_REVIEWED")
                            return Suppressed(seller, buyer, shopKey, flowId, flowVersion,
                                catalog.Revision, currentState, currentState, "HANDOFF", sourceKey,
                                "runtime_failure:unsupported_workflow_action");

                        if (!evidenceReady)
                        {
                            if (action == "ASK_EVIDENCE" && hasBuyer && reply.Length > 0)
                            {
                                if (record == null)
                                {
                                    record = new JObject { ["buyer_key"] = buyerKey, ["flow_id"] = flowId };
                                    records.Add(record);
                                }
                                var stateChanged = !string.Equals(
                                    Convert.ToString(record["current_state"]), currentState, StringComparison.Ordinal);
                                record["flow_version"] = flowVersion;
                                record["current_state"] = currentState;
                                record["pending_source_key"] = sourceKey;
                                record["pending_started_utc_ticks"] = DateTime.UtcNow.Ticks;
                                if (stateChanged || (record.Value<long?>("state_entered_utc_ticks") ?? 0) <= 0)
                                    record["state_entered_utc_ticks"] = DateTime.UtcNow.Ticks;
                                record["updated_utc_ticks"] = DateTime.UtcNow.Ticks;
                                return new ReceptionWorkflowDecision
                                {
                                    Seller = seller, Buyer = buyer, Question = question, ShopKey = shopKey,
                                    FlowId = flowId, FlowVersion = flowVersion, CatalogRevision = catalog.Revision,
                                    State = currentState, NextState = nextState, Action = action,
                                    ReplyText = reply, SourceKey = sourceKey, OrderFingerprint = orderFingerprint,
                                    NextStateTerminal = steps.OfType<JObject>().Any(x =>
                                        string.Equals(Convert.ToString(x["state"]), nextState, StringComparison.Ordinal)
                                        && x.Value<bool?>("terminal") == true),
                                    RequiresSend = true,
                                    Reason = "已根据流程索取缺失证据"
                                };
                            }
                            if (record == null)
                            {
                                record = new JObject { ["buyer_key"] = buyerKey, ["flow_id"] = flowId };
                                records.Add(record);
                            }
                            var missingEvidenceStateChanged = !string.Equals(
                                Convert.ToString(record["current_state"]), currentState, StringComparison.Ordinal);
                            record["flow_version"] = flowVersion;
                            record["current_state"] = currentState;
                            record["last_source_key"] = sourceKey;
                            if (missingEvidenceStateChanged || (record.Value<long?>("state_entered_utc_ticks") ?? 0) <= 0)
                                record["state_entered_utc_ticks"] = DateTime.UtcNow.Ticks;
                            record["updated_utc_ticks"] = DateTime.UtcNow.Ticks;
                            return Suppressed(seller, buyer, shopKey, flowId, flowVersion,
                                catalog.Revision, currentState, currentState, "WAIT", sourceKey,
                                "流程所需证据尚未齐全，已阻止未验证的自动答复");
                        }

                        if (action == "WAIT" || action == "HANDOFF")
                        {
                            if (action == "HANDOFF")
                            {
                                var queued = false;
                                try
                                {
                                    using (ShopSettingsScope.Enter(shop))
                                        queued = HandoffNotificationService.QueueReceptionWorkflowHandoff(
                                            seller, buyer, question, shopKey, flowId);
                                }
                                catch { queued = false; }
                                if (!queued)
                                    return Suppressed(seller, buyer, shopKey, flowId, flowVersion,
                                        catalog.Revision, currentState, currentState, "HANDOFF", sourceKey,
                                        "runtime_failure:handoff_notification_unavailable");
                            }
                            if (record == null)
                            {
                                record = new JObject { ["buyer_key"] = buyerKey, ["flow_id"] = flowId };
                                records.Add(record);
                            }
                            record["flow_version"] = flowVersion;
                            record["current_state"] = nextState;
                            record["last_source_key"] = sourceKey;
                            record["pending_source_key"] = string.Empty;
                            record["pending_started_utc_ticks"] = 0;
                            record["delivery_uncertain"] = false;
                            var transitionTerminal = steps.OfType<JObject>().Any(x =>
                                string.Equals(Convert.ToString(x["state"]), nextState, StringComparison.Ordinal)
                                && x.Value<bool?>("terminal") == true);
                            record["completed_utc_ticks"] = transitionTerminal ? DateTime.UtcNow.Ticks : 0;
                            record["completed_order_fingerprint"] = transitionTerminal ? orderFingerprint : string.Empty;
                            record["state_entered_utc_ticks"] = DateTime.UtcNow.Ticks;
                            record["updated_utc_ticks"] = DateTime.UtcNow.Ticks;
                            return Suppressed(seller, buyer, shopKey, flowId, flowVersion,
                                catalog.Revision, currentState, nextState, action, sourceKey,
                                action == "HANDOFF" ? "流程已交由人工客服处理" : "流程要求等待下一项证据");
                        }

                        if (action == "ASK_EVIDENCE" || action == "REPLY_REVIEWED")
                        {
                            if (reply.Length == 0)
                            {
                                return Suppressed(seller, buyer, shopKey, flowId, flowVersion,
                                    catalog.Revision, currentState, currentState, "HANDOFF", sourceKey,
                                    "runtime_failure:missing_reply_template");
                            }
                            if (record == null)
                            {
                                record = new JObject { ["buyer_key"] = buyerKey, ["flow_id"] = flowId };
                                records.Add(record);
                            }
                            var replyStateChanged = !string.Equals(
                                Convert.ToString(record["current_state"]), currentState, StringComparison.Ordinal);
                            record["flow_version"] = flowVersion;
                            record["current_state"] = currentState;
                            record["pending_source_key"] = sourceKey;
                            record["pending_started_utc_ticks"] = DateTime.UtcNow.Ticks;
                            if (replyStateChanged || (record.Value<long?>("state_entered_utc_ticks") ?? 0) <= 0)
                                record["state_entered_utc_ticks"] = DateTime.UtcNow.Ticks;
                            record["updated_utc_ticks"] = DateTime.UtcNow.Ticks;
                            return new ReceptionWorkflowDecision
                            {
                                Seller = seller, Buyer = buyer, Question = question, ShopKey = shopKey,
                                FlowId = flowId, FlowVersion = flowVersion, CatalogRevision = catalog.Revision,
                                State = currentState, NextState = nextState, Action = action,
                                ReplyText = reply, SourceKey = sourceKey, OrderFingerprint = orderFingerprint,
                                VisualEvidenceMessageKey = required.Any(x =>
                                    Convert.ToString(x) == "image_message" || Convert.ToString(x) == "vision_observation")
                                    ? (!string.IsNullOrWhiteSpace(visualEvidenceMessageKey)
                                        ? visualEvidenceMessageKey
                                        : (hasImage ? messageKey : string.Empty))
                                    : string.Empty,
                                AccountEvidenceMessageKey = required.Any(x =>
                                    Convert.ToString(x) == "account_evidence")
                                    ? accountEvidenceMessageKey : string.Empty,
                                NextStateTerminal = steps.OfType<JObject>().Any(x =>
                                    string.Equals(Convert.ToString(x["state"]), nextState, StringComparison.Ordinal)
                                    && x.Value<bool?>("terminal") == true),
                                RequiresSend = true,
                                Reason = action == "ASK_EVIDENCE" ? "流程索证步骤" : "采用真实人工回复证据"
                            };
                        }
                    }
                    return null;
                });
                if (decision != null && (decision.Reason ?? string.Empty).StartsWith(
                    "runtime_failure:", StringComparison.Ordinal))
                {
                    RegisterFailure(seller, shopKey, decision.FlowId, decision.CatalogRevision,
                        decision.Reason.Substring("runtime_failure:".Length));
                    var handoffQueued = QueueHandoff(shop, seller, buyer, question, shopKey, decision.FlowId);
                    decision.Reason = handoffQueued
                        ? "流程运行异常已记录并通知人工；连续异常达到阈值后将自动回滚"
                        : "流程运行异常已记录，但当前转人工通知渠道不可用；连续异常达到阈值后将自动回滚";
                }
                return decision;
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Reception Agent状态机执行失败，未直接发送或修改订单：" + ex.Message, 10);
                QueueHandoff(shop, seller, buyer, question, shopKey, "runtime-storage-error");
                return new ReceptionWorkflowDecision
                {
                    ShopKey = shopKey, Seller = seller, Buyer = buyer,
                    SuppressReply = true, RequiresSend = false, Action = "HANDOFF",
                    Reason = "接待流程状态存储异常，已停止自动执行"
                };
            }
        }

        internal static bool IsDecisionCurrent(ReceptionWorkflowDecision decision)
        {
            if (decision == null || !decision.RequiresSend) return true;
            ShopContext shop;
            try { shop = ResolveShop(decision.Seller, decision.ShopKey); }
            catch { return false; }
            try
            {
                CatalogIndex catalog;
                using (ShopSettingsScope.Enter(shop))
                    catalog = LoadCatalog(decision.Seller, decision.ShopKey);
                if (catalog == null || catalog.Revision != decision.CatalogRevision)
                    return false;
                var flow = catalog.Flows.FirstOrDefault(x =>
                    string.Equals(Convert.ToString(x["flow_id"]), decision.FlowId, StringComparison.Ordinal));
                if (flow == null || (flow.Value<int?>("flow_version") ?? 0) != decision.FlowVersion)
                    return false;
                var requiresOrderScope = FlowRequiresOrderScope(flow);
                if (requiresOrderScope)
                {
                    List<OrderSnapshot> currentOrders;
                    using (ShopSettingsScope.Enter(shop))
                        currentOrders = LoadRecentNonterminalOrders(
                            decision.Seller, decision.Buyer, decision.ShopKey);
                    var currentMatchingOrders = MatchFlowOrders(flow, currentOrders);
                    if (currentMatchingOrders.Count == 0
                        || !string.Equals(FingerprintOrders(currentMatchingOrders), decision.OrderFingerprint,
                            StringComparison.Ordinal))
                        return false;
                }
                if (!string.IsNullOrWhiteSpace(decision.VisualEvidenceMessageKey)
                    && (VisionImageCacheService.IsMessageKeyWithdrawn(
                            decision.Seller, decision.Buyer, decision.VisualEvidenceMessageKey, decision.ShopKey)
                        || VisualKnowledgeLearningService.IsObservationWithdrawn(
                            decision.ShopKey, decision.Seller, decision.Buyer, decision.VisualEvidenceMessageKey)))
                    return false;
                if (!string.IsNullOrWhiteSpace(decision.AccountEvidenceMessageKey))
                {
                    if (VisionImageCacheService.IsMessageKeyWithdrawn(
                            decision.Seller, decision.Buyer, decision.AccountEvidenceMessageKey, decision.ShopKey)
                        || VisualKnowledgeLearningService.IsObservationWithdrawn(
                            decision.ShopKey, decision.Seller, decision.Buyer, decision.AccountEvidenceMessageKey))
                        return false;
                    AccountVisualEvidence currentAccountEvidence;
                    if (!RecentVisualContextService.TryGetRecentAccountEvidence(
                            decision.ShopKey, decision.Seller, decision.Buyer, out currentAccountEvidence)
                        || currentAccountEvidence == null
                        || !string.Equals(currentAccountEvidence.MessageKey, decision.AccountEvidenceMessageKey,
                            StringComparison.Ordinal))
                        return false;
                }
                return Mutate(shop, document =>
                {
                    var buyerKey = Digest(decision.ShopKey + "|" + decision.Seller + "|" + decision.Buyer);
                    var record = FindRecord(document["records"] as JArray, buyerKey, decision.FlowId);
                    return record != null
                        && string.Equals(Convert.ToString(record["pending_source_key"]), decision.SourceKey, StringComparison.Ordinal)
                        && (record.Value<int?>("flow_version") ?? 0) == decision.FlowVersion
                        && record.Value<bool?>("delivery_uncertain") != true;
                });
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Reception Agent发送前目录/状态二次校验失败，已阻止旧流程回复：" + ex.Message, 10);
                return false;
            }
        }

        internal static void CompleteDecision(ReceptionWorkflowDecision decision, bool sendSucceeded)
        {
            if (decision == null || !decision.RequiresSend || string.IsNullOrWhiteSpace(decision.ShopKey)
                || string.IsNullOrWhiteSpace(decision.FlowId)) return;
            ShopContext shop;
            try { shop = ResolveShop(decision.Seller, decision.ShopKey); }
            catch { return; }
            try
            {
                var committed = Mutate(shop, document =>
                {
                    var buyerKey = Digest(decision.ShopKey + "|" + decision.Seller + "|" + decision.Buyer);
                    var records = document["records"] as JArray;
                    var record = FindRecord(records, buyerKey, decision.FlowId);
                    if (record == null
                        || !string.Equals(Convert.ToString(record["pending_source_key"]), decision.SourceKey, StringComparison.Ordinal)
                        || (record.Value<int?>("flow_version") ?? 0) != decision.FlowVersion)
                        return false;

                    if (sendSucceeded)
                    {
                        record["current_state"] = decision.NextState;
                        record["last_source_key"] = decision.SourceKey;
                        record["delivery_uncertain"] = false;
                        if (decision.NextStateTerminal)
                        {
                            record["completed_utc_ticks"] = DateTime.UtcNow.Ticks;
                            record["completed_order_fingerprint"] = decision.OrderFingerprint ?? string.Empty;
                        }
                        else
                        {
                            record["completed_utc_ticks"] = 0;
                            record["completed_order_fingerprint"] = string.Empty;
                        }
                        record["state_entered_utc_ticks"] = DateTime.UtcNow.Ticks;
                    }
                    else
                    {
                        // A failed/uncertain transport result is not retried by the workflow engine.
                        // The delivery watchdog/manual timeline remains the authority for resolution.
                        record["last_source_key"] = decision.SourceKey;
                        record["delivery_uncertain"] = true;
                    }
                    record["pending_source_key"] = string.Empty;
                    record["pending_started_utc_ticks"] = 0;
                    record["updated_utc_ticks"] = DateTime.UtcNow.Ticks;
                    return true;
                });
                if (!sendSucceeded && committed)
                    QueueHandoff(shop, decision.Seller, decision.Buyer, decision.Question,
                        decision.ShopKey, decision.FlowId);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Reception Agent状态提交失败，后续事件将按未确认发送处理：" + ex.Message, 10);
            }
        }

        internal static void CancelDecision(ReceptionWorkflowDecision decision)
        {
            if (decision == null || !decision.RequiresSend || string.IsNullOrWhiteSpace(decision.ShopKey)
                || string.IsNullOrWhiteSpace(decision.FlowId)) return;
            ShopContext shop;
            try { shop = ResolveShop(decision.Seller, decision.ShopKey); }
            catch { return; }
            try
            {
                Mutate(shop, document =>
                {
                    var buyerKey = Digest(decision.ShopKey + "|" + decision.Seller + "|" + decision.Buyer);
                    var record = FindRecord(document["records"] as JArray, buyerKey, decision.FlowId);
                    if (record == null
                        || !string.Equals(Convert.ToString(record["pending_source_key"]), decision.SourceKey, StringComparison.Ordinal)
                        || (record.Value<int?>("flow_version") ?? 0) != decision.FlowVersion)
                        return false;
                    record["pending_source_key"] = string.Empty;
                    record["pending_started_utc_ticks"] = 0;
                    record["last_source_key"] = decision.SourceKey;
                    record["updated_utc_ticks"] = DateTime.UtcNow.Ticks;
                    return true;
                });
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Reception Agent取消待发送决策失败：" + ex.Message, 10);
            }
        }

        private static bool RegisterFailure(
            string seller, string shopKey, string flowId, long revision, string reason)
        {
            ShopContext shop;
            try { shop = ResolveShop(seller, shopKey); }
            catch { return false; }
            var shouldRollback = false;
            try
            {
                Mutate(shop, document =>
                {
                    var faults = document["faults"] as JArray;
                    var key = flowId + "|" + revision.ToString(CultureInfo.InvariantCulture);
                    var fault = faults.OfType<JObject>().FirstOrDefault(x =>
                        string.Equals(Convert.ToString(x["key"]), key, StringComparison.Ordinal));
                    var now = DateTime.UtcNow.Ticks;
                    if (fault == null)
                    {
                        fault = new JObject
                        {
                            ["key"] = key,
                            ["flow_id"] = flowId,
                            ["catalog_revision"] = revision,
                            ["window_started_utc_ticks"] = now,
                            ["failure_count"] = 0,
                            ["quarantined"] = false
                        };
                        faults.Add(fault);
                    }
                    var windowStart = fault.Value<long?>("window_started_utc_ticks") ?? now;
                    if (now - windowStart > FaultWindow.Ticks)
                    {
                        fault["window_started_utc_ticks"] = now;
                        fault["failure_count"] = 0;
                        fault["quarantined"] = false;
                    }
                    var count = (fault.Value<int?>("failure_count") ?? 0) + 1;
                    fault["failure_count"] = count;
                    fault["last_failure_utc_ticks"] = now;
                    fault["last_failure"] = reason ?? string.Empty;
                    if (count >= AutoRollbackFailureThreshold && fault.Value<bool?>("quarantined") != true)
                    {
                        fault["quarantined"] = true;
                        fault["rollback_pending"] = true;
                        fault["rollback_retry_after_utc_ticks"] = 0;
                        shouldRollback = true;
                    }
                    return true;
                });
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Reception Agent异常计数持久化失败：" + ex.Message, 10);
                return false;
            }

            if (shouldRollback)
            {
                try
                {
                    ReceptionWorkflowCatalogService.RollbackToPreviousPublished(
                        seller, shopKey, revision);
                    InvalidateShop(shopKey);
                    UpdateRollbackRetryState(shop, flowId, revision, false, true, false, 0, string.Empty);
                    Log.ErrorWithMaxCount("Reception Agent检测到同一目录版本连续异常，已自动回滚：flow="
                        + flowId + ", revision=" + revision, 10);
                    return true;
                }
                catch (Exception ex)
                {
                    try
                    {
                        UpdateRollbackRetryState(shop, flowId, revision, true, false, false,
                            DateTime.UtcNow.AddSeconds(30).Ticks, ex.Message);
                    }
                    catch (Exception stateError)
                    {
                        Log.ErrorWithMaxCount("Reception Agent回滚重试状态持久化失败：" + stateError.Message, 10);
                    }
                    EnsureRollbackRetryScheduled(seller, shopKey, flowId, revision);
                    Log.ErrorWithMaxCount("Reception Agent自动回滚暂未执行；当前流程保持隔离并已安排持久化重试：" + ex.Message, 10);
                }
            }
            return false;
        }

        private static string RollbackRetryKey(string shopKey, string flowId, long revision)
        {
            return (shopKey ?? string.Empty) + "|" + (flowId ?? string.Empty) + "|"
                + revision.ToString(CultureInfo.InvariantCulture);
        }

        private static bool TryReadRollbackRetryState(
            ShopContext shop, string flowId, long revision, out long retryAfterUtcTicks)
        {
            retryAfterUtcTicks = 0;
            var key = flowId + "|" + revision.ToString(CultureInfo.InvariantCulture);
            var path = RuntimePath(shop);
            using (var lease = CrossProcessAtomicStateFile.Acquire(path, "ReceptionWorkflowRuntime", 3000))
            {
                if (lease == null || !lease.Acquired)
                    throw new IOException("Reception Agent rollback recovery lock unavailable");
                var document = ReadDocument(path);
                var faults = document["faults"] as JArray;
                var fault = faults == null ? null : faults.OfType<JObject>().FirstOrDefault(x =>
                    string.Equals(Convert.ToString(x["key"]), key, StringComparison.Ordinal));
                if (fault == null || fault.Value<bool?>("quarantined") != true) return false;
                // Older quarantined fault records predate rollback_pending. Treat them as
                // pending so an upgrade can recover a previously failed rollback.
                if (fault.Value<bool?>("rollback_pending") == false
                    || fault.Value<bool?>("rollback_completed") == true
                    || fault.Value<bool?>("rollback_superseded") == true) return false;
                retryAfterUtcTicks = fault.Value<long?>("rollback_retry_after_utc_ticks") ?? 0;
                return true;
            }
        }

        private static void UpdateRollbackRetryState(
            ShopContext shop, string flowId, long revision, bool pending, bool completed,
            bool superseded, long retryAfterUtcTicks, string error)
        {
            Mutate(shop, document =>
            {
                var key = flowId + "|" + revision.ToString(CultureInfo.InvariantCulture);
                var faults = document["faults"] as JArray;
                var fault = faults == null ? null : faults.OfType<JObject>().FirstOrDefault(x =>
                    string.Equals(Convert.ToString(x["key"]), key, StringComparison.Ordinal));
                if (fault == null) return false;
                fault["rollback_pending"] = pending;
                fault["rollback_completed"] = completed;
                fault["rollback_superseded"] = superseded;
                fault["rollback_retry_after_utc_ticks"] = retryAfterUtcTicks;
                var safeError = error ?? string.Empty;
                fault["last_rollback_error"] = safeError.Length <= 320 ? safeError : safeError.Substring(0, 320);
                if (completed) fault["rollback_completed_utc_ticks"] = DateTime.UtcNow.Ticks;
                return true;
            });
        }

        private static void EnsureRollbackRetryScheduled(
            string seller, string shopKey, string flowId, long revision)
        {
            var workerKey = RollbackRetryKey(shopKey, flowId, revision);
            if (string.IsNullOrWhiteSpace(seller) || string.IsNullOrWhiteSpace(shopKey)
                || string.IsNullOrWhiteSpace(flowId) || !RollbackRetryWorkers.TryAdd(workerKey, 0)) return;

            Task.Run(async () =>
            {
                var delay = TimeSpan.FromSeconds(30);
                try
                {
                    while (true)
                    {
                        await Task.Delay(delay).ConfigureAwait(false);
                        ShopContext shop;
                        try { shop = ResolveShop(seller, shopKey); }
                        catch { return; }

                        long retryAfter;
                        bool pending;
                        try { pending = TryReadRollbackRetryState(shop, flowId, revision, out retryAfter); }
                        catch (Exception ex)
                        {
                            Log.ErrorWithMaxCount("Reception Agent回滚重试读取状态失败，稍后重试：" + ex.Message, 10);
                            delay = TimeSpan.FromMinutes(1);
                            continue;
                        }
                        if (!pending) return;
                        var now = DateTime.UtcNow.Ticks;
                        if (retryAfter > now)
                        {
                            delay = TimeSpan.FromTicks(Math.Min(
                                TimeSpan.FromMinutes(5).Ticks, retryAfter - now));
                            continue;
                        }

                        try
                        {
                            var currentCatalog = JObject.Parse(
                                ReceptionWorkflowCatalogService.GetActiveJson(seller, shopKey));
                            var currentRevision = currentCatalog.Value<long?>("catalog_revision") ?? 0;
                            if (currentRevision != revision)
                            {
                                UpdateRollbackRetryState(shop, flowId, revision, false, false, true, 0,
                                    "目录版本已变化，旧版本自动回滚已由新发布取代");
                                return;
                            }

                            ReceptionWorkflowCatalogService.RollbackToPreviousPublished(seller, shopKey, revision);
                            InvalidateShop(shopKey);
                            UpdateRollbackRetryState(shop, flowId, revision, false, true, false, 0, string.Empty);
                            Log.ErrorWithMaxCount("Reception Agent持久化回滚重试成功：flow="
                                + flowId + ", failedRevision=" + revision, 10);
                            return;
                        }
                        catch (Exception ex)
                        {
                            delay = TimeSpan.FromSeconds(Math.Min(300, Math.Max(30, delay.TotalSeconds * 2)));
                            try
                            {
                                UpdateRollbackRetryState(shop, flowId, revision, true, false, false,
                                    DateTime.UtcNow.Add(delay).Ticks, ex.Message);
                            }
                            catch (Exception stateError)
                            {
                                Log.ErrorWithMaxCount("Reception Agent回滚失败后的退避状态写入失败：" + stateError.Message, 10);
                            }
                            Log.ErrorWithMaxCount("Reception Agent回滚重试失败，已退避后继续保持流程隔离：" + ex.Message, 10);
                        }
                    }
                }
                finally
                {
                    byte ignored;
                    RollbackRetryWorkers.TryRemove(workerKey, out ignored);
                }
            });
        }
    }
}