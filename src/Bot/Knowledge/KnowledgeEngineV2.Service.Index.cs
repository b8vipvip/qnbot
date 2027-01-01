using Bot.ChromeNs;
using Bot.ShopScope;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Text.RegularExpressions;

namespace Bot.Knowledge
{
    internal static partial class KnowledgeEngineV2Service
    {
        private sealed class RecordPredicateCacheEntry
        {
            public string Value;
        }

        // Published snapshot records are immutable; weak keys let replaced/evicted
        // records release their inferred predicate without a corpus-sized side cache.
        private static readonly ConditionalWeakTable<KnowledgeV2Record, RecordPredicateCacheEntry>
            RecordPredicateCache = new ConditionalWeakTable<KnowledgeV2Record, RecordPredicateCacheEntry>();

        private static Snapshot GetSnapshot(string seller)
        {
            var shop = ResolveShopRequired(seller);
            Snapshot existing;
            if (Snapshots.TryGetValue(shop.ShopKey, out existing) && existing != null
                    && existing.CorpusVersion == KnowledgeEngineV2Repository.GetCorpusVersion(seller))
                    return TouchSnapshot(existing);
            using (EnterShopLock(BuildLocks, shop.ShopKey))
            {
                if (Snapshots.TryGetValue(shop.ShopKey, out existing) && existing != null
                    && existing.CorpusVersion == KnowledgeEngineV2Repository.GetCorpusVersion(seller))
                    return TouchSnapshot(existing);
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    long version;
                    var records = KnowledgeEngineV2Repository.LoadSnapshotCorpus(seller, out version)
                        .Where(x => x != null)
                        .Select(KnowledgeV2AuthorityPolicy.NormalizeForRead)
                        .Where(x => x != null && x.Enabled
                            && !string.Equals(x.Status, "disabled", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(x.Status, "deleted", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    var snapshot = BuildSnapshot(shop.ShopKey, records);
                    snapshot.CorpusVersion = version;
                    if (!KnowledgeEngineV2Repository.TryPublishSnapshotAtVersion(
                        seller, version, () => PublishSnapshot(snapshot)))
                    {
                        Thread.Yield();
                        continue;
                    }
                    BotLib.Log.Info("Knowledge Engine V2内存索引已构建: shop=" + shop.ShopKey
                        + ", records=" + records.Count + ", builtAt=" + snapshot.BuiltAt.ToString("HH:mm:ss.fff")
                        + ", attempts=" + (attempt + 1));
                    return snapshot;
                }
                // Do not return the last stale generation when writes continuously
                // race a long cold build. Fail closed so the caller can retry.
                throw new InvalidOperationException("Knowledge V2语料在索引构建期间持续变化，已拒绝发布旧快照，请重试。");
            }
        }

        // Budget retained immutable snapshots, not the SQLite corpus. These
        // are conservative estimates, not a process-wide hard memory limit:
        // in-flight readers can temporarily retain an older generation.
        private const long SnapshotCacheBudgetBytes = 192L * 1024 * 1024;
        private const int SnapshotCacheMaxShops = 24;
        private static readonly object SnapshotCacheGate = new object();
        private static Timer SnapshotCacheTimer;
        private static long LastSnapshotCacheMetricsUtcTicks;

        internal sealed class SnapshotCacheMetrics
        {
            public int SnapshotCount;
            public int WorkingMemoryEntryCount;
            public int CloudSyncStateCount;
            public int CloudSyncBaselineRecordCount;
            public int FeedbackStoreCount;
            public int FeedbackAggregateCacheCount;
            public int FeedbackPendingReplyCount;
            public long EstimatedSnapshotBytes;
            public long EstimatedWorkingMemoryBytes;
            public long EstimatedSettingsBytes;
            public long EstimatedCloudSyncBaselineBytes;
            public long EstimatedTotalCacheBytes;
            public long ProcessPrivateBytes;
            public long ProcessWorkingSetBytes;
        }

        internal static SnapshotCacheMetrics GetSnapshotCacheMetrics()
        {
            var entries = Snapshots.ToArray();
            var workingEntries = Working.ToArray();
            var snapshotBytes = entries.Sum(x => Math.Max(0L, x.Value.EstimatedCacheBytes));
            var workingBytes = workingEntries.Sum(x => EstimateWorkingMemoryCacheBytes(x.Value));
            var settingsBytes = SettingsCache.Count * 256L;
            int cloudSyncStates, cloudSyncBaselineRecords;
            long cloudSyncBaselineBytes;
            KnowledgeV2CloudSyncService.GetKnowledgeV2CloudSyncCacheMetrics(
                out cloudSyncStates, out cloudSyncBaselineRecords, out cloudSyncBaselineBytes);
            int feedbackStores, feedbackAggregateCaches, feedbackPendingReplies;
            KnowledgeEngineV2FeedbackService.GetCacheMetrics(
                out feedbackStores, out feedbackAggregateCaches, out feedbackPendingReplies);
            using (var process = Process.GetCurrentProcess())
            {
                process.Refresh();
                return new SnapshotCacheMetrics
                {
                    SnapshotCount = entries.Length,
                    WorkingMemoryEntryCount = workingEntries.Length,
                    EstimatedSnapshotBytes = snapshotBytes,
                    EstimatedWorkingMemoryBytes = workingBytes,
                    EstimatedSettingsBytes = settingsBytes,
                    CloudSyncStateCount = cloudSyncStates,
                    CloudSyncBaselineRecordCount = cloudSyncBaselineRecords,
                    FeedbackStoreCount = feedbackStores,
                    FeedbackAggregateCacheCount = feedbackAggregateCaches,
                    FeedbackPendingReplyCount = feedbackPendingReplies,
                    EstimatedCloudSyncBaselineBytes = cloudSyncBaselineBytes,
                    EstimatedTotalCacheBytes = snapshotBytes + workingBytes + settingsBytes + cloudSyncBaselineBytes,
                    ProcessPrivateBytes = process.PrivateMemorySize64,
                    ProcessWorkingSetBytes = process.WorkingSet64
                };
            }
        }

        private static long EstimateWorkingMemoryCacheBytes(KnowledgeV2WorkingMemory memory)
        {
            if (memory == null) return 64L;
            lock (memory)
            {
                var facts = memory.FactStates ?? new List<KnowledgeV2ConversationFact>();
                var values = new List<string>
                {
                    memory.Seller, memory.Buyer, memory.Subject, memory.Predicate, memory.Intent
                };
                values.AddRange(memory.Entities ?? new List<string>());
                values.AddRange(memory.ObjectReferences ?? new List<string>());
                foreach (var fact in facts)
                {
                    if (fact == null) continue;
                    values.AddRange(new[] { fact.ProductId, fact.ObjectId, fact.CompositeObjectScope,
                        fact.Subject, fact.Predicate, fact.Unit, fact.TextValue, fact.Evidence });
                }
                var characters = values.Sum(x => (long)(x ?? "").Length);
                var entries = (memory.Entities == null ? 0 : memory.Entities.Count)
                    + (memory.ObjectReferences == null ? 0 : memory.ObjectReferences.Count) + facts.Count;
                // Include the per-buyer object, collection, dictionary entry and fact payload overhead.
                return 512L + 8L * characters + 192L * entries;
            }
        }

        private static void LogSnapshotCacheMetrics()
        {
            var now = DateTime.UtcNow.Ticks;
            var prior = Interlocked.Read(ref LastSnapshotCacheMetricsUtcTicks);
            if (now - prior < TimeSpan.FromMinutes(10).Ticks
                || Interlocked.CompareExchange(ref LastSnapshotCacheMetricsUtcTicks, now, prior) != prior) return;
            var metrics = GetSnapshotCacheMetrics();
            BotLib.Log.Info("Knowledge V2缓存实测：snapshotShops=" + metrics.SnapshotCount
                + ", workingMemoryEntries=" + metrics.WorkingMemoryEntryCount
                + ", estimatedSnapshotBytes=" + metrics.EstimatedSnapshotBytes
                + ", estimatedWorkingMemoryBytes=" + metrics.EstimatedWorkingMemoryBytes
                + ", estimatedSettingsBytes=" + metrics.EstimatedSettingsBytes
                + ", cloudSyncStates=" + metrics.CloudSyncStateCount
                + ", cloudSyncBaselineRecords=" + metrics.CloudSyncBaselineRecordCount
                + ", feedbackStores=" + metrics.FeedbackStoreCount
                + ", feedbackAggregateCaches=" + metrics.FeedbackAggregateCacheCount
                + ", feedbackPendingReplies=" + metrics.FeedbackPendingReplyCount
                + ", estimatedCloudSyncBaselineBytes=" + metrics.EstimatedCloudSyncBaselineBytes
                + ", estimatedTotalCacheBytes=" + metrics.EstimatedTotalCacheBytes
                + ", processPrivateBytes=" + metrics.ProcessPrivateBytes
                + ", processWorkingSetBytes=" + metrics.ProcessWorkingSetBytes);
        }

        private static bool IsEstimateIndexKey(string key)
        {
            return !string.IsNullOrWhiteSpace(key)
                && !string.Equals(key.Trim(), "general", StringComparison.OrdinalIgnoreCase);
        }

        private static long EstimateIndexKeyBytes(string first, string second)
        {
            long estimate = 0;
            if (IsEstimateIndexKey(first)) estimate += 112L + 8L * first.Length;
            if (IsEstimateIndexKey(second)
                && !string.Equals(first, second, StringComparison.OrdinalIgnoreCase))
                estimate += 112L + 8L * second.Length;
            return estimate;
        }

        private static long EstimateIndexKeyBytes(HashSet<string> keys)
        {
            if (keys == null || keys.Count == 0) return 0;
            long estimate = 0;
            foreach (var key in keys)
                if (IsEstimateIndexKey(key)) estimate += 112L + 8L * key.Length;
            return estimate;
        }

        private static long EstimateRecordCacheBytes(KnowledgeV2Record row)
        {
            if (row == null) return 64;
            HashSet<string> exactKeys, ngramKeys, entityKeys;
            CollectRecordIndexKeys(row, out exactKeys, out ngramKeys, out entityKeys);
            var atoms = KnowledgeV2AuthorityPolicy.IsProductionApproved(row)
                ? IndexableAtomicFacts(row)
                : null;
            return EstimateRecordCacheBytes(row, exactKeys, ngramKeys, entityKeys, atoms);
        }

        private static void AccumulateListCacheMetrics(
            List<string> values, ref long characters, ref long entries)
        {
            if (values == null) return;
            entries += values.Count;
            for (var i = 0; i < values.Count; i++)
                characters += (values[i] ?? string.Empty).Length;
        }

        private static long EstimateRecordCacheBytes(KnowledgeV2Record row,
            HashSet<string> exactKeys, HashSet<string> ngramKeys, HashSet<string> entityKeys,
            Dictionary<string, HashSet<string>> atoms)
        {
            if (row == null) return 64;
            long characters = (long)(row.Id ?? string.Empty).Length
                + (row.Title ?? string.Empty).Length
                + (row.Answer ?? string.Empty).Length
                + (row.ShortAnswer ?? string.Empty).Length
                + (row.Subject ?? string.Empty).Length
                + (row.Intent ?? string.Empty).Length
                + (row.Predicate ?? string.Empty).Length
                + (row.Type ?? string.Empty).Length
                + (row.RiskLevel ?? string.Empty).Length
                + (row.SourceId ?? string.Empty).Length
                + (row.SourceType ?? string.Empty).Length
                + (row.Status ?? string.Empty).Length;
            long entries = 0;
            AccumulateListCacheMetrics(row.Entities, ref characters, ref entries);
            AccumulateListCacheMetrics(row.Aliases, ref characters, ref entries);
            AccumulateListCacheMetrics(row.Conditions, ref characters, ref entries);
            AccumulateListCacheMetrics(row.Exclusions, ref characters, ref entries);
            AccumulateListCacheMetrics(row.RequiredContext, ref characters, ref entries);
            AccumulateListCacheMetrics(row.ProductIds, ref characters, ref entries);
            AccumulateListCacheMetrics(row.EvidenceImageKnowledgeIds, ref characters, ref entries);
            AccumulateListCacheMetrics(row.EvidenceImageMessageRefs, ref characters, ref entries);
            AccumulateListCacheMetrics(row.EvidenceOrderRefs, ref characters, ref entries);
            var estimate = 2048L + 8L * characters + 160L * entries;

            // BuildSnapshot supplies the exact key sets and atomic facts it already
            // computed while publishing indexes. Incremental callers use the one-arg
            // overload above, so both paths retain the same conservative accounting.
            estimate += EstimateIndexKeyBytes(row.Intent, row.Predicate);
            estimate += EstimateIndexKeyBytes(entityKeys);
            estimate += EstimateIndexKeyBytes(exactKeys);
            estimate += EstimateIndexKeyBytes(ngramKeys);

            if (atoms != null)
            {
                estimate += 192L + 128L * atoms.Count;
                foreach (var atom in atoms)
                {
                    var values = atom.Value;
                    estimate += 8L * (atom.Key ?? string.Empty).Length + 64L * (values == null ? 0 : values.Count);
                    if (values == null) continue;
                    foreach (var value in values)
                        estimate += 8L * (value ?? string.Empty).Length;
                }
            }
            return estimate;
        }

        private static void CollectRecordIndexKeys(KnowledgeV2Record row,
            out HashSet<string> exactKeys, out HashSet<string> ngramKeys, out HashSet<string> entityKeys)
        {
            exactKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ngramKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            entityKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ngramSeen = new HashSet<string>(StringComparer.Ordinal);
            var ngramOrdered = new List<string>();
            CollectRecordIndexKeys(row, exactKeys, ngramKeys, entityKeys, ngramSeen, ngramOrdered);
        }

        private static void CollectRecordIndexKeys(KnowledgeV2Record row,
            HashSet<string> exactKeys, HashSet<string> ngramKeys, HashSet<string> entityKeys)
        {
            var ngramSeen = new HashSet<string>(StringComparer.Ordinal);
            var ngramOrdered = new List<string>();
            CollectRecordIndexKeys(row, exactKeys, ngramKeys, entityKeys, ngramSeen, ngramOrdered);
        }

        private static void CollectRecordIndexKeys(KnowledgeV2Record row,
            HashSet<string> exactKeys, HashSet<string> ngramKeys, HashSet<string> entityKeys,
            HashSet<string> ngramSeen, List<string> ngramOrdered)
        {
            exactKeys.Clear();
            ngramKeys.Clear();
            entityKeys.Clear();
            ngramSeen.Clear();
            ngramOrdered.Clear();
            if (row == null) return;

            // Entity/product tokens have their own index. Do not also insert an
            // entity-only alias such as "电视", "会员" or "账号" into the exact-question
            // and n-gram indexes: those broad tokens flood recall and are not buyer FAQs.
            foreach (var entity in RecordEntities(row))
            {
                var key = KnowledgeEngineV2Semantics.Compact(entity);
                if (key.Length > 0) entityKeys.Add(key);
            }
            if (row.Aliases != null)
                foreach (var alias in row.Aliases)
                {
                    var aliasKey = KnowledgeEngineV2Semantics.Compact(alias);
                    if (aliasKey.Length > 0 && entityKeys.Contains(aliasKey)) continue;
                    AddRecordTextIndexKeys(alias, exactKeys, ngramKeys, ngramSeen, ngramOrdered);
                }
            AddRecordTextIndexKeys(row.Title, exactKeys, ngramKeys, ngramSeen, ngramOrdered);
        }

        private static int CountNormalizedProductIdsUpToTwo(IEnumerable<string> values)
        {
            if (values == null) return 0;
            string first = null;
            var count = 0;
            foreach (var value in values)
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                var normalized = value.Trim();
                if (normalized.StartsWith("product:", StringComparison.OrdinalIgnoreCase))
                    normalized = normalized.Substring("product:".Length).Trim();
                normalized = KnowledgeEngineV2Semantics.Compact(normalized);
                if (normalized.Length == 0) continue;
                if (count == 0)
                {
                    first = normalized;
                    count = 1;
                }
                else if (!string.Equals(first, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    // BuildSnapshot only needs to distinguish zero, one, or
                    // multiple products; stop once the third state is proven.
                    return 2;
                }
            }
            return count;
        }

        private static Snapshot TouchSnapshot(Snapshot snapshot)
        {
            Interlocked.Exchange(ref snapshot.LastAccessUtcTicks, DateTime.UtcNow.Ticks);
            return snapshot;
        }

        private static void PublishSnapshot(Snapshot snapshot)
        {
            lock (SnapshotCacheGate)
            {
                TouchSnapshot(snapshot);
                Snapshots[snapshot.ShopKey] = snapshot;
                TrimSnapshotCacheCore(snapshot.ShopKey, DateTime.UtcNow.Ticks, SnapshotCacheBudgetBytes,
                    SnapshotCacheMaxShops, TimeSpan.FromMinutes(30).Ticks);
            }
            EnsureSnapshotCacheTimer();
        }

        private static void EnsureSnapshotCacheTimer()
        {
            lock (SnapshotCacheGate)
            {
                if (SnapshotCacheTimer != null) return;
                SnapshotCacheTimer = new Timer(_ =>
                {
                    try
                    {
                        lock (SnapshotCacheGate)
                            TrimSnapshotCacheCore(null, DateTime.UtcNow.Ticks, SnapshotCacheBudgetBytes,
                                SnapshotCacheMaxShops, TimeSpan.FromMinutes(30).Ticks);
                        TrimExpiredSettingsCache(DateTime.Now);
                        LogSnapshotCacheMetrics();
                    }
                    catch (Exception ex)
                    {
                        BotLib.Log.ErrorWithMaxCount("Knowledge V2索引/设置缓存回收失败：" + ex.GetType().Name, 10);
                    }
                }, null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));
            }
        }

        private static void TrimExpiredSettingsCache(DateTime now)
        {
            foreach (var pair in SettingsCache.ToArray())
            {
                if (pair.Value != null && pair.Value.ExpiresAt >= now) continue;
                ((ICollection<KeyValuePair<string, RuntimeSettings>>)SettingsCache).Remove(pair);
            }
        }

        // No per-shop lock is acquired here: publishers take the build lock
        // before this cache gate. Eviction never mutates a published snapshot.
        // Exact reference removal prevents a stale sweep deleting a newer one.
        private static void TrimSnapshotCacheCore(string protectedShop, long now, long budget, int maxShops, long idleTicks)
        {
            var entries = Snapshots.ToArray();
            var bytes = entries.Sum(x => x.Value.EstimatedCacheBytes);
            var count = entries.Length;
            foreach (var pair in entries.OrderBy(x => Interlocked.Read(ref x.Value.LastAccessUtcTicks))
                         .ThenBy(x => x.Key, StringComparer.Ordinal))
            {
                if (pair.Key == protectedShop) continue;
                var last = Interlocked.Read(ref pair.Value.LastAccessUtcTicks);
                if (count <= maxShops && bytes <= budget && now - last < idleTicks) continue;
                if (((ICollection<KeyValuePair<string,Snapshot>>)Snapshots).Remove(pair))
                {
                    bytes -= pair.Value.EstimatedCacheBytes;
                    count--;
                    // Working memory is shop-scoped conversational state. Once
                    // its idle index is evicted, discard it too so dormant shops
                    // cannot retain unbounded buyer histories.
                    RemoveWorkingMemoryForShop(pair.Key);
                    RuntimeSettings ignoredSettings;
                    SettingsCache.TryRemove(pair.Key, out ignoredSettings);
                }
            }
        }

        // Working is keyed by a length-prefixed shop/seller/buyer tuple, not by ShopKey.
        // Remove every exact-shop buyer entry when its idle snapshot is evicted.
        private static void RemoveWorkingMemoryForShop(string shopKey)
        {
            var shop = (shopKey ?? string.Empty).Trim();
            if (shop.Length == 0) return;
            var prefix = shop.Length + ":" + shop;
            foreach (var pair in Working.ToArray())
            {
                if (!pair.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                // Conditional key/value removal cannot delete a newer entry that
                // was recreated for the same buyer while this eviction was running.
                ((ICollection<KeyValuePair<string,KnowledgeV2WorkingMemory>>)Working).Remove(pair);
            }
        }

        private static void AddRecordTextIndexKeys(string text, HashSet<string> exactKeys,
            HashSet<string> ngramKeys, HashSet<string> ngramSeen, List<string> ngramOrdered)
        {
            var exact = KnowledgeEngineV2Semantics.Compact(text);
            if (exact.Length >= 2 && !string.Equals(exact, "general", StringComparison.OrdinalIgnoreCase))
                exactKeys.Add(exact);
            KnowledgeEngineV2Semantics.AddRecallNgramsFromCompact(
                exact, 2, 24, ngramKeys, ngramSeen, ngramOrdered);
        }

        private static Snapshot BuildSnapshot(string shopKey, List<KnowledgeV2Record> records)
{
            var snapshot = new Snapshot
            {
                ShopKey = shopKey,
                BuiltAt = DateTime.Now,
                Records = records ?? new List<KnowledgeV2Record>(),
                Exact = NewIndex(),
                Intent = NewIndex(),
                Predicate = NewIndex(),
                Entity = NewIndex(),
                Ngram = NewIndex(),
                UnscopedProductRecords = new HashSet<int>(),
                AtomicFactOwners = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase)
            };
            // Reuse per-record scratch sets while building a cold snapshot. The
            // indexed keys themselves are immutable strings copied into snapshot
            // dictionaries before the sets are cleared for the next row.
            var exactKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ngramKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entityKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ngramSeen = new HashSet<string>(StringComparer.Ordinal);
            var ngramOrdered = new List<string>();
            for (var i = 0; i < snapshot.Records.Count; i++)
            {
                var record = snapshot.Records[i];
                CollectRecordIndexKeys(record, exactKeys, ngramKeys, entityKeys, ngramSeen, ngramOrdered);
                var productCount = CountNormalizedProductIdsUpToTwo(record.ProductIds);
                var approved = KnowledgeV2AuthorityPolicy.IsProductionApproved(record);
                var atoms = approved ? IndexableAtomicFacts(record, productCount) : null;

                snapshot.EstimatedCacheBytes += EstimateRecordCacheBytes(
                    record, exactKeys, ngramKeys, entityKeys, atoms);
                if (productCount == 0)
                {
                    snapshot.UnscopedProductRecords.Add(i);
                    snapshot.EstimatedCacheBytes += 4L;
                }
                if (!IsIndexableRecord(record)) snapshot.InactiveCount++;
                IndexAtomicFacts(snapshot, record, i, false, atoms);
                Add(snapshot.Intent, RecordIntentForMatching(record), i);
                Add(snapshot.Predicate, RecordPredicateForMatching(record), i);
                foreach (var entity in entityKeys) Add(snapshot.Entity, entity, i);
                foreach (var exact in exactKeys) Add(snapshot.Exact, exact, i);
                foreach (var gram in ngramKeys) Add(snapshot.Ngram, gram, i);
            }
            return snapshot;
        }

        private static void IndexAtomicFacts(Snapshot snapshot, KnowledgeV2Record record, int ordinal, bool incremental)
        {
            IndexAtomicFacts(snapshot, record, ordinal, incremental, null);
        }

        private static void IndexAtomicFacts(Snapshot snapshot, KnowledgeV2Record record, int ordinal,
            bool incremental, Dictionary<string, HashSet<string>> atoms)
        {
            if (snapshot == null || record == null || string.IsNullOrWhiteSpace(record.Id)) return;
            if (atoms == null)
            {
                if (!KnowledgeV2AuthorityPolicy.IsProductionApproved(record)) return;
                atoms = IndexableAtomicFacts(record);
            }
            foreach (var key in atoms.Keys)
            {
                if (incremental) AddIncremental(snapshot, AtomicFactOwnersIndexMask, key, ordinal);
                else Add(snapshot.AtomicFactOwners, key, ordinal);
            }
        }

        // Unbound knowledge is not a single shop-wide price or capability.
        // Give each unbound atom a topic namespace derived from exact verified
        // titles/aliases and, when available, a specific structured subject.
        private static IEnumerable<string> AtomicTopics(string title, IEnumerable<string> aliases,
            string subject, string predicate)
        {
            foreach (var text in new[] { title }.Concat(aliases ?? Enumerable.Empty<string>()))
            {
                var normalized = KnowledgeEngineV2Semantics.Compact(text);
                if (normalized.Length >= 4)
                    yield return "q:" + normalized + "|" + string.Join(",", NumericTokens(text));
            }
            var key = KnowledgeEngineV2Semantics.Compact(subject);
            var kind = KnowledgeEngineV2Semantics.NormalizePredicate(predicate);
            if (key.Length >= 2 && key.Length <= 48 && kind != "general"
                && !Regex.IsMatch(key, @"^(?:商品|产品|服务|设备|东西|价格|金额|数量|问题|通用|其他|general)$"))
                yield return "s:" + key + "|" + kind;
        }

        private static Dictionary<string, HashSet<string>> ScopeUnboundAtoms(
            Dictionary<string, HashSet<string>> atoms, IEnumerable<string> topics)
        {
            var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var keys = topics.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var atom in atoms)
            {
                var parts = atom.Key.Split('\u001f');
                if (parts.Length != 4) continue;
                if (parts[0].Length != 0 || parts[1].Length != 0) result[atom.Key] = atom.Value;
                else foreach (var topic in keys)
                    result["unbound:" + topic + atom.Key] = atom.Value;
            }
            return result;
        }

