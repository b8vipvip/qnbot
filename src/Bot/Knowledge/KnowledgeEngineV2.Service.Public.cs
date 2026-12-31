using Bot.ChromeNs;
using Bot.ShopScope;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using System.Text.RegularExpressions;

namespace Bot.Knowledge
{
    internal static partial class KnowledgeEngineV2Service
    {
        private sealed class Snapshot
        {
            public string ShopKey;
            public DateTime BuiltAt;
            public readonly string Generation = Guid.NewGuid().ToString("N");
            public long CorpusVersion;
            public List<KnowledgeV2Record> Records;
            public int InactiveCount;
            public long EstimatedCacheBytes;
            public long LastAccessUtcTicks;
            public Dictionary<string, HashSet<int>> Exact;
            public Dictionary<string, HashSet<int>> Intent;
            public Dictionary<string, HashSet<int>> Predicate;
            public Dictionary<string, HashSet<int>> Entity;
            public Dictionary<string, HashSet<int>> Ngram;
            // Records without a structured product scope remain eligible for a
            // single-product question, but must not force a scan of every scoped posting.
            public HashSet<int> UnscopedProductRecords;
            public Dictionary<string, HashSet<int>> AtomicFactOwners;
            // Bitmask of maps still shared with an older published generation.
            public int SharedIndexMask;
        }

        private sealed class RuntimeSettings
        {
            public bool Enabled;
            public string Mode;
            public double DirectThreshold;
            public double MinConfidence;
            public DateTime ExpiresAt;
        }

        private sealed class ShopScopedLockEntry
        {
            public readonly object Sync = new object();
            public readonly object Gate = new object();
            public int References;
        }

        private sealed class ShopScopedLockLease : IDisposable
        {
            private readonly ConcurrentDictionary<string, ShopScopedLockEntry> _entries;
            private readonly string _shopKey;
            private ShopScopedLockEntry _entry;

            public ShopScopedLockLease(
                ConcurrentDictionary<string, ShopScopedLockEntry> entries,
                string shopKey,
                ShopScopedLockEntry entry)
            {
                _entries = entries;
                _shopKey = shopKey;
                _entry = entry;
            }

            public void Dispose()
            {
                var entry = Interlocked.Exchange(ref _entry, null);
                if (entry == null) return;
                Monitor.Exit(entry.Gate);
                ReleaseShopLockReference(_entries, _shopKey, entry);
            }
        }

        private static readonly ConcurrentDictionary<string, Snapshot> Snapshots = new ConcurrentDictionary<string, Snapshot>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, KnowledgeV2WorkingMemory> Working = new ConcurrentDictionary<string, KnowledgeV2WorkingMemory>(StringComparer.Ordinal);
        // Reference-counted keyed monitors preserve per-ShopKey serialization while
        // retiring entries as soon as the last holder/waiter leaves a removed shop.
        private static readonly ConcurrentDictionary<string, ShopScopedLockEntry> BuildLocks = new ConcurrentDictionary<string, ShopScopedLockEntry>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, RuntimeSettings> SettingsCache = new ConcurrentDictionary<string, RuntimeSettings>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, ShopScopedLockEntry> SettingsLocks = new ConcurrentDictionary<string, ShopScopedLockEntry>(StringComparer.Ordinal);
        private static IDisposable EnterShopLock(
            ConcurrentDictionary<string, ShopScopedLockEntry> entries,
            string shopKey)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            shopKey = (shopKey ?? string.Empty).Trim();
            if (shopKey.Length == 0) throw new ArgumentException("ShopKey不能为空。", nameof(shopKey));

            while (true)
            {
                var entry = entries.GetOrAdd(shopKey, _ => new ShopScopedLockEntry());
                lock (entry.Sync)
                {
                    ShopScopedLockEntry current;
                    if (!entries.TryGetValue(shopKey, out current) || !ReferenceEquals(current, entry))
                        continue;
                    entry.References++;
                }

                var entered = false;
                try
                {
                    Monitor.Enter(entry.Gate, ref entered);
                    if (!entered) throw new InvalidOperationException("店铺操作锁获取失败。");
                    return new ShopScopedLockLease(entries, shopKey, entry);
                }
                catch
                {
                    if (entered) Monitor.Exit(entry.Gate);
                    ReleaseShopLockReference(entries, shopKey, entry);
                    throw;
                }
            }
        }

        private static void ReleaseShopLockReference(
            ConcurrentDictionary<string, ShopScopedLockEntry> entries,
            string shopKey,
            ShopScopedLockEntry entry)
        {
            lock (entry.Sync)
            {
                if (entry.References > 0) entry.References--;
                if (entry.References == 0)
                {
                    // Exact key/value removal cannot retire a replacement entry
                    // created after this lease's generation became obsolete.
                    ((ICollection<KeyValuePair<string, ShopScopedLockEntry>>)entries).Remove(
                        new KeyValuePair<string, ShopScopedLockEntry>(shopKey, entry));
                }
            }
        }

        private static readonly IShopScopedPathProvider Paths = new ShopScopedPathProvider();

        public static bool IsEnabled(string seller) { return GetSettings(seller).Enabled; }
        public static string GetMode(string seller) { return GetSettings(seller).Mode; }

        internal static bool IsDecisionSnapshotCurrent(string seller, KnowledgeV2Decision decision)
        {
            if (decision == null || string.IsNullOrWhiteSpace(decision.SnapshotGeneration)) return false;
            var shop = ResolveShop(seller);
            Snapshot current;
            if (shop == null || !Snapshots.TryGetValue(shop.ShopKey, out current) || current == null
                || current.CorpusVersion != KnowledgeEngineV2Repository.GetCorpusVersion(seller)
                || !string.Equals(current.Generation, decision.SnapshotGeneration, StringComparison.Ordinal)) return false;
            TouchSnapshot(current);
            return true;
        }

        public static bool IsSnapshotReady(string seller)
        {
            var shop = ResolveShop(seller);
            if (shop == null) return false;
            Snapshot snapshot;
            if (!Snapshots.TryGetValue(shop.ShopKey, out snapshot) || snapshot == null
                || snapshot.CorpusVersion != KnowledgeEngineV2Repository.GetCorpusVersion(seller)) return false;
            TouchSnapshot(snapshot);
            return true;
        }

        public static KnowledgeV2Settings GetSettingsView(string seller)
        {
            var settings = GetSettings(seller);
            return new KnowledgeV2Settings { Enabled = true, Mode = settings.Mode, DirectThreshold = settings.DirectThreshold, MinConfidence = settings.MinConfidence };
        }

