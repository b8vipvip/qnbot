using Bot.ChatRecord;
using Bot.ShopScope;
using BotLib;
using BotLib.Db.Sqlite;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Bot.ChromeNs
{
    internal sealed class SendDeliveryWatchdogPendingRow
    {
        [PrimaryKey] public string Id { get; set; }
        public string ShopKey { get; set; }
        public string Seller { get; set; }
        public string Buyer { get; set; }
        public string Question { get; set; }
        public string Answer { get; set; }
        public string Source { get; set; }
        public long DetectedAtTicks { get; set; }
        public long AnswerReadyAtTicks { get; set; }
        public long WatchStartedAtTicks { get; set; }
        public int Started { get; set; }
        public int PhysicalAttemptStarted { get; set; }
        public string PhysicalAttemptId { get; set; }
        public long SubmissionAcceptedTicks { get; set; }
        public string SubmissionEvidence { get; set; }
        public int SupersededByManual { get; set; }
        public int Terminal { get; set; }
        public int Delivered { get; set; }
        public int ReplyTraceUploaded { get; set; }
        public long UpdatedAtTicks { get; set; }
    }

    internal static class SendDeliveryWatchdog
    {
        private const int VerifyDelayMilliseconds = 9000;
        private static readonly ConcurrentDictionary<string, PendingDelivery> Pending =
            new ConcurrentDictionary<string, PendingDelivery>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, DateTime> KnownBotAnswers =
            new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);
        private static readonly object StoreSync = new object();
        private static readonly object PendingIdentitySync = new object();
        private static int _storeReady;
        private static int _recoveryLoaded;
        private static long _lastRecoveryAttemptUtcTicks;
        private static readonly long RecoveryRetryIntervalTicks = TimeSpan.FromSeconds(5).Ticks;

        private sealed class PendingDelivery
        {
            public string Id;
            public string ShopKey;
            public readonly object Sync = new object();
            public int Terminal;
            public bool TerminalDelivered;
            public int VerificationScheduled;
            public ShopContext Shop;
            public string Seller;
            public string Buyer;
            public string Question;
            public string Answer;
            public string Source;
            public DateTime DetectedAt;
            public DateTime AnswerReadyAt;
            public DateTime WatchStartedAt;
            public int Started;
            public int PhysicalAttemptStarted;
            public long PhysicalAttemptGeneration;
            public string PhysicalAttemptId;
            public long SubmissionAcceptedTicks;
            public string SubmissionEvidence;
            public int SupersededByManual;
            // In-memory gate: do not publish a terminal failure until a manual
            // takeover marker has been confirmed durable in SQLite.
            public int ManualTakeoverPersisted;
        }

        private static void EnsureStoreInitialized()
        {
            if (Volatile.Read(ref _storeReady) != 0) return;
            lock (StoreSync)
            {
                if (_storeReady != 0) return;
                DbHelper.Db.Execute("create table if not exists SendDeliveryWatchdogPendingRow (Id text primary key not null,ShopKey text,Seller text,Buyer text,Question text,Answer text,Source text,DetectedAtTicks integer not null default 0,AnswerReadyAtTicks integer not null default 0,WatchStartedAtTicks integer not null default 0,Started integer not null default 0,PhysicalAttemptStarted integer not null default 0,PhysicalAttemptId text,SubmissionAcceptedTicks integer not null default 0,SubmissionEvidence text,SupersededByManual integer not null default 0,Terminal integer not null default 0,Delivered integer not null default 0,ReplyTraceUploaded integer not null default 0,UpdatedAtTicks integer not null default 0)");
                try
                {
                    DbHelper.Db.Execute("alter table SendDeliveryWatchdogPendingRow add column Delivered integer not null default 0");
                }
                catch (Exception ex)
                {
                    if ((ex.Message ?? string.Empty).IndexOf("duplicate column name", StringComparison.OrdinalIgnoreCase) < 0)
                        throw;
                }
                try
                {
                    // Existing rows with Started=1 predate the physical-attempt field and
                    // must be treated as uncertain in-flight sends. New rows explicitly persist 0.
                    DbHelper.Db.Execute("alter table SendDeliveryWatchdogPendingRow add column PhysicalAttemptStarted integer not null default 1");
                }
                catch (Exception ex)
                {
                    if ((ex.Message ?? string.Empty).IndexOf("duplicate column name", StringComparison.OrdinalIgnoreCase) < 0)
                        throw;
                }
                try
                {
                    // Existing terminal rows may predate reliable source metadata. Do not
                    // upload historical/manual traffic as new Bot replies on upgrade.
                    DbHelper.Db.Execute("alter table SendDeliveryWatchdogPendingRow add column ReplyTraceUploaded integer not null default 1");
                    DbHelper.Db.Execute("update SendDeliveryWatchdogPendingRow set ReplyTraceUploaded=0 where Terminal=0");
                }
                catch (Exception ex)
                {
                    if ((ex.Message ?? string.Empty).IndexOf("duplicate column name", StringComparison.OrdinalIgnoreCase) < 0)
                        throw;
                }
                try
                {
                    DbHelper.Db.Execute("alter table SendDeliveryWatchdogPendingRow add column PhysicalAttemptId text");
                }
                catch (Exception ex)
                {
                    if ((ex.Message ?? string.Empty).IndexOf("duplicate column name", StringComparison.OrdinalIgnoreCase) < 0)
                        throw;
                }
                DbHelper.Db.Execute("create index if not exists IX_SendDeliveryWatchdogPending_ReplyTrace on SendDeliveryWatchdogPendingRow(ReplyTraceUploaded,Terminal,Delivered,ShopKey,UpdatedAtTicks)");
                DbHelper.Db.Execute("create index if not exists IX_SendDeliveryWatchdogPending_ShopBuyer on SendDeliveryWatchdogPendingRow(ShopKey,Seller,Buyer,Terminal,UpdatedAtTicks)");
                DbHelper.Db.Execute("create index if not exists IX_SendDeliveryWatchdogPending_Active on SendDeliveryWatchdogPendingRow(Terminal,UpdatedAtTicks)");
                DbHelper.Db.Execute("delete from SendDeliveryWatchdogPendingRow where Terminal<>0 and (Delivered=0 or ReplyTraceUploaded<>0) and UpdatedAtTicks<?",
                    DateTime.Now.AddDays(-30).Ticks);
                _storeReady = 1;
            }
        }

        // The durable send ledger is the reply trace outbox. A network failure or
        // process restart must not discard a confirmed send before HTTP acknowledgement.
        internal static List<SendDeliveryWatchdogPendingRow> ReadUnuploadedReplyShops()
        {
            EnsureStoreInitialized();
            lock (StoreSync)
                return (DbHelper.Db.Select(typeof(SendDeliveryWatchdogPendingRow),
                    "where Terminal<>0 and Delivered<>0 and ReplyTraceUploaded=0 and PhysicalAttemptStarted<>0 group by ShopKey")
                    ?? new List<object>()).OfType<SendDeliveryWatchdogPendingRow>().ToList();
        }

        internal static List<SendDeliveryWatchdogPendingRow> ReadUnuploadedReplies(string shopKey, string seller, int limit)
        {
            EnsureStoreInitialized();
            lock (StoreSync)
                return (DbHelper.Db.Select(typeof(SendDeliveryWatchdogPendingRow),
                    "where ShopKey=? and Seller=? and Terminal<>0 and Delivered<>0 and ReplyTraceUploaded=0 and PhysicalAttemptStarted<>0 order by UpdatedAtTicks,Id limit ?",
                    shopKey, seller, Math.Max(1, Math.Min(100, limit))) ?? new List<object>())
                    .OfType<SendDeliveryWatchdogPendingRow>().ToList();
        }

        internal static void AcknowledgeReplyTraces(string shopKey, IEnumerable<string> ids)
        {
            EnsureStoreInitialized();
            lock (StoreSync)
                foreach (var id in ids)
                    DbHelper.Db.Execute("update SendDeliveryWatchdogPendingRow set ReplyTraceUploaded=1 where ShopKey=? and Id=? and Terminal<>0 and Delivered<>0", shopKey, id);
        }

        private static DateTime SafeTicks(long ticks)
        {
            try { return ticks <= 0 ? DateTime.MinValue : new DateTime(ticks); }
            catch { return DateTime.MinValue; }
        }

        private static bool PersistPending(PendingDelivery pending)
        {
            if (pending == null || string.IsNullOrWhiteSpace(pending.Id)) return false;
            Exception lastError = null;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    EnsureStoreInitialized();
                    var row = new SendDeliveryWatchdogPendingRow
                    {
                        Id = pending.Id,
                        ShopKey = pending.ShopKey ?? (pending.Shop == null ? string.Empty : pending.Shop.ShopKey),
                        Seller = pending.Seller ?? string.Empty,
                        Buyer = pending.Buyer ?? string.Empty,
                        Question = pending.Question ?? string.Empty,
                        Answer = pending.Answer ?? string.Empty,
                        Source = pending.Source ?? string.Empty,
                        DetectedAtTicks = pending.DetectedAt == DateTime.MinValue ? 0 : pending.DetectedAt.Ticks,
                        AnswerReadyAtTicks = pending.AnswerReadyAt == DateTime.MinValue ? 0 : pending.AnswerReadyAt.Ticks,
                        WatchStartedAtTicks = pending.WatchStartedAt == DateTime.MinValue ? 0 : pending.WatchStartedAt.Ticks,
                        Started = Interlocked.CompareExchange(ref pending.Started, 0, 0),
                        PhysicalAttemptStarted = Interlocked.CompareExchange(ref pending.PhysicalAttemptStarted, 0, 0),
                        PhysicalAttemptId = pending.PhysicalAttemptId,
                        SubmissionAcceptedTicks = Interlocked.Read(ref pending.SubmissionAcceptedTicks),
                        SubmissionEvidence = pending.SubmissionEvidence ?? string.Empty,
                        SupersededByManual = Interlocked.CompareExchange(ref pending.SupersededByManual, 0, 0),
                        Terminal = pending.Terminal,
                        ReplyTraceUploaded = MessageProcessingTraceService.IsOperatorSource(pending.Source) ? 1 : 0,
                        UpdatedAtTicks = DateTime.Now.Ticks
                    };
                    lock (StoreSync)
                        DbHelper.Db.SaveRecordsInTransaction(new List<object> { row });
                    return true;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (attempt < 2) Thread.Sleep(40 * (attempt + 1));
                }
            }
            Log.ErrorWithMaxCount("持久化发送回显监控检查点失败：" + (lastError == null ? "unknown" : lastError.GetType().Name), 10);
            return false;
        }

        private static void SchedulePendingPersistenceRetry(PendingDelivery pending)
        {
            if (pending == null) return;
            Task.Run(async () =>
            {
                for (var attempt = 0; attempt < 6; attempt++)
                {
                    await Task.Delay(500 * (attempt + 1)).ConfigureAwait(false);
                    lock (pending.Sync)
                    {
                        PendingDelivery current;
                        if (pending.Terminal != 0
                            || !Pending.TryGetValue(pending.Id, out current)
                            || !ReferenceEquals(current, pending))
                            return;
                        if (PersistPending(pending))
                        {
                            if (Interlocked.CompareExchange(ref pending.SupersededByManual, 0, 0) != 0)
                                Interlocked.Exchange(ref pending.ManualTakeoverPersisted, 1);
                            return;
                        }
                    }
                }
                var detail = Interlocked.Read(ref pending.SubmissionAcceptedTicks) > 0
                    ? "千牛已接受发送动作，但提交证据检查点多次持久化失败"
                    : "人工接管状态检查点多次持久化失败";
                Log.ErrorWithMaxCount(detail + "；保留回显监控并等待后续证据: " + pending.Id, 10);
            });
        }

        private static bool PersistTerminal(PendingDelivery pending, bool delivered = false)
        {
            if (pending == null || string.IsNullOrWhiteSpace(pending.Id)) return false;
            Exception lastError = null;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    EnsureStoreInitialized();
                    lock (StoreSync)
                    {
                        DbHelper.Db.Execute("update SendDeliveryWatchdogPendingRow set Terminal=1,Delivered=?,SubmissionEvidence=?,SubmissionAcceptedTicks=?,UpdatedAtTicks=? where Id=?",
                            delivered ? 1 : 0, pending.SubmissionEvidence ?? string.Empty,
                            Interlocked.Read(ref pending.SubmissionAcceptedTicks), DateTime.Now.Ticks, pending.Id);
                        var persisted = (DbHelper.Db.Select(typeof(SendDeliveryWatchdogPendingRow),
                            "where Id = ? limit 1", pending.Id) ?? new List<object>())
                            .OfType<SendDeliveryWatchdogPendingRow>().FirstOrDefault();
                        var stored = persisted != null && persisted.Terminal != 0
                            && persisted.Delivered == (delivered ? 1 : 0);
                        if (stored) pending.TerminalDelivered = delivered;
                        return stored;
                    }
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (attempt < 2) Thread.Sleep(40 * (attempt + 1));
                }
            }
            Log.ErrorWithMaxCount("持久化发送回显监控终态失败：" + (lastError == null ? "unknown" : lastError.GetType().Name), 10);
            return false;
        }

        private static void RememberKnownBotAnswer(PendingDelivery pending)
        {
            if (pending == null || string.IsNullOrWhiteSpace(pending.ShopKey)) return;
            KnownBotAnswers[AnswerKey(pending.Seller, pending.Buyer, pending.Answer, pending.ShopKey)] =
                DateTime.Now.AddMinutes(2);
            CleanupKnownAnswers();
        }

        // The watchdog never replays a send. After restart it only resumes the
        // read-only seller-echo check for a physical attempt that had already started.
        private static void EnsureRecovered()
        {
            try
            {
                EnsureStoreInitialized();
                if (Volatile.Read(ref _recoveryLoaded) != 0) return;
                var attemptTicks = DateTime.UtcNow.Ticks;
                var priorAttemptTicks = Interlocked.Read(ref _lastRecoveryAttemptUtcTicks);
                if (attemptTicks - priorAttemptTicks < RecoveryRetryIntervalTicks
                    || Interlocked.CompareExchange(ref _lastRecoveryAttemptUtcTicks,
                        attemptTicks, priorAttemptTicks) != priorAttemptTicks)
                    return;

                var recoveries = new List<Tuple<PendingDelivery, int>>();
                var unresolved = false;
                lock (StoreSync)
                {
                    if (_recoveryLoaded != 0) return;
                    var now = DateTime.Now;
                    var recentDelivered = (DbHelper.Db.Select(typeof(SendDeliveryWatchdogPendingRow),
                        "where Terminal<>0 and Delivered<>0 and UpdatedAtTicks>=?",
                        now.AddMinutes(-2).Ticks) ?? new List<object>())
                        .OfType<SendDeliveryWatchdogPendingRow>().ToList();
                    foreach (var delivered in recentDelivered)
                    {
                        if (delivered == null || string.IsNullOrWhiteSpace(delivered.ShopKey)
                            || string.IsNullOrWhiteSpace(delivered.Answer)) continue;
                        var terminalAt = SafeTicks(delivered.UpdatedAtTicks);
                        if (terminalAt == DateTime.MinValue) continue;
                        var expiresAt = terminalAt.AddMinutes(2);
                        if (expiresAt < now) continue;
                        KnownBotAnswers[AnswerKey(delivered.Seller, delivered.Buyer,
                            delivered.Answer, delivered.ShopKey)] = expiresAt;
                    }
                    CleanupKnownAnswers();
                    var rows = (DbHelper.Db.Select(typeof(SendDeliveryWatchdogPendingRow),
                        "where Terminal=0 order by UpdatedAtTicks desc") ?? new List<object>())
                        .OfType<SendDeliveryWatchdogPendingRow>().ToList();
                    foreach (var row in rows)
                    {
                        if (row == null || string.IsNullOrWhiteSpace(row.Id)
                            || string.IsNullOrWhiteSpace(row.ShopKey)
                            || Pending.ContainsKey(row.Id)) continue;
                        var shop = ResolveShop(row.Seller, row.ShopKey);
                        if (shop == null)
                        {
                            unresolved = true;
                            continue;
                        }
                        var pending = new PendingDelivery
                        {
                            Id = row.Id,
                            ShopKey = row.ShopKey,
                            Shop = shop,
                            Seller = row.Seller ?? string.Empty,
                            Buyer = row.Buyer ?? string.Empty,
                            Question = row.Question ?? string.Empty,
                            Answer = row.Answer ?? string.Empty,
                            Source = row.Source ?? string.Empty,
                            DetectedAt = SafeTicks(row.DetectedAtTicks),
                            AnswerReadyAt = SafeTicks(row.AnswerReadyAtTicks),
                            WatchStartedAt = SafeTicks(row.WatchStartedAtTicks),
                            Started = row.Started,
                            PhysicalAttemptStarted = row.PhysicalAttemptStarted,
                            PhysicalAttemptId = RestorePhysicalAttemptId(row),
                            SubmissionAcceptedTicks = row.SubmissionAcceptedTicks,
                            SubmissionEvidence = row.SubmissionEvidence ?? string.Empty,
                            SupersededByManual = row.SupersededByManual,
                            ManualTakeoverPersisted = row.SupersededByManual != 0 ? 1 : 0
                        };
                        if (!Pending.TryAdd(pending.Id, pending)) continue;
                        if (pending.Started == 0 || pending.PhysicalAttemptStarted == 0)
                        {
                            // A pre-send expectation without a durable physical-dispatch marker
                            // is not proof a click happened. Expire it instead of restarting or
                            // duplicating a reply. Old rows are migrated conservatively above.
                            pending.Terminal = 1;
                            if (!PersistTerminal(pending))
                            {
                                PendingDelivery ignored;
                                Pending.TryRemove(pending.Id, out ignored);
                                unresolved = true;
                                continue;
                            }
                            PendingDelivery removed;
                            Pending.TryRemove(pending.Id, out removed);
                            continue;
                        }
                        if (pending.WatchStartedAt == DateTime.MinValue)
                        {
                            pending.WatchStartedAt = DateTime.Now;
                            if (!PersistPending(pending))
                            {
                                PendingDelivery ignored;
                                Pending.TryRemove(pending.Id, out ignored);
                                unresolved = true;
                                continue;
                            }
                        }
                        var elapsed = Math.Max(0d, (DateTime.Now - pending.WatchStartedAt).TotalMilliseconds);
                        var remaining = elapsed >= VerifyDelayMilliseconds
                            ? 0 : VerifyDelayMilliseconds - (int)elapsed;
                        recoveries.Add(Tuple.Create(pending, remaining));
                    }
                }

                // Activate outside StoreSync: Activate serializes against manual takeover
                // under each pending.Sync and persists through StoreSync. Reversing that
                // lock order would deadlock a concurrent manual takeover during recovery.
                foreach (var recovery in recoveries)
                {
                    if (Activate(recovery.Item1, recovery.Item2)) continue;
                    PendingDelivery ignored;
                    Pending.TryRemove(recovery.Item1.Id, out ignored);
                    unresolved = true;
                }
                if (!unresolved) Volatile.Write(ref _recoveryLoaded, 1);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("恢复发送回显监控检查点失败：" + ex.GetType().Name, 10);
            }
        }

        public static void InitializeForApp()
        {
            EnsureRecovered();
            // Shop profiles may finish loading after WPF startup. Retry for a short
            // bounded window so an idle shop can still resume a previous delivery check.
            Task.Run(async () =>
            {
                for (var attempt = 0; attempt < 6 && Volatile.Read(ref _recoveryLoaded) == 0; attempt++)
                {
                    await Task.Delay(5000).ConfigureAwait(false);
                    EnsureRecovered();
                }
            });
        }

        public static void OnBuyerMessageObserved(string seller, string buyer, DateTime observedAt)
        {
            EnsureRecovered();
        }

        public static bool ExpectDelivery(
            string seller,
            string buyer,
            string question,
            string answer,
            string source,
            DateTime detectedAt,
            DateTime answerReadyAt,
            bool force = false,
            string shopKey = null)
        {
            EnsureRecovered();
            answer = (answer ?? string.Empty).Trim();
            if (answer.Length == 0 || answer.StartsWith("错误：", StringComparison.Ordinal)) return false;

            seller = (seller ?? string.Empty).Trim();
            buyer = (buyer ?? string.Empty).Trim();
            if (seller.Length == 0 || buyer.Length == 0) return false;
            var shop = ResolveShop(seller, shopKey);
            if (shop == null) return false;

            bool botEnabledForShop;
            bool autoReplyEnabledForShop;
            using (ShopSettingsScope.Enter(shop, false))
            {
                botEnabledForShop = Params.Robot.CanUseRobotReal;
                autoReplyEnabledForShop = Params.Robot.GetIsAutoReply();
            }
            if (!botEnabledForShop || (!force && !autoReplyEnabledForShop)) return false;

            lock (PendingIdentitySync)
            {
                var existing = FindPending(shop, seller, buyer, answer);
                if (existing != null)
                {
                    lock (existing.Sync)
                    {
                        PendingDelivery current;
                        if (existing.Terminal != 0
                            || !Pending.TryGetValue(existing.Id, out current)
                            || !ReferenceEquals(current, existing)
                            || Interlocked.CompareExchange(ref existing.Started, 0, 0) != 0)
                            return false;
                        var outbound = MessageProcessingTraceService.ResolveOutboundSource(shop.ShopKey, seller, buyer);
                        existing.Question = outbound == null ? (question ?? existing.Question) : outbound.Question;
                        existing.Source = outbound == null ? (source ?? existing.Source) : outbound.Source;
                        return PersistPending(existing);
                    }
                }

                var readyAt = answerReadyAt == DateTime.MinValue ? DateTime.Now : answerReadyAt;
                var outboundSource = MessageProcessingTraceService.ResolveOutboundSource(shop.ShopKey, seller, buyer);
                var pending = new PendingDelivery
                {
                    Id = shop.ShopKey + "-" + Guid.NewGuid().ToString("N"),
                    ShopKey = shop.ShopKey,
                    Shop = shop,
                    Seller = seller,
                    Buyer = buyer,
                    Question = outboundSource == null ? (question ?? string.Empty) : outboundSource.Question,
                    Answer = answer,
                    Source = outboundSource == null ? (source ?? string.Empty) : outboundSource.Source,
                    DetectedAt = detectedAt == DateTime.MinValue ? readyAt : detectedAt,
                    AnswerReadyAt = readyAt,
                    WatchStartedAt = DateTime.MinValue,
                    Started = 0,
                    PhysicalAttemptStarted = 0,
                    SubmissionAcceptedTicks = 0,
                    SubmissionEvidence = string.Empty
                };
                if (!Pending.TryAdd(pending.Id, pending)) return false;
                if (!PersistPending(pending))
                {
                    PendingDelivery ignored;
                    Pending.TryRemove(pending.Id, out ignored);
                    return false;
                }
                Log.Info("已准备本店真实发送回显监控（等待物理发送标记）: shop=" + shop.ShopKey
                    + ", seller=" + pending.Seller + ", buyer=" + pending.Buyer
                    + ", watchdogId=" + pending.Id + ", force=" + force);
                return true;
            }
        }

        public static string EnsurePending(string seller, string buyer, string answer, string shopKey = null)
        {
            EnsureRecovered();
            seller = (seller ?? string.Empty).Trim();
            buyer = (buyer ?? string.Empty).Trim();
            answer = (answer ?? string.Empty).Trim();
            if (seller.Length == 0 || buyer.Length == 0 || answer.Length == 0) return string.Empty;
            var shop = ResolveShop(seller, shopKey);
            if (shop == null) return string.Empty;

            PendingDelivery pending;
            lock (PendingIdentitySync)
            {
                pending = FindPending(shop, seller, buyer, answer);
                // Claim the exact pending answer before another sender can reuse it.
                // The durable Started bit prevents a second concurrent dispatch.
                if (pending != null)
                {
                    lock (pending.Sync)
                    {
                        PendingDelivery current;
                        if (pending.Terminal != 0
                            || !Pending.TryGetValue(pending.Id, out current)
                            || !ReferenceEquals(current, pending)
                            || pending.Started != 0)
                            return string.Empty;
                        var outbound = MessageProcessingTraceService.ResolveOutboundSource(shop.ShopKey, seller, buyer);
                        if (outbound != null)
                        {
                            pending.Question = outbound.Question;
                            pending.Source = outbound.Source;
                        }
                        pending.WatchStartedAt = DateTime.Now;
                        Interlocked.Exchange(ref pending.Started, 1);
                        if (!PersistPending(pending))
                        {
                            Interlocked.Exchange(ref pending.Started, 0);
                            pending.WatchStartedAt = DateTime.MinValue;
                            return string.Empty;
                        }
                    }
                }
                else
                {
                    var now = DateTime.Now;
                    var outbound = MessageProcessingTraceService.ResolveOutboundSource(shop.ShopKey, seller, buyer);
                    pending = new PendingDelivery
                    {
                        Id = shop.ShopKey + "-" + Guid.NewGuid().ToString("N"),
                        ShopKey = shop.ShopKey,
                        Shop = shop,
                        Seller = seller,
                        Buyer = buyer,
                        Question = outbound == null ? string.Empty : outbound.Question,
                        Answer = answer,
                        Source = outbound == null ? "自动发送（来源未标注）" : outbound.Source,
                        DetectedAt = now,
                        AnswerReadyAt = now,
                        WatchStartedAt = now,
                        Started = 1,
                        PhysicalAttemptStarted = 0,
                        SubmissionAcceptedTicks = 0,
                        SubmissionEvidence = string.Empty
                    };
                    if (!Pending.TryAdd(pending.Id, pending)) return string.Empty;
                    if (!PersistPending(pending))
                    {
                        PendingDelivery ignored;
                        Pending.TryRemove(pending.Id, out ignored);
                        return string.Empty;
                    }
                }
            }
            return Activate(pending) ? pending.Id : string.Empty;
        }

        private static string RestorePhysicalAttemptId(SendDeliveryWatchdogPendingRow row)
        {
            // Older checkpoints stay uncertain; do not manufacture a new identity
            // during recovery for a dispatch that may already have happened.
            Guid parsed;
            return row != null && row.PhysicalAttemptStarted != 0
                && Guid.TryParseExact(row.PhysicalAttemptId, "N", out parsed) && parsed != Guid.Empty
                ? parsed.ToString("N")
                : null;
        }

        // A live transport callback cannot survive a process restart. Bind it to both
        // the exact in-memory row and its physical generation, not text or wall-clock time.
        internal sealed class CapturedPhysicalSend
        {
            internal readonly string WatchdogId;
            internal readonly object PendingIdentity;
            internal readonly long Generation;
            internal readonly string AttemptId;

            internal CapturedPhysicalSend(string watchdogId, object pendingIdentity, long generation, string attemptId)
            {
                WatchdogId = watchdogId;
                PendingIdentity = pendingIdentity;
                Generation = generation;
                AttemptId = attemptId;
            }
        }

        public static bool MarkPhysicalSendStarted(
            string seller, string buyer, string answer, string shopKey = null)
        {
            CapturedPhysicalSend ignored;
            return MarkPhysicalSendStartedCore(seller, buyer, answer, shopKey, null, out ignored);
        }

        internal static bool TryCapturePhysicalSendStarted(string seller, string buyer, string answer,
            string shopKey, string expectedWatchdogId, out CapturedPhysicalSend attempt)
        {
            attempt = null;
            if (string.IsNullOrWhiteSpace(shopKey) || string.IsNullOrWhiteSpace(expectedWatchdogId))
                return false;
            return MarkPhysicalSendStartedCore(seller, buyer, answer, shopKey, expectedWatchdogId, out attempt);
        }

        private static bool MarkPhysicalSendStartedCore(string seller, string buyer, string answer,
            string shopKey, string expectedWatchdogId, out CapturedPhysicalSend attempt)
        {
            attempt = null;
            EnsureRecovered();
            seller = (seller ?? string.Empty).Trim();
            buyer = (buyer ?? string.Empty).Trim();
            var normalized = Normalize(answer);
            shopKey = ScopeKey(seller, shopKey);
            if (seller.Length == 0 || buyer.Length == 0 || normalized.Length == 0 || shopKey.Length == 0)
                return false;

            var matches = Pending.Values.Where(x => x != null
                && string.Equals(x.ShopKey, shopKey, StringComparison.Ordinal)
                && string.Equals(x.Seller, seller, StringComparison.Ordinal)
                && string.Equals(x.Buyer, buyer, StringComparison.Ordinal)
                && Normalize(x.Answer) == normalized
                && x.Terminal == 0).ToList();
            if (matches.Count != 1) return false;
            var pending = matches[0];
            lock (pending.Sync)
            {
                PendingDelivery current;
                if (pending.Terminal != 0
                    || (expectedWatchdogId != null
                        && !string.Equals(pending.Id, expectedWatchdogId, StringComparison.Ordinal))
                    || !Pending.TryGetValue(pending.Id, out current)
                    || !ReferenceEquals(current, pending)) return false;
                if (!TryStartPhysicalAttemptLocked(pending, () => PersistPending(pending))) return false;
                if (expectedWatchdogId != null)
                    attempt = new CapturedPhysicalSend(
                        pending.Id, pending, pending.PhysicalAttemptGeneration, pending.PhysicalAttemptId);
                return true;
            }
        }

        private static bool TryStartPhysicalAttemptLocked(PendingDelivery pending, Func<bool> persist)
        {
            // A durable marker authorizes the first dispatch, not another click or send.
            // Fallback may acquire a fresh marker only after a durable rejected-attempt reset.
            if (pending.Started == 0 || pending.PhysicalAttemptStarted != 0) return false;
            pending.WatchStartedAt = DateTime.Now;
            pending.PhysicalAttemptGeneration++;
            // This identity names the physical attempt, not the reusable watchdog row.
            // Persist it together with the dispatch marker before authorizing any action.
            pending.PhysicalAttemptId = Guid.NewGuid().ToString("N");
            Interlocked.Exchange(ref pending.PhysicalAttemptStarted, 1);
            if (persist()) return true;
            Interlocked.Exchange(ref pending.PhysicalAttemptStarted, 0);
            pending.PhysicalAttemptId = null;
            pending.WatchStartedAt = DateTime.MinValue;
            return false;
        }

        // The caller may reset an attempt only after it has conclusive no-submission
        // evidence (platform rejection before dispatch, or the exact Bot-owned draft still
        // present after post-action verification). Partial/ambiguous dispatches must never
        // call this method; a failed durable reset must stop every fallback path.
        public static bool MarkPhysicalSendRejected(
            string seller, string buyer, string answer, string shopKey = null)
        {
            EnsureRecovered();
            seller = (seller ?? string.Empty).Trim();
            buyer = (buyer ?? string.Empty).Trim();
            var normalized = Normalize(answer);
            shopKey = ScopeKey(seller, shopKey);
            if (seller.Length == 0 || buyer.Length == 0 || normalized.Length == 0 || shopKey.Length == 0)
                return false;
            var matches = Pending.Values.Where(x => x != null
                && string.Equals(x.ShopKey, shopKey, StringComparison.Ordinal)
                && string.Equals(x.Seller, seller, StringComparison.Ordinal)
                && string.Equals(x.Buyer, buyer, StringComparison.Ordinal)
                && Normalize(x.Answer) == normalized
                && x.Terminal == 0).ToList();
            if (matches.Count != 1) return false;
            var pending = matches[0];
            lock (pending.Sync)
            {
                PendingDelivery current;
                if (pending.Terminal != 0 || pending.SubmissionAcceptedTicks > 0
                    || !Pending.TryGetValue(pending.Id, out current)
                    || !ReferenceEquals(current, pending)) return false;
                return TryResetPhysicalAttemptLocked(pending, () => PersistPending(pending));
            }
        }

        internal static bool TryResetRejectedPhysicalSend(CapturedPhysicalSend attempt)
        {
            if (attempt == null || string.IsNullOrWhiteSpace(attempt.WatchdogId)) return false;
            PendingDelivery pending;
            if (!Pending.TryGetValue(attempt.WatchdogId, out pending)
                || !ReferenceEquals(pending, attempt.PendingIdentity)) return false;

            lock (pending.Sync)
            {
                PendingDelivery current;
                if (pending.Terminal != 0 || pending.SubmissionAcceptedTicks > 0
                    || pending.PhysicalAttemptStarted == 0
                    || pending.PhysicalAttemptGeneration != attempt.Generation
                    || !Pending.TryGetValue(attempt.WatchdogId, out current)
                    || !ReferenceEquals(current, pending)) return false;

                // Allow a fallback only for this dispatch, not a newer generation.
                return TryResetPhysicalAttemptLocked(pending, () => PersistPending(pending));
            }
        }

        internal static bool TryCancelRejectedPhysicalSend(CapturedPhysicalSend attempt)
        {
            if (attempt == null || string.IsNullOrWhiteSpace(attempt.WatchdogId)) return false;
            PendingDelivery pending;
            if (!Pending.TryGetValue(attempt.WatchdogId, out pending)
                || !ReferenceEquals(pending, attempt.PendingIdentity)) return false;

            lock (pending.Sync)
            {
                PendingDelivery current;
                if (pending.Terminal != 0 || pending.SubmissionAcceptedTicks > 0
                    || pending.PhysicalAttemptStarted == 0
                    || pending.PhysicalAttemptGeneration != attempt.Generation
                    || !Pending.TryGetValue(attempt.WatchdogId, out current)
                    || !ReferenceEquals(current, pending)) return false;

                // There is no fallback on this transport rejection. Reset and retire
                // this row under its lock so another generation cannot slip between them.
                if (!TryResetPhysicalAttemptLocked(pending, () => PersistPending(pending))) return false;
                pending.Terminal = 1;
                if (!PersistTerminal(pending))
                {
                    pending.Terminal = 0;
                    return false;
                }
                PendingDelivery removed;
                return Pending.TryRemove(pending.Id, out removed) && ReferenceEquals(pending, removed);
            }
        }

        private static bool TryResetPhysicalAttemptLocked(PendingDelivery pending, Func<bool> persist)
        {
            if (pending.PhysicalAttemptStarted == 0) return true;
            var originalPhysicalStart = pending.WatchStartedAt;
            var originalAttemptId = pending.PhysicalAttemptId;
            var originalEvidence = pending.SubmissionEvidence;
            pending.PhysicalAttemptGeneration++;
            Interlocked.Exchange(ref pending.PhysicalAttemptStarted, 0);
            pending.WatchStartedAt = DateTime.MinValue;
            pending.PhysicalAttemptId = null;
            if (string.Equals(originalEvidence, UnattributedEchoEvidence, StringComparison.Ordinal))
                pending.SubmissionEvidence = string.Empty;
            if (persist()) return true;
            Interlocked.Exchange(ref pending.PhysicalAttemptStarted, 1);
            pending.WatchStartedAt = originalPhysicalStart;
            pending.PhysicalAttemptId = originalAttemptId;
            pending.SubmissionEvidence = originalEvidence;
            return false;
        }

        public static bool MarkSubmissionAccepted(
            string seller, string buyer, string answer, string evidence, string shopKey = null)
        {
            EnsureRecovered();
            seller = (seller ?? string.Empty).Trim();
            buyer = (buyer ?? string.Empty).Trim();
            answer = (answer ?? string.Empty).Trim();
            evidence = (evidence ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            var normalized = Normalize(answer);
            if (seller.Length == 0 || buyer.Length == 0 || normalized.Length == 0) return false;

            shopKey = ScopeKey(seller, shopKey);
            var matches = Pending
                .Where(pair => pair.Value != null
                    && string.Equals(pair.Value.ShopKey, shopKey, StringComparison.Ordinal)
                    && pair.Value.Terminal == 0
                    && pair.Value.Started != 0
                    && pair.Value.PhysicalAttemptStarted != 0
                    && string.Equals(pair.Value.Seller, seller, StringComparison.Ordinal)
                    && string.Equals(pair.Value.Buyer, buyer, StringComparison.Ordinal)
                    && Normalize(pair.Value.Answer) == normalized)
                .Select(pair => pair.Value)
                .ToList();

            // Stable composer clearing and text-only echo cannot select between
            // multiple same-text physical attempts (for example after recovery).
            if (matches.Count != 1) return false;

            var pending = matches[0];
            var now = DateTime.Now;
            lock (pending.Sync)
            {
                PendingDelivery current;
                if (pending.Terminal != 0
                    || pending.Started == 0
                    || pending.PhysicalAttemptStarted == 0
                    || !Pending.TryGetValue(pending.Id, out current)
                    || !ReferenceEquals(current, pending)) return false;
                pending.SubmissionEvidence = evidence;
                Interlocked.Exchange(ref pending.SubmissionAcceptedTicks, now.Ticks);
                if (!PersistPending(pending))
                {
                    // Keep the in-memory accepted proof so this process never reports
                    // a false send failure; retry the durable checkpoint before timeout.
                    SchedulePendingPersistenceRetry(pending);
                    Log.ErrorWithMaxCount("千牛已接受发送动作，但提交证据暂未落盘；已安排只读持久化重试: "
                        + pending.Id, 10);
                }
            }

            // Submission proof and timeout terminalization share the same per-delivery lock.
            // Whichever transition wins first defines the outcome; a late proof cannot mutate
            // a watchdog that has already been terminalized as failed/cancelled.
            KnownBotAnswers[AnswerKey(seller, buyer, answer, shopKey)] = now.AddMinutes(2);
            CleanupKnownAnswers();
            Log.Info("发送回显监控已记录千牛提交证据，继续等待真实卖家回显但禁止据此判失败/重发: shop="
                + shopKey + ", seller=" + seller + ", buyer=" + buyer
                + ", matchedWatchdogs=1, evidence=" + evidence);
            return true;
        }

        internal static bool IsCapturedPhysicalSendDelivered(CapturedPhysicalSend attempt)
        {
            var pending = attempt == null ? null : attempt.PendingIdentity as PendingDelivery;
            if (pending == null || !string.Equals(pending.Id, attempt.WatchdogId, StringComparison.Ordinal))
                return false;

            lock (pending.Sync)
            {
                return CanConfirmPendingEcho(pending)
                    && pending.PhysicalAttemptGeneration == attempt.Generation
                    && pending.Terminal != 0
                    && pending.TerminalDelivered;
            }
        }

        internal static bool MarkSubmissionAccepted(CapturedPhysicalSend attempt, string evidence)
        {
            var pending = attempt == null ? null : attempt.PendingIdentity as PendingDelivery;
            if (pending == null || !string.Equals(pending.Id, attempt.WatchdogId, StringComparison.Ordinal))
                return false;

            lock (pending.Sync)
            {
                if (!CanConfirmPendingEcho(pending) || pending.PhysicalAttemptGeneration != attempt.Generation)
                    return false;
                // A concurrent seller echo can already have settled this exact object.
                // Only a verified durable delivered terminal counts, never a text-cache hit.
                if (pending.Terminal != 0) return pending.TerminalDelivered;
                PendingDelivery current;
                if (!Pending.TryGetValue(pending.Id, out current) || !ReferenceEquals(current, pending))
                    return false;
                if (pending.SubmissionAcceptedTicks > 0) return true;

                pending.SubmissionEvidence = (evidence ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
                Interlocked.Exchange(ref pending.SubmissionAcceptedTicks, DateTime.Now.Ticks);
                if (!PersistPending(pending))
                    SchedulePendingPersistenceRetry(pending);
            }
            RememberKnownBotAnswer(pending);
            return true;
        }

        public static int CancelPending(string seller, string buyer, string answer, string reason, string shopKey = null,
            string watchdogId = null)
        {
            EnsureRecovered();
            shopKey = ScopeKey(seller, shopKey);
            var normalized = Normalize(answer);
            var matches = Pending
                .Where(pair => pair.Value != null
                    && string.Equals(pair.Value.ShopKey, shopKey, StringComparison.Ordinal)
                    && string.Equals(pair.Value.Seller, (seller ?? string.Empty).Trim(), StringComparison.Ordinal)
                    && string.Equals(pair.Value.Buyer, (buyer ?? string.Empty).Trim(), StringComparison.Ordinal)
                    && pair.Value.PhysicalAttemptStarted == 0
                    && (watchdogId == null || string.Equals(pair.Key, watchdogId, StringComparison.Ordinal))
                    && Normalize(pair.Value.Answer) == normalized)
                .ToList();
            var removedCount = 0;
            foreach (var pair in matches)
            {
                var pending = pair.Value;
                if (pending == null) continue;
                lock (pending.Sync)
                {
                    PendingDelivery current;
                    if (pending.Terminal != 0
                        || Interlocked.CompareExchange(ref pending.PhysicalAttemptStarted, 0, 0) != 0
                        || !Pending.TryGetValue(pair.Key, out current)
                        || !ReferenceEquals(current, pending)) continue;
                    PendingDelivery removed;
                    if (Pending.TryRemove(pair.Key, out removed) && ReferenceEquals(removed, pending))
                    {
                        pending.Terminal = 1;
                        PersistTerminal(pending);
                        removedCount++;
                    }
                }
            }
            if (removedCount > 0)
            {
                Log.Info("已取消本店未开始/不再有效的发送回显监控: shop=" + shopKey
                    + ", seller=" + seller + ", buyer=" + buyer + ", count=" + removedCount
                    + ", reason=" + (reason ?? string.Empty));
            }
            return removedCount;
        }

        public static int MarkManualTakeover(
            string seller, string buyer, string answer, string shopKey = null)
        {
            EnsureRecovered();
            shopKey = ScopeKey(seller, shopKey);
            var normalized = Normalize(answer);
            if (shopKey.Length == 0 || normalized.Length == 0) return 0;
            var matches = Pending.Values
                .Where(x => x != null
                    && string.Equals(x.ShopKey, shopKey, StringComparison.Ordinal)
                    && string.Equals(x.Seller, (seller ?? string.Empty).Trim(), StringComparison.Ordinal)
                    && string.Equals(x.Buyer, (buyer ?? string.Empty).Trim(), StringComparison.Ordinal)
                    && Normalize(x.Answer) == normalized)
                .ToList();
            var markedCount = 0;
            foreach (var pending in matches)
            {
                PendingDelivery observed;
                if (pending.Terminal != 0
                    || !Pending.TryGetValue(pending.Id, out observed)
                    || !ReferenceEquals(observed, pending)) continue;
                // Publish the human-takeover signal before waiting for the terminal
                // lock. If the watchdog has not yet sampled terminal state, it sees
                // this already-observed manual event and defers the negative result.
                Interlocked.Exchange(ref pending.ManualTakeoverPersisted, 0);
                Interlocked.Exchange(ref pending.SupersededByManual, 1);
                lock (pending.Sync)
                {
                    PendingDelivery current;
                    if (pending.Terminal != 0
                        || !Pending.TryGetValue(pending.Id, out current)
                        || !ReferenceEquals(current, pending)) continue;
                    if (!PersistPending(pending))
                    {
                        // Preserve the in-memory suppression immediately, then keep
                        // retrying the durable checkpoint. The watchdog must not
                        // terminalize a negative result while this write is outstanding.
                        SchedulePendingPersistenceRetry(pending);
                        Log.ErrorWithMaxCount("人工接管已在内存中生效，但持久化尚未确认；已安排检查点重试: "
                            + pending.Id, 10);
                    }
                    else
                    {
                        Interlocked.Exchange(ref pending.ManualTakeoverPersisted, 1);
                    }
                    markedCount++;
                }
            }
            if (markedCount > 0)
                Log.Info("本店发送回显监控已标记人工接管；后续仅核验是否已有提交证据，不产生重复发送失败告警: shop="
                    + shopKey + ", seller=" + seller + ", buyer=" + buyer + ", count=" + markedCount);
            return markedCount;
        }

        public static int CancelConversation(string seller, string buyer, string reason, string shopKey = null)
        {
            EnsureRecovered();
            shopKey = ScopeKey(seller, shopKey);
            var matches = Pending
                .Where(pair => pair.Value != null
                    && string.Equals(pair.Value.ShopKey, shopKey, StringComparison.Ordinal)
                    && string.Equals(pair.Value.Seller, (seller ?? string.Empty).Trim(), StringComparison.Ordinal)
                    && string.Equals(pair.Value.Buyer, (buyer ?? string.Empty).Trim(), StringComparison.Ordinal))
                .ToList();
            var removedCount = 0;
            foreach (var pair in matches)
            {
                var pending = pair.Value;
                if (pending == null) continue;
                lock (pending.Sync)
                {
                    PendingDelivery current;
                    if (pending.Terminal != 0
                        || !Pending.TryGetValue(pair.Key, out current)
                        || !ReferenceEquals(current, pending)) continue;
                    PendingDelivery removed;
                    if (Pending.TryRemove(pair.Key, out removed) && ReferenceEquals(removed, pending))
                    {
                        pending.Terminal = 1;
                        PersistTerminal(pending);
                        removedCount++;
                    }
                }
            }
            if (removedCount > 0)
            {
                Log.Info("人工介入后已取消本店发送回显监控: shop=" + shopKey
                    + ", seller=" + seller + ", buyer=" + buyer + ", count=" + removedCount
                    + ", reason=" + (reason ?? string.Empty));
            }
            return removedCount;
        }

        // Inherit the prepared answer's source when the transport expands it into
        // separate physical messages. Never claim or dispatch the unsplit answer.
        internal static IDisposable BeginSegmentTraceSource(ShopContext shop, string seller, string buyer, string answer)
        {
            if (shop == null) return null;
            var current = MessageProcessingTraceService.ResolveOutboundSource(shop.ShopKey, seller, buyer);
            if (current != null) return null;
            var pending = FindPending(shop, seller, buyer, answer);
            if (pending == null) return null;
            lock (pending.Sync)
            {
                if (pending.Terminal != 0) return null;
                return MessageProcessingTraceService.BeginOutboundSource(
                    shop.ShopKey, seller, buyer, pending.Question, pending.Source);
            }
        }

        // An order send may be confirmed by the exact, marked seller history only
        // after its local watchdog has already timed out. Reconcile that attempt's
        // ledger, not all same-text sends or an already-satisfied template segment.
        internal static void ReconcileVerifiedOrderDelivery(string seller, string buyer, string answer,
            string shopKey, DateTime notBefore)
        {
            try
            {
                shopKey = (shopKey ?? string.Empty).Trim();
                if (shopKey.Length == 0 || notBefore == DateTime.MinValue) return;
                EnsureStoreInitialized();
                var normalized = Normalize(answer);
                if (normalized.Length == 0
                    || ResolveShop(seller, shopKey) == null) return;
                if (ConfirmDeliveryCore(seller, buyer, answer, shopKey, notBefore)) return;
                lock (StoreSync)
                {
                    var matches = (DbHelper.Db.Select(typeof(SendDeliveryWatchdogPendingRow),
                        "where ShopKey=? and Seller=? and Buyer=? and Terminal<>0 and PhysicalAttemptStarted<>0 and WatchStartedAtTicks>=?",
                        shopKey, seller, buyer, notBefore.Ticks) ?? new List<object>())
                        .OfType<SendDeliveryWatchdogPendingRow>()
                        .Where(row => Normalize(row.Answer) == normalized).ToList();
                    if (matches.Count != 1 || matches[0].Delivered != 0
                        || MessageProcessingTraceService.IsOperatorSource(matches[0].Source)) return;
                    DbHelper.Db.Execute("update SendDeliveryWatchdogPendingRow set Delivered=1,ReplyTraceUploaded=0,SubmissionEvidence=?,UpdatedAtTicks=? where ShopKey=? and Id=? and Terminal<>0 and Delivered=0 and PhysicalAttemptStarted<>0",
                        "远端卖家历史精确回显确认", DateTime.Now.Ticks, shopKey, matches[0].Id);
                }
            }
            catch (Exception ex)
            {
                // A diagnostics failure must not change a verified send's business result.
                Log.ErrorWithMaxCount("远端确认的Bot回复日志补偿失败：" + ex.GetType().Name, 10);
            }
        }

        private static PendingDelivery FindPending(ShopContext shop, string seller, string buyer, string answer)
        {
            var normalized = Normalize(answer);
            return Pending.Values.FirstOrDefault(value => value != null
                && string.Equals(value.ShopKey, shop.ShopKey, StringComparison.Ordinal)
                && string.Equals(value.Seller, seller, StringComparison.Ordinal)
                && string.Equals(value.Buyer, buyer, StringComparison.Ordinal)
                && Normalize(value.Answer) == normalized);
        }

        private const string UnattributedEchoEvidence = "同内容回显未绑定本次发送";

        private static bool Activate(PendingDelivery pending, int delayMilliseconds = VerifyDelayMilliseconds)
        {
            if (pending == null) return false;
            var startedNow = Interlocked.CompareExchange(ref pending.Started, 1, 0) == 0;
            if (startedNow)
            {
                lock (pending.Sync)
                {
                    PendingDelivery current;
                    if (pending.Terminal != 0
                        || !Pending.TryGetValue(pending.Id, out current)
                        || !ReferenceEquals(current, pending))
                    {
                        Interlocked.Exchange(ref pending.Started, 0);
                        return false;
                    }
                    pending.WatchStartedAt = DateTime.Now;
                    if (!PersistPending(pending))
                    {
                        pending.WatchStartedAt = DateTime.MinValue;
                        Interlocked.Exchange(ref pending.Started, 0);
                        return false;
                    }
                }
            }
            else if (Interlocked.CompareExchange(ref pending.Started, 0, 0) == 0) return false;
            if (Interlocked.CompareExchange(ref pending.VerificationScheduled, 1, 0) != 0) return true;
            Log.Info("已启动本店真实发送回显监控: shop=" + pending.Shop.ShopKey
                + ", seller=" + pending.Seller + ", buyer=" + pending.Buyer
                + ", watchdogId=" + pending.Id);

            Task.Run(async () =>
            {
                await Task.Delay(Math.Max(0, delayMilliseconds));
                PendingDelivery current;
                if (!Pending.TryGetValue(pending.Id, out current)
                    || current == null || !ReferenceEquals(current, pending)) return;

                if (Interlocked.CompareExchange(ref pending.PhysicalAttemptStarted, 0, 0) == 0)
                {
                    Interlocked.Exchange(ref pending.VerificationScheduled, 0);
                    // The pre-send checkpoint is durable, but no physical click has yet
                    // been committed. Keep waiting for the actual dispatch marker.
                    Activate(pending, 1500);
                    return;
                }
                DateTime physicalStartedAt;
                long physicalGeneration;
                lock (pending.Sync)
                {
                    physicalStartedAt = pending.WatchStartedAt;
                    physicalGeneration = pending.PhysicalAttemptGeneration;
                }
                var physicalElapsed = physicalStartedAt == DateTime.MinValue
                    ? 0 : Math.Max(0d, (DateTime.Now - physicalStartedAt).TotalMilliseconds);
                if (physicalElapsed < VerifyDelayMilliseconds)
                {
                    Interlocked.Exchange(ref pending.VerificationScheduled, 0);
                    Activate(pending, Math.Max(250, VerifyDelayMilliseconds - (int)physicalElapsed));
                    return;
                }

                var unattributedEcho = false;
                using (ShopSettingsScope.Enter(pending.Shop))
                {
                    try
                    {
                        var qn = FindQn(pending.Shop, pending.Seller);
                        unattributedEcho = qn != null
                            && qn.HasRecentBotEcho(pending.Buyer, pending.Answer, physicalStartedAt);
                    }
                    catch (Exception ex)
                    {
                        Log.Info("本店发送回显监控检查异常: " + ex.Message);
                    }

                    long submissionTicks = 0;
                    bool supersededByManual = false;
                    var terminalUnattributedEcho = false;
                    var terminalPersistFailed = false;
                    var deferVerification = false;
                    var deferDelay = 1500;
                    lock (pending.Sync)
                    {
                        PendingDelivery currentPending;
                        if (pending.Terminal != 0
                            || !Pending.TryGetValue(pending.Id, out currentPending)
                            || !ReferenceEquals(currentPending, pending)) return;

                        // Recheck under the same lock as physical-dispatch and cancellation.
                        // A rejected DOM/HWND attempt may have reset the marker while the
                        // read-only seller-echo probe was running.
                        if (pending.PhysicalAttemptStarted == 0)
                        {
                            Interlocked.Exchange(ref pending.VerificationScheduled, 0);
                            deferVerification = true;
                        }
                        else
                        {
                            var latestPhysicalStart = pending.WatchStartedAt;
                            var latestElapsed = latestPhysicalStart == DateTime.MinValue
                                ? 0 : Math.Max(0d, (DateTime.Now - latestPhysicalStart).TotalMilliseconds);
                            if (pending.PhysicalAttemptGeneration != physicalGeneration
                                || latestPhysicalStart != physicalStartedAt || latestElapsed < VerifyDelayMilliseconds)
                            {
                                Interlocked.Exchange(ref pending.VerificationScheduled, 0);
                                deferVerification = true;
                                deferDelay = Math.Max(250, VerifyDelayMilliseconds - (int)latestElapsed);
                            }
                            else
                            {
                                submissionTicks = Interlocked.Read(ref pending.SubmissionAcceptedTicks);
                                supersededByManual = Interlocked.CompareExchange(ref pending.SupersededByManual, 0, 0) != 0;
                                var manualTakeoverPersisted =
                                    Interlocked.CompareExchange(ref pending.ManualTakeoverPersisted, 0, 0) != 0;
                                if (submissionTicks <= 0
                                    && supersededByManual && !manualTakeoverPersisted)
                                {
                                    // A transient database failure must not turn a known
                                    // manual takeover into a Bot-send failure after restart.
                                    Interlocked.Exchange(ref pending.VerificationScheduled, 0);
                                    deferVerification = true;
                                    deferDelay = 1500;
                                }
                                else
                                {
                                    pending.Terminal = 1;
                                    // A text cache is a duplicate warning, not evidence of
                                    // this dispatch. Preserve the warning on a DB retry even if
                                    // the cache entry expires, without promoting it to submission.
                                    terminalUnattributedEcho = submissionTicks <= 0 && !supersededByManual
                                        && (unattributedEcho || string.Equals(pending.SubmissionEvidence,
                                            UnattributedEchoEvidence, StringComparison.Ordinal));
                                    if (terminalUnattributedEcho)
                                        pending.SubmissionEvidence = UnattributedEchoEvidence;
                                    // Do not remove the in-memory checkpoint or publish a terminal
                                    // result until SQLite confirms the terminal row is durable.
                                    if (!PersistTerminal(pending, submissionTicks > 0))
                                    {
                                        pending.Terminal = 0;
                                        Interlocked.Exchange(ref pending.VerificationScheduled, 0);
                                        terminalPersistFailed = true;
                                    }
                                    else
                                    {
                                        PendingDelivery removed;
                                        if (!Pending.TryRemove(pending.Id, out removed) || !ReferenceEquals(removed, pending))
                                        {
                                            pending.Terminal = 0;
                                            Interlocked.Exchange(ref pending.VerificationScheduled, 0);
                                            terminalPersistFailed = true;
                                        }
                                    }
                                }
                            }
                        }
                    }
                    if (deferVerification)
                    {
                        Activate(pending, deferDelay);
                        return;
                    }
                    if (terminalPersistFailed)
                    {
                        Log.ErrorWithMaxCount("发送回显监控终态尚未持久化，保留原检查点并只读重试，不发布成功/失败结果: shop="
                            + pending.ShopKey + ", watchdogId=" + pending.Id, 10);
                        Activate(pending, 5000);
                        return;
                    }
                    if (submissionTicks > 0)
                    {
                        RememberKnownBotAnswer(pending);
                        ReplyQualityMetricsService.RecordSendResult(
                            true,
                            Math.Max(0, (long)(DateTime.Now - pending.DetectedAt).TotalMilliseconds));
                        var evidence = string.IsNullOrWhiteSpace(pending.SubmissionEvidence)
                            ? "发送动作后本次Bot精确草稿稳定清空"
                            : pending.SubmissionEvidence;
                        ResponseProgressTracker.MarkDeliveryConfirmed(
                            pending.Seller,
                            pending.Buyer,
                            pending.Answer,
                            "千牛已接收发送提交；实时卖家回显缺失，未据此判失败",
                            pending.Shop.ShopKey,
                            pending.DetectedAt);
                        Log.Info("[本店发送回显缺失但提交已确认] shop=" + pending.Shop.ShopKey
                            + ", seller=" + pending.Seller + ", buyer=" + pending.Buyer
                            + ", watchdogId=" + pending.Id + ", submissionAcceptedAt="
                            + new DateTime(submissionTicks).ToString("HH:mm:ss.fff")
                            + ", evidence=" + evidence
                            + "; 不生成发送失败异常，不触发同文本重发。");
                        return;
                    }

                    if (supersededByManual)
                    {
                        Log.Info("人工客服已接管当前会话；未观察到Bot提交证据，已抑制本次候选答案的发送失败告警: shop="
                            + pending.Shop.ShopKey + ", seller=" + pending.Seller + ", buyer=" + pending.Buyer
                            + ", watchdogId=" + pending.Id);
                        return;
                    }

                    if (terminalUnattributedEcho)
                    {
                        // Keep the durable physical checkpoint for recovery guards,
                        // but report neither proven delivery nor a definite failure.
                        Log.Info("本店发送结果待核验：同内容回显未绑定本次发送；保留物理检查点。shop="
                            + pending.ShopKey + ", watchdogId=" + pending.Id);
                        return;
                    }

                    ReplyQualityMetricsService.RecordSendResult(
                        false,
                        Math.Max(0, (long)(DateTime.Now - pending.DetectedAt).TotalMilliseconds));
                    var reason = "答案已经生成并进入自动发送流程，并且已真正进入发送动作，但在 "
                        + (VerifyDelayMilliseconds / 1000) + " 秒内既未取得本次发送的有效回显，"
                        + "也没有取得输入框稳定清空等千牛提交证据。"
                        + "可能是输入框/发送按钮操作未真正送达、回显事件缺失，或发送结果无法证明。";
                    ResponseProgressTracker.MarkDeliveryTimedOut(
                        pending.Seller, pending.Buyer, pending.Answer, reason, pending.Shop.ShopKey,
                        pending.DetectedAt);
                    Log.Error("[本店发送异常] shop=" + pending.Shop.ShopKey
                        + ", seller=" + pending.Seller + ", buyer=" + pending.Buyer
                        + ", watchdogId=" + pending.Id + ", reason=" + reason);
                    SendFailureAnomalyService.Queue(
                        pending.Seller, pending.Buyer, pending.Question, pending.Answer,
                        pending.Source, reason, pending.DetectedAt, pending.AnswerReadyAt, DateTime.Now);
                }
            });
            return true;
        }

        // Started is only the durable reservation claim. A markerless seller echo
        // cannot confirm delivery until the physical-send fence has actually been crossed.
        // Explicit configured suffix / Qianniu transport markers are handled separately
        // by the message observers and must not terminalize an undispatched reservation.
        private static bool CanConfirmPendingEcho(PendingDelivery pending)
        {
            return pending != null
                && Interlocked.CompareExchange(ref pending.Started, 0, 0) != 0
                && Interlocked.CompareExchange(ref pending.PhysicalAttemptStarted, 0, 0) != 0;
        }

        public static bool ConfirmDelivery(string seller, string buyer, string answer, string shopKey = null)
        {
            return ConfirmDeliveryCore(seller, buyer, answer, shopKey, null);
        }

        internal static bool ConfirmObservedSellerEcho(string seller, string buyer, string answer,
            string shopKey, QNChatMessage message, DateTime receivedAt)
        {
            DateTime sourceUpperBound;
            if (!IncomingMessageSafety.TryGetMessageTimeUpperBound(message, out sourceUpperBound))
                return false;
            return ConfirmDeliveryCore(seller, buyer, answer, shopKey, null,
                new ObservedSellerEcho(sourceUpperBound, receivedAt));
        }

        private sealed class ObservedSellerEcho
        {
            public readonly DateTime SourceUpperBound;
            public readonly DateTime ReceivedAt;

            public ObservedSellerEcho(DateTime sourceUpperBound, DateTime receivedAt)
            {
                SourceUpperBound = sourceUpperBound;
                ReceivedAt = receivedAt;
            }

            public bool CanConfirm(DateTime physicalStart)
            {
                return physicalStart != DateTime.MinValue
                    && ReceivedAt >= physicalStart
                    && SourceUpperBound >= physicalStart;
            }
        }

        private static bool ConfirmDeliveryCore(string seller, string buyer, string answer, string shopKey,
            DateTime? minimumPhysicalStart, ObservedSellerEcho rawEcho = null)
        {
            EnsureRecovered();
            shopKey = ScopeKey(seller, shopKey);
            var normalized = Normalize(answer);
            if (normalized.Length == 0) return false;

            var matched = Pending
                .Where(pair => pair.Value != null
                    && string.Equals(pair.Value.ShopKey, shopKey, StringComparison.Ordinal)
                    && CanConfirmPendingEcho(pair.Value)
                    && string.Equals(pair.Value.Seller, (seller ?? string.Empty).Trim(), StringComparison.Ordinal)
                    && string.Equals(pair.Value.Buyer, (buyer ?? string.Empty).Trim(), StringComparison.Ordinal)
                    && Normalize(pair.Value.Answer) == normalized)
                .ToList();

            // Text-only echo evidence cannot identify which of multiple physical attempts succeeded.
            // Leave ambiguous candidates pending for their independent verification.
            if (matched.Count > 1) return false;

            var confirmed = false;
            var confirmedCount = 0;
            foreach (var pair in matched)
            {
                var pending = pair.Value;
                if (pending == null) continue;
                PendingDelivery removed;
                lock (pending.Sync)
                {
                    PendingDelivery current;
                    if (pending.Terminal != 0
                        || !CanConfirmPendingEcho(pending)
                        || (rawEcho != null && !rawEcho.CanConfirm(pending.WatchStartedAt))
                        || (minimumPhysicalStart.HasValue
                            && (pending.WatchStartedAt < minimumPhysicalStart.Value
                                || MessageProcessingTraceService.IsOperatorSource(pending.Source)))
                        || !Pending.TryGetValue(pair.Key, out current)
                        || !ReferenceEquals(current, pending)) continue;
                    pending.Terminal = 1;
                    pending.SubmissionEvidence = "卖家消息回显确认";
                    if (!PersistTerminal(pending, true))
                    {
                        pending.Terminal = 0;
                        // Preserve the positive echo as evidence and retry the checkpoint,
                        // never resend just because the trace ledger could not be written.
                        pending.SubmissionEvidence = "卖家消息回显已确认，等待持久化";
                        Interlocked.Exchange(ref pending.SubmissionAcceptedTicks, DateTime.Now.Ticks);
                        SchedulePendingPersistenceRetry(pending);
                        confirmed = true;
                        continue;
                    }
                    if (!Pending.TryRemove(pair.Key, out removed) || !ReferenceEquals(removed, pending)) continue;
                }
                confirmed = true;
                confirmedCount++;
                ReplyQualityMetricsService.RecordSendResult(
                    true,
                    Math.Max(0, (long)(DateTime.Now - removed.DetectedAt).TotalMilliseconds));
                ResponseProgressTracker.MarkDeliveryConfirmed(
                    removed.Seller, removed.Buyer, removed.Answer,
                    "已通过卖家消息回显确认真实发送",
                    removed.ShopKey,
                    removed.DetectedAt);
            }
            if (confirmed)
            {
                KnownBotAnswers[AnswerKey(seller, buyer, answer, shopKey)] = DateTime.Now.AddMinutes(2);
                CleanupKnownAnswers();
                Log.Info("通过本店卖家消息回显确认Bot真实发送: shop=" + shopKey
                    + ", seller=" + seller + ", buyer=" + buyer
                    + ", matchedWatchdogs=" + confirmedCount);
                return true;
            }

            // A text-only cache hit cannot establish that the current order attempt
            // was reconciled. Let it continue to its scoped durable ledger lookup.
            if (rawEcho != null) return false;
            if (minimumPhysicalStart.HasValue) return false;
            DateTime expiresAt;
            return KnownBotAnswers.TryGetValue(AnswerKey(seller, buyer, answer, shopKey), out expiresAt)
                && expiresAt >= DateTime.Now;
        }

        internal static bool TryGetPhysicalEvidenceSince(string shopKey, string seller, string buyer, long physicalAttemptSinceTicks, out bool physicalEvidence)
        {
            physicalEvidence = true;
            try
            {
                EnsureStoreInitialized();
                lock (StoreSync)
                    // A failed SQLite step must reach the catch, not look like an empty result.
                    physicalEvidence = DbHelper.Db.ExecuteScalar<int>(
                        "select exists(select 1 from " + nameof(SendDeliveryWatchdogPendingRow) +
                        " where ShopKey=? and Seller=? and Buyer=? and (WatchStartedAtTicks>=? or WatchStartedAtTicks<=0) and (PhysicalAttemptStarted<>0 or Delivered<>0 or SubmissionAcceptedTicks>0))",
                        shopKey, seller, buyer, physicalAttemptSinceTicks) != 0;
                return true;
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("草稿恢复无法证明无物理发送证据：" + ex.GetType().Name, 20);
                return false;
            }
        }

        public static bool IsKnownBotAnswer(string seller, string buyer, string answer, string shopKey = null)
        {
            EnsureRecovered();
            DateTime expiresAt;
            return KnownBotAnswers.TryGetValue(AnswerKey(seller, buyer, answer, shopKey), out expiresAt)
                && expiresAt >= DateTime.Now;
        }

        private static QN FindQn(ShopContext shop, string seller)
        {
            if (shop == null) return null;
            var qn = ShopContextLocator.FindConnectedQnByShopKey(shop.ShopKey);
            if (qn == null || qn.Seller == null || qn.CDP == null || qn.CDP.IsShopIdentityRetired) return null;
            return string.Equals((qn.Seller.Nick ?? string.Empty).Trim(),
                (seller ?? string.Empty).Trim(), StringComparison.Ordinal)
                ? qn
                : null;
        }

        private static ShopContext ResolveShop(string seller, string shopKey = null)
        {
            seller = (seller ?? string.Empty).Trim();
            shopKey = (shopKey ?? string.Empty).Trim();
            if (shopKey.Length > 0)
            {
                try
                {
                    var exact = ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
                    return string.Equals((exact.SellerNick ?? string.Empty).Trim(),
                        seller, StringComparison.Ordinal) ? exact : null;
                }
                catch { return null; }
            }

            var current = ShopSettingsScope.Current;
            if (current != null)
            {
                return string.Equals((current.SellerNick ?? string.Empty).Trim(),
                    seller, StringComparison.Ordinal)
                    ? current
                    : null;
            }
            try { return ShopContextLocator.ResolveRuntimeBySellerNick(seller); }
            catch { return null; }
        }

        private static string ScopeKey(string seller, string shopKey = null)
        {
            shopKey = (shopKey ?? string.Empty).Trim();
            if (shopKey.Length > 0) return shopKey;
            var shop = ResolveShop(seller);
            return shop == null
                ? "unresolved:" + Guid.NewGuid().ToString("N")
                : shop.ShopKey;
        }

        private static void CleanupKnownAnswers()
        {
            var now = DateTime.Now;
            foreach (var pair in KnownBotAnswers)
            {
                if (pair.Value >= now) continue;
                // Remove only the observed expired value. A concurrent echo may
                // have refreshed this key after enumeration.
                ((ICollection<KeyValuePair<string, DateTime>>)KnownBotAnswers).Remove(pair);
            }
        }

        private static string ConversationKey(string seller, string buyer, string shopKey = null)
        {
            return ScopeKey(seller, shopKey) + "#" + (seller ?? string.Empty).Trim()
                + "#" + (buyer ?? string.Empty).Trim();
        }

        private static string AnswerKey(string seller, string buyer, string answer, string shopKey = null)
        {
            return ConversationKey(seller, buyer, shopKey) + "#" + Normalize(answer);
        }

        private static string Normalize(string value)
        {
            // AnswerKey is the single authority for Bot-owned seller-echo identity. Qianniu may add
            // a transport-only trailing [A] marker to the seller echo, while the confirmed outbound
            // body stored in the ledger does not carry it. Canonicalize that suffix here so every
            // producer/consumer of KnownBotAnswers converges on the same identity.
            value = BotOutboundMessageFormatter.StripAiMarker(value ?? string.Empty);
            value = Regex.Replace(value.Trim(), @"\s*\[A\]\s*$", string.Empty, RegexOptions.IgnoreCase);
            return Regex.Replace(value.Trim(), @"\s+", string.Empty);
        }
    }
}