        // A general rule overlaps a product-specific rule only when the
        // verified wording (minus an explicit product label) names the same
        // business topic. Never infer a common price from just the atom kind.
        private static IEnumerable<string> CrossScopeTopics(string title, IEnumerable<string> aliases)
        {
            foreach (var text in new[] { title }.Concat(aliases ?? Enumerable.Empty<string>()))
            {
                var stripped = Regex.Replace(text ?? "",
                    @"(?i)(?:(?:商品|产品|宝贝)\s*(?:ID|编号|编码)|(?:product|item|goods)[_\s-]?id)\s*[:：=#]?\s*\d{8,20}", "");
                var key = KnowledgeEngineV2Semantics.Compact(stripped);
                if (key.Length >= 4)
                    yield return key + "|" + string.Join(",", NumericTokens(stripped));
            }
        }

        private static void AddCrossScopeAtoms(Dictionary<string, HashSet<string>> target,
            Dictionary<string, HashSet<string>> atoms, IEnumerable<string> topics)
        {
            var keys = topics.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var atom in atoms)
            {
                var parts = atom.Key.Split('\u001f');
                if (parts.Length != 4 || parts[1].Length != 0) continue;
                foreach (var topic in keys)
                {
                    var suffix = topic + "\u001f" + parts[2] + "\u001f" + parts[3];
                    var key = parts[0].Length == 0 ? "cross-g:" + suffix
                        : "cross-p:" + parts[0] + "\u001f" + suffix;
                    target[key] = atom.Value;
                }
            }
        }

