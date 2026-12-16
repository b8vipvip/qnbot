using Bot.ChromeNs;
using Bot.ShopScope;
using BotLib.Db.Sqlite;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using System.Threading;

namespace Bot.Knowledge
{
    internal sealed class KnowledgeV2FeedbackEventRow
    {
        [PrimaryKey]
        public string Id { get; set; }
        public string KnowledgeId { get; set; }
        public string Seller { get; set; }
        public string Buyer { get; set; }
        public string EventType { get; set; }
        public string Question { get; set; }
        public string Answer { get; set; }
        public string Evidence { get; set; }
        public long CreatedAtTicks { get; set; }
        public long CloudUtcTicks { get; set; }
    }

    internal sealed class KnowledgeV2FeedbackCursorRow
    {
        [PrimaryKey]
        public string Id { get; set; }
        public string Epoch { get; set; }
        public long Cursor { get; set; }
    }

    internal sealed class KnowledgeV2FeedbackAckRow
    {
        [PrimaryKey]
        public string Id { get; set; }
        public long CreatedAtTicks { get; set; }
    }

    internal sealed class KnowledgeV2QualityItem
    {
        public string KnowledgeId { get; set; }
        public string Title { get; set; }
        public string Type { get; set; }
        public int UseCount { get; set; }
        public int AcceptedCount { get; set; }
        public int CorrectionCount { get; set; }
        public int WithdrawCount { get; set; }
        public int SendFailureCount { get; set; }
        public double CorrectionRate { get; set; }
        public double QualityScore { get; set; }
        public DateTime LastUsedAt { get; set; }
        public string HealthStatus { get; set; }
        public string LastEvidence { get; set; }

        public string CorrectionRateText { get { return (CorrectionRate * 100).ToString("0.0") + "%"; } }
        public string QualityText { get { return (QualityScore * 100).ToString("0") + "%"; } }
        public string LastUsedAtText { get { return LastUsedAt == DateTime.MinValue ? "-" : LastUsedAt.ToString("MM-dd HH:mm:ss"); } }
    }

    internal static class KnowledgeEngineV2FeedbackService
    {
        private sealed class StoreState
        {
            public readonly object Sync = new object();
            public SQLiteHelper Db;
            public string Path;
        }

        private sealed class PendingReply
        {
            public readonly object Sync = new object();
            public string ShopKey;
            public string Seller;
            public string Buyer;
            public string KnowledgeId;
            public string Question;
            public string Answer;
            public DateTime SentAt;
            public bool NegativeBuyerReaction;
            public bool BuyerFollowup;
            public bool WithdrawalRecorded;
        }

        private sealed class Aggregate
        {
            public int Sent;
            public int Accepted;
            public int Correction;
            public int Withdraw;
            public int SendFailed;
            public int Negative;
            public readonly Dictionary<string, Aggregate> ByAnswer = new Dictionary<string, Aggregate>(StringComparer.Ordinal);
            public DateTime LastUsedAt;
            public DateTime LastEvidenceAt;
            public string LastEvidence;
        }

        private sealed class AggregateCache
        {
            public ConcurrentDictionary<string, Aggregate> ByKnowledgeId;
            public DateTime ExpiresUtc;
            public long LastAccessUtcTicks;
        }

        private const int MaxAggregateCacheShops = 32;
        private const int MaxPendingFeedbackReplies = 2048;
        private const int FeedbackAggregateReadPageSize = 512;
        private static Timer _runtimeCacheTimer;
        private static int _runtimeCacheTimerStarted;
        private static readonly IShopScopedPathProvider Paths = new ShopScopedPathProvider();
        private static readonly ConcurrentDictionary<string, StoreState> Stores =
            new ConcurrentDictionary<string, StoreState>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, PendingReply> Pending =
            new ConcurrentDictionary<string, PendingReply>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, AggregateCache> AggregateCaches =
            new ConcurrentDictionary<string, AggregateCache>(StringComparer.Ordinal);
        private static int _cleanupCounter;

        public static void Warm(string seller)
        {
            GetAggregates(seller);
        }

        internal static void GetCacheMetrics(out int storeCount, out int aggregateCacheCount, out int pendingReplyCount)
        {
            storeCount = Stores.Count;
            aggregateCacheCount = AggregateCaches.Count;
            pendingReplyCount = Pending.Count;
        }

