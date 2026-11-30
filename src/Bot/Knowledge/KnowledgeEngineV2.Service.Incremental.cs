using System;
using System.Collections.Generic;
using System.Linq;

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
            lock (BuildLocks.GetOrAdd(shopKey, _ => new object()))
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
                PublishSnapshot(next);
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
            lock (BuildLocks.GetOrAdd(shop.ShopKey, _ => new object()))
            {
                // A bulk/cloud callback can arrive after a newer local edit.
                // Rebuild from the committed repository, never the old caller list.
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
                PublishSnapshot(snapshot);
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
                Exact = CloneIndex(source.Exact),
                Intent = CloneIndex(source.Intent),
                Predicate = CloneIndex(source.Predicate),
                Entity = CloneIndex(source.Entity),
                Ngram = CloneIndex(source.Ngram),
                AtomicFactsByRecord = new Dictionary<string, Dictionary<string, HashSet<string>>>(
                    source.AtomicFactsByRecord, StringComparer.Ordinal),
                AtomicFactOwners = CloneIndex(source.AtomicFactOwners)
            };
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
            Func<KnowledgeV2Record, IEnumerable<string>> exact = row =>
                (row.Aliases ?? new List<string>()).Concat(new[] { row.Title })
                    .Select(KnowledgeEngineV2Semantics.Compact).Where(x => x.Length >= 2);
            Func<KnowledgeV2Record, IEnumerable<string>> grams = row =>
                (row.Aliases ?? new List<string>()).Concat(new[] { row.Title })
                    .SelectMany(alias => KnowledgeEngineV2Semantics.RecallNgrams(
                        KnowledgeEngineV2Semantics.Compact(alias), 2, 24));
            UpdateIndexEntries(snapshot.Intent, new[] { previous.Intent }, new[] { replacement.Intent }, ordinal);
            UpdateIndexEntries(snapshot.Predicate, new[] { previous.Predicate }, new[] { replacement.Predicate }, ordinal);
            UpdateIndexEntries(snapshot.Entity, RecordEntities(previous).Select(KnowledgeEngineV2Semantics.Compact),
                RecordEntities(replacement).Select(KnowledgeEngineV2Semantics.Compact), ordinal);
            UpdateIndexEntries(snapshot.Exact, exact(previous), exact(replacement), ordinal);
            UpdateIndexEntries(snapshot.Ngram, grams(previous), grams(replacement), ordinal);

            Dictionary<string, HashSet<string>> oldAtoms;
            if (!snapshot.AtomicFactsByRecord.TryGetValue(previous.Id, out oldAtoms))
                oldAtoms = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var approved = KnowledgeV2AuthorityPolicy.IsProductionApproved(replacement);
            var newAtoms = approved ? IndexableAtomicFacts(replacement)
                : new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            UpdateIndexEntries(snapshot.AtomicFactOwners, oldAtoms.Keys, newAtoms.Keys, ordinal);
            if (approved) snapshot.AtomicFactsByRecord[replacement.Id] = newAtoms;
            else snapshot.AtomicFactsByRecord.Remove(previous.Id);
        }

        private static void UpdateIndexEntries(Dictionary<string, HashSet<int>> index,
            IEnumerable<string> oldKeys, IEnumerable<string> newKeys, int ordinal)
        {
            var before = new HashSet<string>(oldKeys.Select(x => (x ?? "").Trim()), index.Comparer);
            var after = new HashSet<string>(newKeys.Select(x => (x ?? "").Trim()), index.Comparer);
            foreach (var key in before.Where(x => !after.Contains(x))) Remove(index, key, ordinal);
            foreach (var key in after.Where(x => !before.Contains(x))) AddIncremental(index, key, ordinal);
        }

        private static void AddRecordToIndexes(Snapshot snapshot, KnowledgeV2Record record, int id)
        {
            if (snapshot == null || record == null || !record.Enabled) return;
            IndexAtomicFacts(snapshot, record, id, true);
            AddIncremental(snapshot.Intent, record.Intent, id);
            AddIncremental(snapshot.Predicate, record.Predicate, id);
            foreach (var entity in RecordEntities(record))
                AddIncremental(snapshot.Entity, KnowledgeEngineV2Semantics.Compact(entity), id);
            foreach (var alias in (record.Aliases ?? new List<string>()).Concat(new[] { record.Title }))
            {
                var exact = KnowledgeEngineV2Semantics.Compact(alias);
                if (exact.Length >= 2) AddIncremental(snapshot.Exact, exact, id);
                foreach (var gram in KnowledgeEngineV2Semantics.RecallNgrams(exact, 2, 24))
                    AddIncremental(snapshot.Ngram, gram, id);
            }
        }

        private static void RemoveRecordFromIndexes(Snapshot snapshot, KnowledgeV2Record record, int id)
        {
            if (snapshot == null || record == null) return;
            if (!string.IsNullOrWhiteSpace(record.Id))
            {
                Dictionary<string, HashSet<string>> atoms;
                if (snapshot.AtomicFactsByRecord.TryGetValue(record.Id, out atoms))
                {
                    foreach (var key in atoms.Keys) Remove(snapshot.AtomicFactOwners, key, id);
                    snapshot.AtomicFactsByRecord.Remove(record.Id);
                }
            }
            Remove(snapshot.Intent, record.Intent, id);
            Remove(snapshot.Predicate, record.Predicate, id);
            foreach (var entity in RecordEntities(record))
                Remove(snapshot.Entity, KnowledgeEngineV2Semantics.Compact(entity), id);
            foreach (var alias in (record.Aliases ?? new List<string>()).Concat(new[] { record.Title }))
            {
                var exact = KnowledgeEngineV2Semantics.Compact(alias);
                if (exact.Length >= 2) Remove(snapshot.Exact, exact, id);
                foreach (var gram in KnowledgeEngineV2Semantics.RecallNgrams(exact, 2, 24))
                    Remove(snapshot.Ngram, gram, id);
            }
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