        private static string CrossScopeGenericKey(string key)
        {
            if (!key.StartsWith("cross-p:", StringComparison.Ordinal)) return null;
            var separator = key.IndexOf('\u001f');
            return separator < 0 ? null : "cross-g:" + key.Substring(separator + 1);
        }

        private static Dictionary<string, HashSet<string>> IndexableAtomicFacts(KnowledgeV2Record record)
        {
            var productCount = record == null ? 0
                : KnowledgeEngineV2Semantics.NormalizeProductIds(record.ProductIds).Count;
            return IndexableAtomicFacts(record, productCount);
        }

        private static Dictionary<string, HashSet<string>> IndexableAtomicFacts(KnowledgeV2Record record, int productCount)
        {
            var raw = PreSendAnswerValidator.ComparableRecordFactAtoms(record, false);
            // Most knowledge records do not contain a production-comparable fact.
            // In that common case there is nothing to scope or cross-index; return
            // the empty atom map directly instead of allocating topic sets and
            // traversing aliases for every row during a cold 50k-record rebuild.
            if (raw.Count == 0) return raw;
            var result = ScopeUnboundAtoms(raw, AtomicTopics(record.Title, record.Aliases, record.Subject, record.Predicate));
            // Do not synthesize a product owner for explicitly multi-product or
            // model-scoped facts. Their existing scoped index remains authoritative.
            if (productCount <= 1)
                AddCrossScopeAtoms(result, raw, CrossScopeTopics(record.Title, record.Aliases));
            return result;
        }

        private static bool UnboundTopicCompatible(string key, KnowledgeV2Record record, KnowledgeV2Record selected,
            KnowledgeV2Query query)
        {
            if (!key.StartsWith("unbound:s:", StringComparison.Ordinal)) return true;
            // A broad parser label alone never establishes shared business
            // identity. Require a close wording witness with identical numbers.
            var left = selected == null ? new[] { query.Original }
                : new[] { selected.Title }.Concat(selected.Aliases ?? new List<string>());
            return left.Any(a => new[] { record.Title }.Concat(record.Aliases ?? new List<string>())
                .Any(b => SameAnswerNumbers(a, b) && KnowledgeEngineV2Semantics.TextSimilarity(a, b) >= 0.86));
        }

        // Check the full applicable atom bucket, not just ranked/visible matches.
        // A conflict or an exhausted bucket is not a safe auto-send decision.
        private static bool HasApplicableAtomicConflict(Snapshot snapshot, KnowledgeV2Query query,
            string answer, KnowledgeV2Record selected, string seller,
            string approvedV2ContextEvidence = null)
        {
            if (snapshot == null || query == null || string.IsNullOrWhiteSpace(answer)) return false;
            if (query.ProductEvidenceConflict || query.ObjectEvidenceConflict) return true;
            var products = (query.Entities ?? new List<string>()).Where(KnowledgeEngineV2Semantics.IsProductEntity)
                .Select(x => x.Substring("product:".Length)).ToList();
            var question = (query.Original ?? "") + " " + string.Join(" ", query.ObjectReferences ?? new List<string>());
            Dictionary<string, HashSet<string>> claims;
            if (selected != null && KnowledgeV2AuthorityPolicy.IsProductionApproved(selected))
            {
                // Compute only the selected record's atom map on demand. Keeping
                // this duplicate graph in every hot snapshot costs O(corpus atoms)
                // memory and forces a full dictionary copy on each incremental edit.
                claims = IndexableAtomicFacts(selected);
            }
            else
            {
                var raw = PreSendAnswerValidator.ComparableFactAtoms(question, answer, products, false);
                claims = ScopeUnboundAtoms(raw, AtomicTopics(query.Original, null, query.Subject, query.Predicate));
                if (products.Count == 1) AddCrossScopeAtoms(claims, raw, CrossScopeTopics(query.Original, null));
            }
            var budget = 512;
            foreach (var claim in claims)
            {
                if (claim.Value.Count > 1) return true;
                var lookupKey = claim.Key;
                if (claim.Key.StartsWith("cross-p:", StringComparison.Ordinal))
                {
                    // A product assertion may be contradicted by a general rule.
                    lookupKey = CrossScopeGenericKey(claim.Key);
                }
                else if (claim.Key.StartsWith("cross-g:", StringComparison.Ordinal))
                {
                    // With no verified product identity, do not borrow a
                    // specific product's rule to contradict a generic answer.
                    if (products.Count != 1) continue;
                    lookupKey = "cross-p:" + products[0] + "\u001f" + claim.Key.Substring("cross-g:".Length);
                }
                if (lookupKey == null) continue;
                HashSet<int> ordinals;
                if (!snapshot.AtomicFactOwners.TryGetValue(lookupKey, out ordinals)) continue;
                foreach (var ordinal in ordinals)
                {
                    var record = snapshot.Records[ordinal];
                    var queryPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(query.Predicate);
                    if (!string.Equals(queryPredicate, "general", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(RecordPredicateForMatching(record), queryPredicate, StringComparison.OrdinalIgnoreCase))
                        continue;
                    // Duplicate aliases can share an atom bucket. The bounded
                    // check still fails closed on a genuinely dense conflict set.
                    if (--budget < 0) return true;
                    HashSet<string> values;
                    var atoms = record == null || !KnowledgeV2AuthorityPolicy.IsProductionApproved(record)
                        ? null : IndexableAtomicFacts(record);
                    if (atoms == null || !atoms.TryGetValue(lookupKey, out values)
                        || values.All(claim.Value.Contains)) continue;
                    string reason;
                    if (!KnowledgeEngineV2Semantics.IsApplicableForConflict(record, query, out reason)
                        || !UnboundTopicCompatible(claim.Key, record, selected, query)) continue;
                    if (selected != null && KnowledgeEngineV2Semantics.AreConditionScopesProvablyDisjoint(selected, record))
                        continue;
                    if (!string.IsNullOrWhiteSpace(seller)
                        && ShopReceptionPolicy.IsQuarantined(seller, record.Id, record.Title, record.Answer)) continue;
                    if (!string.IsNullOrWhiteSpace(approvedV2ContextEvidence)
                        && PreSendAnswerValidator.IsConditionallyResolvedCapabilityConflict(
                            question, answer, approvedV2ContextEvidence, record))
                        continue;
                    return true;
                }
            }
            return false;
        }

        internal static bool HasCurrentAtomicAnswerConflict(
            string seller, string question, string answer, KnowledgeV2Decision decision,
            string approvedV2ContextEvidence = null)
        {
            if (string.IsNullOrWhiteSpace(seller) || string.IsNullOrWhiteSpace(answer)) return false;
            var query = decision != null && decision.Query != null
                ? decision.Query : KnowledgeEngineV2Semantics.Parse(question, null);
            var snapshot = GetSnapshot(seller);
            if (decision != null && !string.IsNullOrWhiteSpace(decision.SnapshotGeneration)
                && decision.SnapshotGeneration != snapshot.Generation) return true;
            return HasApplicableAtomicConflict(
                snapshot, query, answer, null, seller, approvedV2ContextEvidence);
        }

        private static string RecordSemanticText(KnowledgeV2Record record)
        {
            if (record == null) return string.Empty;
            // Entity scope must come only from the question/title and its aliases.
            // Answer text can mention unrelated devices, models or products and must
            // never broaden the record's inferred subject scope.
            return string.Join(" ", new[] { record.Title }
                .Concat(record.Aliases ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x)));
        }