        private static void EnsureRuntimeCacheTimer()
        {
            if (Interlocked.CompareExchange(ref _runtimeCacheTimerStarted, 1, 0) != 0) return;
            _runtimeCacheTimer = new Timer(_ =>
            {
                try { TrimRuntimeCaches(DateTime.UtcNow, MaxAggregateCacheShops); }
                catch (Exception ex)
                {
                    BotLib.Log.ErrorWithMaxCount("Knowledge V2反馈缓存回收失败: " + ex.GetType().Name, 10);
                }
            }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        }

        public static void RecordDirectSend(string seller, string buyer, string knowledgeId,
            string question, string answer, bool success, string failureReason)
        {
            seller = Clean(seller);
            buyer = Clean(buyer);
            knowledgeId = Clean(knowledgeId);
            if (seller.Length == 0 || buyer.Length == 0 || knowledgeId.Length == 0) return;

            var shop = ResolveShopRequired(seller);
            AppendEvent(seller, buyer, knowledgeId, success ? "sent" : "send_failed",
                question, answer, success ? "direct_local_reply" : Clean(failureReason));
            if (!success) return;

            Pending[PendingKey(shop.ShopKey, buyer)] = new PendingReply
            {
                ShopKey = shop.ShopKey,
                Seller = seller,
                Buyer = buyer,
                KnowledgeId = knowledgeId,
                Question = question ?? string.Empty,
                Answer = answer ?? string.Empty,
                SentAt = DateTime.Now
            };
            CleanupPending();
        }

        public static void ObserveBuyerMessage(string seller, string buyer, string text, DateTime messageTime)
        {
            PendingReply pending;
            if (!TryGetPending(seller, buyer, out pending) || !IsAfterSend(pending, messageTime)) return;
            text = Clean(text);
            if (text.Length == 0) return;

            if (IsPositiveAcknowledgement(text))
            {
                lock (pending.Sync)
                {
                    // A thank-you after a failed or withdrawn answer is not
                    // evidence that the original answer was correct.
                    if (pending.NegativeBuyerReaction || pending.WithdrawalRecorded) return;
                    if (!RemovePending(pending)) return;
                }
                AppendEvent(pending.Seller, pending.Buyer, pending.KnowledgeId, "accepted",
                    pending.Question, pending.Answer, "buyer_positive:" + Truncate(text, 100));
                return;
            }

            var negative = IsNegativeReaction(text);
            lock (pending.Sync)
            {
                if (!IsCurrentPending(pending)) return;
                pending.BuyerFollowup = true;
                if (!negative || pending.NegativeBuyerReaction) return;
                pending.NegativeBuyerReaction = true;
            }
            // One negative signal per delivered answer, even if the same buyer
            // notification is replayed by CDP or repeatedly delivered after reconnect.
            AppendEvent(pending.Seller, pending.Buyer, pending.KnowledgeId, "buyer_negative",
                pending.Question, pending.Answer, Truncate(text, 160));
        }

        public static void ObserveSellerMessage(string seller, string buyer, string text, DateTime messageTime)
        {
            PendingReply pending;
            if (!TryGetPending(seller, buyer, out pending) || !IsAfterSend(pending, messageTime)) return;
            text = Clean(text);
            if (text.Length == 0) return;

            // An unmarked late echo is not proof of human approval either.
            if (BotMessageSuffixService.IsBotAuthoredEcho(text)) return;
            var age = messageTime - pending.SentAt;
            if (age > TimeSpan.FromMinutes(3))
            {
                RemovePending(pending);
                return;
            }

            var similarity = KnowledgeEngineV2Semantics.TextSimilarity(pending.Answer, text);
            // Identical seller text may be a delayed Bot echo at any age.
            // Only buyer acknowledgements can establish acceptance here.
            if (similarity >= 0.92 && KnowledgeEngineV2Service.AnswerFactsCompatible(pending.Answer, text)) return;

            bool negative;
            lock (pending.Sync) negative = pending.NegativeBuyerReaction || pending.WithdrawalRecorded;
            if (negative && (similarity < 0.78 || !KnowledgeEngineV2Service.AnswerFactsCompatible(pending.Answer, text)))
            {
                if (!RemovePending(pending)) return;
                AppendEvent(pending.Seller, pending.Buyer, pending.KnowledgeId, "correction",
                    pending.Question, pending.Answer, "manual_reply:" + Truncate(text, 220));
            }
        }

        public static void ObserveWithdrawal(string seller, string buyer, string evidence, DateTime messageTime)
        {
            PendingReply pending;
            if (!TryGetPending(seller, buyer, out pending) || !IsAfterSend(pending, messageTime)) return;
            lock (pending.Sync)
            {
                if (!IsCurrentPending(pending)) return;
                if (pending.WithdrawalRecorded) return;
                pending.WithdrawalRecorded = true;
                pending.NegativeBuyerReaction = true;
            }
            AppendEvent(pending.Seller, pending.Buyer, pending.KnowledgeId, "withdrawal",
                pending.Question, pending.Answer, Truncate(evidence, 180));
        }

        public static double GetQualityAdjustment(string seller, string knowledgeId, string answer)
        {
            knowledgeId = Clean(knowledgeId);
            if (knowledgeId.Length == 0) return 0;
            Aggregate aggregate;
            if (!GetAggregates(seller).TryGetValue(knowledgeId, out aggregate) || aggregate == null) return 0;
            var version = AnswerVersion(answer);
            if (version == null) return 0;
            int sent;
            int accepted;
            int correction;
            int withdraw;
            int negative;
            lock (aggregate)
            {
                Aggregate exact;
                if (!aggregate.ByAnswer.TryGetValue(version, out exact)) return 0;
                sent = exact.Sent;
                accepted = exact.Accepted;
                correction = exact.Correction;
                withdraw = exact.Withdraw;
                negative = exact.Negative;
            }
            if (sent < 2) return 0;

            var uses = Math.Max(1, sent);
            var acceptedRatio = accepted / (double)uses;
            var correctionRatio = correction / (double)uses;
            var withdrawRatio = withdraw / (double)uses;
            // Transport send failures are intentionally excluded from knowledge-quality penalties.
            // Buyer disagreement alone is weaker than verified human
            // correction; it can reduce confidence, but cannot auto-edit facts.
            var adjustment = Math.Min(0.04, acceptedRatio * 0.04)
                - correctionRatio * 0.14
                - withdrawRatio * 0.18
                - Math.Min(0.04, negative / (double)uses * 0.04);
            if (correction + withdraw >= 2) adjustment -= 0.025;
            return Math.Max(-0.18, Math.Min(0.05, adjustment));
        }

        public static List<KnowledgeV2QualityItem> GetQualityItems(string seller)
        {
            var aggregates = GetAggregates(seller);
            var records = KnowledgeEngineV2Repository.LoadAll(seller)
                .Where(x => x != null && !string.Equals(x.Status, "deleted", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var result = new List<KnowledgeV2QualityItem>();
            foreach (var record in records)
            {
                Aggregate aggregate;
                aggregates.TryGetValue(record.Id ?? string.Empty, out aggregate);
                aggregate = aggregate ?? new Aggregate();
                int sent;
                int acceptedEvidence;
                int correctionEvidence;
                int withdrawEvidence;
                int sendFailed;
                DateTime lastUsed;
                string lastEvidence;
                lock (aggregate)
                {
                    sent = aggregate.Sent;
                    acceptedEvidence = aggregate.Accepted;
                    correctionEvidence = aggregate.Correction;
                    withdrawEvidence = aggregate.Withdraw;
                    sendFailed = aggregate.SendFailed;
                    lastUsed = aggregate.LastUsedAt;
                    lastEvidence = aggregate.LastEvidence;
                }
                var useCount = Math.Max(0, record.UseCount) + sent;
                var accepted = Math.Max(0, record.AcceptedCount) + acceptedEvidence;
                var correction = Math.Max(0, record.CorrectionCount) + correctionEvidence;
                var withdraw = Math.Max(0, record.WithdrawCount) + withdrawEvidence;
                var correctionRate = (correction + withdraw) / (double)Math.Max(1, useCount);
                var acceptedRatio = accepted / (double)Math.Max(1, useCount);
                var quality = Clamp(record.Confidence * 0.55
                    + record.Authority * 0.25
                    + 0.20
                    + Math.Min(0.08, acceptedRatio * 0.08)
                    - correction / (double)Math.Max(1, useCount) * 0.35
                    - withdraw / (double)Math.Max(1, useCount) * 0.45);
                var status = "健康";
                if (useCount >= 3 && (quality < 0.62 || correction + withdraw >= 2 || correctionRate >= 0.20)) status = "低质量";
                else if (useCount >= 2 && (quality < 0.76 || correction > 0 || withdraw > 0)) status = "观察";
                else if (useCount == 0) status = "未使用";

                result.Add(new KnowledgeV2QualityItem
                {
                    KnowledgeId = record.Id,
                    Title = record.Title,
                    Type = record.Type,
                    UseCount = useCount,
                    AcceptedCount = accepted,
                    CorrectionCount = correction,
                    WithdrawCount = withdraw,
                    SendFailureCount = sendFailed,
                    CorrectionRate = correctionRate,
                    QualityScore = quality,
                    LastUsedAt = lastUsed,
                    HealthStatus = status,
                    LastEvidence = lastEvidence ?? string.Empty
                });
            }
            return result
                .OrderBy(x => x.HealthStatus == "低质量" ? 0 : (x.HealthStatus == "观察" ? 1 : (x.HealthStatus == "未使用" ? 3 : 2)))
                .ThenBy(x => x.QualityScore)
                .ThenByDescending(x => x.UseCount)
                .ToList();
        }

        public static List<KnowledgeV2FeedbackEventRow> GetRecentEvents(string seller, string knowledgeId, int maxCount)
        {
            var state = GetState(ResolveShopRequired(seller));
            knowledgeId = Clean(knowledgeId);
            var limit = Math.Max(1, Math.Min(100, maxCount <= 0 ? 20 : maxCount));
            lock (state.Sync)
            {
                if (knowledgeId.Length == 0)
                    return state.Db.Select(typeof(KnowledgeV2FeedbackEventRow),
                        "order by CreatedAtTicks desc, Id desc limit ?", limit)
                        .OfType<KnowledgeV2FeedbackEventRow>().ToList();
                return state.Db.Select(typeof(KnowledgeV2FeedbackEventRow),
                    "where KnowledgeId = ? order by CreatedAtTicks desc, Id desc limit ?",
                    knowledgeId, limit).OfType<KnowledgeV2FeedbackEventRow>().ToList();
            }
        }

        private static void AppendEvent(string seller, string buyer, string knowledgeId,
            string eventType, string question, string answer, string evidence)
        {
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            var row = new KnowledgeV2FeedbackEventRow
            {
                Id = Guid.NewGuid().ToString("N"),
                KnowledgeId = Clean(knowledgeId),
                Seller = Clean(seller),
                Buyer = Clean(buyer),
                EventType = Clean(eventType).ToLowerInvariant(),
                Question = Truncate(question, 800),
                Answer = Truncate(answer, 1400),
                Evidence = Truncate(evidence, 500),
                CreatedAtTicks = DateTime.Now.Ticks,
                CloudUtcTicks = DateTime.UtcNow.Ticks
            };
            // Serialize writes with cold-cache construction and publication.
            lock (state.Sync)
            {
                state.Db.SaveOneRecord(row);
                AggregateCache cached;
                if (AggregateCaches.TryGetValue(shop.ShopKey, out cached)
                    && cached != null && cached.ByKnowledgeId != null
                    && cached.ExpiresUtc > DateTime.UtcNow)
                {
                    ApplyEventToAggregate(cached.ByKnowledgeId, row);
                    TouchAggregateCache(cached);
                }
            }

            if (Interlocked.Increment(ref _cleanupCounter) % 200 == 0)
            {
                try
                {
                    var cutoff = DateTime.Now.AddDays(-180).Ticks;
                    lock (state.Sync)
                    {
                        state.Db.Execute("delete from KnowledgeV2FeedbackEventRow where CreatedAtTicks < ?", cutoff);
                        state.Db.Execute("delete from KnowledgeV2FeedbackAckRow where CreatedAtTicks < ?", cutoff);
                        AggregateCache ignored;
                        AggregateCaches.TryRemove(shop.ShopKey, out ignored);
                    }
                }
                catch { }
            }
        }

        private static ConcurrentDictionary<string, Aggregate> GetAggregates(string seller)
        {
            EnsureRuntimeCacheTimer();
            var shop = ResolveShopRequired(seller);
            AggregateCache cached;
            if (AggregateCaches.TryGetValue(shop.ShopKey, out cached)
                && cached != null && cached.ByKnowledgeId != null && cached.ExpiresUtc > DateTime.UtcNow)
            {
                TouchAggregateCache(cached);
                return cached.ByKnowledgeId;
            }

            var state = GetState(shop);
            lock (state.Sync)
            {
                if (AggregateCaches.TryGetValue(shop.ShopKey, out cached)
                    && cached != null && cached.ByKnowledgeId != null && cached.ExpiresUtc > DateTime.UtcNow)
                {
                    TouchAggregateCache(cached);
                    return cached.ByKnowledgeId;
                }

                var result = new ConcurrentDictionary<string, Aggregate>(StringComparer.Ordinal);
                var nowLocal = DateTime.Now;
                var localCutoff = nowLocal.AddDays(-180).Ticks;
                var utcCutoff = nowLocal.ToUniversalTime().AddDays(-180).Ticks;
                var page = state.Db.Select(typeof(KnowledgeV2FeedbackEventRow),
                    "where (CreatedAtTicks >= ? or (CreatedAtTicks <= 0 and CloudUtcTicks >= ?)) "
                    + "order by CreatedAtTicks desc, Id desc limit ?",
                    localCutoff, utcCutoff, FeedbackAggregateReadPageSize)
                    .OfType<KnowledgeV2FeedbackEventRow>().ToList();

                // Aggregate in bounded pages while holding the same repository lock used by
                // AppendEvent. This preserves a consistent view without materializing 180 days
                // of raw feedback rows into one large List.
                while (page.Count > 0)
                {
                    foreach (var x in page.Where(x => x != null && !string.IsNullOrWhiteSpace(x.KnowledgeId)
                        && FeedbackUtcTicks(x) >= utcCutoff))
                        ApplyEventToAggregate(result, x);

                    if (page.Count < FeedbackAggregateReadPageSize) break;
                    var last = page[page.Count - 1];
                    page = state.Db.Select(typeof(KnowledgeV2FeedbackEventRow),
                        "where (CreatedAtTicks >= ? or (CreatedAtTicks <= 0 and CloudUtcTicks >= ?)) "
                        + "and (CreatedAtTicks < ? or (CreatedAtTicks = ? and Id < ?)) "
                        + "order by CreatedAtTicks desc, Id desc limit ?",
                        localCutoff, utcCutoff, last.CreatedAtTicks, last.CreatedAtTicks,
                        last.Id ?? string.Empty, FeedbackAggregateReadPageSize)
                        .OfType<KnowledgeV2FeedbackEventRow>().ToList();
                }

                var nowUtc = DateTime.UtcNow;
                var next = new AggregateCache
                {
                    ByKnowledgeId = result,
                    ExpiresUtc = nowUtc.AddMinutes(1),
                    LastAccessUtcTicks = nowUtc.Ticks
                };
                AggregateCaches[shop.ShopKey] = next;
                return next.ByKnowledgeId;
            }
        }

        private static void TouchAggregateCache(AggregateCache cache)
        {
            if (cache != null)
                Interlocked.Exchange(ref cache.LastAccessUtcTicks, DateTime.UtcNow.Ticks);
        }

        private static long AggregateCacheLastAccessUtcTicks(AggregateCache cache)
        {
            return cache == null ? 0L : Interlocked.Read(ref cache.LastAccessUtcTicks);
        }

        private static int TrimRuntimeCaches(DateTime nowUtc, int maxAggregateCacheShops)
        {
            if (nowUtc == DateTime.MinValue) nowUtc = DateTime.UtcNow;
            if (maxAggregateCacheShops < 1) maxAggregateCacheShops = 1;
            var removed = 0;

            // A TTL is not reclamation by itself. Remove expired entries and then
            // enforce a process-wide LRU bound across shops. Compare-and-remove keeps
            // a concurrently rebuilt cache from being deleted by an older snapshot.
            foreach (var pair in AggregateCaches.ToArray())
            {
                if (pair.Value != null && pair.Value.ExpiresUtc > nowUtc) continue;
                if (((ICollection<KeyValuePair<string, AggregateCache>>)AggregateCaches).Remove(pair))
                    removed++;
            }

            var liveCaches = AggregateCaches.ToArray();
            var remaining = liveCaches.Length;
            foreach (var pair in liveCaches.OrderBy(x => AggregateCacheLastAccessUtcTicks(x.Value))
                .ThenBy(x => x.Key, StringComparer.Ordinal))
            {
                if (remaining <= maxAggregateCacheShops) break;
                if (((ICollection<KeyValuePair<string, AggregateCache>>)AggregateCaches).Remove(pair))
                {
                    remaining--;
                    removed++;
                }
            }

            removed += TrimPendingReplies(DateTime.Now, MaxPendingFeedbackReplies, true);
            return removed;
        }

        internal static int TrimRuntimeCachesForTesting(int maxAggregateCacheShops, DateTime nowUtc)
        {
            return TrimRuntimeCaches(nowUtc, maxAggregateCacheShops);
        }

        private static int TrimPendingReplies(DateTime now, int maxEntries, bool force)
        {
            if (maxEntries < 1) maxEntries = 1;
            var entries = Pending.ToArray();
            if (!force && entries.Length < 200) return 0;
            var removed = 0;
            var cutoff = now.AddMinutes(-5);
            foreach (var pair in entries)
            {
                if (pair.Value != null && pair.Value.SentAt >= cutoff) continue;
                if (((ICollection<KeyValuePair<string, PendingReply>>)Pending).Remove(pair))
                    removed++;
            }

            var count = Pending.Count;
            if (count > maxEntries)
            {
                foreach (var pair in Pending.ToArray()
                    .OrderBy(x => x.Value == null ? DateTime.MinValue : x.Value.SentAt)
                    .Take(count - maxEntries))
                {
                    if (((ICollection<KeyValuePair<string, PendingReply>>)Pending).Remove(pair))
                        removed++;
                }
            }
            return removed;
        }

        private static string AnswerVersion(string answer)
        {
            answer = Clean(answer);
            // The ledger retains at most 1400 characters. An exactly capped
            // value might be truncated, so do not use it as version evidence.
            if (answer.Length == 0 || answer.Length >= 1400) return null;
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(answer))).Replace("-", "");
        }

        private static void ApplyEventToAggregate(ConcurrentDictionary<string, Aggregate> target, KnowledgeV2FeedbackEventRow row)
        {
            if (target == null || row == null || string.IsNullOrWhiteSpace(row.KnowledgeId)) return;
            var item = target.GetOrAdd(row.KnowledgeId, _ => new Aggregate());
            lock (item)
            {
                Accumulate(item, row);
                var version = AnswerVersion(row.Answer);
                if (version == null) return;
                Aggregate exact;
                if (!item.ByAnswer.TryGetValue(version, out exact))
                    item.ByAnswer[version] = exact = new Aggregate();
                Accumulate(exact, row);
            }
        }

        private static void Accumulate(Aggregate item, KnowledgeV2FeedbackEventRow row)
        {
            var type = (row.EventType ?? string.Empty).Trim().ToLowerInvariant();
            if (type == "sent") item.Sent++;
            else if (type == "accepted") item.Accepted++;
            else if (type == "correction") item.Correction++;
            else if (type == "withdrawal") item.Withdraw++;
            else if (type == "buyer_negative") item.Negative++;
            else if (type == "send_failed") item.SendFailed++;
            var at = SafeDate(row.CreatedAtTicks);
            if (type == "sent" && at > item.LastUsedAt) item.LastUsedAt = at;
            if (at >= item.LastEvidenceAt)
            {
                item.LastEvidenceAt = at;
                item.LastEvidence = type + (string.IsNullOrWhiteSpace(row.Evidence) ? string.Empty : "：" + row.Evidence);
            }
        }

        private static StoreState GetState(ShopContext shop)
        {
            EnsureRuntimeCacheTimer();
            return Stores.GetOrAdd(shop.ShopKey, _ =>
            {
                var root = Paths.GetKnowledgeRoot(shop);
                if (!Directory.Exists(root)) Directory.CreateDirectory(root);
                var path = Path.Combine(root, "knowledge-feedback-v2.db");
                var state = new StoreState { Path = path };
                state.Db = new SQLiteHelper(path, new List<Type>
                {
                    typeof(KnowledgeV2FeedbackEventRow), typeof(KnowledgeV2FeedbackCursorRow), typeof(KnowledgeV2FeedbackAckRow)
                })
                {
                    ExternalOperationLock = state.Sync
                };
                return state;
            });
        }

        private static ShopContext ResolveShopRequired(string seller)
        {
            var current = ShopSettingsScope.Current;
            var shop = current ?? ShopContextLocator.ResolveBySellerNick(Clean(seller));
            if (shop == null || !shop.HasStableSellerId || string.IsNullOrWhiteSpace(shop.ShopKey)
                || (!DirectOrderIdentityResolver.IdentityEquals(shop.SellerNick, seller)
                    && !DirectOrderIdentityResolver.IdentityEquals(shop.DisplayName, seller)))
                throw new InvalidOperationException("Knowledge V2 feedback无法确定当前店铺身份。");
            return shop;
        }

        private static bool TryGetPending(string seller, string buyer, out PendingReply pending)
        {
            pending = null;
            seller = Clean(seller);
            buyer = Clean(buyer);
            var shop = ResolveShopRequired(seller);
            if (!Pending.TryGetValue(PendingKey(shop.ShopKey, buyer), out pending) || pending == null)
            {
                var matches = Pending.Values.Where(x => x != null
                    && string.Equals(x.ShopKey, shop.ShopKey, StringComparison.Ordinal)
                    && string.Equals(x.Seller, seller, StringComparison.Ordinal)
                    && BuyerIdentityAliasService.AreEquivalent(seller, x.Buyer, buyer))
                    .Take(2).ToList();
                if (matches.Count != 1) return false;
                pending = matches[0];
            }
            if (pending.SentAt < DateTime.Now.AddMinutes(-3))
            {
                RemovePending(pending);
                pending = null;
                return false;
            }
            return true;
        }

        private static bool IsAfterSend(PendingReply pending, DateTime messageTime)
        {
            return pending != null && messageTime != DateTime.MinValue
                && messageTime >= pending.SentAt
                && messageTime <= DateTime.Now.AddSeconds(5)
                && messageTime - pending.SentAt <= TimeSpan.FromMinutes(3);
        }

        private static string FeedbackAckKey(string scope, string epoch, string id)
        {
            return scope.Length + ":" + scope + ":" + epoch + ":" + id;
        }

        private static long FeedbackUtcTicks(KnowledgeV2FeedbackEventRow row)
        {
            return row.CloudUtcTicks > 0 ? row.CloudUtcTicks
                : DateTime.SpecifyKind(new DateTime(row.CreatedAtTicks), DateTimeKind.Local).ToUniversalTime().Ticks;
        }

        internal static JObject BuildCloudFeedbackRequest(string seller, string scope)
        {
            var state = GetState(ResolveShopRequired(seller));
            lock (state.Sync)
            {
                var cursor = state.Db.ReadOneRecord<KnowledgeV2FeedbackCursorRow>(x => x.Id == scope);
                var epoch = cursor == null ? string.Empty : cursor.Epoch ?? string.Empty;
                var nowLocal = DateTime.Now;
                var localCutoff = nowLocal.AddDays(-180).Ticks;
                var utcCutoff = nowLocal.ToUniversalTime().AddDays(-180).Ticks;
                var outgoing = new JArray();

                var page = state.Db.Select(typeof(KnowledgeV2FeedbackEventRow),
                    "where CreatedAtTicks >= ? order by CreatedAtTicks asc, Id asc limit ?",
                    localCutoff, FeedbackAggregateReadPageSize)
                    .OfType<KnowledgeV2FeedbackEventRow>().ToList();
                while (page.Count > 0 && outgoing.Count < 200)
                {
                    var ackKeys = page.Select(x => FeedbackAckKey(scope, epoch, x.Id)).ToList();
                    var acknowledged = ReadAckIdsByIds(state.Db, ackKeys);
                    foreach (var x in page)
                    {
                        var ackKey = FeedbackAckKey(scope, epoch, x.Id);
                        if (acknowledged.Contains(ackKey)) continue;
                        outgoing.Add(new JObject
                        {
                            ["Id"] = x.Id, ["KnowledgeId"] = x.KnowledgeId,
                            ["EventType"] = x.EventType, ["UtcTicks"] = FeedbackUtcTicks(x)
                        });
                        if (outgoing.Count >= 200) break;
                    }

                    if (outgoing.Count >= 200 || page.Count < FeedbackAggregateReadPageSize) break;
                    var last = page[page.Count - 1];
                    page = state.Db.Select(typeof(KnowledgeV2FeedbackEventRow),
                        "where CreatedAtTicks >= ? and (CreatedAtTicks > ? or (CreatedAtTicks = ? and Id > ?)) "
                        + "order by CreatedAtTicks asc, Id asc limit ?",
                        localCutoff, last.CreatedAtTicks, last.CreatedAtTicks,
                        last.Id ?? string.Empty, FeedbackAggregateReadPageSize)
                        .OfType<KnowledgeV2FeedbackEventRow>().ToList();
                }

                // Preserve the canonical Id order and digest bytes while streaming through SHA-256.
                long retainedCount = 0;
                string digest;
                using (var sha = SHA256.Create())
                {
                    var first = true;
                    var digestPage = state.Db.Select(typeof(KnowledgeV2FeedbackEventRow),
                        "where (CreatedAtTicks >= ? or (CreatedAtTicks <= 0 and CloudUtcTicks >= ?)) "
                        + "order by Id asc limit ?",
                        localCutoff, utcCutoff, FeedbackAggregateReadPageSize)
                        .OfType<KnowledgeV2FeedbackEventRow>().ToList();
                    while (digestPage.Count > 0)
                    {
                        foreach (var x in digestPage)
                        {
                            if (x == null || FeedbackUtcTicks(x) < utcCutoff) continue;
                            retainedCount++;
                            var canonical = string.Join("\n", new[]
                            {
                                x.Id, Convert.ToBase64String(Encoding.UTF8.GetBytes(x.KnowledgeId ?? string.Empty)),
                                x.EventType, FeedbackUtcTicks(x).ToString(System.Globalization.CultureInfo.InvariantCulture)
                            });
                            AppendFeedbackDigestLine(sha, canonical, ref first);
                        }

                        if (digestPage.Count < FeedbackAggregateReadPageSize) break;
                        var lastId = digestPage[digestPage.Count - 1].Id ?? string.Empty;
                        digestPage = state.Db.Select(typeof(KnowledgeV2FeedbackEventRow),
                            "where (CreatedAtTicks >= ? or (CreatedAtTicks <= 0 and CloudUtcTicks >= ?)) "
                            + "and Id > ? order by Id asc limit ?",
                            localCutoff, utcCutoff, lastId, FeedbackAggregateReadPageSize)
                            .OfType<KnowledgeV2FeedbackEventRow>().ToList();
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    digest = BitConverter.ToString(sha.Hash).Replace("-", string.Empty).ToLowerInvariant();
                }

                return new JObject
                {
                    ["epoch"] = epoch,
                    ["cursor"] = Math.Max(0L, cursor == null ? 0L : cursor.Cursor),
                    ["events"] = outgoing,
                    ["local_event_count"] = retainedCount,
                    ["local_event_digest"] = digest
                };
            }
        }

        internal static bool ApplyCloudFeedbackResponse(string seller, string scope, JObject request, JObject response)
        {
            var shop = ResolveShopRequired(seller);
            var epoch = (string)response["epoch"];
            var cursor = response["cursor"];
            var page = response["events"] as JArray;
            var acks = response["ack_ids"] as JArray;
            var hasMore = response["has_more"];
            var resetRequiredToken = response["reset_required"];
            var resetRequired = resetRequiredToken != null
                && resetRequiredToken.Type == JTokenType.Boolean && resetRequiredToken.Value<bool>();
            var resubmitLocalEventsToken = response["resubmit_local_events"];
            var resubmitLocalEvents = resubmitLocalEventsToken != null
                && resubmitLocalEventsToken.Type == JTokenType.Boolean && resubmitLocalEventsToken.Value<bool>();
            Guid epochId;
            if (!Guid.TryParseExact(epoch, "N", out epochId) || epochId == Guid.Empty
                || cursor == null || cursor.Type != JTokenType.Integer || cursor.Value<long>() < 0
                || page == null || page.Count > 200 || acks == null || hasMore == null || hasMore.Type != JTokenType.Boolean
                || (resetRequiredToken != null && resetRequiredToken.Type != JTokenType.Boolean)
                || (resubmitLocalEventsToken != null && resubmitLocalEventsToken.Type != JTokenType.Boolean)
                || (resubmitLocalEvents && !resetRequired)
                || (epoch == (string)request["epoch"] && cursor.Value<long>() < request["cursor"].Value<long>() && !resetRequired))
                throw new InvalidDataException("反馈同步响应无效，未更新游标。");
            var submitted = ((JArray)request["events"]).Select(x => (string)x["Id"]).ToList();
            if (acks.Any(x => x.Type != JTokenType.String)
                || acks.Count != submitted.Count || !new HashSet<string>(submitted, StringComparer.Ordinal).SetEquals(acks.Values<string>()))
                throw new InvalidDataException("反馈同步确认未覆盖完整提交批次。");
            var incoming = new List<KnowledgeV2FeedbackEventRow>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var types = new HashSet<string>(new[] { "sent", "send_failed", "accepted", "correction", "withdrawal", "buyer_negative" }, StringComparer.Ordinal);
            foreach (var item in page)
            {
                var id = (string)item["Id"];
                var kid = (string)item["KnowledgeId"];
                var type = (string)item["EventType"];
                var ticks = item["UtcTicks"];
                Guid eventId;
                if (!Guid.TryParseExact(id, "N", out eventId) || eventId == Guid.Empty || !seen.Add(id)
                    || string.IsNullOrWhiteSpace(kid) || kid.Length > 200 || !types.Contains(type)
                    || ticks == null || ticks.Type != JTokenType.Integer || ticks.Value<long>() <= 0
                    || ticks.Value<long>() > DateTime.UtcNow.AddMinutes(5).Ticks)
                    throw new InvalidDataException("反馈同步事件无效。");
                var utc = ticks.Value<long>();
                incoming.Add(new KnowledgeV2FeedbackEventRow
                {
                    Id = id, KnowledgeId = kid, EventType = type, Seller = shop.SellerNick,
                    Buyer = string.Empty, Question = string.Empty, Answer = string.Empty,
                    Evidence = "cloud_synced_statistic", CloudUtcTicks = utc,
                    CreatedAtTicks = new DateTime(utc, DateTimeKind.Utc).ToLocalTime().Ticks
                });
            }
            var state = GetState(shop);
            lock (state.Sync)
            {
                var prior = state.Db.ReadOneRecord<KnowledgeV2FeedbackCursorRow>(x => x.Id == scope);
                if ((prior == null ? string.Empty : prior.Epoch ?? string.Empty) != (string)request["epoch"]
                    || (prior == null ? 0L : prior.Cursor) != request["cursor"].Value<long>())
                    throw new InvalidOperationException("反馈同步游标已变化，拒绝迟到响应。");
                var existing = ReadExistingEventsByIds(state.Db, incoming.Select(x => x.Id));
                var writes = new List<object>();
                foreach (var row in incoming)
                {
                    KnowledgeV2FeedbackEventRow old;
                    if (existing.TryGetValue(row.Id, out old))
                    {
                        if (old.KnowledgeId != row.KnowledgeId || old.EventType != row.EventType || FeedbackUtcTicks(old) != row.CloudUtcTicks)
                            throw new InvalidDataException("云端反馈与本地同ID事件冲突。");
                    }
                    else writes.Add(row);
                    writes.Add(new KnowledgeV2FeedbackAckRow { Id = FeedbackAckKey(scope, epoch, row.Id), CreatedAtTicks = row.CreatedAtTicks });
                }
                foreach (var id in submitted.Where(x => !seen.Contains(x)))
                    writes.Add(new KnowledgeV2FeedbackAckRow { Id = FeedbackAckKey(scope, epoch, id), CreatedAtTicks = DateTime.Now.Ticks });
                writes.Add(new KnowledgeV2FeedbackCursorRow { Id = scope, Epoch = epoch, Cursor = cursor.Value<long>() });
                if (resubmitLocalEvents)
                {
                    var ackPrefix = FeedbackAckKey(scope, epoch, string.Empty);
                    state.Db.Execute(
                        "delete from KnowledgeV2FeedbackAckRow where substr(Id,1,?) = ?",
                        ackPrefix.Length, ackPrefix);
                }
                // Event rows, acknowledgement and cursor are durable in the SAME SQLite transaction.
                state.Db.SaveRecordsInTransaction(writes);
                AggregateCache ignored;
                AggregateCaches.TryRemove(shop.ShopKey, out ignored);
            }
            return hasMore.Value<bool>() || submitted.Count == 200;
        }

        internal static List<KnowledgeV2FeedbackEventRow> ExportEvents(string seller)
        {
            var state = GetState(ResolveShopRequired(seller));
            lock (state.Sync)
                return state.Db.ReadRecords<KnowledgeV2FeedbackEventRow>(null)
                    .Where(x => x != null).OrderBy(x => x.CreatedAtTicks).ToList();
        }

        internal static void ValidateBackupEvents(IEnumerable<KnowledgeV2FeedbackEventRow> events, IEnumerable<KnowledgeV2Record> records)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var knowledgeIds = new HashSet<string>((records ?? Enumerable.Empty<KnowledgeV2Record>())
                .Where(x => x != null).Select(x => x.Id), StringComparer.Ordinal);
            var types = new HashSet<string>(new[] { "sent", "send_failed", "accepted", "correction", "withdrawal", "buyer_negative" }, StringComparer.Ordinal);
            foreach (var row in events ?? Enumerable.Empty<KnowledgeV2FeedbackEventRow>())
            {
                Guid eventId;
                if (row == null || !Guid.TryParseExact(row.Id, "N", out eventId) || eventId == Guid.Empty
                    || !ids.Add(row.Id) || !knowledgeIds.Contains(row.KnowledgeId)
                    || !types.Contains(row.EventType) || row.CreatedAtTicks <= 0
                    || row.CreatedAtTicks > DateTime.Now.AddMinutes(5).Ticks
                    || row.CloudUtcTicks < 0 || row.CloudUtcTicks > DateTime.UtcNow.AddMinutes(5).Ticks
                    || (row.Question ?? string.Empty).Length > 800 || (row.Answer ?? string.Empty).Length > 1400
                    || (row.Evidence ?? string.Empty).Length > 500)
                    throw new InvalidDataException("知识包反馈事件无效、重复或没有对应知识。");
            }
        }

        internal static int MergeBackupEvents(string seller, string sourceShopKey, IEnumerable<KnowledgeV2FeedbackEventRow> events)
        {
            var shop = ResolveShopRequired(seller);
            if (!string.Equals(shop.ShopKey, sourceShopKey, StringComparison.Ordinal))
                throw new InvalidOperationException("反馈备份仅允许恢复到原店铺。");
            var records = KnowledgeEngineV2Repository.LoadAll(seller);
            var incoming = (events ?? Enumerable.Empty<KnowledgeV2FeedbackEventRow>()).ToList();
            ValidateBackupEvents(incoming, records);
            if (incoming.Any(x => !DirectOrderIdentityResolver.IdentityEquals(x.Seller, shop.SellerNick)
                && !DirectOrderIdentityResolver.IdentityEquals(x.Seller, shop.DisplayName)))
                throw new InvalidDataException("反馈事件卖家身份不匹配。");
            var state = GetState(shop);
            lock (state.Sync)
            {
                var existing = ReadExistingEventsByIds(state.Db, incoming.Select(x => x.Id));
                var cutoff = DateTime.UtcNow.AddDays(-180).Ticks;
                var additions = new List<object>();
                foreach (var row in incoming.Where(x => FeedbackUtcTicks(x) >= cutoff))
                {
                    KnowledgeV2FeedbackEventRow old;
                    if (!existing.TryGetValue(row.Id, out old))
                    {
                        additions.Add(row);
                        continue;
                    }
                    if (old.KnowledgeId != row.KnowledgeId || old.EventType != row.EventType
                        || FeedbackUtcTicks(old) != FeedbackUtcTicks(row))
                        throw new InvalidDataException("反馈备份包含与当前事件同ID但内容冲突的记录。");
                    // Cloud statistical mirrors deliberately omit private evidence.
                    // Restoring the original same-shop backup can safely enrich them.
                    if (old.Evidence == "cloud_synced_statistic" && row.Evidence != "cloud_synced_statistic")
                        additions.Add(row);
                }
                if (additions.Count > 0)
                {
                    state.Db.SaveRecordsInTransaction(additions);
                    AggregateCache ignored;
                    AggregateCaches.TryRemove(shop.ShopKey, out ignored);
                }
                return additions.Count;
            }
        }

        private static HashSet<string> ReadAckIdsByIds(SQLiteHelper db, IEnumerable<string> ids)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            var values = (ids ?? Enumerable.Empty<string>())
                .Select(Clean).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            const int batchSize = 400;
            for (var offset = 0; offset < values.Count; offset += batchSize)
            {
                var batch = values.Skip(offset).Take(batchSize).ToList();
                var query = "where Id in (" + string.Join(",", Enumerable.Repeat("?", batch.Count)) + ")";
                foreach (var row in db.Select(typeof(KnowledgeV2FeedbackAckRow), query, batch.Cast<object>().ToArray())
                    .OfType<KnowledgeV2FeedbackAckRow>())
                {
                    if (row != null && !string.IsNullOrWhiteSpace(row.Id)) result.Add(row.Id);
                }
            }
            return result;
        }