        public static void SetSettings(string seller, bool enabled, string mode, double threshold, double minConfidence)
        {
            if (double.IsNaN(threshold) || double.IsInfinity(threshold)
                || double.IsNaN(minConfidence) || double.IsInfinity(minConfidence))
                throw new ArgumentOutOfRangeException(nameof(threshold), "文本知识检索阈值必须是有限数字。");
            var shop = ResolveShopRequired(seller);
            using (EnterShopLock(SettingsLocks, shop.ShopKey))
            {
                var store = new ShopScopedSettingsStore(shop, Paths);
                var direct = Math.Max(0.70, Math.Min(0.96, threshold));
                var confidence = Math.Max(0.50, Math.Min(0.95, minConfidence));
                // Persist one complete setting revision before publishing the cache.
                var values = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    { KnowledgeEngineV2Constants.SettingsEnabled, "1" },
                    { KnowledgeEngineV2Constants.SettingsMode, KnowledgeEngineV2Constants.ModeProduction },
                    { KnowledgeEngineV2Constants.SettingsDirectThreshold, direct.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) },
                    { KnowledgeEngineV2Constants.SettingsMinConfidence, confidence.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) }
                };
                store.MergeValues(values, true);
                var persisted = store.ExportValues();
                foreach (var pair in values)
                {
                    string value;
                    if (!persisted.TryGetValue(pair.Key, out value)
                        || !string.Equals(value, pair.Value, StringComparison.Ordinal))
                    {
                        RuntimeSettings ignored;
                        SettingsCache.TryRemove(shop.ShopKey, out ignored);
                        throw new InvalidOperationException("Knowledge V2设置写入后校验失败。");
                    }
                }
                SettingsCache[shop.ShopKey] = new RuntimeSettings
                {
                    Enabled = true,
                    Mode = KnowledgeEngineV2Constants.ModeProduction,
                    DirectThreshold = double.Parse(values[KnowledgeEngineV2Constants.SettingsDirectThreshold], System.Globalization.CultureInfo.InvariantCulture),
                    MinConfidence = double.Parse(values[KnowledgeEngineV2Constants.SettingsMinConfidence], System.Globalization.CultureInfo.InvariantCulture),
                    ExpiresAt = DateTime.Now.AddMinutes(5)
                };
            }
        }

        internal static bool TryRestorePortableSettings(string seller, KnowledgeV2Settings before, KnowledgeV2Settings target)
        {
            if (before == null || target == null) return false;
            var shop = ResolveShopRequired(seller);
            using (EnterShopLock(SettingsLocks, shop.ShopKey))
            {
                RuntimeSettings ignored;
                SettingsCache.TryRemove(shop.ShopKey, out ignored);
                var current = GetSettingsView(seller);
                var direct = Math.Round(Math.Max(0.70, Math.Min(0.96, target.DirectThreshold)), 3);
                var confidence = Math.Round(Math.Max(0.50, Math.Min(0.95, target.MinConfidence)), 3);
                if (current.DirectThreshold == direct && current.MinConfidence == confidence) return true;
                if (current.DirectThreshold != before.DirectThreshold || current.MinConfidence != before.MinConfidence)
                    return false;
                SetSettings(seller, true, KnowledgeEngineV2Constants.ModeProduction, direct, confidence);
                return true;
            }
        }

        // Preserve the original public 3-argument entry point for existing callers.
        public static KnowledgeV2Decision Resolve(string seller, string buyer, string message)
        {
            return Resolve(seller, buyer, message, null, null);
        }

        public static KnowledgeV2Decision Resolve(
            string seller, string buyer, string message,
            DateTime? sourceObservedAt, string originalBuyerMessage)
        {
            return ResolveInternal(seller, buyer, message, false, string.Empty, string.Empty, false,
                null, null, sourceObservedAt, originalBuyerMessage);
        }

        internal static KnowledgeV2Decision ResolveWithCommerceContext(
            string seller, string buyer, string message, CommerceContextSnapshot commerce)
        {
            return ResolveWithCommerceContext(seller, buyer, message, commerce, null, null);
        }

        internal static KnowledgeV2Decision ResolveWithCommerceContext(
            string seller, string buyer, string message, CommerceContextSnapshot commerce,
            DateTime? sourceObservedAt, string originalBuyerMessage)
        {
            return ResolveInternal(seller, buyer, message, false, string.Empty, string.Empty, false,
                commerce, null, sourceObservedAt, originalBuyerMessage);
        }

        // Visual/OCR evidence enriches entity recall without becoming the buyer's question.
        // Intent, predicate, exact aliases, high-risk checks and working memory remain
        // derived only from the buyer's own message.
        public static KnowledgeV2Decision ResolveWithEvidence(
            string seller, string buyer, string message, string evidenceText, string evidenceSubject)
        {
            return ResolveWithEvidence(seller, buyer, message, evidenceText, evidenceSubject, null, null);
        }

        public static KnowledgeV2Decision ResolveWithEvidence(
            string seller,
            string buyer,
            string message,
            string evidenceText,
            string evidenceSubject,
            DateTime? sourceObservedAt,
            string originalBuyerMessage)
        {
            return ResolveInternal(seller, buyer, message, false, evidenceText, evidenceSubject, false,
                null, null, sourceObservedAt, originalBuyerMessage);
        }

        // A ShopKey-scoped, operator-curated image match may complete a short visual
        // follow-up such as "你看看". It still requires an approved, normal-risk V2
        // answer and the existing score/conflict checks; OCR alone never enables this path.
        public static KnowledgeV2Decision ResolveWithCuratedImageKnowledgeEvidence(
            string seller,
            string buyer,
            string message,
            string evidenceText,
            string evidenceSubject,
            CommerceContextSnapshot commerce = null,
            string observedEvidenceText = null)
        {
            return ResolveWithCuratedImageKnowledgeEvidence(
                seller, buyer, message, evidenceText, evidenceSubject, commerce, observedEvidenceText, null, null);
        }

        public static KnowledgeV2Decision ResolveWithCuratedImageKnowledgeEvidence(
            string seller,
            string buyer,
            string message,
            string evidenceText,
            string evidenceSubject,
            CommerceContextSnapshot commerce,
            string observedEvidenceText,
            DateTime? sourceObservedAt,
            string originalBuyerMessage)
        {
            return ResolveWithCuratedImageKnowledgeEvidence(seller, buyer, message, evidenceText, evidenceSubject,
                commerce, observedEvidenceText, sourceObservedAt, originalBuyerMessage, null, null);
        }

        internal static KnowledgeV2Decision ResolveWithCuratedImageKnowledgeEvidence(
            string seller, string buyer, string message, string evidenceText, string evidenceSubject,
            CommerceContextSnapshot commerce, string observedEvidenceText, DateTime? sourceObservedAt,
            string originalBuyerMessage, string verifiedImageMessageKey, string verifiedImageKnowledgeId)
        {
            var hasCuratedImageKnowledge = !string.IsNullOrWhiteSpace(evidenceText)
                && evidenceText.IndexOf("【已命中本店人工维护的图片知识】", StringComparison.Ordinal) >= 0;
            return ResolveInternal(
                seller, buyer, message, false, evidenceText, evidenceSubject, hasCuratedImageKnowledge, commerce,
                observedEvidenceText ?? string.Empty, sourceObservedAt, originalBuyerMessage,
                verifiedImageMessageKey, verifiedImageKnowledgeId);
        }

        // Simulator-specific safety evaluation: retain every knowledge, conflict,
        // risk and confidence check but ignore the LIVE delivery mode switches.
        // Never modify settings or authorize an outbound buyer message here.
        internal static KnowledgeV2Decision ResolveSandbox(string seller, string buyer, string message)
        {
            return ResolveInternal(seller, buyer, message, true, string.Empty, string.Empty, false);
        }

        private static void ClearInheritedScopeForObservedProductChange(
            KnowledgeV2Query query, string buyerAuthoredMessage, string observedProduct)
        {
            if (query == null || string.IsNullOrWhiteSpace(observedProduct)) return;
            var priorProducts = (query.Entities ?? new List<string>())
                .Where(KnowledgeEngineV2Semantics.IsProductEntity)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (priorProducts.Count == 1
                && string.Equals(priorProducts[0], observedProduct, StringComparison.OrdinalIgnoreCase)) return;

            var explicitObjects = KnowledgeEngineV2Semantics.ExtractNamedObjectReferences(buyerAuthoredMessage);
            var previousObjects = new HashSet<string>(query.ObjectReferences ?? new List<string>(),
                StringComparer.OrdinalIgnoreCase);
            query.ObjectReferences = explicitObjects.Take(10).ToList();
            query.ObjectReferenceOverflow = explicitObjects.Count > 10;
            query.ObjectEvidenceConflict = query.ObjectReferenceOverflow || explicitObjects
                .GroupBy(x => x.Split(':')[0], StringComparer.OrdinalIgnoreCase)
                .Any(g => g.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1);
            query.IsOrdinalObjectReference = false;
            query.IsOrdinalProductReference = false;
            query.ResolvedObjectReference = explicitObjects.Count == 1 ? explicitObjects[0] : null;
            query.Entities = (query.Entities ?? new List<string>())
                .Where(x => !previousObjects.Contains(x)).Concat(query.ObjectReferences)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // A buyer-level fact (e.g. age) can survive a product change. A fact
            // with no product owner but a product/model-specific subject cannot.
            query.ContextFacts = (query.ContextFacts ?? new List<KnowledgeV2ConversationFact>())
                .Where(x => x != null && (!string.IsNullOrWhiteSpace(x.ProductId)
                    || (!KnowledgeEngineV2Semantics.IsProductScopedConversationFact(x.Subject, x.Predicate)
                        && !KnowledgeEngineV2Semantics.IsObjectScopedConversationFact(x.Subject, x.Predicate))))
                .ToList();
        }

        private static void ApplyObservedObjectScope(
            KnowledgeV2Query query, string buyerAuthoredMessage, string observedEvidenceText)
        {
            if (query == null || string.IsNullOrWhiteSpace(observedEvidenceText)) return;
            var buyerObjects = KnowledgeEngineV2Semantics.ExtractNamedObjectReferences(buyerAuthoredMessage);
            var observedObjects = KnowledgeEngineV2Semantics.ExtractNamedObjectReferences(observedEvidenceText);
            if (observedObjects.Count == 0) return;

            var observedOverflow = observedObjects.Count > 10;
            var repeatedKind = observedObjects.GroupBy(x => x.Split(':')[0], StringComparer.OrdinalIgnoreCase)
                .Any(g => g.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1);
            if (buyerObjects.Count > 0)
            {
                if (observedOverflow || !new HashSet<string>(buyerObjects, StringComparer.OrdinalIgnoreCase)
                    .SetEquals(observedObjects))
                    query.ObjectEvidenceConflict = true;
                if (observedOverflow) query.ObjectReferenceOverflow = true;
                return;
            }

            // OCR can supersede an inherited object just as an explicit current
            // product ID supersedes the previous product. Never keep the old
            // model/specification fact scope after the image identifies another one.
            var previousObjects = new HashSet<string>(
                query.ObjectReferences ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            query.ObjectEvidenceConflict = observedOverflow || repeatedKind;
            query.ObjectReferenceOverflow = observedOverflow;
            query.IsOrdinalObjectReference = false;
            query.ResolvedObjectReference = observedObjects.Count == 1 && !query.ObjectEvidenceConflict
                ? observedObjects[0] : null;
            query.ObjectReferences = observedObjects.Take(10).ToList();
            var remainingEntities = (query.Entities ?? new List<string>())
                .Where(x => !previousObjects.Contains(x) && !string.IsNullOrWhiteSpace(x))
                .ToList();
            query.Entities = remainingEntities.Where(KnowledgeEngineV2Semantics.IsProductEntity)
                .Concat(query.ObjectReferences)
                .Concat(remainingEntities.Where(x => !KnowledgeEngineV2Semantics.IsProductEntity(x)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .ToList();
        }

        private static void RestrictQueryContextFactsToCurrentScope(KnowledgeV2Query query)
        {
            if (query == null) return;
            var requestedProductIds = (query.Entities ?? new List<string>())
                .Where(KnowledgeEngineV2Semantics.IsProductEntity)
                .Select(x => x.Substring("product:".Length))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var requestedObjects = (query.ObjectReferences ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var relevantFacts = (query.ContextFacts ?? new List<KnowledgeV2ConversationFact>())
                .Where(x => x != null
                    && (string.IsNullOrWhiteSpace(x.ProductId)
                        || (!query.ProductEvidenceConflict && requestedProductIds.Count > 0
                            && requestedProductIds.Contains(x.ProductId, StringComparer.OrdinalIgnoreCase)))
                    && KnowledgeEngineV2Semantics.IsConversationFactObjectApplicable(x, requestedObjects, query.ObjectEvidenceConflict))
                .OrderByDescending(x => x.ObservedAt)
                .Take(32)
                .ToList();
            query.ContextFacts = relevantFacts;
            query.ConditionEvidence = string.Join("；", relevantFacts
                .Where(x => !x.IsConflicted && !string.IsNullOrWhiteSpace(x.Evidence))
                .Select(x => (string.IsNullOrWhiteSpace(x.ProductId) ? string.Empty : "商品ID:" + x.ProductId + " ")
                    + (string.IsNullOrWhiteSpace(x.ObjectId) ? string.Empty : x.ObjectId + " ")
                    + x.Evidence));
        }

        private static KnowledgeV2Decision ResolveInternal(
            string seller,
            string buyer,
            string message,
            bool sandbox,
            string evidenceText,
            string evidenceSubject,
            bool curatedImageEvidence,
            CommerceContextSnapshot commerce = null,
            string observedEvidenceText = null,
            DateTime? sourceObservedAt = null,
            string originalBuyerMessage = null,
            string verifiedImageMessageKey = null,
            string verifiedImageKnowledgeId = null)
        {
            var total = Stopwatch.StartNew();
            var settings = GetSettings(seller);
            var decision = new KnowledgeV2Decision { Enabled = settings.Enabled, Mode = settings.Mode };
            if (!decision.Enabled)
            {
                decision.Reason = "Knowledge Engine V2已关闭";
                decision.DirectReplyDecision = "not_evaluated";
                decision.TotalMs = total.ElapsedMilliseconds;
                return decision;
            }
            message = (message ?? string.Empty).Trim();
            var buyerAuthoredMessage = string.IsNullOrWhiteSpace(originalBuyerMessage)
                ? message : originalBuyerMessage.Trim();
            var hasEvidence = !string.IsNullOrWhiteSpace(evidenceText);
            if (IsMediaPlaceholder(message)) message = string.Empty;
            if (message.Length == 0 && !hasEvidence)
            {
                decision.Reason = "空消息或媒体消息不走文本知识引擎";
                decision.DirectReplyDecision = "not_evaluated";
                decision.TotalMs = total.ElapsedMilliseconds;
                return decision;
            }

            var parseSw = Stopwatch.StartNew();
            var shop = ResolveShopRequired(seller);
            var memory = GetWorkingMemory(shop.ShopKey, seller, buyer);
            var observedAt = sourceObservedAt.HasValue && sourceObservedAt.Value != DateTime.MinValue
                ? sourceObservedAt.Value
                : ResolveBuyerMessageObservedAt(seller, buyer, shop.ShopKey, message);
            if (observedAt.Kind == DateTimeKind.Utc) observedAt = observedAt.ToLocalTime();
            if (observedAt > DateTime.Now.AddMinutes(2)) observedAt = DateTime.Now;
            var query = KnowledgeEngineV2Semantics.ParseWithObservationTime(message, memory, observedAt);
            query.UserOriginal = buyerAuthoredMessage;
            query.StrategyShopId = shop.ShopId;
            // Read the complete shop strategy set once before recall/ranking so
            // every candidate observes the same policy revision snapshot.
            try
            {
                query.StrategyRules = KnowledgeEngineV2Repository.LoadStrategyRules(seller);
            }
            catch (Exception)
            {
                query.StrategyRulesLoadError = "策略配置读取失败";
                query.StrategyRules = new List<KnowledgeV2StrategyRule>();
            }
            // Context supplies the missing subject/scope, but an explicit semantic
            // frame in the buyer's current turn always wins over the previous topic.
            // This keeps "then, price?" from inheriting a prior payment predicate.
            if (KnowledgeEngineV2Semantics.HasExplicitSemanticFrame(buyerAuthoredMessage))
            {
                query.Intent = KnowledgeEngineV2Semantics.DetectIntent(buyerAuthoredMessage);
                query.Predicate = KnowledgeEngineV2Semantics.DetectPredicate(buyerAuthoredMessage);
            }
            if (commerce != null && commerce.HasStructuredOrder)
                query.VerifiedCommerceScope = CommerceContextService.BuildPolicyScopeToken(commerce);
            // Persist only buyer-authored query semantics. OCR/menu labels must never
            // become the next turn's working-memory intent, predicate or subject.
            // An image-only message has no buyer-authored query to update memory with.
            // Preserve the previous subject instead of replacing it with an empty parse.
            if (!sandbox && message.Length > 0)
                UpdateWorkingMemory(shop.ShopKey, seller, buyer, query);
            if (hasEvidence)
            {
                var buyerMessageHasProductId = KnowledgeEngineV2Semantics.ExtractEntities(buyerAuthoredMessage)
                    .Any(x => (x ?? string.Empty).StartsWith("product:", StringComparison.OrdinalIgnoreCase));
                var evidenceEntities = KnowledgeEngineV2Semantics.ExtractEntities(evidenceText)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    // Prefer an explicitly labeled OCR product ID over generic OCR terms.
                    .OrderByDescending(x => x.StartsWith("product:", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                // Product identifiers may only originate in the current OCR text,
                // not in a reference screenshot, rule label or configured description.
                var actualProducts = KnowledgeEngineV2Semantics.ExtractEntities(observedEvidenceText ?? evidenceText)
                    .Where(x => x.StartsWith("product:", StringComparison.OrdinalIgnoreCase)).ToList();
                evidenceEntities = actualProducts.Concat(evidenceEntities.Where(x => !x.StartsWith("product:", StringComparison.OrdinalIgnoreCase)))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var evidenceHasProductId = actualProducts.Count > 0;
                if (actualProducts.Count > 10)
                {
                    query.ProductEvidenceConflict = true;
                    query.ProductReferenceOverflow = true;
                }
                else if (!buyerMessageHasProductId && actualProducts.Count > 1)
                    query.ProductEvidenceConflict = true;
                var buyerProducts = KnowledgeEngineV2Semantics.ExtractEntities(buyerAuthoredMessage)
                    .Where(x => x.StartsWith("product:", StringComparison.OrdinalIgnoreCase)).ToList();
                if (buyerMessageHasProductId && evidenceHasProductId)
                {
                    if (!new HashSet<string>(buyerProducts, StringComparer.OrdinalIgnoreCase).SetEquals(actualProducts))
                        query.ProductEvidenceConflict = true;
                    else if (actualProducts.Count == 1)
                    {
                        query.ProductEvidenceConflict = false;
                        query.ProductReferenceOverflow = false;
                    }
                }
                if (buyerMessageHasProductId)
                {
                    // The current buyer-authored product ID is authoritative over OCR.
                    evidenceEntities = evidenceEntities
                        .Where(x => !x.StartsWith("product:", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }
                else if (evidenceHasProductId)
                {
                    // A single labeled product ID in the current image supersedes an
                    // inherited ambiguous/stale product scope. Multiple IDs remain ambiguous.
                    if (actualProducts.Count == 1)
                    {
                        query.ProductEvidenceConflict = false;
                        query.ProductReferenceOverflow = false;
                        ClearInheritedScopeForObservedProductChange(query, buyerAuthoredMessage, actualProducts[0]);
                    }
                    else if (actualProducts.Count > 1)
                        query.ProductEvidenceConflict = true;
                    query.Entities = (query.Entities ?? new List<string>())
                        .Where(x => !(x ?? string.Empty).StartsWith("product:", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }
                var configuredSubject = (evidenceSubject ?? string.Empty).Trim();
                if (configuredSubject.Contains("{") || configuredSubject.Contains("}"))
                    configuredSubject = string.Empty;
                if (configuredSubject.Length >= 2 && !configuredSubject.StartsWith("product:", StringComparison.OrdinalIgnoreCase))
                    evidenceEntities.Insert(0, configuredSubject);

                if (!buyerMessageHasProductId && evidenceHasProductId)
                {
                    // The image is the freshest product evidence. Put its explicitly labeled
                    // product ID before other OCR and inherited query entities so the bounded
                    // ten-entity query cannot silently drop the product key.
                    var evidenceProductIds = evidenceEntities
                        .Where(x => x.StartsWith("product:", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    var evidenceNonProductEntities = evidenceEntities
                        .Where(x => !x.StartsWith("product:", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    var queryEntities = (query.Entities ?? new List<string>())
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .ToList();
                    query.Entities = evidenceProductIds
                        .Concat(query.ObjectReferences ?? new List<string>())
                        .Concat(evidenceNonProductEntities)
                        .Concat(queryEntities)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(10)
                        .ToList();
                }
                else
                {
                    query.Entities = (query.Entities ?? new List<string>())
                        .Concat(query.ObjectReferences ?? new List<string>())
                        .Concat(evidenceEntities)
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(10)
                        .ToList();
                }
                if (configuredSubject.Length >= 2)
                    query.Subject = string.IsNullOrWhiteSpace(query.Subject)
                        ? configuredSubject
                        : configuredSubject + "/" + query.Subject;
                ApplyObservedObjectScope(query, buyerAuthoredMessage, observedEvidenceText ?? evidenceText);
            }
            if (commerce != null && commerce.HasStructuredOrder && !string.IsNullOrWhiteSpace(commerce.ItemId))
            {
                var authoritative = "product:" + commerce.ItemId.Trim();
                var queryProducts = (query.Entities ?? new List<string>()).Where(x => x.StartsWith("product:", StringComparison.OrdinalIgnoreCase)).ToList();
                if (queryProducts.Any(x => !string.Equals(x, authoritative, StringComparison.OrdinalIgnoreCase)))
                    query.ProductEvidenceConflict = true;
                else if (!queryProducts.Contains(authoritative, StringComparer.OrdinalIgnoreCase))
                {
                    ClearInheritedScopeForObservedProductChange(query, buyerAuthoredMessage, authoritative);
                    query.Entities.Insert(0, authoritative);
                }
            }
            // OCR and verified order evidence can replace an inherited product
            // after buyer-text memory was hydrated. Re-filter facts against the final
            // query scope before retrieval so the old product cannot leak into evidence.
            RestrictQueryContextFactsToCurrentScope(query);
            // Preserve the buyer-authored text for safety checks even when retrieval
            // used a context-expanded query. A short subjectless question can inherit
            // scope only when this query actually contains a recent, non-generic entity
            // that was absent from the buyer's own message.
            query.UserOriginal = buyerAuthoredMessage ?? string.Empty;
            query.ContextDependent = query.ContextDependent
                || KnowledgeEngineV2Semantics.IsContextDependent(buyerAuthoredMessage)
                || HasImplicitResolvedContextDependency(buyerAuthoredMessage, query);
            decision.Query = query;
            decision.ContextDependent = query.ContextDependent;
            decision.WorkingMemoryReason = query.WorkingMemoryReason ?? string.Empty;
            decision.ParseMs = parseSw.ElapsedMilliseconds;
            if (query.ProductEvidenceConflict || query.ObjectEvidenceConflict)
            {
                decision.HasConflict = true;
                decision.Reason = query.ObjectEvidenceConflict
                    ? (query.ObjectReferenceOverflow
                        ? "当前会话中的型号/规格对象超过安全解析上限，禁止截断后猜测指代"
                        : "买家使用了多个型号/规格对象的代词，但当前指代无法唯一确定，禁止跨对象采用知识答案")
                    : "买家问题、当前图片或已核验订单商品不一致，禁止自动采用知识答案";
                decision.SafetyGateReason = decision.Reason;
                decision.DirectReplyDecision = "blocked";
                decision.TotalMs = total.ElapsedMilliseconds;
                return decision;
            }

            var snapshot = GetSnapshot(seller);
            decision.SnapshotGeneration = snapshot.Generation;
            if (!hasEvidence && (commerce == null || !commerce.HasStructuredOrder)
                && TryResolveIndependentProductContext(seller, snapshot, query, decision))
            {
                decision.DirectReplyDecision = decision.CanDirectReply ? "allowed" : "blocked";
                decision.TotalMs = total.ElapsedMilliseconds;
                return decision;
            }
            var recallSw = Stopwatch.StartNew();
            var policyRejections = new Dictionary<string, int>(StringComparer.Ordinal);
            Action<string> recordPolicyRejection = reason =>
            {
                int count;
                policyRejections.TryGetValue(reason, out count);
                policyRejections[reason] = count + 1;
            };
            query.PolicyEvidenceLoader = recalled =>
            {
                // Check external evidence only if a recalled record opts in. Neither
                // a buyer's text nor the curated-image marker is an evidence identity.
                query.PolicyEvidenceBuyer = buyer;
                if (recalled.Any(i => snapshot.Records[i]?.Policy?.RequireOrderMatch == true))
                {
                    string itemId;
                    query.PolicyOrderVerified = CommerceContextService.TryConfirmKnowledgePolicyOrder(
                        shop.ShopKey, seller, buyer, commerce, buyerAuthoredMessage, out itemId);
                    query.PolicyOrderItemId = itemId;
                    if (query.PolicyOrderVerified) query.PolicyCommerce = commerce;
                }
                if (recalled.Any(i => snapshot.Records[i]?.Policy?.RequireImageEvidence == true)
                    && ConditionalBusinessAdviceService.TryConfirmKnowledgePolicyImage(
                        shop.ShopKey, seller, buyer, verifiedImageMessageKey, verifiedImageKnowledgeId))
                {
                    query.PolicyVerifiedImageId = verifiedImageKnowledgeId;
                    query.PolicyImageMessageKey = verifiedImageMessageKey;
                }
                // Count configured scope rejections before the ranking budget prunes
                // them, so a policy-filtered miss cannot look like no recall.
                decision.RawCandidateCount = recalled.Count();
                foreach (var index in recalled)
                {
                    var record = snapshot.Records[index];
                    string reason;
                    if (record != null && record.Policy != null
                        && KnowledgeV2AuthorityPolicy.IsProductionApproved(record)
                        && !KnowledgeV2RecordPolicy.AllowsAutomaticUse(record, query, out reason))
                    {
                        decision.PolicyScopeRejectedCount++;
                        recordPolicyRejection(reason);
                    }
                }
            };
            HashSet<int> candidates;
            try { candidates = Recall(seller, snapshot, query); }
            finally { query.PolicyEvidenceLoader = null; }
            decision.CandidateCount = candidates.Count;
            decision.RecallBudgetAmbiguous = query.RecallBudgetAmbiguous;
            decision.HasConflict = query.RecallBudgetAmbiguous;
            decision.RecallMs = recallSw.ElapsedMilliseconds;

            var rankSw = Stopwatch.StartNew();
            List<KnowledgeV2Match> rankedMatches;
            query.PolicyScoreRejectionObserver = reason =>
            {
                decision.PolicyScoreRejectedCount++;
                recordPolicyRejection(reason);
            };
            try
            {
                rankedMatches = candidates.Select(i => Score(seller, snapshot.Records[i], query)).Where(x => x != null && x.Score >= 0.30).OrderByDescending(x => x.Score).ThenByDescending(x => x.ConfidenceScore).ThenBy(x => x.Record.Id, StringComparer.Ordinal).ToList();
            }
            finally { query.PolicyScoreRejectionObserver = null; }
            decision.RankedCandidateCount = rankedMatches.Count;
            decision.PolicyRejectionSummary = string.Join("；", policyRejections.OrderByDescending(x => x.Value)
                .ThenBy(x => x.Key, StringComparer.Ordinal).Take(8).Select(x => x.Key + " (" + x.Value + ")"));
            // AI context has a wider, separately validated candidate set. This does
            // not change allProductionMatches or the local direct-send decision.
            var aiContextCandidates = rankedMatches
                .Where(x => IsEligibleAiContextMatch(x, query))
                .ToList();
            // Reserve a small part of the AI context budget for approved prerequisite
            // facts (login/binding, installation, activation and similar requirements)
            // that share the same device/application scope as a capability question.
            // These records are context only; they never authorize a direct reply.
            var relatedPrerequisites = aiContextCandidates
                .Where(x => IsRelatedPrerequisiteContextMatch(x, query))
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.ConfidenceScore)
                .ThenBy(x => x.Record.Id, StringComparer.Ordinal)
                .Take(2)
                .ToList();
            var primaryContext = aiContextCandidates
                .Where(x => !IsRelatedPrerequisiteContextMatch(x, query))
                .Take(Math.Max(0, 8 - relatedPrerequisites.Count))
                .ToList();
            decision.ContextMatches = primaryContext.Concat(relatedPrerequisites)
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.ConfidenceScore)
                .ThenBy(x => x.Record.Id, StringComparer.Ordinal)
                .ToList();
            var allProductionMatches = rankedMatches.Where(x => IsEligibleProductionMatch(x, query)).ToList();
            decision.ProductionCandidateCount = allProductionMatches.Count;
            var productionMatches = allProductionMatches.Take(5).ToList();
            // Operator-reviewed direct replies take precedence at the exact question
            // boundary; confidence observations never delay an explicit manual save.
            // Other semantically similar questions continue through normal safety ranking.
            var manualExactMatches = allProductionMatches
                .Where(x => x != null
                    && x.Record != null
                    && string.Equals((x.Record.SourceType ?? "").Trim(),
                        "manual_reviewed_direct", StringComparison.OrdinalIgnoreCase)
                    && (x.Record.Aliases ?? new List<string>()).Concat(new[] { x.Record.Title })
                        .Any(a => ExactQuestionMatches(a, GetBuyerAuthoredQuestion(query, query.Original))))
                .ToList();
            var manualExactConflict = manualExactMatches.Count > 1;
            var manualExact = manualExactConflict ? null : manualExactMatches.FirstOrDefault();
            var manualSimilar = manualExact == null && !manualExactConflict
                ? allProductionMatches
                    .Where(x => IsStrongManualReviewedSimilarMatch(x, query)
                        || IsStrongExplicitHumanConfirmationSimilarMatch(x, query)
                        || IsStrongAutoPublishedHumanEvidenceSimilarMatch(x, query))
                    .OrderByDescending(x => x.Score)
                    .ThenByDescending(x => x.AliasScore)
                    .ThenBy(x => x.Record.Id, StringComparer.Ordinal)
                    .FirstOrDefault()
                : null;
            var best = manualExact ?? manualSimilar ?? productionMatches.FirstOrDefault();
            var visibleMatches = rankedMatches.Take(5).ToList();
            if (best != null && !visibleMatches.Contains(best)) visibleMatches.Add(best);
            decision.Matches = visibleMatches;
            decision.RankMs = rankSw.ElapsedMilliseconds;

            var decideSw = Stopwatch.StartNew();
            if (best == null)
            {
                var onlyUnapprovedCandidates = rankedMatches.Count > 0
                    && rankedMatches.All(x => x != null && x.Record != null
                        && KnowledgeV2AuthorityPolicy.IsCandidate(x.Record));
                decision.Reason = onlyUnapprovedCandidates
                    ? "当前只命中尚未批准的学习候选，继续 AI 链路"
                    : (rankedMatches.Count > 0
                        ? "检索到相关候选，但没有候选通过生产授权、数字一致性或自动适用性校验，继续 AI 链路"
                        : "结构化索引没有找到足够相关的候选知识");
                // Report policy rejections separately from semantic misses.
                // Do not log customer text or record contents here.
                if (!string.IsNullOrEmpty(decision.PolicyRejectionSummary))
                {
                    decision.SafetyGateReason = "知识策略拒绝候选：" + decision.PolicyRejectionSummary;
                    decision.Reason += "；" + decision.SafetyGateReason;
                }
                Finish(decision, total, decideSw);
                return decision;
            }
            var second = productionMatches.FirstOrDefault(x => x != null
                && !object.ReferenceEquals(x, best));
            // An explicit human correction of this exact standalone question wins over
            // older generic answers; unrelated queries still use conflict rejection.
            decision.HasConflict = decision.HasConflict || manualExactConflict || (manualExact == null
                && allProductionMatches.Any(x => !ReferenceEquals(x, best) && HasConflict(best, x, query)))
                || allProductionMatches.Any(x => !ReferenceEquals(x, best) && HasApplicableScopedConflict(best, x, query))
                || HasApplicableAtomicConflict(snapshot, query, best.Record.Answer, best.Record, seller);
            var margin = second == null ? best.Score : best.Score - second.Score;
            var resolvedStrategy = KnowledgeEngineV2Repository.ResolveStrategyForRecord(
                seller, best.Record, query);
            var effectivePolicy = resolvedStrategy != null && resolvedStrategy.IsValid
                ? resolvedStrategy.Policy : null;
            var strategyValid = resolvedStrategy != null && resolvedStrategy.IsValid;
            var threshold = strategyValid
                ? KnowledgeV2RecordPolicy.EffectiveMinSemanticScore(effectivePolicy, settings.DirectThreshold)
                : 1.0;
            var minConfidence = strategyValid
                ? KnowledgeV2RecordPolicy.EffectiveMinConfidence(effectivePolicy, settings.MinConfidence)
                : 1.0;
            decision.EffectiveRecordPolicy = strategyValid
                ? (resolvedStrategy.SourceScope ?? "general") + ":r" + resolvedStrategy.Revision
                : "invalid:" + (resolvedStrategy == null ? "missing" : resolvedStrategy.RejectionReason);
            var queryRisk = KnowledgeEngineV2Semantics.IsHighRisk(
                    GetBuyerAuthoredMessage(query, message));
            var answerRisk = KnowledgeEngineV2Semantics.IsHighRisk(best.Record.Answer);
            var recordRisk = string.Equals(best.Record.RiskLevel, "high", StringComparison.OrdinalIgnoreCase)
                || string.Equals(best.Record.RiskLevel, "critical", StringComparison.OrdinalIgnoreCase);
            var highRisk = queryRisk || answerRisk || recordRisk;
            decision.RiskGateSource = string.Join("+", new[] { queryRisk ? "query" : "", answerRisk ? "answer" : "", recordRisk ? "record" : "" }
                .Where(x => x.Length != 0));
            var sameFactSecond = second != null && string.Equals(KnowledgeEngineV2Semantics.FactKey(best.Record), KnowledgeEngineV2Semantics.FactKey(second.Record), StringComparison.Ordinal);
            var safeConsensus = HasSafeDirectConsensus(best, productionMatches, query, threshold, minConfidence, highRisk);
            var effectiveMargin = (sameFactSecond && AnswersEquivalent(best.Record.Answer, second.Record.Answer)) || safeConsensus ? Math.Max(margin, 0.12) : margin;
            var predicateCovered = CoversDirectCapabilityQuestion(query, best.Record.Answer);
            var standaloneSafe = predicateCovered && (IsSafeStandaloneLocalDirect(query, message, best.Record)
                || (curatedImageEvidence && IsSafeCuratedImageFollowUp(query, message)));
            var safetyGateReason = !predicateCovered
                ? "候选知识答案没有回答当前设备/功能支持问题，禁止直接回复"
                : standaloneSafe ? string.Empty
                : GetDirectReplySafetyGateReason(query, message, best.Record, highRisk);

            var approvedExact = manualExact != null && object.ReferenceEquals(best, manualExact);
            var approvedSimilar = manualSimilar != null && object.ReferenceEquals(best, manualSimilar);
            decision.CanDirectReply = strategyValid
                && effectivePolicy != null
                && effectivePolicy.AllowAutoDirectReply != false
                && effectivePolicy.RequireManualReview != true
                && !decision.HasConflict
                && !highRisk
                && standaloneSafe
                && best.Record.Enabled
                && best.ConfidenceScore >= minConfidence
                && (approvedExact || approvedSimilar || (best.Score >= threshold
                    && (best.AliasScore >= 0.94 || best.PredicateScore >= 0.99)
                    && (effectiveMargin >= 0.08 || best.AliasScore >= 0.98)));
            decision.SelectedMatch = decision.CanDirectReply ? best : null;
            decision.Answer = decision.CanDirectReply ? (best.Record.Answer ?? string.Empty).Trim() : string.Empty;
            decision.SafetyGateReason = safetyGateReason;
            if (!decision.CanDirectReply && string.IsNullOrWhiteSpace(decision.SafetyGateReason))
            {
                if (decision.HasConflict) decision.SafetyGateReason = query.RecallBudgetAmbiguous
                    ? "检索候选预算不完整，无法证明当前知识是唯一可靠答案"
                    : "知识证据存在相互矛盾的生产事实";
                else if (highRisk) decision.SafetyGateReason = "问题或候选知识属于高风险内容";
                else if (best.ConfidenceScore < minConfidence) decision.SafetyGateReason = "候选知识置信度低于本地直答阈值";
                else decision.SafetyGateReason = BuildRejectReason(best, decision, threshold, minConfidence, effectiveMargin, highRisk);
            }
            decision.DirectReplyDecision = decision.CanDirectReply ? "allowed" : "blocked";
            decision.Reason = decision.CanDirectReply
                ? (approvedExact ? "人工审核精确问法直答即时生效：score="
                    : (approvedSimilar ? "人工审核相似问法通过同意图/同谓词/主体校验直答：score="
                    : "V2结构化知识已通过直答安全检查：score="))
                    + best.Score.ToString("0.00") + ", predicate=" + query.Predicate + ", candidates=" + candidates.Count + (safeConsensus ? ", consensus=safe" : string.Empty)
                : (!string.IsNullOrWhiteSpace(decision.SafetyGateReason) ? decision.SafetyGateReason : BuildRejectReason(best, decision, threshold, minConfidence, effectiveMargin, highRisk));
            Finish(decision, total, decideSw);
            return decision;
        }

        // Only explicit, separately labelled questions are decomposed. Never
        // infer which product a pronoun or an unlabeled follow-up refers to.
        private static DateTime ResolveBuyerMessageObservedAt(
            string seller, string buyer, string shopKey, string message)
        {
            var now = DateTime.Now;
            var normalized = KnowledgeEngineV2Semantics.Compact(message);
            if (normalized.Length == 0) return now;
            try
            {
                // Use the message's source timestamp rather than processing time.
                // This protects state updates when several asynchronous reply jobs
                // reach the knowledge engine out of chronological order.
                var turns = ConversationContextStore.GetRecentTurns(
                    seller, buyer, string.Empty, 24, shopKey);
                var turn = (turns ?? new List<ConversationContextTurn>())
                    .Where(x => x != null && x.Role == "user" && !x.Withdrawn
                        && KnowledgeEngineV2Semantics.Compact(x.Text) == normalized)
                    .OrderByDescending(x => x.PreciseTimeTicks > DateTime.MinValue.Ticks
                        ? x.PreciseTimeTicks
                        : (x.Timestamp == DateTime.MinValue ? 0 : x.Timestamp.Ticks))
                    .FirstOrDefault();
                if (turn == null) return now;
                DateTime observed;
                if (turn.PreciseTimeTicks > DateTime.MinValue.Ticks
                    && turn.PreciseTimeTicks <= DateTime.MaxValue.Ticks)
                    observed = new DateTime(turn.PreciseTimeTicks, DateTimeKind.Local);
                else if (turn.Timestamp != DateTime.MinValue)
                    observed = turn.Timestamp.Kind == DateTimeKind.Utc
                        ? turn.Timestamp.ToLocalTime()
                        : turn.Timestamp;
                else
                    return now;
                // Future timestamps are usually a platform clock anomaly; do not
                // poison the buyer's memory with a future-dated event.
                return observed > now.AddMinutes(2) ? now : observed;
            }
            catch
            {
                return now;
            }
        }

        internal static List<KnowledgeV2Query> SplitIndependentProductQuestions(KnowledgeV2Query parent)
        {
            var empty = new List<KnowledgeV2Query>();
            if (parent == null || parent.ProductEvidenceConflict || parent.ContextDependent
                || !string.IsNullOrWhiteSpace(parent.VerifiedCommerceScope)
                || KnowledgeEngineV2Semantics.IsHighRisk(GetBuyerAuthoredMessage(parent, parent.Original))) return empty;
            var ids = (parent.Entities ?? new List<string>()).Where(KnowledgeEngineV2Semantics.IsProductEntity)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (ids.Count < 2 || ids.Count > 3) return empty;
            var parts = Regex.Split(parent.Original ?? string.Empty, @"[，；;。！？!?\r\n]+|(?<!\d),|,(?!\d)")
                .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            if (parts.Count != ids.Count) return empty;
            var queries = new List<KnowledgeV2Query>();
            foreach (var part in parts)
            {
                var parsed = KnowledgeEngineV2Semantics.Parse(part, null);
                var product = parsed.Entities.Where(KnowledgeEngineV2Semantics.IsProductEntity).ToList();
                if (product.Count != 1 || parsed.ContextDependent || !ids.Contains(product[0], StringComparer.OrdinalIgnoreCase)
                    || queries.Any(q => q.IndependentProductId == product[0])) return empty;
                // A label must actually occur in this clause, not solely in
                // inherited memory or a bare number that could be an order ID.
                var label = new Regex(@"(?i)(?:(?:商品|产品|宝贝)\s*(?:ID|编号|编码)|(?:product|item|goods)[_\s-]?id)\s*[:：=#]?\s*" +
                    Regex.Escape(product[0].Substring("product:".Length)) + @"(?!\d)");
                if (!label.IsMatch(part)) return empty;
                var question = label.Replace(part, "").Trim();
                if (question.Length < 2) return empty;
                parsed.IndependentProductId = product[0];
                parsed.IndependentQuestion = question;
                parsed.Normalized = KnowledgeEngineV2Semantics.Compact(question);
                queries.Add(parsed);
            }
            return queries;
        }

        private static bool IsIndependentExactMatch(KnowledgeV2Record record, KnowledgeV2Query query)
        {
            return record != null && query != null
                && !string.IsNullOrWhiteSpace(query.IndependentProductId)
                && !string.IsNullOrWhiteSpace(query.IndependentQuestion)
                && KnowledgeEngineV2Semantics.NormalizeProductIds(record.ProductIds).Count == 1
                && KnowledgeEngineV2Semantics.NormalizeProductIds(record.ProductIds)
                    .Contains(query.IndependentProductId.Substring("product:".Length), StringComparer.OrdinalIgnoreCase)
                && (record.Aliases ?? new List<string>()).Concat(new[] { record.Title })
                    .Any(alias => ExactQuestionMatches(alias, query.IndependentQuestion)
                        || ExactQuestionMatches(alias, GetBuyerAuthoredQuestion(query, query.Original)));
        }

        private static bool TryResolveIndependentProductContext(string seller, Snapshot snapshot,
            KnowledgeV2Query parent, KnowledgeV2Decision decision)
        {
            var queries = SplitIndependentProductQuestions(parent);
            if (queries.Count == 0) return false;
            var matches = new List<KnowledgeV2Match>();
            foreach (var query in queries)
            {
                var candidates = Recall(seller, snapshot, query);
                decision.CandidateCount += candidates.Count;
                if (query.RecallBudgetAmbiguous)
                {
                    decision.HasConflict = true;
                    decision.Reason = "分商品知识候选超过安全检索预算，需要核实";
                    return true;
                }
                var eligible = new List<KnowledgeV2Match>();
                foreach (var ordinal in candidates)
                {
                    var record = snapshot.Records[ordinal];
                    if (!IsIndependentExactMatch(record, query)) continue;
                    var match = Score(seller, record, query);
                    if (match == null) continue;
                    match.ContextQuery = query;
                    // The exact alias was matched against only the text after
                    // removing this independently verified product label.
                    match.AliasScore = 1;
                    match.Score = Math.Max(match.Score, 0.97);
                    if (match.ConfidenceScore >= KnowledgeV2RecordPolicy.EffectiveMinConfidence(match.Record.Policy, 0.68)
                        && IsEligibleContextMatch(match, parent))
                        eligible.Add(match);
                }
                var best = eligible.OrderByDescending(x => x.ConfidenceScore)
                    .ThenBy(x => x.Record.Id, StringComparer.Ordinal).FirstOrDefault();
                if (best == null || eligible.Any(x => !ReferenceEquals(x, best)
                    && !AnswersEquivalent(x.Record.Answer, best.Record.Answer)))
                {
                    decision.HasConflict = true;
                    decision.Reason = "部分商品缺少独立精确知识或存在矛盾，需要逐项核实";
                    return true;
                }
                if (HasApplicableAtomicConflict(snapshot, query, best.Record.Answer, best.Record, seller))
                {
                    decision.HasConflict = true;
                    decision.Reason = "分商品知识存在原子事实冲突，需要核实";
                    return true;
                }
                matches.Add(best);
            }
            // Never concatenate independently matched fixed replies for auto-send.
            // The AI must produce each labelled clause and pass final fact validation.
            decision.Matches = matches;
            decision.CanDirectReply = false;
            decision.Reason = "各商品独立精确匹配，仅提供按商品隔离的AI事实证据";
            return true;
        }

        internal static bool IsEligibleProductionMatch(KnowledgeV2Match match, KnowledgeV2Query query)
        {
            if (!IsApprovedProductionMatch(match) || query == null || query.ProductEvidenceConflict) return false;
            // Numeric qualifiers in a buyer question must be backed by a saved
            // wording, not by a generic predicate score or punctuation folding.
            // Product IDs independently proven in the structured scope are excluded.
            if (!HasCompatibleQuestionNumbers(match.Record, query)) return false;
            string reason;
            if (!KnowledgeEngineV2Semantics.IsApplicable(match.Record, query, out reason)) return false;
            if (!KnowledgeV2RecordPolicy.AllowsAutomaticUse(match.Record, query, out reason)) return false;
            if (match == null || match.Record == null
                || !KnowledgeV2AuthorityPolicy.IsAutoPublishedHumanEvidenceSource(match.Record.SourceType))
                return true;

            // Auto-published FAQ facts may answer an exact saved title/alias or a
            // rigorously validated semantic paraphrase. Do not let the generic
            // production fallback bypass the stronger human-evidence retrieval gate.
            var exactAlias = (match.Record.Aliases ?? new List<string>())
                .Concat(new[] { match.Record.Title })
                .Any(alias => ExactQuestionMatches(alias, GetBuyerAuthoredQuestion(query, query.Original)));
            return exactAlias || IsIndependentExactMatch(match.Record, query)
                || IsStrongAutoPublishedHumanEvidenceSimilarMatch(match, query);
        }

        // Context/conditional paths must not turn the debugging display list
        // into an alternate source of authority.
        internal static bool HasContextConflict(IEnumerable<KnowledgeV2Match> matches)
        {
            var list = matches.ToList();
            if (list.Count > 0 && list.All(x => x.ContextQuery != null
                && !string.IsNullOrWhiteSpace(x.ContextQuery.IndependentProductId)))
                return list.GroupBy(x => x.ContextQuery.IndependentProductId, StringComparer.OrdinalIgnoreCase)
                    .Any(g => HasAnswerDisagreement(g.Select(x => x.Record).ToList()));
            return HasAnswerDisagreement(list.Select(x => x.Record).ToList());
        }

        internal static bool IsEligibleContextMatch(KnowledgeV2Match match, KnowledgeV2Query query)
        {
            if (match == null || query == null || query.ProductEvidenceConflict) return false;
            var scoped = match.ContextQuery;
            if (scoped != null)
            {
                if (string.IsNullOrWhiteSpace(scoped.IndependentProductId)
                    || !(query.Entities ?? new List<string>()).Contains(scoped.IndependentProductId, StringComparer.OrdinalIgnoreCase)
                    || !IsIndependentExactMatch(match.Record, scoped)) return false;
                query = scoped;
            }
            if (!IsEligibleProductionMatch(match, query)) return false;
            string policyReason;
            if (!KnowledgeV2RecordPolicy.AllowsAutomaticUse(match.Record, query, out policyReason)) return false;
            return !string.Equals(match.Record.RiskLevel, "high", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(match.Record.RiskLevel, "critical", StringComparison.OrdinalIgnoreCase)
                && !KnowledgeEngineV2Semantics.IsHighRisk(match.Record.Answer)
                && !(match.Record.RequiredContext ?? new List<string>()).Any(ConditionalBusinessAdviceService.IsEvidenceRequirement);
        }

        // AI may synthesize from semantically related production facts even when
        // the stricter local-direct matcher rejects an auto-learned paraphrase.
        // Applicability, numeric/product scope, risk and typed evidence gates remain mandatory.
        internal static bool IsRelatedPrerequisiteContextMatch(
            KnowledgeV2Match match, KnowledgeV2Query query)
        {
            if (match == null || match.Record == null || query == null
                || match.Score < 0.30 || match.ConfidenceScore < KnowledgeV2RecordPolicy.EffectiveMinConfidence(match.Record.Policy, 0.68))
                return false;
            var queryPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(query.Predicate);
            if (queryPredicate != "device_support" && queryPredicate != "feature_support"
                && queryPredicate != "product_variant" && queryPredicate != "membership_type")
                return false;

            var prerequisitePredicate = KnowledgeEngineV2Semantics.NormalizePredicate(
                match.SemanticPredicate ?? match.Record.Predicate);
            if (prerequisitePredicate != "account_binding" && prerequisitePredicate != "requirements"
                && prerequisitePredicate != "activation_method" && prerequisitePredicate != "procedure")
                return false;

            var scopedQuery = match.ContextQuery ?? query;
            var queryEntities = (scopedQuery.Entities ?? new List<string>())
                .Concat(KnowledgeEngineV2Semantics.ExtractEntities(
                    (scopedQuery.UserOriginal ?? scopedQuery.Original) + " " + scopedQuery.Subject))
                .Select(KnowledgeEngineV2Semantics.Compact)
                .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var recordEntities = (match.SemanticEntities ?? match.Record.Entities ?? new List<string>())
                .Concat(KnowledgeEngineV2Semantics.ExtractEntities(
                    match.Record.Title + " " + match.Record.Answer + " " + match.Record.Subject))
                .Select(KnowledgeEngineV2Semantics.Compact)
                .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var sharedDeviceScope = queryEntities.Any(entity =>
                Regex.IsMatch(entity, @"电视|TV|大屏|手机|电脑|平板|车机|机顶盒|投影|安卓|Android|iOS|Windows|macOS|设备|型号",
                    RegexOptions.IgnoreCase)
                && recordEntities.Any(candidate =>
                    candidate.IndexOf(entity, StringComparison.OrdinalIgnoreCase) >= 0
                    || entity.IndexOf(candidate, StringComparison.OrdinalIgnoreCase) >= 0));
            if (!sharedDeviceScope) return false;

            var queryAppEntities = queryEntities.Where(entity =>
                Regex.IsMatch(entity, @"酷狗|QQ|音乐|视频|APP|应用|软件|客户端", RegexOptions.IgnoreCase)).ToList();
            if (queryAppEntities.Count > 0 && !queryAppEntities.Any(entity =>
                recordEntities.Any(candidate =>
                    candidate.IndexOf(entity, StringComparison.OrdinalIgnoreCase) >= 0
                    || entity.IndexOf(candidate, StringComparison.OrdinalIgnoreCase) >= 0)))
                return false;

            return recordEntities.Any(entity =>
                Regex.IsMatch(entity, @"账号|酷狗|QQ|音乐|会员|软件|应用|APP|登录|登陆|绑定|授权|安装|下载|升级|更新|连接|联网",
                    RegexOptions.IgnoreCase));
        }

        internal static bool IsEligibleAiContextMatch(KnowledgeV2Match match, KnowledgeV2Query query)
        {
            if (match == null || match.Record == null || query == null
                || !IsApprovedProductionMatch(match)
                || query.ProductEvidenceConflict || query.ObjectEvidenceConflict
                || query.RecallBudgetAmbiguous)
                return false;

            var scoped = match.ContextQuery;
            if (scoped != null)
            {
                if (string.IsNullOrWhiteSpace(scoped.IndependentProductId)
                    || !(query.Entities ?? new List<string>()).Contains(scoped.IndependentProductId, StringComparer.OrdinalIgnoreCase)
                    || !IsIndependentExactMatch(match.Record, scoped))
                    return false;
                query = scoped;
            }

            if (!HasCompatibleQuestionNumbers(match.Record, query)) return false;
            string reason;
            if (!KnowledgeEngineV2Semantics.IsApplicable(match.Record, query, out reason)) return false;
            // AI context is still an automatic-use path. It may broaden the
            // semantic purpose (AI synthesis instead of direct reply), but it
            // must not bypass explicit per-record or inherited shop policy.
            if (!KnowledgeV2RecordPolicy.AllowsAutomaticUse(match.Record, query, out reason)) return false;
            if (string.Equals(match.Record.RiskLevel, "high", StringComparison.OrdinalIgnoreCase)
                || string.Equals(match.Record.RiskLevel, "critical", StringComparison.OrdinalIgnoreCase)
                || KnowledgeEngineV2Semantics.IsHighRisk(match.Record.Answer))
                return false;
            if ((match.Record.RequiredContext ?? new List<string>())
                .Any(ConditionalBusinessAdviceService.IsEvidenceRequirement))
                return false;
            return true;
        }

        private static string GetBuyerAuthoredMessage(KnowledgeV2Query query, string fallback)
        {
            return query == null || string.IsNullOrWhiteSpace(query.UserOriginal)
                ? (fallback ?? string.Empty)
                : query.UserOriginal;
        }

        private static string GetBuyerAuthoredQuestion(KnowledgeV2Query query, string fallback)
        {
            if (query != null && !string.IsNullOrWhiteSpace(query.IndependentQuestion))
                return query.IndependentQuestion;
            return GetBuyerAuthoredMessage(query, fallback);
        }

        private static bool HasSafeResolvedScopeForSimilarDirect(KnowledgeV2Query query)
        {
            if (query == null) return false;
            // Similarity is allowed for a contextual follow-up only after the
            // current ShopKey/buyer conversation supplied a concrete inherited
            // product or named-object scope. A mere Working Memory flag is not proof.
            return (!query.ContextDependent && string.IsNullOrWhiteSpace(query.WorkingMemoryReason))
                || HasResolvedContextScope(query);
        }

        private static bool HasSafeIndependentQuestionForSimilarDirect(
            KnowledgeV2Query query, KnowledgeV2Record record)
        {
            // An unsuccessful memory expansion is not actual dependence on an
            // earlier question. Apply the same standalone re-evaluation used
            // by the final direct gate, without borrowing any inherited evidence.
            if (query == null || record == null
                || string.IsNullOrWhiteSpace(query.WorkingMemoryReason)
                || query.ProductEvidenceConflict || query.ObjectEvidenceConflict || query.RecallBudgetAmbiguous
                || HasResolvedContextScope(query))
                return false;

            // Do not fall back to expanded retrieval text when the buyer's own
            // question is unavailable.
            if (string.IsNullOrWhiteSpace(query.UserOriginal)) return false;
            var buyerMessage = GetBuyerAuthoredQuestion(query, query.UserOriginal);
            if (KnowledgeEngineV2Semantics.IsContextDependent(buyerMessage)) return false;
            var standalone = KnowledgeEngineV2Semantics.Parse(buyerMessage, null);
            if (standalone != null)
            {
                // Re-evaluate the buyer-authored question without inherited context,
                // but retain the exact ShopId-scoped policy snapshot already loaded
                // for this decision. Parsing with null memory must not erase policy
                // authority and turn an otherwise safe standalone FAQ into a block.
                standalone.StrategyShopId = query.StrategyShopId;
                standalone.StrategyRules = query.StrategyRules;
                standalone.StrategyRulesLoadError = query.StrategyRulesLoadError;
            }
            string applicabilityReason;
            return standalone != null
                && KnowledgeEngineV2Semantics.IsApplicable(record, standalone, out applicabilityReason)
                && IsSafeUnscopedSemanticAnswer(standalone, buyerMessage, record);
        }

        private static bool IsStrongManualReviewedSimilarMatch(
            KnowledgeV2Match match,
            KnowledgeV2Query query)
        {
            if (match == null || match.Record == null || query == null
                || (!HasSafeResolvedScopeForSimilarDirect(query)
                    && !HasSafeIndependentQuestionForSimilarDirect(query, match.Record)))
                return false;
            if (!string.Equals((match.Record.SourceType ?? string.Empty).Trim(),
                    "manual_reviewed_direct", StringComparison.OrdinalIgnoreCase))
                return false;
            if (match.Score < 0.82 || match.AliasScore < 0.80
                || match.PredicateScore < 0.99 || match.IntentScore < 0.99
                || match.ConfidenceScore < 0.94)
                return false;
            if (KnowledgeEngineV2Semantics.IsHighRisk(GetBuyerAuthoredMessage(query, query.Original))
                || KnowledgeEngineV2Semantics.IsHighRisk(match.Record.Answer))
                return false;

            var subjectSimilarity = KnowledgeEngineV2Semantics.TextSimilarity(
                query.Subject ?? string.Empty, match.Record.Subject ?? string.Empty);
            return match.EntityScore >= 0.66 || subjectSimilarity >= 0.82;
        }

        private static bool IsStrongExplicitHumanConfirmationSimilarMatch(
            KnowledgeV2Match match,
            KnowledgeV2Query query)
        {
            if (match == null || match.Record == null || query == null
                || (!HasSafeResolvedScopeForSimilarDirect(query)
                    && !HasSafeIndependentQuestionForSimilarDirect(query, match.Record)))
                return false;

            var sourceType = (match.Record.SourceType ?? string.Empty).Trim();
            if (!KnowledgeV2AuthorityPolicy.IsExplicitHumanConfirmationSource(sourceType)
                || string.Equals(sourceType, "manual_reviewed_direct", StringComparison.OrdinalIgnoreCase))
                return false;

            // Explicitly human-confirmed/manual-edited records may answer strong
            // semantic paraphrases. Keep a strict intent/predicate, lexical, confidence,
            // subject and scope floor; history scans and AI-only candidates do not qualify.
            if (match.Score < 0.84 || match.AliasScore < 0.55
                || match.PredicateScore < 0.99 || match.IntentScore < 0.99
                || match.ConfidenceScore < 0.82)
                return false;
            if (KnowledgeEngineV2Semantics.IsHighRisk(GetBuyerAuthoredMessage(query, query.Original))
                || KnowledgeEngineV2Semantics.IsHighRisk(match.Record.Answer))
                return false;

            var subjectSimilarity = KnowledgeEngineV2Semantics.TextSimilarity(
                query.Subject ?? string.Empty, match.Record.Subject ?? string.Empty);
            return match.EntityScore >= 0.80 || subjectSimilarity >= 0.86;
        }

        private static bool IsStrongAutoPublishedHumanEvidenceSimilarMatch(
            KnowledgeV2Match match,
            KnowledgeV2Query query)
        {
            if (match == null || match.Record == null || query == null
                || (!HasSafeResolvedScopeForSimilarDirect(query)
                    && !HasSafeIndependentQuestionForSimilarDirect(query, match.Record)))
                return false;
            if (!KnowledgeV2AuthorityPolicy.IsAutoPublishedHumanEvidenceSource(match.Record.SourceType))
                return false;
            // The answer is backed by an exact live buyer message and a subsequent
            // non-Bot human reply. Permit a carefully bounded semantic match without
            // pretending the AI confidence score alone is proof.
            // Human-evidence auto-published facts can answer natural paraphrases
            // that share a complete semantic frame and concrete subject even when
            // their wording differs from the saved alias. Keep a meaningful lexical
            // floor plus a stricter score/entity floor; applicability, conflicts,
            // confidence, risk and the final direct-safety gate still run separately.
            if (match.Score < 0.84 || match.AliasScore < 0.55
                || match.PredicateScore < 0.99 || match.IntentScore < 0.99
                || match.ConfidenceScore < 0.90)
                return false;
            if (KnowledgeEngineV2Semantics.IsHighRisk(GetBuyerAuthoredMessage(query, query.Original))
                || KnowledgeEngineV2Semantics.IsHighRisk(match.Record.Answer))
                return false;

            var subjectSimilarity = KnowledgeEngineV2Semantics.TextSimilarity(
                query.Subject ?? string.Empty, match.Record.Subject ?? string.Empty);
            return match.EntityScore >= 0.80 || subjectSimilarity >= 0.86;
        }

        private static bool IsSafeStandaloneLocalDirect(
            KnowledgeV2Query query, string message, KnowledgeV2Record record)
        {
            if (query == null || record == null
                || !KnowledgeV2AuthorityPolicy.IsProductionApproved(record))
                return false;
            var buyerMessage = GetBuyerAuthoredQuestion(query, message);
            var compact = KnowledgeEngineV2Semantics.Compact(buyerMessage);
            if (string.IsNullOrWhiteSpace(compact)) return false;

            // Control messages, identifiers and volatile order-state updates must
            // never inherit a previous FAQ and become an automatic fixed reply.
            if (Regex.IsMatch(compact, @"^\d{5,20}$")) return false;
            if (Regex.IsMatch(compact, @"^[?？!！.。]+$")) return false;
            if (Regex.IsMatch(compact,
                @"(人工|客服|转人工|投诉|不满意|有病|垃圾|骗子|差评|举报|生气|退款|退货|充没|充上没|到账没|没到账|未到账|付款没|发货没|没发货|未发货|订单状态|处理进度|订单进度|处理好了吗|处理完成了吗|补差价|人工核对|首充|之前充值过|历史充值)",
                RegexOptions.IgnoreCase)) return false;

            if (!string.IsNullOrWhiteSpace(query.WorkingMemoryReason)
                && !HasResolvedContextScope(query))
            {
                // A complete store-wide question is not a pronoun merely because
                // the memory parser attempted an expansion. Re-evaluate only the
                // buyer-authored query against genuinely unscoped knowledge.
                if (query.ProductEvidenceConflict || query.ObjectEvidenceConflict || query.RecallBudgetAmbiguous
                    || KnowledgeEngineV2Semantics.IsContextDependent(buyerMessage))
                    return false;
                var standalone = KnowledgeEngineV2Semantics.Parse(buyerMessage, null);
                string applicabilityReason;
                return standalone != null
                    && KnowledgeEngineV2Semantics.IsApplicable(record, standalone, out applicabilityReason)
                    && IsSafeUnscopedSemanticAnswer(standalone, buyerMessage, record);
            }

            // A follow-up may use the previous turn only when its own semantic
            // frame is explicit and the resolved product/object scope is unique.
            // Do not reject query.ContextDependent unconditionally here: ParseWithObservationTime
            // keeps that flag even after Working Memory has resolved the reference.
            var dependsOnConversation = query.ContextDependent
                || KnowledgeEngineV2Semantics.IsContextDependent(buyerMessage);
            if (dependsOnConversation)
            {
                if (!KnowledgeEngineV2Semantics.HasExplicitSemanticFrame(buyerMessage)
                    || !HasResolvedContextScope(query))
                    return false;
            }
            else if (!KnowledgeEngineV2Semantics.HasExplicitConcreteSubject(buyerMessage))
            {
                // Generic nouns such as "会员/账号/商品" do not uniquely scope a
                // product fact. They may use only a verified, unscoped semantic FAQ
                // that passes the same intent/predicate and evidence checks.
                // Subject-free questions are allowed across all semantic categories,
                // but only against an active, normal-risk, genuinely unscoped fact
                // whose intent and predicate match the current buyer question.
                return IsSafeUnscopedSemanticAnswer(query, buyerMessage, record);
            }

            // Product-bound records require an explicit or uniquely inherited
            // product ID. A generic entity such as "会员" is not a product ID.
            var recordProductIds = KnowledgeEngineV2Semantics.NormalizeProductIds(record.ProductIds);
            if (recordProductIds.Count > 0)
            {
                var queryProductIds = KnowledgeEngineV2Semantics.NormalizeProductIds(
                    (query.Entities ?? new List<string>())
                        .Where(KnowledgeEngineV2Semantics.IsProductEntity)
                        .Select(x => x.Substring("product:".Length)));
                if (queryProductIds.Count == 0
                    || !queryProductIds.All(id => recordProductIds.Contains(id, StringComparer.OrdinalIgnoreCase)))
                    return false;
            }

            return !query.ProductEvidenceConflict
                && !query.ObjectEvidenceConflict
                && !query.RecallBudgetAmbiguous;
        }

        private static bool HasResolvedContextScope(KnowledgeV2Query query)
        {
            if (query == null || query.ProductEvidenceConflict
                || query.ObjectEvidenceConflict || query.RecallBudgetAmbiguous)
                return false;

            // Do not mistake an entity repeated in the buyer's own pronoun phrase
            // ("这个会员") for a resolved previous-turn subject. The usable scope
            // must have been supplied by prior context, such as a product ID,
            // concrete entity or named model/specification.
            var original = query.UserOriginal ?? string.Empty;
            var originalEntities = new HashSet<string>(
                KnowledgeEngineV2Semantics.ExtractEntities(original), StringComparer.OrdinalIgnoreCase);
            var inheritedEntity = (query.Entities ?? new List<string>())
                .Any(x => !string.IsNullOrWhiteSpace(x) && !originalEntities.Contains(x));
            if (inheritedEntity) return true;

            var originalObjects = new HashSet<string>(
                KnowledgeEngineV2Semantics.ExtractNamedObjectReferences(original), StringComparer.OrdinalIgnoreCase);
            return (query.ObjectReferences ?? new List<string>())
                .Any(x => !string.IsNullOrWhiteSpace(x) && !originalObjects.Contains(x));
        }

        private static bool HasImplicitResolvedContextDependency(
            string buyerMessage, KnowledgeV2Query query)
        {
            if (query == null) return false;
            var compact = KnowledgeEngineV2Semantics.Compact(buyerMessage);
            if (compact.Length == 0 || compact.Length > 8
                || !KnowledgeEngineV2Semantics.HasExplicitSemanticFrame(buyerMessage)
                || KnowledgeEngineV2Semantics.HasExplicitConcreteSubject(buyerMessage)
                || KnowledgeEngineV2Semantics.ExtractProductIds(buyerMessage).Count > 0
                || KnowledgeEngineV2Semantics.ExtractNamedObjectReferences(buyerMessage).Count > 0)
                return false;
            if (string.Equals(KnowledgeEngineV2Semantics.DetectIntent(buyerMessage), "greeting", StringComparison.OrdinalIgnoreCase))
                return false;

            var originalEntities = new HashSet<string>(
                KnowledgeEngineV2Semantics.ExtractEntities(buyerMessage), StringComparer.OrdinalIgnoreCase);
            var inheritedEntity = (query.Entities ?? new List<string>()).Any(x =>
                !originalEntities.Contains(x)
                && (KnowledgeEngineV2Semantics.IsProductEntity(x)
                    || !KnowledgeEngineV2Semantics.IsGenericReferenceSubject(x)));
            var originalObjects = new HashSet<string>(
                KnowledgeEngineV2Semantics.ExtractNamedObjectReferences(buyerMessage), StringComparer.OrdinalIgnoreCase);
            var inheritedObject = (query.ObjectReferences ?? new List<string>()).Any(x =>
                !originalObjects.Contains(x) && !string.IsNullOrWhiteSpace(x));
            return inheritedEntity || inheritedObject
                || !string.IsNullOrWhiteSpace(query.WorkingMemoryReason);
        }

        internal static bool IsSafeUnscopedSemanticAnswer(
            KnowledgeV2Query query, string buyerMessage, KnowledgeV2Record record)
        {
            if (query == null || record == null
                || query.ProductEvidenceConflict || query.ObjectEvidenceConflict || query.RecallBudgetAmbiguous
                || !KnowledgeEngineV2Semantics.HasExplicitSemanticFrame(buyerMessage))
                return false;

            if (!record.Enabled
                || !string.Equals((record.Status ?? string.Empty).Trim(), "active", StringComparison.OrdinalIgnoreCase)
                || !string.Equals((record.RiskLevel ?? string.Empty).Trim(), "normal", StringComparison.OrdinalIgnoreCase))
                return false;

            var queryIntent = KnowledgeEngineV2Semantics.NormalizeIntent(query.Intent);
            var queryPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(query.Predicate);
            var recordIntent = RecordIntentForMatching(record);
            var recordPredicate = RecordPredicateForMatching(record);
            if (queryIntent == "general" || queryPredicate == "general"
                || !string.Equals(queryIntent, recordIntent, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(queryPredicate, recordPredicate, StringComparison.OrdinalIgnoreCase))
                return false;

            if ((record.ProductIds ?? new List<string>()).Any(x => !string.IsNullOrWhiteSpace(x))
                || (record.Conditions ?? new List<string>()).Any(x => !string.IsNullOrWhiteSpace(x))
                || (record.Exclusions ?? new List<string>()).Any(x => !string.IsNullOrWhiteSpace(x))
                || (record.RequiredContext ?? new List<string>()).Any(x => !string.IsNullOrWhiteSpace(x))
                || (record.EvidenceOrderRefs ?? new List<string>()).Any(x => !string.IsNullOrWhiteSpace(x))
                || (record.EvidenceImageKnowledgeIds ?? new List<string>()).Any(x => !string.IsNullOrWhiteSpace(x))
                || (record.EvidenceImageMessageRefs ?? new List<string>()).Any(x => !string.IsNullOrWhiteSpace(x)))
                return false;

            // A store-wide query such as "多少钱" may use a generic membership
            // answer, but must not borrow a device/app-specific fact merely because
            // that record has no ProductId. An inherited entity from Working Memory
            // is valid scope and is included in query.Entities.
            var buyerEntities = new HashSet<string>(
                query.Entities ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            if (RecordEntities(record).Any(x =>
                !KnowledgeEngineV2Semantics.IsGenericReferenceSubject(x)
                && !buyerEntities.Contains(x)))
                return false;

            var answer = (record.Answer ?? string.Empty).Trim();
            if (answer.Length == 0) return false;
            // A numeric price without an identified product/plan is not a safe
            // store-wide answer. Other semantic categories use the same generic
            // scope checks above, without inheriting this price-only restriction.
            if (queryPredicate == "price"
                && Regex.IsMatch(answer, @"\d|[¥￥$]|人民币|美元|RMB|USD|元|块钱", RegexOptions.IgnoreCase))
                return false;
            return true;
        }

        internal static bool CoversDirectCapabilityQuestion(KnowledgeV2Query query, string answer)
        {
            if (query == null) return false;
            var predicate = KnowledgeEngineV2Semantics.NormalizePredicate(query.Predicate);
            if (predicate != "device_support" && predicate != "feature_support") return true;
            var value = (answer ?? string.Empty).Trim();
            // A short yes/no or a concrete capability conclusion is relevant;
            // "不用备注，下单后联系我" is an order instruction, not capability evidence.
            return Regex.IsMatch(value, @"^(?:可以|不可以|能|不能|能用|不能用|支持|不支持|可用|不可用|是的|不是)[\s，。！!,.~～]*(?:亲[\s，。！!]*)?$")
                || Regex.IsMatch(value, @"(?:不?支持|不?兼容|不适用|适用于|可(?:以)?(?:正常)?(?:使用|安装|播放|运行|登录)|(?:能|不能|无法|不可以)(?:够)?(?:正常)?(?:使用|用|安装|播放|运行|登录)|不可用|可用|需要(?:进一步)?(?:确认|核实)|无法确认|不能确认|不确定|取决于|以.{1,20}(?:为准|为依据))", RegexOptions.IgnoreCase);
        }

        private static string GetDirectReplySafetyGateReason(
            KnowledgeV2Query query, string message, KnowledgeV2Record record, bool highRisk)
        {
            if (query == null) return "缺少有效的 Knowledge V2 查询";
            if (record == null || !KnowledgeV2AuthorityPolicy.IsProductionApproved(record))
                return "候选或未达到生产授权门槛的知识不能本地直答";
            var buyerMessage = GetBuyerAuthoredMessage(query, message);
            var compact = KnowledgeEngineV2Semantics.Compact(buyerMessage);
            if (string.IsNullOrWhiteSpace(compact)) return "消息为空，不能进行本地直答";
            if (Regex.IsMatch(compact, @"^\d{5,20}$")) return "消息仅包含数字标识，不能继承会话事实";
            if (Regex.IsMatch(compact, @"^[?？!！.。]+$")) return "消息仅包含标点，缺少可独立验证的业务意图";
            if (Regex.IsMatch(compact,
                @"(人工|客服|转人工|投诉|不满意|有病|垃圾|骗子|差评|举报|生气|退款|退货|充没|充上没|到账没|没到账|未到账|付款没|发货没|没发货|未发货|订单状态|处理进度|订单进度|处理好了吗|处理完成了吗|补差价|人工核对|首充|之前充值过|历史充值)",
                RegexOptions.IgnoreCase))
                return "命中人工、投诉、售后或订单状态控制语义，交由完整上下文/人工链路";
            if (query.ProductEvidenceConflict) return "商品范围证据冲突，不能确定当前问题对应的商品";
            if (query.ObjectEvidenceConflict) return "型号/规格对象指代不唯一，不能跨对象直答";
            if (query.RecallBudgetAmbiguous) return "检索候选预算不完整，无法证明当前知识是唯一可靠答案";
            if (highRisk) return "问题或候选知识属于高风险内容";

            var dependsOnConversation = query.ContextDependent
                || KnowledgeEngineV2Semantics.IsContextDependent(buyerMessage);
            if (dependsOnConversation)
            {
                if (!KnowledgeEngineV2Semantics.HasExplicitSemanticFrame(buyerMessage))
                    return "当前追问缺少明确的业务意图和谓词，不能仅凭上一轮内容自动直答";
                if (!HasResolvedContextScope(query))
                    return "当前追问的商品或业务对象未能唯一解析，不能继承上一轮知识";
            }
            else if (!KnowledgeEngineV2Semantics.HasExplicitConcreteSubject(buyerMessage)
                && !IsSafeUnscopedSemanticAnswer(query, buyerMessage, record))
            {
                return "当前问题没有明确主体，候选知识必须是语义匹配且无商品、订单、条件或图片证据依赖的通用知识";
            }

            return "当前消息未通过 Knowledge V2 本地直答安全门";
        }

        private static bool IsSafeCuratedImageFollowUp(KnowledgeV2Query query, string message)
        {
            if (query == null || !query.ContextDependent) return false;
            var buyerMessage = GetBuyerAuthoredMessage(query, message);
            var compact = KnowledgeEngineV2Semantics.Compact(buyerMessage);
            if (compact.Length == 0 || compact.Length > 16
                || KnowledgeEngineV2Semantics.IsHighRisk(buyerMessage))
                return false;
            if (Regex.IsMatch(compact,
                @"(人工|客服|转人工|投诉|不满意|有病|垃圾|骗子|差评|举报|生气|退款|退货|充没|充上没|到账没|付款没|发货没)"))
                return false;

            // Only short image-follow-up utterances are allowed to reuse the current
            // curated image as evidence. Arbitrary context-dependent text remains fail-closed.
            return Regex.IsMatch(compact,
                @"^(?:图片)?(?:你)?(?:看看|看下|看一下|看一看|帮我看看|帮看看|你帮我看看|这个|这种|这类|这张|这页|这个支持吗|这种支持吗|这类能用吗|这个能用吗|支持吗|能用吗|可以吗|对吗)$");
        }

        private static bool HasSafeDirectConsensus(KnowledgeV2Match best, List<KnowledgeV2Match> productionMatches, KnowledgeV2Query query, double threshold, double minConfidence, bool highRisk)
        {
            if (best == null || best.Record == null || query == null || highRisk || productionMatches == null || productionMatches.Count < 2 || best.Score < threshold || best.ConfidenceScore < minConfidence) return false;
            if (query.ContextDependent && (query.Entities == null || query.Entities.Count < 1) && string.IsNullOrWhiteSpace(query.Subject)) return false;
            var close = productionMatches.Where(x => x != null && x.Record != null).Where(x => best.Score - x.Score < 0.08).Where(x => x.Score >= threshold && x.ConfidenceScore >= minConfidence).Take(4).ToList();
            if (close.Count < 2) return false;
            foreach (var candidate in close.Where(x => !ReferenceEquals(x, best)))
            {
                if (!candidate.Record.Enabled || string.Equals(candidate.Record.RiskLevel, "high", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(candidate.Record.RiskLevel, "critical", StringComparison.OrdinalIgnoreCase)
                    || KnowledgeEngineV2Semantics.IsHighRisk(candidate.Record.Answer)) return false;
                if (!SameConsensusScope(best.Record, candidate.Record)) return false;
                if (!AnswersEquivalent(best.Record.Answer, candidate.Record.Answer)) return false;
            }
            return true;
        }

        private static bool SameConsensusScope(KnowledgeV2Record left, KnowledgeV2Record right)
        {
            if (left == null || right == null) return false;
            var leftPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(left.Predicate);
            var rightPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(right.Predicate);
            var leftIntent = KnowledgeEngineV2Semantics.NormalizeIntent(left.Intent);
            var rightIntent = KnowledgeEngineV2Semantics.NormalizeIntent(right.Intent);
            if (leftPredicate != "general" && rightPredicate != "general" && !string.Equals(leftPredicate, rightPredicate, StringComparison.OrdinalIgnoreCase)) return false;
            if (leftIntent != "general" && rightIntent != "general" && !string.Equals(leftIntent, rightIntent, StringComparison.OrdinalIgnoreCase)) return false;
            if (AnswersEquivalent(left.Answer, right.Answer)) return true;
            return EntitySimilarity(left.Entities, right.Entities) >= 0.50;
        }

        private static bool HasAnswerPolarityConflict(string left, string right)
        {
            var leftDirection = AnswerDirection(left);
            var rightDirection = AnswerDirection(right);
            return leftDirection != 0 && rightDirection != 0 && leftDirection != rightDirection;
        }

        private static int AnswerDirection(string answer)
        {
            var value = KnowledgeEngineV2Semantics.Compact(answer);
            if (value.Length == 0) return 0;
            const string negativePattern = "不支持|不能使用|不能用|无法使用|无法用|不可以|不可使用|不可用|不适用|不允许|不能|无法|禁止|不提供|不包含|未开通|已失效|已过期|无需|不需要";
            var negative = Regex.IsMatch(value, negativePattern);
            var positive = Regex.IsMatch(Regex.Replace(value, negativePattern, string.Empty),
                "支持|可以|适用于|能用|可用|允许|提供|包含|已开通|有效|需要|必须");
            if (negative && !positive) return -1;
            if (positive && !negative) return 1;
            return 0;
        }

        private static bool IsApprovedProductionMatch(KnowledgeV2Match match)
        {
            return KnowledgeV2AuthorityPolicy.IsProductionApproved(match == null ? null : match.Record);
        }

        // Context extraction reads the same committed in-memory snapshot as retrieval;
        // the management API below still reads the full repository including tombstones.
        internal static IEnumerable<KnowledgeV2Record> GetProductionContextRecords(string seller)
        {
            return GetSnapshot(seller).Records
                .Where(KnowledgeV2AuthorityPolicy.IsProductionApproved)
                .Where(x => !ShopReceptionPolicy.IsQuarantined(seller, x.Id, x.Title, x.Answer));
        }

        public static List<KnowledgeV2Record> GetRecords(string seller)
        {
            return KnowledgeEngineV2Repository.LoadAll(seller).Where(x => x != null).Select(Clone).Select(KnowledgeV2AuthorityPolicy.NormalizeForRead).ToList();
        }

        public static List<KnowledgeV2Conflict> GetConflicts(string seller)
        {
            var snapshot = GetSnapshot(seller);
            // Conflict governance is a management path; derive atomic review facts
            // on demand instead of retaining a second full per-record atom graph in
            // every hot retrieval snapshot.
            var conflicts = GetConflictsForRecordsWithAtoms(snapshot.Records, null);
            // Management callers may edit returned records. Never expose
            // mutable references from the immutable live retrieval snapshot.
            foreach (var conflict in conflicts)
                conflict.Records = conflict.Records.Select(Clone).ToList();
            return conflicts;
        }

        internal static List<KnowledgeV2Conflict> GetConflictsForRecords(IEnumerable<KnowledgeV2Record> records)
        {
            return GetConflictsForRecordsWithAtoms(records, null);
        }

        private static List<KnowledgeV2Conflict> GetConflictsForRecordsWithAtoms(IEnumerable<KnowledgeV2Record> records,
            Dictionary<string, Dictionary<string, HashSet<string>>> cachedAtoms)
        {
            var approved = records.Where(KnowledgeV2AuthorityPolicy.IsProductionApproved).ToList();
            var conflicts = new List<KnowledgeV2Conflict>();
            var exactBudget = 12000;
            foreach (var group in approved.GroupBy(KnowledgeEngineV2Semantics.FactKey)
                .Where(g => !string.IsNullOrWhiteSpace(g.Key) && g.Count() > 1))
            {
                bool incomplete;
                var members = FindConflictMembers(group, ref exactBudget, out incomplete);
                if (members.Count > 1 && !incomplete)
                    conflicts.Add(new KnowledgeV2Conflict { FactKey = group.Key, Subject = group.First().Subject,
                        Predicate = group.First().Predicate, Records = members });
                if (incomplete)
                {
                    conflicts.Add(new KnowledgeV2Conflict { FactKey = "budget-review:" + group.Key,
                        Subject = group.First().Subject, Predicate = group.First().Predicate,
                        RequiresScopeReview = true, ReviewIncomplete = true,
                        Records = members.Concat(group).Distinct().Take(100).ToList() });
                    break;
                }
            }
            var scopedBudget = 100000;
            AddAtomicScopeConflictReviews(approved, conflicts, ref scopedBudget, cachedAtoms);
            if (scopedBudget <= 0 || conflicts.Any(c => c.FactKey.StartsWith("scope-budget-review:atomic-", StringComparison.Ordinal)))
                return conflicts;

            // Different applicability signatures can conflict for a subset of
            // products/conditions. Surface these for scope editing, not the
            // destructive "keep one, disable the rest" workflow.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in approved.Where(x => !string.IsNullOrWhiteSpace(x.Title))
                .GroupBy(x => KnowledgeEngineV2Semantics.Compact(x.Title) + "|" + string.Join(",", NumericTokens(x.Title))))
            {
                var items = group.OrderBy(x => x.Id, StringComparer.Ordinal).ToList();
                if (items.Count < 2) continue;
                var factKeys = items.ToDictionary(x => x.Id, KnowledgeEngineV2Semantics.FactKey, StringComparer.Ordinal);
                if (factKeys.Values.Distinct(StringComparer.Ordinal).Count() < 2) continue;
                var numericKeys = items.Select(x => string.Join("|", NumericTokens(x.Answer))).ToArray();
                var directions = items.Select(x => AnswerDirection(x.Answer)).ToArray();
                var signatures = items.Select((x, i) => Tuple.Create(numericKeys[i], directions[i])).ToArray();
                if (signatures.Distinct().Count() < 2) continue;
                var products = items.Select(x => KnowledgeEngineV2Semantics.NormalizeProductIds(x.ProductIds)).ToArray();
                var productIndex = new Dictionary<string, Dictionary<Tuple<string, int>, List<int>>>(StringComparer.OrdinalIgnoreCase);
                var unbound = new Dictionary<Tuple<string, int>, List<int>>();
                var all = new Dictionary<Tuple<string, int>, List<int>>();
                for (var i = 0; i < items.Count; i++)
                {
                    AddScopedConflictIndex(all, signatures[i], i);
                    if (products[i].Count == 0) AddScopedConflictIndex(unbound, signatures[i], i);
                    foreach (var product in products[i])
                    {
                        Dictionary<Tuple<string, int>, List<int>> bucket;
                        if (!productIndex.TryGetValue(product, out bucket))
                            productIndex[product] = bucket = new Dictionary<Tuple<string, int>, List<int>>();
                        AddScopedConflictIndex(bucket, signatures[i], i);
                    }
                }
                for (var i = 0; i < items.Count; i++)
                {
                    // Traverse only incompatible answer signatures within overlapping
                    // product ranges, with no full per-record candidate sorting.
                    IEnumerable<Dictionary<Tuple<string, int>, List<int>>> indexes = products[i].Count == 0
                        ? new[] { all }
                        : new[] { unbound }.Concat(products[i].Select(product => productIndex[product]));
                    var left = items[i];
                    var compared = new HashSet<int>();
                    foreach (var index in indexes)
                    foreach (var bucket in index)
                    {
                        if (scopedBudget-- <= 0)
                        {
                            conflicts.Add(IncompleteScopeReview(group.Key, items));
                            return conflicts;
                        }
                        if (numericKeys[i] == bucket.Key.Item1
                            && (directions[i] == 0 || bucket.Key.Item2 == 0 || directions[i] == bucket.Key.Item2)) continue;
                        var offset = bucket.Value.BinarySearch(i + 1);
                        if (offset < 0) offset = ~offset;
                        for (var k = offset; k < bucket.Value.Count; k++)
                        {
                            if (scopedBudget-- <= 0)
                            {
                                conflicts.Add(IncompleteScopeReview(group.Key, items));
                                return conflicts;
                            }
                            var j = bucket.Value[k];
                            if (!compared.Add(j)) continue;
                            var right = items[j];
                            if (factKeys[left.Id] == factKeys[right.Id]
                                || !KnowledgeEngineV2Semantics.ProductScopesOverlap(left, right)) continue;
                            if (AnswerFactsCompatible(left.Answer, right.Answer)
                                || KnowledgeEngineV2Semantics.AreConditionScopesProvablyDisjoint(left, right)) continue;
                            var ids = new[] { left.Id, right.Id }.OrderBy(x => x, StringComparer.Ordinal);
                            var key = "scope-review:" + string.Join("|", ids);
                            if (!seen.Add(key)) continue;
                            conflicts.Add(new KnowledgeV2Conflict { FactKey = key, Subject = left.Subject,
                                Predicate = left.Predicate, RequiresScopeReview = true,
                                Records = new List<KnowledgeV2Record> { left, right } });
                            if (seen.Count >= 200)
                            {
                                conflicts.Add(IncompleteScopeReview(group.Key, items));
                                return conflicts;
                            }
                        }
                    }
                }
            }
            return conflicts;
        }

        // Index explicit product/model atomic facts across record titles and
        // applicability signatures. Conflicts here are advisory scope reviews,
        // never permission to disable an entire record with unrelated facts.
        private static void AddAtomicScopeConflictReviews(List<KnowledgeV2Record> records,
            List<KnowledgeV2Conflict> conflicts, ref int budget,
            Dictionary<string, Dictionary<string, HashSet<string>>> cachedAtoms)
        {
            var index = new Dictionary<string, Dictionary<string, List<KnowledgeV2Record>>>(StringComparer.OrdinalIgnoreCase);
            var genericCrossKeys = new HashSet<string>(records.Where(r =>
                    KnowledgeEngineV2Semantics.NormalizeProductIds(r.ProductIds).Count == 0)
                .SelectMany(r => GetAtomicReviewFacts(r, cachedAtoms).Keys)
                .Where(k => k.StartsWith("cross-g:", StringComparison.Ordinal)), StringComparer.OrdinalIgnoreCase);
            foreach (var record in records.OrderBy(x => x.Id, StringComparer.Ordinal))
            foreach (var atom in GetAtomicReviewFacts(record, cachedAtoms))
            foreach (var value in atom.Value)
            {
                var indexKey = atom.Key;
                if (indexKey.StartsWith("cross-p:", StringComparison.Ordinal))
                {
                    indexKey = CrossScopeGenericKey(indexKey);
                    if (indexKey == null || !genericCrossKeys.Contains(indexKey)) continue;
                }
                if (budget-- <= 0)
                {
                    conflicts.Add(IncompleteScopeReview("atomic-index", records));
                    return;
                }
                Dictionary<string, List<KnowledgeV2Record>> values;
                if (!index.TryGetValue(indexKey, out values))
                    index[indexKey] = values = new Dictionary<string, List<KnowledgeV2Record>>(StringComparer.OrdinalIgnoreCase);
                List<KnowledgeV2Record> owners;
                if (!values.TryGetValue(value, out owners)) values[value] = owners = new List<KnowledgeV2Record>();
                owners.Add(record);
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in index.Where(x => x.Value.Count > 1))
            {
                // Same-title records are already handled by the original
                // conflict governance. Partition before enumerating pairs so
                // dense same-title groups do not consume the atomic budget.
                var values = entry.Value.Values.Select(list => list.GroupBy(r =>
                    KnowledgeEngineV2Semantics.Compact(r.Title) + "|" + string.Join(",", NumericTokens(r.Title)))
                    .ToList()).ToList();
                for (var i = 0; i < values.Count; i++)
                for (var j = i + 1; j < values.Count; j++)
                foreach (var leftGroup in values[i])
                foreach (var rightGroup in values[j])
                {
                    if (budget-- <= 0)
                    {
                        conflicts.Add(IncompleteScopeReview("atomic-conflicts", records));
                        return;
                    }
                    if (leftGroup.Key == rightGroup.Key) continue;
                    foreach (var left in leftGroup)
                    foreach (var right in rightGroup)
                    {
                    if (budget-- <= 0 || seen.Count >= 200)
                    {
                        conflicts.Add(IncompleteScopeReview("atomic-conflicts", records));
                        return;
                    }
                    if (left.Id == right.Id
                        || (entry.Key.StartsWith("cross-g:", StringComparison.Ordinal)
                            && (KnowledgeEngineV2Semantics.NormalizeProductIds(left.ProductIds).Count == 0)
                                == (KnowledgeEngineV2Semantics.NormalizeProductIds(right.ProductIds).Count == 0))
                        || !UnboundTopicCompatible(entry.Key, right, left, null)
                        || KnowledgeEngineV2Semantics.AreConditionScopesProvablyDisjoint(left, right)) continue;
                    var key = "atomic-scope-review:" + string.Join("|", new[] { left.Id, right.Id }.OrderBy(x => x, StringComparer.Ordinal));
                    if (!seen.Add(key)) continue;
                    conflicts.Add(new KnowledgeV2Conflict { FactKey = key, Subject = left.Subject,
                        Predicate = left.Predicate, RequiresScopeReview = true, AtomicIndexKey = entry.Key,
                        Records = new List<KnowledgeV2Record> { left, right } });
                    }
                }
            }
        }

        // Require exactly equal applicability; overlapping but different
        // scopes are visible for review, never batch rewritten.
        private static string AtomicConflictScope(KnowledgeV2Record record)
        {
            Func<IEnumerable<string>,string> list = items => string.Join("\u001e",
                (items ?? Enumerable.Empty<string>()).Select(x => (x ?? "").Trim().ToLowerInvariant())
                    .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal));
            return JsonConvert.SerializeObject(new[] {
                list(record.ProductIds), list(record.Conditions), list(record.RequiredContext), list(record.Exclusions), list(record.Entities),
                record.Subject ?? "", record.Intent ?? "", record.Predicate ?? "", record.Type ?? "", record.RiskLevel ?? ""
            });
        }

        internal static KnowledgeV2AtomicConflictPreview BuildAtomicConflictPreview(
            List<KnowledgeV2Record> records, string conflictKey)
        {
            var preview = new KnowledgeV2AtomicConflictPreview { ConflictKey = conflictKey,
                Fingerprint = KnowledgeEngineV2Repository.ComputeCloudSyncFingerprint(records),
                Reason = "冲突范围不同、事实不独立或检测预算不足，需单项人工审核。" };
            var conflicts = GetConflictsForRecords(records);
            var conflict = conflicts.FirstOrDefault(x => x.FactKey == conflictKey && !string.IsNullOrWhiteSpace(x.AtomicIndexKey));
            if (conflict == null || conflict.Records.Count != 2) return preview;
            // Surface a logical-equivalence proof to reviewers, but do not
            // broaden the exact-scope mutation gate or rewrite source conditions.
            if (AtomicConflictScope(conflict.Records[0]) != AtomicConflictScope(conflict.Records[1])
                && KnowledgeEngineV2Semantics.AreConditionScopesProvablyEquivalent(
                    conflict.Records[0], conflict.Records[1]))
                preview.Reason = "条件逻辑等价；原始适用范围或元数据仍有差异，需单项审核。";
            var indexKey = conflict.AtomicIndexKey;
            var cross = indexKey.StartsWith("cross-g:", StringComparison.Ordinal);
            var scopes = conflict.Records.Select(AtomicConflictScope).Distinct(StringComparer.Ordinal).ToList();
            var candidates = cross || scopes.Count != 1 ? conflict.Records : records.Where(r =>
                KnowledgeV2AuthorityPolicy.IsProductionApproved(r) && AtomicConflictScope(r) == scopes[0]
                && IndexableAtomicFacts(r).ContainsKey(indexKey)).Take(21).ToList();
            if (candidates.Count > 20) { preview.Reason = "同范围冲突超过20条，请缩小范围。"; candidates = conflict.Records; }
            var allIndependent = true;
            foreach (var record in candidates)
            {
                var atoms = KnowledgeEngineV2Repository.BuildAtomicFactRows(record, null, null);
                var indexed = IndexableAtomicFacts(record);
                // Resolve the exact raw typed atom from its index namespace.
                var matching = atoms.Where(atom =>
                {
                    var raw = atom.FactKey;
                    if (cross)
                    {
                        var parts = raw.Split('\u001f');
                        return parts.Length == 4 && parts[1].Length == 0
                            && indexKey.EndsWith("\u001f" + parts[2] + "\u001f" + parts[3], StringComparison.OrdinalIgnoreCase)
                            && indexed.Keys.Any(k => string.Equals(k, indexKey, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(CrossScopeGenericKey(k), indexKey, StringComparison.OrdinalIgnoreCase));
                    }
                    return string.Equals(raw, indexKey, StringComparison.OrdinalIgnoreCase)
                        || (indexKey.StartsWith("unbound:", StringComparison.Ordinal)
                            && indexKey.EndsWith(raw, StringComparison.OrdinalIgnoreCase));
                }).ToList();
                if (matching.Count != 1) allIndependent = false;
                foreach (var atom in matching)
                    preview.Items.Add(new KnowledgeV2AtomicConflictItem { KnowledgeId = record.Id, Title = record.Title,
                        AtomId = atom.Id, FactValue = atom.FactValue, EvidenceClause = atom.EvidenceClause,
                        ParentVersion = atom.ParentVersion, EvidenceReference = record.SourceId });
            }
            if (!cross && scopes.Count == 1 && allIndependent && candidates.Count <= 20
                && candidates.All(r => !KnowledgeEngineV2Semantics.IsHighRisk(r.Title + " " + r.Answer)
                    && !string.Equals(r.RiskLevel, "high", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(r.RiskLevel, "critical", StringComparison.OrdinalIgnoreCase))
                && preview.Items.Count == candidates.Count && preview.Items.Select(x => x.FactValue)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1
                && !conflicts.Any(x => x.ReviewIncomplete)
                && preview.Reason != "同范围冲突超过20条，请缩小范围。")
            {
                // Only permit values that can safely replace every other row.
                // The mutation path rechecks the selected value, versions and full corpus.
                preview.CanBatch = preview.Items.Any(winner => preview.Items.All(item =>
                {
                    if (item.FactValue == winner.FactValue) return true;
                    string answer;
                    var record = candidates.Single(x => x.Id == item.KnowledgeId);
                    return KnowledgeEngineV2Repository.TryBuildAtomicFactCorrection(record, item.AtomId, winner.FactValue, out answer);
                }));
                if (preview.CanBatch) preview.Reason = "仅统一当前同范围原子事实，保留所有其他事实。";
            }
            return preview;
        }

        private static Dictionary<string, HashSet<string>> GetAtomicReviewFacts(KnowledgeV2Record record,
            Dictionary<string, Dictionary<string, HashSet<string>>> cachedAtoms)
        {
            Dictionary<string, HashSet<string>> atoms;
            if (cachedAtoms != null && cachedAtoms.TryGetValue(record.Id, out atoms)) return atoms;
            return IndexableAtomicFacts(record);
        }

        private static void AddScopedConflictIndex(Dictionary<Tuple<string, int>, List<int>> index,
            Tuple<string, int> key, int ordinal)
        {
            List<int> bucket;
            if (!index.TryGetValue(key, out bucket)) index[key] = bucket = new List<int>();
            bucket.Add(ordinal);
        }

        private static KnowledgeV2Conflict IncompleteScopeReview(string key, List<KnowledgeV2Record> items)
        {
            return new KnowledgeV2Conflict { FactKey = "scope-budget-review:" + key,
                Subject = items[0].Subject, Predicate = items[0].Predicate,
                RequiresScopeReview = true, ReviewIncomplete = true, Records = items.Take(100).ToList() };
        }

        private static List<KnowledgeV2Record> FindConflictMembers(IEnumerable<KnowledgeV2Record> records,
            ref int budget, out bool incomplete)
        {
            incomplete = false;
            var groups = records.GroupBy(x => x.Answer ?? string.Empty, StringComparer.Ordinal)
                .Select(g => g.GroupBy(x => new
                {
                    Title = x.Title ?? string.Empty,
                    Aliases = string.Concat((x.Aliases ?? new List<string>()).Select(a =>
                        (a ?? string.Empty).Length + ":" + (a ?? string.Empty)))
                }).Select(v => v.ToList()).ToList()).ToList();
            var conflicting = new HashSet<KnowledgeV2Record>();
            // One contradictory witness proves membership; there is no need
            // to enumerate every edge of a dense contradiction graph.
            if (groups.Count < 2) return new List<KnowledgeV2Record>();
            for (var i = 0; i < groups.Count; i++)
            foreach (var left in groups[i])
            {
                if (conflicting.Contains(left[0])) continue;
                bool found = false;
                for (var j = 0; j < groups.Count && !found; j++)
                {
                    if (i == j) continue;
                    foreach (var right in groups[j])
                    {
                        if (budget-- <= 0)
                        {
                            incomplete = true;
                            return records.Where(conflicting.Contains).ToList();
                        }
                        if (!IsMeaningfulConflictPair(left[0], right[0])) continue;
                        conflicting.UnionWith(left);
                        conflicting.UnionWith(right);
                        found = true;
                        break;
                    }
                }
            }
            return records.Where(conflicting.Contains).ToList();
        }

        internal static bool TryResolveConflict(string seller, string expectedFingerprint, string factKey, string selectedId, bool asCandidate, string operationReceipt = null)
        {
            var records = KnowledgeEngineV2Repository.LoadAll(seller);
            if (string.IsNullOrWhiteSpace(expectedFingerprint) ||
                KnowledgeEngineV2Repository.ComputeCloudSyncFingerprint(records) != expectedFingerprint) return false;
            var conflict = GetConflictsForRecords(records).SingleOrDefault(x => x.FactKey == factKey);
            if (conflict != null && conflict.RequiresScopeReview) return false;
            var selected = conflict == null ? null : conflict.Records.FirstOrDefault(x => x.Id == selectedId);
            if (selected == null) return false;
            var conflicting = conflict.Records.Where(x => x.Id != selectedId && IsMeaningfulConflictPair(selected, x)).ToList();
            if (conflicting.Count == 0) return false;
            // A fact-key bucket can contain unrelated procedures or disjoint
            // conflicts. Preserve every record that does not contradict the selection.
            foreach (var record in conflicting)
            {
                record.Enabled = false;
                record.Status = asCandidate ? "candidate" : "disabled";
                if (asCandidate) record.Type = "learning_candidate";
                record.UpdatedAt = DateTime.Now;
            }
            // One CAS transaction for the entire group; never apply a partial resolution.
            return KnowledgeEngineV2Repository.TryReplaceAllIfUnchanged(seller, expectedFingerprint, records, null, operationReceipt);
        }

        public static KnowledgeV2Stats GetStats(string seller)
        {
            var snapshot = GetSnapshot(seller);
            var all = KnowledgeEngineV2Repository.LoadAll(seller)
                .Where(x => x != null && !string.Equals(x.Status, "deleted", StringComparison.OrdinalIgnoreCase))
                .Select(KnowledgeV2AuthorityPolicy.NormalizeForRead).ToList();
            return new KnowledgeV2Stats
            {
                Total = all.Count,
                BusinessFacts = all.Count(x => x.Type == "business_fact" || x.Type == "presale"),
                Procedures = all.Count(x => x.Type == "procedure"),
                SafetyRules = all.Count(x => x.Type == "safety_rule"),
                LearningCandidates = all.Count(KnowledgeV2AuthorityPolicy.IsCandidate),
                ProductBound = all.Count(x => x.ProductIds != null && x.ProductIds.Count > 0),
                Conflicts = GetConflicts(seller).Count,
                SnapshotBuiltAt = snapshot.BuiltAt,
                DatabasePath = KnowledgeEngineV2Repository.GetDatabasePath(seller)
            };
        }

        public static void Invalidate(string seller)
        {
            var shop = ResolveShop(seller);
            if (shop == null) return;
            using (EnterShopLock(BuildLocks, shop.ShopKey))
            {
                lock (SnapshotCacheGate)
                {
                    Snapshot ignored;
                    Snapshots.TryRemove(shop.ShopKey, out ignored);
                }
            }
        }

        public static void Warm(string seller) { GetSnapshot(seller); }

        public static void PromoteCandidate(string seller, string id)
        {
            var record = KnowledgeEngineV2Repository.LoadCommittedRecord(seller, id);
            if (record != null)
                TryPromoteCandidate(seller, id, KnowledgeEngineV2Repository.EditorRecordFingerprint(record));
        }

        internal static bool TryPromoteCandidate(string seller, string id, string expectedFingerprint,
            out string failureReason)
        {
            failureReason = string.Empty;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(expectedFingerprint))
            {
                failureReason = "缺少知识编号或记录版本";
                return false;
            }
            var record = KnowledgeEngineV2Repository.LoadCommittedRecord(seller, id);
            if (record == null || string.Equals(record.Status, "deleted", StringComparison.OrdinalIgnoreCase))
            {
                failureReason = "文本知识不存在或已删除";
                return false;
            }
            if (!string.Equals(record.Status, "candidate", StringComparison.OrdinalIgnoreCase)
                || !KnowledgeV2AuthorityPolicy.IsCandidate(record))
            {
                failureReason = "记录已不再处于待确认状态，可能已被其他操作处理";
                return false;
            }
            if (!string.Equals(KnowledgeEngineV2Repository.EditorRecordFingerprint(record), expectedFingerprint,
                StringComparison.Ordinal))
            {
                failureReason = "记录版本已变化，可能被其他设备修改；请刷新后重新审核";
                return false;
            }

            // Legacy compatibility entry point for clients that still submit a
            // single-record activation. Preserve original provenance, scope, conditions
            // and risk; lifecycle activation does not claim human verification.
            record.Enabled = true;
            KnowledgeV2AuthorityPolicy.Promote(record);
            return KnowledgeEngineV2Repository.TrySaveEditorRecord(seller, record, expectedFingerprint, "candidate-promotion:" + id, null, out failureReason);
        }

        internal static bool TryPromoteCandidate(string seller, string id, string expectedFingerprint)
        {
            string ignoredFailureReason;
            return TryPromoteCandidate(seller, id, expectedFingerprint, out ignoredFailureReason);
        }
    }
}