        private static string InferRecordSemanticValue(
            string title, IEnumerable<string> aliases, string answer, Func<string, string> classifier)
        {
            if (classifier == null) return "general";
            var primary = classifier(title ?? string.Empty);
            if (!string.Equals(primary, "general", StringComparison.OrdinalIgnoreCase))
                return primary;
            var candidates = (aliases ?? Enumerable.Empty<string>())
                .Concat(new[] { answer })
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => classifier(x))
                .Where(x => !string.IsNullOrWhiteSpace(x)
                    && !string.Equals(x, "general", StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(x => x.Count())
                .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            return candidates == null ? "general" : candidates.Key;
        }

        private static string RecordIntentForMatching(KnowledgeV2Record record)
        {
            if (record == null) return "general";
            var stored = KnowledgeEngineV2Semantics.NormalizeIntent(record.Intent);
            if (!string.Equals(stored, "general", StringComparison.OrdinalIgnoreCase)) return stored;
            return InferRecordSemanticValue(record.Title, record.Aliases, record.Answer, KnowledgeEngineV2Semantics.DetectIntent);
        }

        private static string RecordPredicateForMatching(KnowledgeV2Record record)
        {
            if (record == null) return "general";
            return RecordPredicateCache.GetValue(record, ComputeRecordPredicateForMatching).Value;
        }

        private static RecordPredicateCacheEntry ComputeRecordPredicateForMatching(KnowledgeV2Record record)
        {
            var stored = KnowledgeEngineV2Semantics.NormalizePredicate(record.Predicate);
            if (!string.Equals(stored, "general", StringComparison.OrdinalIgnoreCase))
            {
                // Legacy edition questions were sometimes stored as device_support.
                // Reclassify only that narrow case; all other explicit predicates take
                // the O(1) stored-value path without running semantic regexes.
                if (string.Equals(stored, "device_support", StringComparison.OrdinalIgnoreCase)
                    && KnowledgeEngineV2Semantics.IsProductVariantQuestion(record.Title))
                    stored = "product_variant";
                return new RecordPredicateCacheEntry { Value = stored };
            }

            return new RecordPredicateCacheEntry
            {
                Value = InferRecordSemanticValue(
                    record.Title, record.Aliases, record.Answer, KnowledgeEngineV2Semantics.DetectPredicate)
            };
        }

        private static IEnumerable<string> RecordEntities(KnowledgeV2Record record)
        {
            if (record == null) return Enumerable.Empty<string>();
            var entities = (record.Entities ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToList();
            // Older imports often left Entities empty. Infer only when there is no
            // explicit domain entity, so we do not silently broaden a curated scope.
            if (!entities.Any(x => !KnowledgeEngineV2Semantics.IsProductEntity(x)))
                entities.AddRange(KnowledgeEngineV2Semantics.ExtractEntities(RecordSemanticText(record)));
            var products = (record.ProductIds ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x =>
                {
                    var value = x.Trim();
                    if (value.StartsWith("product:", StringComparison.OrdinalIgnoreCase))
                        value = value.Substring("product:".Length).Trim();
                    return value.Length == 0 ? string.Empty : "product:" + value;
                });
            return entities.Concat(products)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static HashSet<int> BuildProductScopeCandidates(Snapshot snapshot, KnowledgeV2Query query)
        {
            if (snapshot == null || query == null || query.ProductEvidenceConflict || query.ProductReferenceOverflow)
                return null;
            var productIds = KnowledgeEngineV2Semantics.NormalizeProductIds(
                (query.Entities ?? new List<string>()).Where(x =>
                    !string.IsNullOrWhiteSpace(x)
                    && x.StartsWith("product:", StringComparison.OrdinalIgnoreCase)));
            if (productIds.Count == 0) return null;

            HashSet<int> candidates = null;
            foreach (var productId in productIds)
            {
                HashSet<int> ids;
                var key = KnowledgeEngineV2Semantics.Compact("product:" + productId);
                if (!snapshot.Entity.TryGetValue(key, out ids) || ids == null)
                    return new HashSet<int>();
                if (candidates == null) candidates = new HashSet<int>(ids);
                else candidates.IntersectWith(ids);
                if (candidates.Count == 0) break;
            }
            if (candidates == null) candidates = new HashSet<int>();
            // IsApplicable permits unscoped knowledge for one product, but rejects
            // it for multi-product questions. Keep that exact rule in the candidate set.
            if (productIds.Count == 1 && snapshot.UnscopedProductRecords != null)
                candidates.UnionWith(snapshot.UnscopedProductRecords);
            return candidates;
        }

        private static HashSet<int> IntersectCandidates(HashSet<int> source, HashSet<int> scope)
        {
            if (source == null || scope == null) return source;
            var result = new HashSet<int>();
            var smaller = source.Count <= scope.Count ? source : scope;
            foreach (var id in smaller)
                if (source.Contains(id) && scope.Contains(id)) result.Add(id);
            return result;
        }

        private static void AddFromIndexScoped(Dictionary<string, HashSet<int>> index, string key,
            HashSet<int> target, HashSet<int> scope)
        {
            if (scope == null)
            {
                AddFromIndex(index, key, target);
                return;
            }
            key = (key ?? string.Empty).Trim();
            if (key.Length == 0 || key == "general" || scope.Count == 0) return;
            HashSet<int> ids;
            if (!index.TryGetValue(key, out ids) || ids == null || ids.Count == 0) return;
            var smaller = scope.Count <= ids.Count ? scope : ids;
            foreach (var id in smaller)
                if (scope.Contains(id) && ids.Contains(id)) target.Add(id);
        }

        private static HashSet<int> Recall(string seller, Snapshot snapshot, KnowledgeV2Query query)
        {
            var result = new HashSet<int>();
            // Strong product scope is applied before touching broad intent,
            // predicate, entity, exact, and n-gram postings. This prevents a
            // common title bucket from forcing a full-corpus wrong-product scan.
            var productScope = BuildProductScopeCandidates(snapshot, query);
            var exact = new HashSet<int>();
            HashSet<int> indexedExact;
            if (snapshot.Exact.TryGetValue(query.Normalized, out indexedExact))
                exact.UnionWith(IntersectCandidates(indexedExact, productScope));

            // Context expansion is useful for applicability, but it must not erase
            // an exact alias from the buyer's actual message. For explicit-intent
            // questions (e.g. "多少钱"), retain that buyer-authored exact bucket too.
            var buyerOriginal = GetBuyerAuthoredQuestion(query, query.Original).Trim();
            if (buyerOriginal.Length > 0
                && buyerOriginal.IndexOfAny(new[] { '\r', '\n' }) < 0
                && KnowledgeEngineV2Semantics.HasExplicitSemanticFrame(buyerOriginal))
            {
                var buyerExactKey = KnowledgeEngineV2Semantics.Compact(buyerOriginal);
                if (buyerExactKey.Length >= 2
                    && !string.Equals(buyerExactKey, query.Normalized, StringComparison.Ordinal)
                    && snapshot.Exact.TryGetValue(buyerExactKey, out indexedExact))
                    exact.UnionWith(IntersectCandidates(indexedExact, productScope));
            }
            result.UnionWith(exact);
            var hasResolvedContext = HasResolvedContextScope(query);
            // Do not load the corpus-wide "general" buckets for an unresolved
            // contextual fragment. Keep useful typed intent/predicate candidates
            // (such as a contextual price follow-up), but avoid broad fallback scans.
            if (!query.ContextDependent || !string.Equals(query.Predicate, "general", StringComparison.OrdinalIgnoreCase))
                AddFromIndexScoped(snapshot.Predicate, query.Predicate, result, productScope);
            if (!query.ContextDependent || !string.Equals(query.Intent, "general", StringComparison.OrdinalIgnoreCase))
                AddFromIndexScoped(snapshot.Intent, query.Intent, result, productScope);
            // A context-dependent fragment without a uniquely resolved prior
            // product/object must not fan out across every record sharing a generic
            // entity (for example "电视" or "K歌用"). Keep entity recall for complete
            // standalone questions or when Working Memory supplies a verified scope.
            if (!query.ContextDependent || hasResolvedContext)
                foreach (var entity in query.Entities ?? new List<string>())
                    AddFromIndexScoped(snapshot.Entity, KnowledgeEngineV2Semantics.Compact(entity), result, productScope);

            var gramVotes = new Dictionary<int, int>();
            if (!query.ContextDependent || hasResolvedContext)
                foreach (var gram in KnowledgeEngineV2Semantics.RecallNgrams(query.Normalized, 2, 24))
                {
                    HashSet<int> ids;
                    if (!snapshot.Ngram.TryGetValue(gram, out ids)) continue;
                    if (productScope == null)
                    {
                        foreach (var id in ids)
                        {
                            int count;
                            gramVotes[id] = gramVotes.TryGetValue(id, out count) ? count + 1 : 1;
                        }
                    }
                    else
                    {
                        var smaller = productScope.Count <= ids.Count ? productScope : ids;
                        foreach (var id in smaller)
                        {
                            if (!productScope.Contains(id) || !ids.Contains(id)) continue;
                            int count;
                            gramVotes[id] = gramVotes.TryGetValue(id, out count) ? count + 1 : 1;
                        }
                    }
                }
            // Do not consume the lexical budget with wrong-product results
            // before checking applicability. Retain votes for final tie-breaking.
            foreach (var item in gramVotes) result.Add(item.Key);
            // Hydrate only opt-in evidence before applicability pruning; otherwise
            // valid scoped candidates disappear when the corpus exceeds the budget.
            if (query.PolicyEvidenceLoader != null) query.PolicyEvidenceLoader(result);
            query.RecallBudgetAmbiguous = false;
            if (result.Count > 96)
            {
                // Never prune exact aliases before applicability and conflict checks.
                // A broad predicate/intent bucket can otherwise displace a reviewed FAQ.
                // Compact exact keys discard punctuation, so e.g. 1.2 and 12
                // can enter the same posting list. Prefer production records with
                // compatible question numbers before the 96-candidate cap; the
                // final eligibility and conflict checks still run unchanged.
                var numberedExactQuery = NumericTokens(query.Original).Any() || NumericTokens(buyerOriginal).Any();
                var applicableExact = (exact ?? new HashSet<int>()).Where(i =>
                    {
                        string ignored;
                        return KnowledgeEngineV2Semantics.IsApplicable(snapshot.Records[i], query, out ignored);
                    })
                    .OrderByDescending(i => KnowledgeV2AuthorityPolicy.IsProductionApproved(snapshot.Records[i]))
                    .ThenByDescending(i => !numberedExactQuery || HasCompatibleQuestionNumbers(snapshot.Records[i], query))
                    .ThenBy(i => snapshot.Records[i].Id, StringComparer.Ordinal).ToList();
                // Only complete buyer questions deserve the entire exact-key
                // reserve. Generic topic aliases can belong to hundreds of
                // unrelated records; keep room for non-exact semantic candidates.
                var exactQuestionPriority = buyerOriginal.IndexOfAny(new[] { '\r', '\n' }) < 0
                    // A context-expanded retrieval key (for example, "电视") must not
                    // inherit the full 96-slot exact reserve from the buyer's longer
                    // question. The buyer's own exact bucket is retained separately.
                    && string.Equals(query.Normalized, KnowledgeEngineV2Semantics.Compact(query.Original), StringComparison.Ordinal)
                    && string.Equals(query.Normalized, KnowledgeEngineV2Semantics.Compact(buyerOriginal), StringComparison.Ordinal)
                    && KnowledgeEngineV2Semantics.HasExplicitSemanticFrame(buyerOriginal)
                    && IsQuestionLikeBuyerText(buyerOriginal);
                var exactReserve = exactQuestionPriority ? 96 : 48;
                var exactIds = new HashSet<int>(applicableExact.Take(exactReserve));
                var applicableExactIds = new HashSet<int>(applicableExact);
                // Filter scope-inapplicable candidates before consuming the
                // bounded ranking budget. Do not allow excess generic aliases
                // back into the non-exact reserve through broad index postings.
                var ordered = result.Where(i => !applicableExactIds.Contains(i))
                    .Where(i =>
                    {
                        string ignored;
                        return KnowledgeEngineV2Semantics.IsApplicable(snapshot.Records[i], query, out ignored);
                    })
                    .OrderByDescending(i => KnowledgeV2AuthorityPolicy.IsProductionApproved(snapshot.Records[i]))
                    .ThenByDescending(i => PreliminaryScore(snapshot.Records[i], query))
                    .ThenByDescending(i => gramVotes.ContainsKey(i) ? gramVotes[i] : 0)
                    .ThenBy(i => snapshot.Records[i].Id, StringComparer.Ordinal).ToList();
                var broadCount = Math.Min(ordered.Count, 96 - exactIds.Count);
                if (!exactQuestionPriority)
                {
                    // Unapproved broad candidates must not crowd out approved
                    // exact records just because they are in a reserved bucket.
                    var approvedBroadCount = ordered.TakeWhile(i =>
                        KnowledgeV2AuthorityPolicy.IsProductionApproved(snapshot.Records[i])).Count();
                    broadCount = Math.Min(broadCount, Math.Max(approvedBroadCount, 96 - applicableExact.Count));
                }
                // Backfill spare broad slots with applicable exact records so
                // a generic-only corpus still gets the full existing budget.
                exactIds.UnionWith(applicableExact.Skip(exactIds.Count)
                    .Take(96 - exactIds.Count - broadCount));
                var omittedExact = applicableExact.Where(i => !exactIds.Contains(i)).ToList();
                // All omitted exact records remain conflict witnesses even
                // when the corresponding alias cannot monopolize recall.
                query.RecallBudgetAmbiguous = HasPrunedMeaningfulConflict(
                    snapshot, exactIds, omittedExact);
                var selected = new HashSet<int>(exactIds);
                selected.UnionWith(ordered.Take(broadCount));
                var overflow = ordered.Skip(broadCount).Concat(omittedExact);
                if (!query.RecallBudgetAmbiguous)
                {
                    // Only genuine buyer-authored exact questions constrain
                    // conflict anchors. Generic aliases do not hide conflicts
                    // between retained semantic candidates and omitted records.
                    var conflictAnchors = exactQuestionPriority && exactIds.Count > 0 ? exactIds : selected;
                    query.RecallBudgetAmbiguous = HasPrunedQueryRelevantConflict(
                        seller, snapshot, conflictAnchors, overflow, query);
                }
                return selected;
            }
            return result;
        }

        private static bool HasPrunedMeaningfulConflict(
            Snapshot snapshot, IEnumerable<int> retainedIds, IEnumerable<int> prunedIds)
        {
            if (snapshot == null || snapshot.Records == null
                || retainedIds == null || prunedIds == null) return false;

            var retained = retainedIds
                .Where(i => i >= 0 && i < snapshot.Records.Count)
                .Where(i => KnowledgeV2AuthorityPolicy.IsProductionApproved(snapshot.Records[i]))
                .Distinct().ToList();
            if (retained.Count == 0) return false;

            // Most large exact-question buckets are duplicate imports with the
            // same approved answer. If every retained answer for a predicate is
            // identical, omitted rows with that same predicate/answer cannot be
            // a meaningful conflict. Detect this before building question/fact
            // indexes so 50k-row cold-start recall does not perform millions of
            // redundant pair comparisons.
            var retainedAnswersByPredicate = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in retained)
            {
                var record = snapshot.Records[id];
                var predicate = RecordPredicateForMatching(record) ?? string.Empty;
                HashSet<string> answers;
                if (!retainedAnswersByPredicate.TryGetValue(predicate, out answers))
                {
                    answers = new HashSet<string>(StringComparer.Ordinal);
                    retainedAnswersByPredicate[predicate] = answers;
                }
                answers.Add(record.Answer ?? string.Empty);
            }

            var byFactKey = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            var byQuestion = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            foreach (var id in retained)
            {
                var record = snapshot.Records[id];
                var factKey = KnowledgeEngineV2Semantics.FactKey(record);
                if (!string.IsNullOrWhiteSpace(factKey))
                    AddConflictIndexEntry(byFactKey, factKey, id);
                foreach (var question in (record.Aliases ?? new List<string>())
                    .Concat(new[] { record.Title })
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(KnowledgeEngineV2Semantics.Compact)
                    .Where(x => x.Length > 0)
                    .Distinct(StringComparer.Ordinal))
                    AddConflictIndexEntry(byQuestion, question, id);
            }

            foreach (var prunedId in prunedIds)
            {
                if (prunedId < 0 || prunedId >= snapshot.Records.Count) continue;
                var pruned = snapshot.Records[prunedId];
                if (!KnowledgeV2AuthorityPolicy.IsProductionApproved(pruned)) continue;
                HashSet<string> retainedAnswers;
                var predicate = RecordPredicateForMatching(pruned) ?? string.Empty;
                if (!retainedAnswersByPredicate.TryGetValue(predicate, out retainedAnswers)
                    || (retainedAnswers.Count == 1 && retainedAnswers.Contains(pruned.Answer ?? string.Empty)))
                    continue;
                var possibleConflicts = new HashSet<int>();
                List<int> matches;
                var factKey = KnowledgeEngineV2Semantics.FactKey(pruned);
                if (!string.IsNullOrWhiteSpace(factKey) && byFactKey.TryGetValue(factKey, out matches))
                    possibleConflicts.UnionWith(matches);
                foreach (var question in (pruned.Aliases ?? new List<string>())
                    .Concat(new[] { pruned.Title })
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(KnowledgeEngineV2Semantics.Compact)
                    .Where(x => x.Length > 0)
                    .Distinct(StringComparer.Ordinal))
                {
                    if (byQuestion.TryGetValue(question, out matches))
                        possibleConflicts.UnionWith(matches);
                }
                foreach (var retainedId in possibleConflicts)
                    if (IsMeaningfulConflictPair(snapshot.Records[retainedId], pruned))
                        return true;
            }
            return false;
        }

        // Broad intent/predicate/entity buckets contain many records that merely share
        // a device or category. Only let an omitted record block direct reply when
        // both sides independently score as real matches for this buyer's wording.
        // Exact-alias overflow continues to use HasPrunedMeaningfulConflict above.
        private static bool HasPrunedQueryRelevantConflict(
            string seller, Snapshot snapshot, IEnumerable<int> retainedIds,
            IEnumerable<int> prunedIds, KnowledgeV2Query query)
        {
            if (snapshot == null || snapshot.Records == null || query == null
                || retainedIds == null || prunedIds == null) return false;

            var retainedMatches = new HashSet<int>();
            foreach (var id in retainedIds
                .Where(i => i >= 0 && i < snapshot.Records.Count)
                .Where(i => KnowledgeV2AuthorityPolicy.IsProductionApproved(snapshot.Records[i]))
                .Distinct())
            {
                if (!IsQueryRelevantConflictRecord(seller, snapshot.Records[id], query, 0.78)) continue;
                retainedMatches.Add(id);
            }
            if (retainedMatches.Count == 0) return false;

            // Avoid scoring every member of a dense duplicate-question bucket
            // when all retained, query-relevant answers for its predicate are
            // identical. Such rows cannot form a meaningful conflict pair.
            var retainedAnswersByPredicate = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in retainedMatches)
            {
                var record = snapshot.Records[id];
                var predicate = RecordPredicateForMatching(record) ?? string.Empty;
                HashSet<string> answers;
                if (!retainedAnswersByPredicate.TryGetValue(predicate, out answers))
                {
                    answers = new HashSet<string>(StringComparer.Ordinal);
                    retainedAnswersByPredicate[predicate] = answers;
                }
                answers.Add(record.Answer ?? string.Empty);
            }

            var byFactKey = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            var byQuestion = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            foreach (var id in retainedMatches)
            {
                var record = snapshot.Records[id];
                var factKey = KnowledgeEngineV2Semantics.FactKey(record);
                if (!string.IsNullOrWhiteSpace(factKey))
                    AddConflictIndexEntry(byFactKey, factKey, id);
                foreach (var question in (record.Aliases ?? new List<string>())
                    .Concat(new[] { record.Title })
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(KnowledgeEngineV2Semantics.Compact)
                    .Where(x => x.Length > 0)
                    .Distinct(StringComparer.Ordinal))
                    AddConflictIndexEntry(byQuestion, question, id);
            }

            var scoredPrunedCount = 0;
            foreach (var prunedId in prunedIds)
            {
                if (prunedId < 0 || prunedId >= snapshot.Records.Count) continue;
                var pruned = snapshot.Records[prunedId];
                if (!KnowledgeV2AuthorityPolicy.IsProductionApproved(pruned)) continue;
                HashSet<string> retainedAnswers;
                var predicate = RecordPredicateForMatching(pruned) ?? string.Empty;
                if (!retainedAnswersByPredicate.TryGetValue(predicate, out retainedAnswers)
                    || (retainedAnswers.Count == 1 && retainedAnswers.Contains(pruned.Answer ?? string.Empty)))
                    continue;

                var possibleConflicts = new HashSet<int>();
                List<int> matches;
                var factKey = KnowledgeEngineV2Semantics.FactKey(pruned);
                if (!string.IsNullOrWhiteSpace(factKey) && byFactKey.TryGetValue(factKey, out matches))
                    possibleConflicts.UnionWith(matches);
                foreach (var question in (pruned.Aliases ?? new List<string>())
                    .Concat(new[] { pruned.Title })
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(KnowledgeEngineV2Semantics.Compact)
                    .Where(x => x.Length > 0)
                    .Distinct(StringComparer.Ordinal))
                {
                    if (byQuestion.TryGetValue(question, out matches))
                        possibleConflicts.UnionWith(matches);
                }
                if (possibleConflicts.Count == 0) continue;

                // Cheaply discard broad lexical buckets that do not contain a
                // genuine fact/question conflict before spending the relevance budget.
                var hasMeaningfulPair = false;
                foreach (var retainedId in possibleConflicts)
                {
                    if (!retainedMatches.Contains(retainedId)) continue;
                    if (IsMeaningfulConflictPair(snapshot.Records[retainedId], pruned))
                    {
                        hasMeaningfulPair = true;
                        break;
                    }
                }
                if (!hasMeaningfulPair) continue;

                // Bound full relevance scoring only for actual conflict-shaped pairs.
                if (++scoredPrunedCount > 2048) return true;
                if (!IsQueryRelevantConflictRecord(seller, pruned, query, 0.74)) continue;
                return true;
            }
            return false;
        }

        private static void AddConflictIndexEntry(Dictionary<string, List<int>> index, string key, int id)
        {
            List<int> values;
            if (!index.TryGetValue(key, out values))
            {
                values = new List<int>();
                index[key] = values;
            }
            values.Add(id);
        }

        private static double CalculateAliasSimilarity(
            KnowledgeV2Record record, KnowledgeV2Query query)
        {
            if (record == null || query == null) return 0;
            var buyerOriginal = GetBuyerAuthoredQuestion(query, query.Original).Trim();
            var aliasQuestion = buyerOriginal.Length > 0
                && buyerOriginal.IndexOfAny(new[] { '\r', '\n' }) < 0
                && KnowledgeEngineV2Semantics.HasExplicitSemanticFrame(buyerOriginal)
                    ? buyerOriginal
                    : query.Original;
            var alias = (record.Aliases ?? new List<string>()).Concat(new[] { record.Title })
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => SameAnswerNumbers(aliasQuestion, x)
                    ? KnowledgeEngineV2Semantics.TextSimilarity(aliasQuestion, x) : 0)
                .DefaultIfEmpty(0).Max();

            // Bare topic/operation aliases ("账号绑定", "会员充值", "电视端")
            // are useful recall hints, but are not exact buyer questions. Do not
            // let them trigger the exact-alias score boost or bypass the candidate
            // margin gate. Explicit interrogatives such as "多少钱" and "怎么绑定"
            // retain full exact-match weight.
            if (!IsQuestionLikeBuyerText(aliasQuestion))
                alias = Math.Min(alias, 0.90);
            return alias;
        }