        private static Dictionary<string, KnowledgeV2FeedbackEventRow> ReadExistingEventsByIds(
            SQLiteHelper db, IEnumerable<string> ids)
        {
            var result = new Dictionary<string, KnowledgeV2FeedbackEventRow>(StringComparer.Ordinal);
            var values = (ids ?? Enumerable.Empty<string>())
                .Select(Clean).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            const int batchSize = 400;
            for (var offset = 0; offset < values.Count; offset += batchSize)
            {
                var batch = values.Skip(offset).Take(batchSize).ToList();
                var query = "where Id in (" + string.Join(",", Enumerable.Repeat("?", batch.Count)) + ")";
                foreach (var row in db.Select(typeof(KnowledgeV2FeedbackEventRow), query, batch.Cast<object>().ToArray())
                    .OfType<KnowledgeV2FeedbackEventRow>())
                {
                    if (row != null && !string.IsNullOrWhiteSpace(row.Id)) result[row.Id] = row;
                }
            }
            return result;
        }

        private static void AppendFeedbackDigestLine(SHA256 sha, string line, ref bool first)
        {
            if (!first)
            {
                var separator = new byte[] { 10 };
                sha.TransformBlock(separator, 0, separator.Length, separator, 0);
            }
            var bytes = Encoding.UTF8.GetBytes(line ?? string.Empty);
            if (bytes.Length > 0) sha.TransformBlock(bytes, 0, bytes.Length, bytes, 0);
            first = false;
        }

