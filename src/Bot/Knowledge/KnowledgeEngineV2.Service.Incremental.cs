using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Bot.Knowledge
{
    internal static partial class KnowledgeEngineV2Service
    {
        /// <summary>
        /// Applies one record to an already-built snapshot without re-reading or re-parsing
        /// the whole knowledge repository. Enabled records are indexed; disabled records remain
        /// in the snapshot as non-indexed management state so edits do not create a cold-query gap.
        /// A new immutable-style snapshot is assembled under the per-shop build lock and then
        /// swapped atomically, so concurrent buyer queries keep seeing a complete snapshot.
        /// </summary>
        internal static void ApplyRecordUpdate(string seller, KnowledgeV2Record record)
        {
            if (record == null || string.IsNullOrWhiteSpace(record.Id))
            {
                Invalidate(seller);
                return;
            }
            var shop = ResolveShop(seller);
            if (shop == null) return;

            RefreshCommittedRecord(seller, shop.ShopKey, record.Id);
        }

        private static void RefreshCommittedRecord(string seller, string shopKey, string id)
        {
            using (EnterShopLock(BuildLocks, shopKey))
            {
                Snapshot current;
                if (!Snapshots.TryGetValue(shopKey, out current) || current == null)
                {
                    Warm(seller);
                    return;
                }
                // Never publish the caller's possibly stale post-commit payload.
                // Read SQLite while holding the same lock used by cold/bulk builds.
                long version;
                string mutationId;
                var record = KnowledgeEngineV2Repository.LoadCommittedRecordForSnapshot(seller, id, out version, out mutationId);
                if (current.CorpusVersion == version) return;
                // Delayed callbacks or bulk writes may span multiple commits. Only
                // patch a single-row snapshot when its predecessor is exact.
                if (version != current.CorpusVersion + 1 || !string.Equals(id, mutationId, StringComparison.Ordinal))
                {
                    Warm(seller);
                    return;
                }
                if (record != null) record = KnowledgeV2AuthorityPolicy.NormalizeForRead(record);
                var next = CloneSnapshot(current);
                var index = next.Records.FindIndex(x => x != null
                    && string.Equals(x.Id, id, StringComparison.Ordinal));
                var indexable = record != null && record.Enabled
                    && !string.Equals(record.Status, "disabled", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(record.Status, "deleted", StringComparison.OrdinalIgnoreCase);
                var indexesUpdated = false;
                if (index >= 0)
                {
                    var previous = next.Records[index];
                    var replacement = Clone(record) ?? Clone(previous);
                    if (record == null)
                    {
                        replacement.Enabled = false;
                        replacement.Status = "deleted";
                    }
                    var previouslyIndexable = IsIndexableRecord(previous);
                    if (previouslyIndexable && !indexable) next.InactiveCount++;
                    else if (!previouslyIndexable && indexable) next.InactiveCount--;
                    if (indexable && previouslyIndexable)
                    {
                        ReplaceRecordInIndexes(next, previous, replacement, index);
                        indexesUpdated = true;
                    }
                    else RemoveRecordFromIndexes(next, previous, index);
                    next.EstimatedCacheBytes += EstimateRecordCacheBytes(replacement) - EstimateRecordCacheBytes(previous);
                    next.Records[index] = replacement;
                }
                else if (indexable)
                {
                    index = next.Records.Count;
                    next.Records.Add(Clone(record));
                    next.EstimatedCacheBytes += EstimateRecordCacheBytes(record);
                }

                if (indexable && index >= 0)
                {
                    if (!indexesUpdated) AddRecordToIndexes(next, next.Records[index], index);
                }

                next.BuiltAt = DateTime.Now;
                // Incremental deletion retains stable ordinal slots for readers.
                // Periodically compact a new snapshot so years of edits/deletes
                // cannot retain every historical record object in the live index.
                if (ShouldCompactSnapshot(next))
                    next = BuildSnapshot(shopKey, next.Records.Where(IsIndexableRecord).ToList());
                next.CorpusVersion = version;
                if (!KnowledgeEngineV2Repository.TryPublishSnapshotAtVersion(
                    seller, version, () => PublishSnapshot(next)))
                {
                    // A later write committed while this incremental generation
                    // was being assembled. Never expose the obsolete projection.
                    Invalidate(seller);
                }
            }
        }

        /// <summary>
        /// Removes one record from all runtime indexes without shifting snapshot record positions.
        /// A disabled tombstone is kept in the in-memory list so every existing index id remains stable.
        /// </summary>
        internal static void ApplyRecordDelete(string seller, string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            var shop = ResolveShop(seller);
            if (shop == null) return;

            RefreshCommittedRecord(seller, shop.ShopKey, id);
        }

        /// <summary>
        /// Replaces the complete runtime snapshot in one atomic swap. Bulk import/restore therefore
        /// keeps serving the previous snapshot until the new one is fully built instead of exposing
        /// an empty/cold interval to buyer traffic.
        /// </summary>
        internal static void ReplaceSnapshot(string seller, IEnumerable<KnowledgeV2Record> records)
        {
            var shop = ResolveShop(seller);
            if (shop == null) return;
            using (EnterShopLock(BuildLocks, shop.ShopKey))
            {
                // A bulk/cloud callback can arrive after a newer local edit.
                // Rebuild from the committed repository, never the old caller list.
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    long version;
                    var enabled = KnowledgeEngineV2Repository.LoadSnapshotCorpus(seller, out version)
                        .Where(x => x != null)
                        .Select(KnowledgeV2AuthorityPolicy.NormalizeForRead)
                        .Where(x => x != null && x.Enabled
                            && !string.Equals(x.Status, "disabled", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(x.Status, "deleted", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    var snapshot = BuildSnapshot(shop.ShopKey, enabled);
                    snapshot.CorpusVersion = version;
                    if (KnowledgeEngineV2Repository.TryPublishSnapshotAtVersion(
                        seller, version, () => PublishSnapshot(snapshot))) return;
                    Thread.Yield();
                }
                // A bulk rebuild is best-effort after the committed write. If
                // contention persists, invalidate the stale cache; the next buyer
                // request performs a fresh fenced build instead of using old data.
                Invalidate(seller);
            }
        }

        private static bool IsIndexableRecord(KnowledgeV2Record record)
        {
            return record != null && record.Enabled
                && !string.Equals(record.Status, "disabled", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(record.Status, "deleted", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ShouldCompactSnapshot(Snapshot snapshot)
        {
            var inactive = snapshot.InactiveCount;
            return inactive >= 128 && (inactive >= 1024 || inactive * 4 >= snapshot.Records.Count);
        }

        private static Snapshot CloneSnapshot(Snapshot source)
        {
            return new Snapshot
            {
                ShopKey = source.ShopKey,
                BuiltAt = source.BuiltAt,
                // Records in a published snapshot are never modified in place;
                // only the replacement row needs a deep copy.
                Records = source.Records.ToList(),
                InactiveCount = source.InactiveCount,
                EstimatedCacheBytes = source.EstimatedCacheBytes,
                // The previous generation remains immutable for in-flight readers.
                // Share its index maps until this generation actually changes a posting.
                Exact = source.Exact,
                Intent = source.Intent,
                Predicate = source.Predicate,
                Entity = source.Entity,
                Ngram = source.Ngram,
                UnscopedProductRecords = source.UnscopedProductRecords,
                AtomicFactOwners = source.AtomicFactOwners,
                SharedIndexMask = AllIndexMasks
            };
        }

        private const int ExactIndexMask = 1;
        private const int IntentIndexMask = 2;
        private const int PredicateIndexMask = 4;
        private const int EntityIndexMask = 8;
        private const int NgramIndexMask = 16;
        private const int AtomicFactOwnersIndexMask = 32;
        private const int UnscopedProductRecordsIndexMask = 64;
        private const int AllIndexMasks = ExactIndexMask | IntentIndexMask | PredicateIndexMask
            | EntityIndexMask | NgramIndexMask | AtomicFactOwnersIndexMask | UnscopedProductRecordsIndexMask;

        private static void EnsureIndexWritable(Snapshot snapshot, int mask)
        {
            if (snapshot == null || (snapshot.SharedIndexMask & mask) == 0) return;
            switch (mask)
            {
                case ExactIndexMask: snapshot.Exact = CloneIndex(snapshot.Exact); break;
                case IntentIndexMask: snapshot.Intent = CloneIndex(snapshot.Intent); break;
                case PredicateIndexMask: snapshot.Predicate = CloneIndex(snapshot.Predicate); break;
                case EntityIndexMask: snapshot.Entity = CloneIndex(snapshot.Entity); break;
                case NgramIndexMask: snapshot.Ngram = CloneIndex(snapshot.Ngram); break;
                case AtomicFactOwnersIndexMask: snapshot.AtomicFactOwners = CloneIndex(snapshot.AtomicFactOwners); break;
                case UnscopedProductRecordsIndexMask:
                    snapshot.UnscopedProductRecords = new HashSet<int>(snapshot.UnscopedProductRecords ?? new HashSet<int>());
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(mask));
            }
            snapshot.SharedIndexMask &= ~mask;
        }

        private static Dictionary<string, HashSet<int>> GetIndex(Snapshot snapshot, int mask)
        {
            switch (mask)
            {
                case ExactIndexMask: return snapshot.Exact;
                case IntentIndexMask: return snapshot.Intent;
                case PredicateIndexMask: return snapshot.Predicate;
                case EntityIndexMask: return snapshot.Entity;
                case NgramIndexMask: return snapshot.Ngram;
                case AtomicFactOwnersIndexMask: return snapshot.AtomicFactOwners;
                default: throw new ArgumentOutOfRangeException(nameof(mask));
            }
        }

        private static Dictionary<string, HashSet<int>> CloneIndex(Dictionary<string, HashSet<int>> source)
        {
            var result = NewIndex();
            foreach (var pair in source ?? NewIndex())
                // Share unchanged buckets. Incremental Add/Remove clone each
                // affected bucket before mutation, preserving older readers.
                result[pair.Key] = pair.Value;
            return result;
        }

        // Copy-on-write only the changed postings. An answer-only edit in a
        // 10,000-row common title bucket must not clone that bucket twice.
        private static void ReplaceRecordInIndexes(Snapshot snapshot, KnowledgeV2Record previous,
            KnowledgeV2Record replacement, int ordinal)
        {
            UpdateUnscopedProductIndex(snapshot, previous, replacement, ordinal);
            Func<KnowledgeV2Record, IEnumerable<string>> exact = row =>
                (row.Aliases ?? new List<string>()).Concat(new[] { row.Title })
                    .Select(KnowledgeEngineV2Semantics.Compact).Where(x => x.Length >= 2);
            Func<KnowledgeV2Record, IEnumerable<string>> grams = row =>
                (row.Aliases ?? new List<string>()).Concat(new[] { row.Title })
                    .SelectMany(alias => KnowledgeEngineV2Semantics.RecallNgrams(
                        KnowledgeEngineV2Semantics.Compact(alias), 2, 24));
            UpdateIndexEntries(snapshot, IntentIndexMask,
                new[] { previous.Intent }, new[] { replacement.Intent }, ordinal);
            UpdateIndexEntries(snapshot, PredicateIndexMask,
                new[] { previous.Predicate }, new[] { replacement.Predicate }, ordinal);
            UpdateIndexEntries(snapshot, EntityIndexMask,
                RecordEntities(previous).Select(KnowledgeEngineV2Semantics.Compact),
                RecordEntities(replacement).Select(KnowledgeEngineV2Semantics.Compact), ordinal);
            UpdateIndexEntries(snapshot, ExactIndexMask, exact(previous), exact(replacement), ordinal);
            UpdateIndexEntries(snapshot, NgramIndexMask, grams(previous), grams(replacement), ordinal);

            var oldAtoms = KnowledgeV2AuthorityPolicy.IsProductionApproved(previous)
                ? IndexableAtomicFacts(previous)
                : new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var approved = KnowledgeV2AuthorityPolicy.IsProductionApproved(replacement);
            var newAtoms = approved ? IndexableAtomicFacts(replacement)
                : new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            UpdateIndexEntries(snapshot, AtomicFactOwnersIndexMask, oldAtoms.Keys, newAtoms.Keys, ordinal);
        }

        private static void UpdateIndexEntries(Snapshot snapshot, int mask,
            IEnumerable<string> oldKeys, IEnumerable<string> newKeys, int ordinal)
        {
            var index = GetIndex(snapshot, mask);
            var before = new HashSet<string>(oldKeys.Select(x => (x ?? "").Trim()), index.Comparer);
            var after = new HashSet<string>(newKeys.Select(x => (x ?? "").Trim()), index.Comparer);
            var removed = before.Where(x => !after.Contains(x)).ToList();
            var added = after.Where(x => !before.Contains(x)).ToList();
            if (removed.Count == 0 && added.Count == 0) return;
            EnsureIndexWritable(snapshot, mask);
            index = GetIndex(snapshot, mask);
            foreach (var key in removed) Remove(index, key, ordinal);
            foreach (var key in added) AddIncremental(index, key, ordinal);
        }

        private static void AddRecordToIndexes(Snapshot snapshot, KnowledgeV2Record record, int id)
        {
            if (snapshot == null || record == null || !record.Enabled) return;
            if (IsUnscopedProductRecord(record)) AddUnscopedProductRecord(snapshot, id);
            IndexAtomicFacts(snapshot, record, id, true);
            AddIncremental(snapshot, IntentIndexMask, RecordIntentForMatching(record), id);
            AddIncremental(snapshot, PredicateIndexMask, RecordPredicateForMatching(record), id);
            foreach (var entity in RecordEntities(record))
                AddIncremental(snapshot, EntityIndexMask, KnowledgeEngineV2Semantics.Compact(entity), id);
            foreach (var alias in (record.Aliases ?? new List<string>()).Concat(new[] { record.Title }))
            {
                var exact = KnowledgeEngineV2Semantics.Compact(alias);
                if (exact.Length >= 2) AddIncremental(snapshot, ExactIndexMask, exact, id);
                foreach (var gram in KnowledgeEngineV2Semantics.RecallNgrams(exact, 2, 24))
                    AddIncremental(snapshot, NgramIndexMask, gram, id);
            }
        }

        private static void RemoveRecordFromIndexes(Snapshot snapshot, KnowledgeV2Record record, int id)
        {
            if (snapshot == null || record == null) return;
            if (IsUnscopedProductRecord(record)) RemoveUnscopedProductRecord(snapshot, id);
            if (KnowledgeV2AuthorityPolicy.IsProductionApproved(record))
            {
                var atoms = IndexableAtomicFacts(record);
                foreach (var key in atoms.Keys) Remove(snapshot, AtomicFactOwnersIndexMask, key, id);
            }
            Remove(snapshot, IntentIndexMask, RecordIntentForMatching(record), id);
            Remove(snapshot, PredicateIndexMask, RecordPredicateForMatching(record), id);
            foreach (var entity in RecordEntities(record))
                Remove(snapshot, EntityIndexMask, KnowledgeEngineV2Semantics.Compact(entity), id);
            foreach (var alias in (record.Aliases ?? new List<string>()).Concat(new[] { record.Title }))
            {
                var exact = KnowledgeEngineV2Semantics.Compact(alias);
                if (exact.Length >= 2) Remove(snapshot, ExactIndexMask, exact, id);
                foreach (var gram in KnowledgeEngineV2Semantics.RecallNgrams(exact, 2, 24))
                    Remove(snapshot, NgramIndexMask, gram, id);
            }
        }

        private static bool IsUnscopedProductRecord(KnowledgeV2Record record)
        {
            return record != null
                && KnowledgeEngineV2Semantics.NormalizeProductIds(record.ProductIds).Count == 0;
        }

        private static void UpdateUnscopedProductIndex(Snapshot snapshot, KnowledgeV2Record previous,
            KnowledgeV2Record replacement, int ordinal)
        {
            var wasUnscoped = IsUnscopedProductRecord(previous);
            var isUnscoped = IsUnscopedProductRecord(replacement);
            if (wasUnscoped == isUnscoped) return;
            if (isUnscoped) AddUnscopedProductRecord(snapshot, ordinal);
            else RemoveUnscopedProductRecord(snapshot, ordinal);
        }

        private static void AddUnscopedProductRecord(Snapshot snapshot, int ordinal)
        {
            if (snapshot == null) return;
            if (snapshot.UnscopedProductRecords == null)
                snapshot.UnscopedProductRecords = new HashSet<int>();
            if (snapshot.UnscopedProductRecords.Contains(ordinal)) return;
            EnsureIndexWritable(snapshot, UnscopedProductRecordsIndexMask);
            if (snapshot.UnscopedProductRecords.Add(ordinal))
                snapshot.EstimatedCacheBytes += 4L;
        }

        private static void RemoveUnscopedProductRecord(Snapshot snapshot, int ordinal)
        {
            if (snapshot == null || snapshot.UnscopedProductRecords == null
                || !snapshot.UnscopedProductRecords.Contains(ordinal)) return;
            EnsureIndexWritable(snapshot, UnscopedProductRecordsIndexMask);
            if (snapshot.UnscopedProductRecords.Remove(ordinal))
                snapshot.EstimatedCacheBytes = Math.Max(0L, snapshot.EstimatedCacheBytes - 4L);
        }

        private static void AddIncremental(Snapshot snapshot, int mask, string key, int id)
        {
            key = (key ?? string.Empty).Trim();
            if (snapshot == null || key.Length == 0 || key == "general") return;
            var index = GetIndex(snapshot, mask);
            HashSet<int> previous;
            if (index.TryGetValue(key, out previous) && previous != null && previous.Contains(id)) return;
            EnsureIndexWritable(snapshot, mask);
            index = GetIndex(snapshot, mask);
            AddIncremental(index, key, id);
        }

        private static void AddIncremental(Dictionary<string, HashSet<int>> index, string key, int id)
        {
            key = (key ?? string.Empty).Trim();
            if (key.Length == 0 || key == "general") return;
            HashSet<int> previous;
            if (index.TryGetValue(key, out previous) && previous != null && previous.Contains(id)) return;
            var next = previous == null ? new HashSet<int>() : new HashSet<int>(previous);
            next.Add(id);
            index[key] = next;
        }

        private static void Remove(Snapshot snapshot, int mask, string key, int id)
        {
            key = (key ?? string.Empty).Trim();
            if (snapshot == null || key.Length == 0 || key == "general") return;
            var index = GetIndex(snapshot, mask);
            HashSet<int> values;
            if (!index.TryGetValue(key, out values) || values == null || !values.Contains(id)) return;
            EnsureIndexWritable(snapshot, mask);
            index = GetIndex(snapshot, mask);
            Remove(index, key, id);
        }

        private static void Remove(Dictionary<string, HashSet<int>> index, string key, int id)
        {
            key = (key ?? string.Empty).Trim();
            if (key.Length == 0 || key == "general") return;
            HashSet<int> values;
            if (!index.TryGetValue(key, out values) || values == null || !values.Contains(id)) return;
            var next = new HashSet<int>(values);
            next.Remove(id);
            if (next.Count == 0) index.Remove(key);
            else index[key] = next;
        }
    }
}