        private static bool IsQuestionLikeBuyerText(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            if (value.IndexOfAny(new[] { '?', '？' }) >= 0) return true;
            return Regex.IsMatch(value,
                @"吗|么|呢|怎么|如何|是否|能否|可不可以|能不能|有没有|有无|多少|多久|什么时候|为什么|什么|哪里|哪儿|哪个|哪种|怎样|可否|会不会",
                RegexOptions.IgnoreCase);
        }

        private static KnowledgeV2Match Score(string seller, KnowledgeV2Record record, KnowledgeV2Query query)
        {
            if (record == null || query == null) return null;
            string applicabilityReason;
            if (ShopReceptionPolicy.IsQuarantined(seller, record.Id, record.Title, record.Answer))
                return null;
            if (!KnowledgeEngineV2Semantics.IsApplicable(record, query, out applicabilityReason))
            {
                return null;
            }
            // Score explicit buyer wording independently from any context prompt
            // prepended for AI/model understanding. This preserves exact aliases on
            // short but meaningful questions such as "多少钱" without discarding
            // the resolved conversation scope used by applicability checks.
            var alias = CalculateAliasSimilarity(record, query);
            var semanticPredicate = RecordPredicateForMatching(record);
            var semanticIntent = RecordIntentForMatching(record);
            var semanticEntities = RecordEntities(record).ToList();
            var predicate = string.Equals(query.Predicate, semanticPredicate, StringComparison.OrdinalIgnoreCase) ? 1.0
                : (query.Predicate == "general" || semanticPredicate == "general" ? 0.30 : 0.0);
            var intent = string.Equals(query.Intent, semanticIntent, StringComparison.OrdinalIgnoreCase) ? 1.0
                : (query.Intent == "general" || semanticIntent == "general" ? 0.35 : 0.0);
            var entity = EntitySimilarity(query.Entities, semanticEntities);
            // Offline export audits intentionally have no live ShopId/feedback store.
            // Production callers supply a stable seller; without one, keep ranking deterministic.
            var feedbackAdjustment = string.IsNullOrWhiteSpace(seller)
                ? 0.0
                : KnowledgeEngineV2FeedbackService.GetQualityAdjustment(seller, record.Id, record.Answer);
            var confidence = Clamp(record.Confidence * 0.72 + record.Authority * 0.28 + feedbackAdjustment);
            var score = Clamp(predicate * 0.34 + entity * 0.25 + intent * 0.17 + alias * 0.16 + confidence * 0.08);
            if (alias >= 0.98) score = Math.Max(score, 0.97);
            else if (predicate >= 0.99 && entity >= 0.66 && intent >= 0.99) score = Math.Max(score, 0.89);
            KnowledgeV2RecordPolicy effectivePolicy;
            string strategyReason;
            var strategyResolved = KnowledgeV2RecordPolicy.TryResolveEffectivePolicy(
                record, query, out effectivePolicy, out strategyReason);
            var policyScoreReason = strategyResolved
                ? KnowledgeV2RecordPolicy.ScoreRejectionReason(effectivePolicy, score, confidence)
                : (strategyReason ?? "店铺策略解析失败");
            if (policyScoreReason.Length != 0)
            {
                if (query.PolicyScoreRejectionObserver != null) query.PolicyScoreRejectionObserver(policyScoreReason);
                return null;
            }
            return new KnowledgeV2Match
            {
                Record = record,
                SemanticIntent = semanticIntent,
                SemanticPredicate = semanticPredicate,
                SemanticEntities = semanticEntities,
                Score = score,
                AliasScore = alias,
                EntityScore = entity,
                PredicateScore = predicate,
                IntentScore = intent,
                ConfidenceScore = confidence,
                Reason = "predicate=" + predicate.ToString("0.00")
                    + ", entity=" + entity.ToString("0.00")
                    + ", intent=" + intent.ToString("0.00")
                    + ", alias=" + alias.ToString("0.00")
                    + ", confidence=" + confidence.ToString("0.00")
                    + ", feedback=" + feedbackAdjustment.ToString("+0.000;-0.000;0.000")
            };
        }

        private static double PreliminaryScore(KnowledgeV2Record record, KnowledgeV2Query query)
        {
            if (record == null) return 0;
            var score = 0.0;
            if (RecordPredicateForMatching(record) == query.Predicate) score += 4;
            if (RecordIntentForMatching(record) == query.Intent) score += 2;
            score += EntitySimilarity(query.Entities, RecordEntities(record)) * 3;
            return score;
        }

        private static bool IsQueryRelevantConflictScore(
            double score, double aliasScore, double intentScore, double predicateScore,
            double entityScore, KnowledgeV2Query query, double minimumScore)
        {
            if (query == null || score < minimumScore) return false;
            if (aliasScore >= 0.30) return true;
            return query.ContextDependent
                && intentScore >= 0.99
                && predicateScore >= 0.99
                && entityScore >= 0.66;
        }