        private static bool IsCurrentPending(PendingReply pending)
        {
            // Feedback that leaves a reply pending cannot use compare-and-remove.
            // Recheck the exact candidate before claiming the signal instead.
            PendingReply current;
            return Pending.TryGetValue(PendingKey(pending.ShopKey, pending.Buyer), out current)
                && ReferenceEquals(current, pending);
        }

        private static bool RemovePending(PendingReply pending)
        {
            if (pending == null) return false;
            // Compare-and-remove: an old acknowledgement must never remove a newer reply.
            return ((ICollection<KeyValuePair<string, PendingReply>>)Pending).Remove(
                new KeyValuePair<string, PendingReply>(PendingKey(pending.ShopKey, pending.Buyer), pending));
        }

        private static void CleanupPending()
        {
            TrimPendingReplies(DateTime.Now, MaxPendingFeedbackReplies, false);
        }

        private static bool IsPositiveAcknowledgement(string value)
        {
            var compact = Compact(value);
            if (compact.Length > 16) return false;
            var tokens = new[] { "谢谢", "感谢", "明白了", "解决了", "已解决", "问题解决了" };
            return tokens.Any(x => string.Equals(compact, x, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsNegativeReaction(string value)
        {
            var compact = Compact(value);
            var tokens = new[] { "不是", "不对", "错了", "不行", "不能", "没用", "还是不对", "不支持", "不可以", "搞错", "答非所问" };
            return tokens.Any(x => compact.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static string PendingKey(string shopKey, string buyer)
        {
            shopKey = Clean(shopKey);
            return shopKey.Length + ":" + shopKey + Clean(buyer);
        }

        private static string Compact(string value)
        {
            return new string(Clean(value).Where(ch => !char.IsWhiteSpace(ch) && !char.IsPunctuation(ch)).ToArray()).ToLowerInvariant();
        }

        private static string Clean(string value) { return (value ?? string.Empty).Trim(); }
        private static string Truncate(string value, int max)
        {
            value = Clean(value);
            return value.Length <= max ? value : value.Substring(0, max);
        }
        private static DateTime SafeDate(long ticks)
        {
            try { return ticks <= 0 ? DateTime.MinValue : new DateTime(ticks); }
            catch { return DateTime.MinValue; }
        }
        private static double Clamp(double value) { return double.IsNaN(value) || double.IsInfinity(value) ? 0 : Math.Max(0, Math.Min(1, value)); }
    }
}