        private static bool IsQueryRelevantConflictRecord(
            string seller, KnowledgeV2Record record, KnowledgeV2Query query, double minimumScore)
        {
            if (record == null || query == null) return false;
            if (!string.IsNullOrWhiteSpace(seller)
                && ShopReceptionPolicy.IsQuarantined(seller, record.Id, record.Title, record.Answer))
                return false;
            string applicabilityReason;
            // Conflict witnesses must remain visible even when their own record policy
            // prohibits automatic replies; only hard scope/identity checks apply.
            if (!KnowledgeEngineV2Semantics.IsApplicableForConflict(record, query, out applicabilityReason))
                return false;

            var alias = CalculateAliasSimilarity(record, query);
            var semanticPredicate = RecordPredicateForMatching(record);
            var semanticIntent = RecordIntentForMatching(record);
            var semanticEntities = RecordEntities(record).ToList();
            var predicate = string.Equals(query.Predicate, semanticPredicate, StringComparison.OrdinalIgnoreCase) ? 1.0
                : (query.Predicate == "general" || semanticPredicate == "general" ? 0.30 : 0.0);
            var intent = string.Equals(query.Intent, semanticIntent, StringComparison.OrdinalIgnoreCase) ? 1.0
                : (query.Intent == "general" || semanticIntent == "general" ? 0.35 : 0.0);
            var entity = EntitySimilarity(query.Entities, semanticEntities);
            var feedbackAdjustment = string.IsNullOrWhiteSpace(seller)
                ? 0.0
                : KnowledgeEngineV2FeedbackService.GetQualityAdjustment(seller, record.Id, record.Answer);
            var confidence = Clamp(record.Confidence * 0.72 + record.Authority * 0.28 + feedbackAdjustment);
            var score = Clamp(predicate * 0.34 + entity * 0.25 + intent * 0.17 + alias * 0.16 + confidence * 0.08);
            if (alias >= 0.98) score = Math.Max(score, 0.97);
            else if (predicate >= 0.99 && entity >= 0.66 && intent >= 0.99)
                score = Math.Max(score, 0.89);
            return IsQueryRelevantConflictScore(
                score, alias, intent, predicate, entity, query, minimumScore);
        }

        private static bool IsQueryRelevantConflictMatch(
            KnowledgeV2Match match, KnowledgeV2Query query, double minimumScore)
        {
            if (match == null || match.Record == null) return false;
            return IsQueryRelevantConflictScore(match.Score, match.AliasScore,
                match.IntentScore, match.PredicateScore, match.EntityScore, query, minimumScore);
        }

        private static bool HasConflict(KnowledgeV2Match best, KnowledgeV2Match second, KnowledgeV2Query query)
        {
            if (best == null || second == null || best.Record == null || second.Record == null || query == null) return false;
            var queryPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(query.Predicate);
            if (!string.Equals(queryPredicate, "general", StringComparison.OrdinalIgnoreCase)
                && (!string.Equals(RecordPredicateForMatching(best.Record), queryPredicate, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(RecordPredicateForMatching(second.Record), queryPredicate, StringComparison.OrdinalIgnoreCase)))
                return false;
            if (!IsQueryRelevantConflictMatch(best, query, 0.78)
                || !IsQueryRelevantConflictMatch(second, query, 0.74)) return false;
            return IsMeaningfulConflictPair(best.Record, second.Record);
        }

        private static bool HasApplicableScopedConflict(KnowledgeV2Match best, KnowledgeV2Match other, KnowledgeV2Query query)
        {
            if (best == null || other == null || best.Record == null || other.Record == null || query == null)
                return false;
            var queryPredicate = KnowledgeEngineV2Semantics.NormalizePredicate(query.Predicate);
            if (!string.Equals(queryPredicate, "general", StringComparison.OrdinalIgnoreCase)
                && (!string.Equals(RecordPredicateForMatching(best.Record), queryPredicate, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(RecordPredicateForMatching(other.Record), queryPredicate, StringComparison.OrdinalIgnoreCase)))
                return false;
            if (!IsQueryRelevantConflictMatch(best, query, 0.78)
                || !IsQueryRelevantConflictMatch(other, query, 0.74)
                || !KnowledgeEngineV2Semantics.ProductScopesOverlap(best.Record, other.Record))
                return false;
            var left = best.Record;
            var right = other.Record;
            if ((left.ProductIds == null || left.ProductIds.Count == 0)
                && (right.ProductIds == null || right.ProductIds.Count == 0)
                && (left.Conditions == null || left.Conditions.Count == 0)
                && (right.Conditions == null || right.Conditions.Count == 0)
                && (left.RequiredContext == null || left.RequiredContext.Count == 0)
                && (right.RequiredContext == null || right.RequiredContext.Count == 0)
                && (left.Exclusions == null || left.Exclusions.Count == 0)
                && (right.Exclusions == null || right.Exclusions.Count == 0))
                return false;
            // Both candidates have already passed the same query applicability
            // gate. Different condition signatures do not resolve overlapping
            // business claims by themselves.
            if (IsMeaningfulConflictPair(left, right)) return true;
            if (best.PredicateScore < 0.99 || other.PredicateScore < 0.99
                || best.IntentScore < 0.75 || other.IntentScore < 0.75
                || KnowledgeEngineV2Semantics.TextSimilarity(left.Title, right.Title) < 0.86
                || !SameAnswerNumbers(left.Title, right.Title))
                return false;
            return !AnswerFactsCompatible(left.Answer, right.Answer);
        }

        private static bool HasAnswerDisagreement(List<KnowledgeV2Record> records)
        {
            records = records ?? new List<KnowledgeV2Record>();
            for (var i = 0; i < records.Count; i++)
            {
                for (var j = i + 1; j < records.Count; j++)
                {
                    if (IsMeaningfulConflictPair(records[i], records[j])) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// The FactKey intentionally groups a broad business scope for retrieval, so two records sharing
        /// one FactKey are not automatically contradictory. A real conflict must also describe nearly the
        /// same buyer question and contain incompatible conclusions. This prevents unrelated procedures
        /// such as “how to bind”, “how to confirm” and “what to do after binding” from appearing as a
        /// destructive conflict group merely because their answer wording is different.
        /// </summary>
        private static bool IsMeaningfulConflictPair(KnowledgeV2Record left, KnowledgeV2Record right)
        {
            if (left == null || right == null) return false;
            var leftPredicate = RecordPredicateForMatching(left);
            var rightPredicate = RecordPredicateForMatching(right);
            if (!string.Equals(leftPredicate, rightPredicate, StringComparison.OrdinalIgnoreCase)) return false;
            // Exact identical non-empty answers cannot be a contradictory pair. Check
            // this before ProductScopesOverlap, which normalizes product IDs; dense
            // same-answer buckets otherwise repeat that work for every retained/pruned pair.
            if (!string.IsNullOrWhiteSpace(left.Answer)
                && string.Equals(left.Answer, right.Answer, StringComparison.Ordinal)) return false;
            if (!KnowledgeEngineV2Semantics.ProductScopesOverlap(left, right)) return false;
            var exactQuestion = (left.Aliases ?? new List<string>()).Concat(new[] { left.Title })
                .Any(a => (right.Aliases ?? new List<string>()).Concat(new[] { right.Title })
                    .Any(b => ExactQuestionMatches(a, b)));
            if (!exactQuestion && !string.Equals(KnowledgeEngineV2Semantics.FactKey(left),
                KnowledgeEngineV2Semantics.FactKey(right), StringComparison.Ordinal)) return false;
            if (AnswersEquivalent(left.Answer, right.Answer)) return false;
            // Two applicable records claiming the exact same wording but different
            // conclusions cannot be resolved safely by ranking alone.
            if (exactQuestion) return true;

            if (!SameAnswerNumbers(left.Title, right.Title)) return false;
            var questionSimilarity = KnowledgeEngineV2Semantics.TextSimilarity(left.Title, right.Title);
            if (questionSimilarity < 0.72) return false;
            if (questionSimilarity >= 0.86 && !SameAnswerNumbers(left.Answer, right.Answer)) return true;

            var leftDirection = AnswerDirection(left.Answer);
            var rightDirection = AnswerDirection(right.Answer);
            if (leftDirection != 0 && rightDirection != 0)
                return leftDirection != rightDirection;

            // Near-identical questions where one answer explicitly says "unsupported/cannot" and the
            // other answer no longer carries that restriction are still review-worthy. Keep this narrow:
            // it catches stale-vs-current business rules without turning generic wording differences into conflicts.
            return questionSimilarity >= 0.86
                && leftDirection != rightDirection
                && (leftDirection < 0 || rightDirection < 0);
        }

        internal static bool AnswerFactsCompatible(string left, string right)
        {
            return !HasAnswerPolarityConflict(left, right) && SameAnswerNumbers(left, right);
        }

        private static bool AnswersEquivalent(string left, string right)
        {
            // Similar strings can have opposite meaning or different quantities:
            // "supports" versus "does not support", or 1.2 versus 12.
            return !HasAnswerPolarityConflict(left, right)
                && SameAnswerNumbers(left, right)
                && KnowledgeEngineV2Semantics.TextSimilarity(left, right) >= 0.68;
        }

        private static IEnumerable<string> NumericTokens(string value)
        {
            // Preserve signs, decimal points and multi-part versions, unlike Compact.
            const string pattern = @"[+\-−]?\d+(?:[.,]\d+)*";
            return Regex.Matches(value ?? string.Empty, pattern).Cast<Match>().Select(x => x.Value);
        }

        private static bool SameAnswerNumbers(string left, string right)
        {
            return NumericTokens(left).SequenceEqual(NumericTokens(right), StringComparer.Ordinal);
        }

        private static bool ExactQuestionMatches(string left, string right)
        {
            var key = KnowledgeEngineV2Semantics.Compact(left);
            var rightKey = KnowledgeEngineV2Semantics.Compact(right);
            // Entity-only aliases (电视/会员/账号/充值等) are retrieval tokens,
            // not buyer questions. They must never create a conflict merely because
            // two unrelated records share the same generic alias.
            return key.Length > 0 && key == rightKey
                && SameAnswerNumbers(left, right)
                && KnowledgeEngineV2Semantics.HasExplicitSemanticFrame(left)
                && KnowledgeEngineV2Semantics.HasExplicitSemanticFrame(right)
                && IsQuestionLikeBuyerText(left)
                && IsQuestionLikeBuyerText(right);
        }

        private static bool HasCompatibleQuestionNumbers(KnowledgeV2Record record, KnowledgeV2Query query)
        {
            if (record == null || query == null) return false;
            var bound = new HashSet<string>((record.ProductIds ?? new List<string>())
                .Select(x => (x ?? string.Empty).Trim())
                .Select(x => x.StartsWith("product:", StringComparison.OrdinalIgnoreCase) ? x.Substring(8) : x),
                StringComparer.OrdinalIgnoreCase);
            var verifiedProducts = new HashSet<string>((query.Entities ?? new List<string>())
                .Where(x => x.StartsWith("product:", StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Substring(8)).Where(bound.Contains), StringComparer.OrdinalIgnoreCase);
            // A self-contained buyer turn must not inherit numeric tokens from a
            // stale contextual prompt. A genuinely contextual follow-up may retain
            // numbers only after its product/object scope has been resolved.
            var numericQuestion = query.ContextDependent && HasResolvedContextScope(query)
                ? query.Original
                : GetBuyerAuthoredQuestion(query, query.Original);
            var numbers = NumericTokens(numericQuestion).Where(x => !verifiedProducts.Contains(x)).ToList();
            return (record.Aliases ?? new List<string>()).Concat(new[] { record.Title })
                .Any(alias => !string.IsNullOrWhiteSpace(alias) && numbers.SequenceEqual(
                    NumericTokens(alias).Where(x => !verifiedProducts.Contains(x)), StringComparer.Ordinal));
        }

        private static double EntitySimilarity(IEnumerable<string> left, IEnumerable<string> right)
        {
            var a = (left ?? Enumerable.Empty<string>()).Select(KnowledgeEngineV2Semantics.Compact)
                .Where(x => x.Length >= 2).Distinct().ToList();
            var b = (right ?? Enumerable.Empty<string>()).Select(KnowledgeEngineV2Semantics.Compact)
                .Where(x => x.Length >= 2).Distinct().ToList();
            if (a.Count == 0 || b.Count == 0) return 0;
            var matched = a.Count(x => b.Any(y => x == y || x.Contains(y) || y.Contains(x)));
            return Clamp(matched / (double)Math.Min(4, a.Count));
        }

        private static string BuildRejectReason(KnowledgeV2Match best, KnowledgeV2Decision decision,
            double threshold, double minConfidence, double margin, bool highRisk)
        {
            if (best == null) return "没有候选";
            if (decision.HasConflict) return "同一明确业务问题存在相互矛盾的生产知识";
            if (highRisk) return "高风险问题继续交给安全/AI链路";
            if (best.Record.Status == "candidate") return "学习候选尚未批准，不能直接发送";
            if (best.Score < threshold) return "结构化匹配分不足：" + best.Score.ToString("0.00") + " < " + threshold.ToString("0.00");
            if (best.ConfidenceScore < minConfidence) return "知识可信度不足：" + best.ConfidenceScore.ToString("0.00") + " < " + minConfidence.ToString("0.00");
            if (best.PredicateScore < 0.99 && best.AliasScore < 0.94) return "Predicate尚未明确且问法不是精确/近似精确命中";
            if (margin < 0.08 && best.AliasScore < 0.98) return "候选分差不足，需要上下文/AI确认";
            return "当前回复模式或安全门控不允许本地直答";
        }

        private static void Finish(KnowledgeV2Decision decision, Stopwatch total, Stopwatch decisionSw)
        {
            decision.DecisionMs = decisionSw.ElapsedMilliseconds;
            decision.TotalMs = total.ElapsedMilliseconds;
            if (string.IsNullOrWhiteSpace(decision.DirectReplyDecision))
                decision.DirectReplyDecision = decision.CanDirectReply ? "allowed" : "blocked";
        }

        private const int SoftWorkingMemoryLimit = 256;
        // Bound the total buyer-context cache even during a burst of continuously
        // active conversations; one busy shop must not consume every shop's budget.
        private const int HardWorkingMemoryLimit = 4096;
        private const int HardWorkingMemoryLimitPerShop = 512;
        private static long _lastWorkingMemorySweepTicks;

        internal static int CachedWorkingMemoryCount { get { return Working.Count; } }

        private static KnowledgeV2WorkingMemory GetWorkingMemory(string shopKey, string seller, string buyer)
        {
            if (string.IsNullOrWhiteSpace(buyer)) return null;
            KnowledgeV2WorkingMemory memory;
            if (!Working.TryGetValue(WorkingKey(shopKey, seller, buyer), out memory) || memory == null) return null;
            lock (memory)
            {
                var now = DateTime.Now;
                var lastObservedAt = memory.LastObservedAt == DateTime.MinValue
                    ? memory.UpdatedAt : memory.LastObservedAt;
                if (lastObservedAt < now.AddMinutes(-45)) return null;
                var facts = (memory.FactStates ?? new List<KnowledgeV2ConversationFact>())
                    .Where(x => x != null && x.ObservedAt >= now.AddMinutes(-45))
                    .OrderByDescending(x => x.ObservedAt)
                    .Take(32)
                    .Select(x => new KnowledgeV2ConversationFact
                    {
                        ProductId = x.ProductId, ObjectId = x.ObjectId, CompositeObjectScope = x.CompositeObjectScope,
                        Subject = x.Subject, Predicate = x.Predicate,
                        Value = x.Value, NumericValue = x.NumericValue, Unit = x.Unit,
                        TextValue = x.TextValue,
                        Evidence = x.Evidence, ObservedAt = x.ObservedAt, IsConflicted = x.IsConflicted
                    }).ToList();
                return new KnowledgeV2WorkingMemory
                {
                    Seller = memory.Seller, Buyer = memory.Buyer, Subject = memory.Subject,
                    Predicate = memory.Predicate, Intent = memory.Intent, UpdatedAt = memory.UpdatedAt,
                    LastObservedAt = memory.LastObservedAt,
                    Entities = (memory.Entities ?? new List<string>()).ToList(),
                    ObjectReferences = (memory.ObjectReferences ?? new List<string>()).ToList(),
                    ProductEvidenceConflict = memory.ProductEvidenceConflict,
                    ProductReferenceOverflow = memory.ProductReferenceOverflow,
                    ObjectEvidenceConflict = memory.ObjectEvidenceConflict,
                    ObjectReferenceOverflow = memory.ObjectReferenceOverflow,
                    FactStates = facts
                };
            }
        }

        private static void UpdateWorkingMemory(string shopKey, string seller, string buyer, KnowledgeV2Query query)
        {
            if (query == null || string.IsNullOrWhiteSpace(buyer)) return;
            var now = DateTime.Now;
            var eventTime = query.ObservedAt == DateTime.MinValue ? now : query.ObservedAt;
            // Reject replayed history before creating a cache entry; otherwise an
            // old task for a new buyer leaves behind an empty, falsely fresh record.
            if (eventTime < now.AddMinutes(-45) || eventTime > now.AddMinutes(2))
            {
                query.ContextFacts = new List<KnowledgeV2ConversationFact>();
                query.CurrentConditionEvidence = string.Empty;
                query.ConditionEvidence = string.Empty;
                return;
            }
            var key = WorkingKey(shopKey, seller, buyer);
            var current = Working.GetOrAdd(key, _ => new KnowledgeV2WorkingMemory
            {
                Seller = seller ?? string.Empty,
                Buyer = buyer ?? string.Empty,
                UpdatedAt = now
            });
            lock (current)
            {
                var priorProductIds = (current.Entities ?? new List<string>())
                    .Where(KnowledgeEngineV2Semantics.IsProductEntity)
                    .Select(x => x.Substring("product:".Length))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var priorObjectReferences = (current.ObjectReferences ?? new List<string>())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                // Ignore out-of-order worker jobs. They must not overwrite newer
                // state or extend its source-time freshness window.
                if (current.LastObservedAt != DateTime.MinValue && eventTime < current.LastObservedAt)
                {
                    // A late worker job must not feed its stale standalone facts
                    // into the current answer even though persistence correctly
                    // rejects the out-of-order event.
                    query.ContextFacts = new List<KnowledgeV2ConversationFact>();
                    query.CurrentConditionEvidence = string.Empty;
                    query.ConditionEvidence = string.Empty;
                    return;
                }
                if (current.FactStates == null) current.FactStates = new List<KnowledgeV2ConversationFact>();
                current.FactStates = current.FactStates
                    .Where(x => x != null && x.ObservedAt >= now.AddMinutes(-45))
                    .ToList();
                var lastObservedAt = current.LastObservedAt == DateTime.MinValue
                    ? current.UpdatedAt : current.LastObservedAt;
                var memoryExpired = lastObservedAt < now.AddMinutes(-45);
                var requestedProductIds = (query.Entities ?? new List<string>())
                    .Where(KnowledgeEngineV2Semantics.IsProductEntity)
                    .Select(x => x.Substring("product:".Length))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var explicitProductSwitch = !query.IsOrdinalProductReference
                    && !query.ProductEvidenceConflict && requestedProductIds.Count > 0
                    && !new HashSet<string>(priorProductIds, StringComparer.OrdinalIgnoreCase).SetEquals(requestedProductIds);
                QuarantineUnscopedProductFactsForScopeChange(
                    current, memoryExpired, query.ProductEvidenceConflict, priorProductIds, requestedProductIds);
                QuarantineUnscopedObjectFactsForScopeChange(
                    current, memoryExpired, query.ObjectEvidenceConflict, priorObjectReferences,
                    query.ObjectReferences ?? new List<string>());
                if (!query.ContextDependent || memoryExpired)
                {
                    // A standalone/new turn starts a new semantic context, including
                    // empty fields. Explicit fact states remain individually scoped and
                    // expire independently rather than being silently renewed.
                    current.Subject = query.Subject ?? string.Empty;
                    current.Predicate = query.Predicate ?? "general";
                    current.Intent = query.Intent ?? "general";
                    current.Entities = (query.Entities ?? new List<string>()).OrderByDescending(KnowledgeEngineV2Semantics.IsProductEntity).Take(10).ToList();
                    if (memoryExpired) current.FactStates.Clear();
                    current.ObjectReferences = (query.ObjectReferences ?? new List<string>()).ToList();
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(query.Subject)) current.Subject = query.Subject;
                    if (!query.IsOrdinalObjectReference && (explicitProductSwitch
                        || (query.ObjectReferences != null && query.ObjectReferences.Count > 0)))
                        current.ObjectReferences = (query.ObjectReferences ?? new List<string>()).ToList();
                    if (query.Predicate != "general") current.Predicate = query.Predicate;
                    if (query.Intent != "general") current.Intent = query.Intent;
                    if (!query.IsOrdinalProductReference && query.Entities != null && query.Entities.Count > 0)
                        current.Entities = query.Entities.OrderByDescending(KnowledgeEngineV2Semantics.IsProductEntity).Take(10).ToList();
                }

                var buyerAuthoredMessage = string.IsNullOrWhiteSpace(query.UserOriginal)
                    ? query.Original : query.UserOriginal;
                var newFacts = KnowledgeEngineV2Semantics.ExtractConversationFacts(
                    buyerAuthoredMessage, query, current, eventTime);
                foreach (var fact in newFacts)
                {
                    var factKey = KnowledgeEngineV2Semantics.FactStateKey(fact);
                    var existing = current.FactStates.FirstOrDefault(x =>
                        string.Equals(KnowledgeEngineV2Semantics.FactStateKey(x), factKey,
                            StringComparison.OrdinalIgnoreCase));
                    if (existing == null)
                    {
                        current.FactStates.Add(fact);
                        continue;
                    }
                    if (fact.ObservedAt < existing.ObservedAt) continue;
                    if (fact.ObservedAt > existing.ObservedAt)
                    {
                        current.FactStates.Remove(existing);
                        current.FactStates.Add(fact);
                        continue;
                    }

                    // Two different assertions with indistinguishable source times
                    // are not ordered. Preserve an explicit conflict until a later
                    // timestamped message resolves it; never pick whichever job won.
                    var conflict = existing.IsConflicted || fact.IsConflicted
                        || existing.Value != fact.Value
                        || (existing.NumericValue.HasValue != fact.NumericValue.HasValue)
                        || (existing.NumericValue.HasValue && fact.NumericValue.HasValue
                            && (existing.NumericValue.Value != fact.NumericValue.Value
                                || !string.Equals(existing.Unit ?? string.Empty, fact.Unit ?? string.Empty,
                                    StringComparison.OrdinalIgnoreCase)))
                        || (!string.IsNullOrWhiteSpace(existing.TextValue)
                            && !string.IsNullOrWhiteSpace(fact.TextValue)
                            && !string.Equals(existing.TextValue, fact.TextValue, StringComparison.OrdinalIgnoreCase));
                    if (conflict)
                    {
                        existing.Value = null;
                        existing.NumericValue = null;
                        existing.TextValue = null;
                        existing.IsConflicted = true;
                        existing.Evidence = string.Join("；", new[] { existing.Evidence, fact.Evidence }
                            .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal));
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(existing.TextValue) && !string.IsNullOrWhiteSpace(fact.TextValue))
                            existing.TextValue = fact.TextValue;
                    }
                    if (!existing.IsConflicted && !string.IsNullOrWhiteSpace(fact.Evidence)
                        && (existing.Evidence ?? string.Empty).IndexOf(fact.Evidence, StringComparison.Ordinal) < 0)
                    {
                        existing.Evidence = string.Join("；", new[] { existing.Evidence, fact.Evidence }
                            .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal));
                    }
                }
                current.FactStates = current.FactStates
                    .OrderByDescending(x => x.ObservedAt)
                    .Take(32)
                    .ToList();
                current.ProductEvidenceConflict = query.ProductEvidenceConflict;
                current.ProductReferenceOverflow = query.ProductReferenceOverflow;
                current.ObjectEvidenceConflict = query.ObjectEvidenceConflict;
                current.ObjectReferenceOverflow = query.ObjectReferenceOverflow;
                current.LastObservedAt = eventTime > current.LastObservedAt ? eventTime : current.LastObservedAt;
                current.UpdatedAt = now;

                // Rebuild the query's evidence from the exact accepted memory
                // snapshot after merge. ParseWithObservationTime runs before this
                // write and therefore cannot see a same-timestamp conflict that
                // UpdateWorkingMemory discovers while comparing persisted facts.

                var requestedObjects = (query.ObjectReferences ?? new List<string>())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var relevantFacts = KnowledgeEngineV2Semantics.ScopeConversationFactsToQueryContext(
                    current.FactStates.Where(x =>
                        (string.IsNullOrWhiteSpace(x.ProductId)
                            || (!query.ProductEvidenceConflict && requestedProductIds.Count > 0
                                && requestedProductIds.Contains(x.ProductId, StringComparer.OrdinalIgnoreCase)))
                        && KnowledgeEngineV2Semantics.IsConversationFactObjectApplicable(x, requestedObjects, query.ObjectEvidenceConflict)),
                    query, requestedProductIds,
                    memoryExpired ? new List<string>() : priorProductIds)
                    .OrderByDescending(x => x.ObservedAt)
                    .Take(32)
                    .ToList();
                var conflictedCurrentKeys = new HashSet<string>(
                    current.FactStates.Where(x => x != null && x.IsConflicted)
                        .Select(KnowledgeEngineV2Semantics.FactStateKey),
                    StringComparer.OrdinalIgnoreCase);
                query.CurrentConditionEvidence = newFacts.Any(x =>
                    conflictedCurrentKeys.Contains(KnowledgeEngineV2Semantics.FactStateKey(x)))
                    ? string.Empty
                    : KnowledgeEngineV2Semantics.BuildCurrentConditionEvidence(buyerAuthoredMessage);
                query.ContextFacts = relevantFacts.Select(x => new KnowledgeV2ConversationFact
                {
                    ProductId = x.ProductId,
                    ObjectId = x.ObjectId,
                    CompositeObjectScope = x.CompositeObjectScope,
                    Subject = x.Subject,
                    Predicate = x.Predicate,
                    Value = x.Value,
                    NumericValue = x.NumericValue,
                    Unit = x.Unit,
                    TextValue = x.TextValue,
                    Evidence = x.Evidence,
                    ObservedAt = x.ObservedAt,
                    IsConflicted = x.IsConflicted
                }).ToList();
                query.ConditionEvidence = string.Join("；", query.ContextFacts
                    .Where(x => !x.IsConflicted && !string.IsNullOrWhiteSpace(x.Evidence))
                    .Select(x => (string.IsNullOrWhiteSpace(x.ProductId) ? string.Empty : "商品ID:" + x.ProductId + " ")
                        + (string.IsNullOrWhiteSpace(x.ObjectId) ? string.Empty : x.ObjectId + " ")
                        + x.Evidence));
            }
            SweepExpiredWorkingMemoryIfDue();
        }

        internal static void QuarantineUnscopedObjectFactsForScopeChange(
            KnowledgeV2WorkingMemory memory,
            bool memoryExpired,
            bool objectEvidenceConflict,
            IList<string> priorObjectReferences,
            IList<string> requestedObjectReferences)
        {
            if (memory == null || memoryExpired || objectEvidenceConflict) return;
            var prior = (priorObjectReferences ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var requested = (requestedObjectReferences ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var sameObjectScope = prior.Count > 0 && requested.Count > 0
                && new HashSet<string>(prior, StringComparer.OrdinalIgnoreCase).SetEquals(requested);
            if ((prior.Count == 0 && requested.Count == 0) || sameObjectScope) return;

            foreach (var fact in (memory.FactStates ?? new List<KnowledgeV2ConversationFact>())
                .Where(x => x != null && string.IsNullOrWhiteSpace(x.ObjectId)
                    && KnowledgeEngineV2Semantics.IsObjectScopedConversationFact(x.Subject, x.Predicate)))
            {
                fact.Value = null;
                fact.NumericValue = null;
                fact.TextValue = null;
                fact.IsConflicted = true;
            }
        }

        internal static void QuarantineUnscopedProductFactsForScopeChange(
            KnowledgeV2WorkingMemory memory,
            bool memoryExpired,
            bool productEvidenceConflict,
            IList<string> priorProductIds,
            IList<string> requestedProductIds)
        {
            if (memory == null || memoryExpired || productEvidenceConflict) return;
            var prior = (priorProductIds ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var requested = (requestedProductIds ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var sameSingleProductScope = prior.Count == 1 && requested.Count == 1
                && string.Equals(prior[0], requested[0], StringComparison.OrdinalIgnoreCase);
            if ((prior.Count == 0 && requested.Count == 0) || sameSingleProductScope) return;

            foreach (var fact in (memory.FactStates ?? new List<KnowledgeV2ConversationFact>())
                .Where(x => x != null && string.IsNullOrWhiteSpace(x.ProductId)
                    && KnowledgeEngineV2Semantics.IsProductScopedConversationFact(x.Subject, x.Predicate)))
            {
                fact.Value = null;
                fact.NumericValue = null;
                fact.TextValue = null;
                fact.IsConflicted = true;
            }
        }

        private static void SweepExpiredWorkingMemoryIfDue()
        {
            var now = DateTime.Now;
            var nowTicks = DateTime.UtcNow.Ticks;
            var previous = Interlocked.Read(ref _lastWorkingMemorySweepTicks);
            if (previous != 0 && nowTicks - previous < TimeSpan.FromMinutes(10).Ticks)
                return;
            if (Interlocked.CompareExchange(ref _lastWorkingMemorySweepTicks, nowTicks, previous)
                != previous) return;

            // The resolver already ignores memory older than 45 minutes.
            // Retain slightly longer to avoid races with in-flight queries;
            // always remove entries idle for 24 hours, and pressure-prune
            // only entries outside the resolver's 45-minute context window.
            var entries = Working.ToArray().OrderBy(x =>
                x.Value == null ? DateTime.MinValue
                    : (x.Value.LastObservedAt == DateTime.MinValue ? x.Value.UpdatedAt : x.Value.LastObservedAt))
                .ThenBy(x => x.Key, StringComparer.Ordinal).ToList();
            var shopCounts = entries.GroupBy(x => WorkingShopPrefix(x.Key), StringComparer.Ordinal)
                .ToDictionary(x => x.Key, x => x.Count(), StringComparer.Ordinal);
            var remaining = entries.Count;
            foreach (var pair in entries)
            {
                var memory = pair.Value;
                if (memory == null)
                {
                    KnowledgeV2WorkingMemory nullEntry;
                    if (Working.TryRemove(pair.Key, out nullEntry)) remaining--;
                    continue;
                }
                lock (memory)
                {
                    var lastObservedAt = memory.LastObservedAt == DateTime.MinValue ? memory.UpdatedAt : memory.LastObservedAt;
                    var idle = now - lastObservedAt;
                    var shopPrefix = WorkingShopPrefix(pair.Key);
                    int shopCount;
                    shopCounts.TryGetValue(shopPrefix, out shopCount);
                    var overHardLimit = remaining > HardWorkingMemoryLimit
                        || shopCount > HardWorkingMemoryLimitPerShop;
                    if (idle < TimeSpan.FromDays(1) && !overHardLimit
                        && (remaining <= SoftWorkingMemoryLimit || idle < TimeSpan.FromMinutes(60))) continue;
                    KnowledgeV2WorkingMemory current;
                    if (!Working.TryGetValue(pair.Key, out current)
                        || !ReferenceEquals(current, memory)) continue;
                    KnowledgeV2WorkingMemory ignored;
                    if (Working.TryRemove(pair.Key, out ignored))
                    {
                        remaining--;
                        if (shopCounts.ContainsKey(shopPrefix)) shopCounts[shopPrefix] = Math.Max(0, shopCount - 1);
                    }
                }
            }
        }

        private static Dictionary<string, HashSet<int>> NewIndex()
        {
            return new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        }

        private static void Add(Dictionary<string, HashSet<int>> index, string key, int id)
        {
            key = (key ?? string.Empty).Trim();
            if (key.Length == 0 || key == "general") return;
            HashSet<int> set;
            if (!index.TryGetValue(key, out set))
            {
                set = new HashSet<int>();
                index[key] = set;
            }
            set.Add(id);
        }

        private static void AddFromIndex(Dictionary<string, HashSet<int>> index, string key, HashSet<int> target)
        {
            if (string.IsNullOrWhiteSpace(key) || key == "general") return;
            HashSet<int> ids;
            if (index.TryGetValue(key, out ids)) target.UnionWith(ids);
        }

        private static RuntimeSettings GetSettings(string seller)
        {
            var shop = ResolveShop(seller);
            if (shop == null)
            {
                return new RuntimeSettings
                {
                    Enabled = true,
                    Mode = KnowledgeEngineV2Constants.ModeProduction,
                    DirectThreshold = KnowledgeEngineV2Constants.DefaultDirectThreshold,
                    MinConfidence = KnowledgeEngineV2Constants.DefaultMinConfidence,
                    ExpiresAt = DateTime.Now.AddMinutes(1)
                };
            }
            EnsureSnapshotCacheTimer();
            RuntimeSettings cached;
            if (SettingsCache.TryGetValue(shop.ShopKey, out cached)
                && cached != null && cached.ExpiresAt >= DateTime.Now) return cached;
            using (EnterShopLock(SettingsLocks, shop.ShopKey))
            {
                if (SettingsCache.TryGetValue(shop.ShopKey, out cached)
                    && cached != null && cached.ExpiresAt >= DateTime.Now) return cached;
                try
                {
                    var values = new ShopScopedSettingsStore(shop, Paths).ExportValues();
                    string enabledRaw;
                    string thresholdRaw;
                    string confidenceRaw;
                    double threshold;
                    double confidence;
                    // V2 is mandatory. Legacy settings cannot turn it off.
                    var enabled = true;
                    var mode = KnowledgeEngineV2Constants.ModeProduction;
                    threshold = values.TryGetValue(KnowledgeEngineV2Constants.SettingsDirectThreshold, out thresholdRaw)
                        && double.TryParse(thresholdRaw, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out threshold)
                        ? threshold : KnowledgeEngineV2Constants.DefaultDirectThreshold;
                    confidence = values.TryGetValue(KnowledgeEngineV2Constants.SettingsMinConfidence, out confidenceRaw)
                        && double.TryParse(confidenceRaw, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out confidence)
                        ? confidence : KnowledgeEngineV2Constants.DefaultMinConfidence;
                    // Older installations or restored settings may already contain
                    // non-finite values; Math.Min/Max alone do not sanitize NaN.
                    if (double.IsNaN(threshold) || double.IsInfinity(threshold))
                        threshold = KnowledgeEngineV2Constants.DefaultDirectThreshold;
                    if (double.IsNaN(confidence) || double.IsInfinity(confidence))
                        confidence = KnowledgeEngineV2Constants.DefaultMinConfidence;
                    cached = new RuntimeSettings
                    {
                        Enabled = enabled,
                        Mode = mode,
                        DirectThreshold = Math.Max(0.70, Math.Min(0.96, threshold)),
                        MinConfidence = Math.Max(0.50, Math.Min(0.95, confidence)),
                        ExpiresAt = DateTime.Now.AddMinutes(5)
                    };
                    SettingsCache[shop.ShopKey] = cached;
                    return cached;
                }
                catch
                {
                    return new RuntimeSettings
                    {
                        Enabled = true,
                        Mode = KnowledgeEngineV2Constants.ModeProduction,
                        DirectThreshold = KnowledgeEngineV2Constants.DefaultDirectThreshold,
                        MinConfidence = KnowledgeEngineV2Constants.DefaultMinConfidence,
                        ExpiresAt = DateTime.Now.AddSeconds(30)
                    };
                }
            }
        }

        private static ShopContext ResolveShop(string seller)
        {
            try
            {
                var current = ShopSettingsScope.Current;
                var shop = current ?? ShopContextLocator.ResolveBySellerNick((seller ?? string.Empty).Trim());
                if (shop == null || !shop.HasStableSellerId || string.IsNullOrWhiteSpace(shop.ShopKey)
                    || (!DirectOrderIdentityResolver.IdentityEquals(shop.SellerNick, seller)
                        && !DirectOrderIdentityResolver.IdentityEquals(shop.DisplayName, seller)))
                    return null;
                return shop;
            }
            catch { return null; }
        }

        private static ShopContext ResolveShopRequired(string seller)
        {
            var shop = ResolveShop(seller);
            if (shop == null) throw new InvalidOperationException("Knowledge Engine V2无法确定当前店铺身份。");
            return shop;
        }

        private static string WorkingKey(string shopKey, string seller, string buyer)
        {
            var shop = (shopKey ?? string.Empty).Trim();
            var account = (seller ?? string.Empty).Trim();
            var contact = (buyer ?? string.Empty).Trim();
            return shop.Length + ":" + shop + account.Length + ":" + account + contact.Length + ":" + contact;
        }

        private static string WorkingShopPrefix(string workingKey)
        {
            workingKey = workingKey ?? string.Empty;
            var separator = workingKey.IndexOf(':');
            int shopLength;
            if (separator <= 0
                || !int.TryParse(workingKey.Substring(0, separator), out shopLength)
                || shopLength < 0 || separator + 1 + shopLength > workingKey.Length)
                return string.Empty;
            return workingKey.Substring(0, separator + 1 + shopLength);
        }

        private static bool IsMediaPlaceholder(string value)
        {
            value = (value ?? string.Empty).Trim();
            return value == "[图片]" || value == "[视频]" || value == "[语音]" || value == "[表情]";
        }

        private static KnowledgeV2Record Clone(KnowledgeV2Record source)
        {
            return JsonConvert.DeserializeObject<KnowledgeV2Record>(JsonConvert.SerializeObject(source));
        }

        private static double Clamp(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return 0;
            return Math.Max(0, Math.Min(1, value));
        }
    }
}
