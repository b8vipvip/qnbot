using Bot.Automation.ChatDeskNs;
using Bot.Options;
using Bot.ShopScope;
using BotLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Bot.ChromeNs
{
    internal enum AutoDeliveryAttemptOutcome
    {
        Deferred = 0,
        Completed = 1,
        TerminalNoAction = 2,
        ConfirmationUncertain = 3
    }

    internal sealed class AutoDeliveryAttemptResult
    {
        public AutoDeliveryAttemptOutcome Outcome { get; set; }
        public string Reason { get; set; }

        public static AutoDeliveryAttemptResult Deferred(string reason)
        {
            return new AutoDeliveryAttemptResult { Outcome = AutoDeliveryAttemptOutcome.Deferred, Reason = reason ?? string.Empty };
        }

        public static AutoDeliveryAttemptResult Completed(string reason)
        {
            return new AutoDeliveryAttemptResult { Outcome = AutoDeliveryAttemptOutcome.Completed, Reason = reason ?? string.Empty };
        }

        public static AutoDeliveryAttemptResult Terminal(string reason)
        {
            return new AutoDeliveryAttemptResult { Outcome = AutoDeliveryAttemptOutcome.TerminalNoAction, Reason = reason ?? string.Empty };
        }

        public static AutoDeliveryAttemptResult Uncertain(string reason)
        {
            return new AutoDeliveryAttemptResult { Outcome = AutoDeliveryAttemptOutcome.ConfirmationUncertain, Reason = reason ?? string.Empty };
        }
    }

    internal static class AutoDeliveryCoordinator
    {
        private sealed class PendingRecord
        {
            public string Key { get; set; }
            public OrderSnapshot Snapshot { get; set; }
            public DateTime EnqueuedAt { get; set; }
            public DateTime DueAt { get; set; }
            public DateTime NextAttemptAt { get; set; }
            public DateTime ExpiresAt { get; set; }
            public int Attempts { get; set; }
            public int ConfirmationUncertainCount { get; set; }
            public DateTime? ConfirmationIntentAt { get; set; }
            // Durable ownership token for the current worker. A stale process must
            // never defer/remove a row or consume confirmation rights after a new
            // process has reclaimed the expired lease.
            public string WorkerClaimId { get; set; }
        }

        private sealed class StateDocument
        {
            public int Schema { get; set; }
            public List<PendingRecord> Pending { get; set; }

            public StateDocument()
            {
                Schema = 2;
                Pending = new List<PendingRecord>();
            }
        }

        private static readonly object Sync = new object();
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);
        // Durable claim lease prevents another Bot process from taking the same queue row
        // while the first process is still doing network/UI preflight. A crashed owner
        // becomes eligible again after this bounded lease.
        private static readonly TimeSpan WorkerClaimLease = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan SilentPreflightRetryDelay = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan ConversationNavigationRetryDelay = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan UncertainRetryDelay = TimeSpan.FromMinutes(2);
        // The configured delay can be 24 hours; retain one additional day for retry/recovery after the due time.
        private static readonly TimeSpan MaxPendingAge = TimeSpan.FromHours(48);
        private static StateDocument _state;
        private static volatile bool _stateLoadFailed;
        private static volatile bool _stateFileMustExistForRecovery;
        private static Timer _timer;
        private static int _initialized;
        private static int _workerRunning;

        private static string StateMarkerPath()
        {
            return StatePath() + ".initialized";
        }

        // File.Exists can return false for access errors. Treat only explicit not-found
        // exceptions as absence; every other filesystem error must fail closed.
        private static bool TryGetFilePresence(string path, out bool exists)
        {
            exists = false;
            try
            {
                File.GetAttributes(path);
                exists = true;
                return true;
            }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("检查自动发货持久化文件状态失败，按文件可能存在处理：" + ex.Message, 10);
                exists = true;
                return false;
            }
        }

        private static void MarkStateLoadFailed()
        {
            _stateLoadFailed = true;
            try
            {
                bool queueExists;
                bool markerExists;
                if (_initialized != 0
                    || !TryGetFilePresence(StatePath(), out queueExists)
                    || queueExists
                    || !TryGetFilePresence(StateMarkerPath(), out markerExists)
                    || markerExists)
                    _stateFileMustExistForRecovery = true;
            }
            catch { _stateFileMustExistForRecovery = true; }
        }

        public static void Initialize()
        {
            lock (Sync)
            {
                // Serialize the first load with every public queue operation. A second
                // caller must not observe _initialized before _state is ready.
                if (_initialized != 0) return;
                AutoDeliveryConfirmationLedger.Initialize();
                _stateLoadFailed = false;
                var path = StatePath();
                using (var lease = CrossProcessAtomicStateFile.Acquire(path, "VirtualGoodsAutoDeliveryQueue", 3000))
                {
                    if (lease == null || !lease.Acquired)
                    {
                        MarkStateLoadFailed();
                        EnsureRecoveryTimerLocked();
                        Log.ErrorWithMaxCount("获取自动发货任务队列跨进程锁失败；保留原任务文件并暂停自动发货，后台将持续重试恢复。", 10);
                        return;
                    }
                    if (!ReloadStateForMutationLocked(true))
                    {
                        MarkStateLoadFailed();
                        EnsureRecoveryTimerLocked();
                        Log.ErrorWithMaxCount("自动发货任务队列读取失败；保留原状态文件并暂停自动发货，后台将持续重试恢复。", 10);
                        return;
                    }
                    CleanupExpiredLocked(DateTime.Now);
                    if (!SaveStateLocked())
                    {
                        MarkStateLoadFailed();
                        EnsureRecoveryTimerLocked();
                        Log.ErrorWithMaxCount("自动发货任务队列初始化持久化失败；保留原任务状态并暂停自动发货，后台将持续重试恢复。", 10);
                        return;
                    }
                    _stateLoadFailed = false;
                    _stateFileMustExistForRecovery = true;
                    _initialized = 1;
                    EnsureRecoveryTimerLocked();
                }
            }
            Log.Info("虚拟商品自动发货协调器已启动：静默订单预检→仅候选订单切换买家→准确订单号+待发货→无需物流→持久防重账本→确认发货；任何不确定均失败关闭。 pending=" + PendingCount());
        }

        private static void EnsureRecoveryTimerLocked()
        {
            if (_timer == null)
                _timer = new Timer(_ => OnTimerTick(), null, Timeout.Infinite, Timeout.Infinite);
            _timer.Change(3000, 5000);
        }

        private static void OnTimerTick()
        {
            if (_stateLoadFailed && !TryRecoverQueueState()) return;
            if (!_stateLoadFailed) ScheduleWorker();
        }

        private static bool TryRecoverQueueState()
        {
            lock (Sync)
            {
                if (!_stateLoadFailed) return true;
                var path = StatePath();
                using (var lease = CrossProcessAtomicStateFile.Acquire(path, "VirtualGoodsAutoDeliveryQueue", 3000))
                {
                    if (lease == null || !lease.Acquired) return false;
                    // Force a fresh disk read; never recover by treating an unreadable queue as empty.
                    _stateLoadFailed = false;
                    var allowMissing = !_stateFileMustExistForRecovery && _initialized == 0;
                    if (!ReloadStateForMutationLocked(allowMissing))
                    {
                        MarkStateLoadFailed();
                        return false;
                    }
                    CleanupExpiredLocked(DateTime.Now);
                    if (!SaveStateLocked()) return false;
                    _stateLoadFailed = false;
                    _stateFileMustExistForRecovery = true;
                    _initialized = 1;
                    EnsureRecoveryTimerLocked();
                    Log.Info("自动发货队列从临时锁/存储故障中恢复：已重新载入持久队列并恢复后台调度。 pending="
                        + (_state == null || _state.Pending == null ? 0 : _state.Pending.Count));
                    return true;
                }
            }
        }

        public static bool IsOperational()
        {
            Initialize();
            bool queueReady;
            lock (Sync) queueReady = !_stateLoadFailed && _state != null && _state.Pending != null;
            return queueReady && AutoDeliveryConfirmationLedger.IsOperational();
        }

        public static bool Enqueue(OrderSnapshot snapshot)
        {
            if (snapshot == null || string.IsNullOrWhiteSpace(snapshot.Seller) || string.IsNullOrWhiteSpace(snapshot.Buyer) || string.IsNullOrWhiteSpace(snapshot.OrderId)) return true;
            Initialize();
            if (_stateLoadFailed) return false;
            if (!AutoDeliveryConfirmationLedger.IsSafeOrderId(snapshot.OrderId))
            {
                Log.ErrorWithMaxCount("自动发货拒绝非安全订单号：仅允许16-24位纯数字真实订单号。orderId=" + (snapshot.OrderId ?? string.Empty), 20);
                return true;
            }
            if (string.IsNullOrWhiteSpace(snapshot.ShopKey))
            {
                try { snapshot.ShopKey = ShopContextLocator.ResolveRuntimeBySellerNick(snapshot.Seller).ShopKey; }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("自动发货事件缺少可验证ShopKey，拒绝入队: seller="
                        + snapshot.Seller + ", orderId=" + snapshot.OrderId + ", error=" + ex.Message, 20);
                    return false;
                }
            }
            ShopContext snapshotShop;
            try { snapshotShop = ShopContextLocator.ResolveRuntimeByShopId(snapshot.ShopKey); }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("自动发货任务ShopKey无法恢复，拒绝入队: shopKey="
                    + snapshot.ShopKey + ", error=" + ex.Message, 20);
                return false;
            }
            if (snapshotShop == null || !string.Equals(snapshotShop.SellerNick, snapshot.Seller, StringComparison.Ordinal))
                return false;
            if (AutoDeliveryConfirmationLedger.HasIntent(snapshot.ShopKey, snapshot.Seller, snapshot.OrderId))
            {
                Log.Info("自动发货订单已有长期确认防重记录，拒绝重新入队: seller=" + snapshot.Seller + ", orderId=" + snapshot.OrderId + ", repeatConfirm=false");
                return AutoDeliveryConfirmationLedger.IsOperational();
            }
            AutoDeliveryConfig cfg;
            using (ShopSettingsScope.Enter(snapshotShop))
                cfg = AutoDeliverySettings.Load(snapshot.Seller);
            if (cfg == null) return false;
            if (!cfg.Enabled) return true;
            if (snapshot.EventType != OrderEventType.Created && snapshot.EventType != OrderEventType.Paid) return true;

            var now = DateTime.Now;
            var anchor = ResolveAnchor(snapshot, now);
            var expiresAt = anchor.Add(MaxPendingAge);
            if (expiresAt <= now)
            {
                // The event cursor may replay a backlog after a long process outage.
                // Never turn a stale order event into a fresh 24-hour auto-delivery window.
                Log.Info("自动发货忽略超过最大事件年龄的历史订单，不重新开启自动发货窗口: shopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", snapshot.ShopKey)
                    + ", orderId=" + snapshot.OrderId);
                return true;
            }
            var due = anchor.AddMinutes(cfg.DelayMinutes);
            if (due < now) due = now;
            var key = BuildKey(snapshot.ShopKey, snapshot.Seller, snapshot.OrderId);
            lock (Sync)
            {
                var path = StatePath();
                using (var lease = CrossProcessAtomicStateFile.Acquire(path, "VirtualGoodsAutoDeliveryQueue", 3000))
                {
                    if (lease == null || !lease.Acquired)
                    {
                        MarkStateLoadFailed();
                        Log.ErrorWithMaxCount("自动发货入队无法取得跨进程队列锁；暂停队列写入且不推进事件游标。", 10);
                        return false;
                    }
                    if (!ReloadStateForMutationLocked(false)) return false;
                    if (AutoDeliveryConfirmationLedger.HasIntent(snapshot.ShopKey, snapshot.Seller, snapshot.OrderId))
                        return AutoDeliveryConfirmationLedger.IsOperational();
                    var existing = _state.Pending.FirstOrDefault(x => x != null && string.Equals(x.Key, key, StringComparison.Ordinal));
                    if (existing == null)
                    {
                        var legacyKey = BuildLegacyKey(snapshot.Seller, snapshot.OrderId);
                        if (_state.Pending.Any(x => x != null && string.Equals(x.Key, legacyKey, StringComparison.Ordinal)))
                        {
                            Log.ErrorWithMaxCount("自动发货发现旧版未归属ShopKey的同订单任务，保留旧任务并阻止新店铺重复入队: seller="
                                + snapshot.Seller + ", orderId=" + snapshot.OrderId, 20);
                            return true;
                        }
                    }
                    if (existing == null)
                    {
                        existing = new PendingRecord
                        {
                            Key = key,
                            Snapshot = CloneSnapshot(snapshot),
                            EnqueuedAt = now,
                            DueAt = due,
                            NextAttemptAt = due,
                            ExpiresAt = expiresAt,
                            Attempts = 0,
                            ConfirmationUncertainCount = 0,
                            ConfirmationIntentAt = null
                        };
                        _state.Pending.Add(existing);
                        Log.Info("虚拟商品自动发货任务已入队: seller=" + snapshot.Seller + ", buyer=" + snapshot.Buyer + ", orderId=" + snapshot.OrderId + ", delayMinutes=" + cfg.DelayMinutes + ", due=" + due.ToString("yyyy-MM-dd HH:mm:ss"));
                    }
                    else
                    {
                        MergeSnapshot(existing.Snapshot, snapshot);
                        var refreshedAnchor = ResolveAnchor(existing.Snapshot, now);
                        var refreshedExpiresAt = refreshedAnchor.Add(MaxPendingAge);
                        if (refreshedExpiresAt <= now)
                        {
                            existing.ExpiresAt = now;
                            CleanupExpiredLocked(now);
                            if (!SaveStateLocked()) return false;
                            return true;
                        }
                        existing.DueAt = refreshedAnchor.AddMinutes(cfg.DelayMinutes);
                        if (existing.DueAt < now) existing.DueAt = now;
                        if (!existing.ConfirmationIntentAt.HasValue && existing.NextAttemptAt < existing.DueAt) existing.NextAttemptAt = existing.DueAt;
                        existing.ExpiresAt = refreshedExpiresAt;
                        Log.Info("虚拟商品自动发货任务已用新订单状态刷新: seller=" + snapshot.Seller + ", orderId=" + snapshot.OrderId + ", due=" + existing.DueAt.ToString("yyyy-MM-dd HH:mm:ss") + ", confirmationIntent=" + existing.ConfirmationIntentAt.HasValue);
                    }
                    CleanupExpiredLocked(now);
                    if (!SaveStateLocked()) return false;
                }
            }
            ScheduleWorker();
            return true;
        }

        public static void ReconfigureSeller(string seller, bool enabled, int delayMinutes)
        {
            Initialize();
            if (_stateLoadFailed) return;
            seller = (seller ?? string.Empty).Trim();
            if (seller.Length == 0) return;
            ShopContext shop;
            try { shop = ShopContextLocator.ResolveCurrentOrBySellerNick(seller); }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("自动发货重配置无法确认店铺身份，未修改其他店铺队列: seller="
                    + seller + ", error=" + ex.Message, 20);
                return;
            }
            if (shop == null || string.IsNullOrWhiteSpace(shop.ShopKey)
                || !string.Equals(shop.SellerNick, seller, StringComparison.Ordinal)) return;
            var shopKey = shop.ShopKey;
            delayMinutes = AutoDeliverySettings.Clamp(delayMinutes);
            var now = DateTime.Now;
            var preservedForVerification = 0;
            lock (Sync)
            {
                var path = StatePath();
                using (var lease = CrossProcessAtomicStateFile.Acquire(path, "VirtualGoodsAutoDeliveryQueue", 3000))
                {
                    if (lease == null || !lease.Acquired)
                    {
                        MarkStateLoadFailed();
                        Log.ErrorWithMaxCount("自动发货重配置无法取得跨进程队列锁；暂停队列写入。", 10);
                        return;
                    }
                    if (!ReloadStateForMutationLocked(false)) return;
                    if (!enabled)
                    {
                        var scoped = _state.Pending.Where(x => x != null && x.Snapshot != null
                            && string.Equals(x.Snapshot.ShopKey ?? string.Empty, shopKey, StringComparison.Ordinal)
                            && string.Equals(x.Snapshot.Seller ?? string.Empty, seller, StringComparison.Ordinal)).ToList();
                        var removed = 0;
                        foreach (var record in scoped)
                        {
                            if (HasConfirmationIntent(record))
                            {
                                if (!record.ConfirmationIntentAt.HasValue)
                                    record.ConfirmationIntentAt = now;
                                record.NextAttemptAt = now;
                                preservedForVerification++;
                                continue;
                            }
                            _state.Pending.Remove(record);
                            removed++;
                        }
                        if (removed > 0 || preservedForVerification > 0)
                            Log.Info("关闭自动发货后已取消未执行任务，并保留已消耗确认权限的任务进行只读复核: seller="
                                + seller + ", cancelled=" + removed + ", verificationOnly=" + preservedForVerification);
                    }
                    else
                    {
                        foreach (var record in _state.Pending.Where(x => x != null && x.Snapshot != null
                            && string.Equals(x.Snapshot.ShopKey ?? string.Empty, shopKey, StringComparison.Ordinal)
                            && string.Equals(x.Snapshot.Seller ?? string.Empty, seller, StringComparison.Ordinal)))
                        {
                            var anchor = ResolveAnchor(record.Snapshot, now);
                            record.DueAt = anchor.AddMinutes(delayMinutes);
                            if (record.DueAt < now) record.DueAt = now;
                            if (!record.ConfirmationIntentAt.HasValue) record.NextAttemptAt = record.DueAt;
                        }
                    }
                    if (!SaveStateLocked()) return;
                }
            }
            if (enabled || preservedForVerification > 0) ScheduleWorker();
        }

        public static bool TryPersistConfirmationIntent(string shopKey, string seller, string orderId, string workerClaimId)
        {
            Initialize();
            if (_stateLoadFailed) return false;
            shopKey = (shopKey ?? string.Empty).Trim();
            seller = (seller ?? string.Empty).Trim();
            orderId = (orderId ?? string.Empty).Trim();
            workerClaimId = (workerClaimId ?? string.Empty).Trim();
            Guid claimGuid;
            if (shopKey.Length == 0 || seller.Length == 0
                || !Guid.TryParseExact(workerClaimId, "N", out claimGuid)
                || !AutoDeliveryConfirmationLedger.IsSafeOrderId(orderId)) return false;
            var key = BuildKey(shopKey, seller, orderId);
            lock (Sync)
            {
                var path = StatePath();
                using (var lease = CrossProcessAtomicStateFile.Acquire(path, "VirtualGoodsAutoDeliveryQueue", 3000))
                {
                    if (lease == null || !lease.Acquired)
                    {
                        MarkStateLoadFailed();
                        Log.Error("自动发货无法取得跨进程队列锁，拒绝消费确认权限: seller=" + seller + ", orderId=" + orderId);
                        return false;
                    }
                    if (!ReloadStateForMutationLocked(false)) return false;
                    var live = FindLiveRecordLocked(key);
                    if (live == null || live.Snapshot == null || live.ConfirmationIntentAt.HasValue
                        || !string.Equals(live.WorkerClaimId ?? string.Empty, workerClaimId, StringComparison.Ordinal)
                        || live.NextAttemptAt <= DateTime.Now) return false;
                    bool existingIntent;
                    if (!AutoDeliveryConfirmationLedger.TryGetIntent(shopKey, seller, orderId, out existingIntent))
                    {
                        Log.Error("自动发货无法读取该订单的长期确认账本状态；拒绝消费确认权限: seller=" + seller + ", orderId=" + orderId);
                        return false;
                    }
                    if (existingIntent)
                    {
                        live.ConfirmationIntentAt = DateTime.Now;
                        live.NextAttemptAt = DateTime.Now.Add(WorkerClaimLease);
                        SaveStateLocked();
                        return false;
                    }
                    // A readable but full ledger blocks new confirmation admission. Do not
                    // manufacture a per-order ConfirmationIntentAt flag when no intent exists.
                    if (!AutoDeliveryConfirmationLedger.IsOperational())
                    {
                        Log.Error("自动发货长期确认账本不可接纳新意图；保持队列待复核且不伪造订单确认屏障: seller=" + seller + ", orderId=" + orderId);
                        return false;
                    }
                    var now = DateTime.Now;
                    if (!AutoDeliveryConfirmationLedger.TryRecordIntent(shopKey, seller, orderId, now))
                    {
                        bool racedIntent;
                        if (AutoDeliveryConfirmationLedger.TryGetIntent(shopKey, seller, orderId, out racedIntent)
                            && racedIntent)
                        {
                            live.ConfirmationIntentAt = now;
                            live.NextAttemptAt = now.Add(WorkerClaimLease);
                            SaveStateLocked();
                        }
                        return false;
                    }
                    live.ConfirmationIntentAt = now;
                    live.NextAttemptAt = now.Add(WorkerClaimLease);
                    if (!SaveStateLocked())
                    {
                        Log.Error("自动发货队列防重标记持久化失败；长期账本已保留，拒绝确认发货: seller=" + seller + ", orderId=" + orderId);
                        return false;
                    }
                    Log.Info("自动发货确认动作长期防重屏障已写入: seller=" + seller + ", orderId=" + orderId + ", at=" + now.ToString("yyyy-MM-dd HH:mm:ss.fff") + ", repeatConfirm=false");
                    return true;
                }
            }
        }

        private static bool IsSameWorkerClaim(PendingRecord live, PendingRecord claimed)
        {
            return live != null && claimed != null
                && !string.IsNullOrWhiteSpace(claimed.WorkerClaimId)
                && string.Equals(live.WorkerClaimId ?? string.Empty, claimed.WorkerClaimId, StringComparison.Ordinal);
        }

        public static bool RenewWorkerClaim(string shopKey, string seller, string orderId, string workerClaimId)
        {
            Initialize();
            if (_stateLoadFailed) return false;
            shopKey = (shopKey ?? string.Empty).Trim();
            seller = (seller ?? string.Empty).Trim();
            orderId = (orderId ?? string.Empty).Trim();
            workerClaimId = (workerClaimId ?? string.Empty).Trim();
            Guid claimGuid;
            if (shopKey.Length == 0 || seller.Length == 0
                || !Guid.TryParseExact(workerClaimId, "N", out claimGuid)
                || !AutoDeliveryConfirmationLedger.IsSafeOrderId(orderId)) return false;

            lock (Sync)
            {
                var path = StatePath();
                using (var lease = CrossProcessAtomicStateFile.Acquire(path, "VirtualGoodsAutoDeliveryQueue", 3000))
                {
                    if (lease == null || !lease.Acquired)
                    {
                        MarkStateLoadFailed();
                        Log.ErrorWithMaxCount("自动发货续租无法取得跨进程队列锁；停止确认流程。", 10);
                        return false;
                    }
                    if (!ReloadStateForMutationLocked(false)) return false;
                    var live = FindLiveRecordLocked(BuildKey(shopKey, seller, orderId));
                    var now = DateTime.Now;
                    if (live == null || !string.Equals(live.WorkerClaimId ?? string.Empty, workerClaimId, StringComparison.Ordinal)
                        || live.NextAttemptAt <= now) return false;
                    live.NextAttemptAt = now.Add(WorkerClaimLease);
                    return SaveStateLocked();
                }
            }
        }

        private static bool IsWorkerClaimCurrent(PendingRecord record)
        {
            return record != null && record.Snapshot != null
                && RenewWorkerClaim(record.Snapshot.ShopKey, record.Snapshot.Seller,
                    record.Snapshot.OrderId, record.WorkerClaimId);
        }

        private static void ScheduleWorker()
        {
            if (_stateLoadFailed) return;
            if (Interlocked.CompareExchange(ref _workerRunning, 1, 0) != 0) return;
            Task.Run(RunWorkerAsync);
        }

        private static async Task RunWorkerAsync()
        {
            try
            {
                while (true)
                {
                    if (_stateLoadFailed) return;
                    PendingRecord record;
                    var now = DateTime.Now;
                    lock (Sync)
                    {
                        var path = StatePath();
                        using (var lease = CrossProcessAtomicStateFile.Acquire(path, "VirtualGoodsAutoDeliveryQueue", 3000))
                        {
                            if (lease == null || !lease.Acquired)
                            {
                                MarkStateLoadFailed();
                                Log.ErrorWithMaxCount("自动发货工作线程无法取得跨进程队列锁；暂停执行以避免重复领取任务。", 10);
                                return;
                            }
                            if (!ReloadStateForMutationLocked(false))
                            {
                                MarkStateLoadFailed();
                                Log.ErrorWithMaxCount("自动发货工作线程无法可靠重载队列状态；暂停调度并交由后台恢复tick重试。", 10);
                                return;
                            }
                            CleanupExpiredLocked(now);
                            record = _state.Pending.Where(x => x != null && x.Snapshot != null && x.NextAttemptAt <= now).OrderBy(x => x.NextAttemptAt).FirstOrDefault();
                            if (record == null)
                            {
                                if (!SaveStateLocked())
                                {
                                    MarkStateLoadFailed();
                                    Log.ErrorWithMaxCount("自动发货空闲队列状态无法持久化；暂停调度并交由后台恢复tick重试。", 10);
                                }
                                return;
                            }
                            // The claim is written under the same cross-process mutex as the
                            // read. A second Bot process reloads this deadline and cannot claim
                            // the same row while the first process is working.
                            record.WorkerClaimId = Guid.NewGuid().ToString("N");
                            record.NextAttemptAt = now.Add(WorkerClaimLease);
                            record.Attempts++;
                            if (!SaveStateLocked()) return;
                        }
                    }
                    await ProcessRecordAsync(record).ConfigureAwait(false);
                    await Task.Delay(100).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("虚拟商品自动发货队列异常：" + ex.Message, 10);
            }
            finally
            {
                Interlocked.Exchange(ref _workerRunning, 0);
            }
        }

        private static async Task ProcessRecordAsync(PendingRecord record)
        {
            if (record == null || record.Snapshot == null) return;
            var snapshot = record.Snapshot;
            ShopContext shop;
            if (string.IsNullOrWhiteSpace(snapshot.ShopKey))
            {
                // Legacy schema-2 records may have been loaded while their shop was
                // offline or their same-nickname identity was ambiguous. Retry the
                // resolver when the worker runs again; it succeeds only for one
                // unambiguous registered/runtime shop and never guesses across stores.
                try { shop = ShopContextLocator.ResolveRuntimeBySellerNick(snapshot.Seller); }
                catch (Exception ex)
                {
                    DeferRecord(record, TimeSpan.FromHours(1), "旧版任务等待唯一ShopKey恢复：" + ex.Message);
                    return;
                }
                if (shop == null || string.IsNullOrWhiteSpace(shop.ShopKey)
                    || !string.Equals(shop.SellerNick, snapshot.Seller, StringComparison.Ordinal))
                {
                    DeferRecord(record, TimeSpan.FromHours(1), "旧版任务无法验证唯一卖家身份，继续等待人工复核");
                    return;
                }

                var legacyKey = record.Key;
                var resolvedKey = BuildKey(shop.ShopKey, snapshot.Seller, snapshot.OrderId);
                var collision = false;
                lock (Sync)
                {
                    var path = StatePath();
                    using (var lease = CrossProcessAtomicStateFile.Acquire(path, "VirtualGoodsAutoDeliveryQueue", 3000))
                    {
                        if (lease == null || !lease.Acquired)
                        {
                            MarkStateLoadFailed();
                            Log.ErrorWithMaxCount("旧版自动发货任务归属恢复无法取得跨进程队列锁；暂停队列执行。", 10);
                            return;
                        }
                        if (!ReloadStateForMutationLocked(false)) return;
                        var live = FindLiveRecordLocked(legacyKey);
                        if (!IsSameWorkerClaim(live, record) || live.Snapshot == null
                            || !string.IsNullOrWhiteSpace(live.Snapshot.ShopKey)
                            || !string.Equals(live.Snapshot.Seller, snapshot.Seller, StringComparison.Ordinal)
                            || !string.Equals(live.Snapshot.OrderId, snapshot.OrderId, StringComparison.Ordinal)) return;
                        record = live;
                        collision = _state.Pending.Any(x => x != null && !ReferenceEquals(x, live)
                            && string.Equals(x.Key, resolvedKey, StringComparison.Ordinal));
                        if (!collision)
                        {
                            live.Snapshot.ShopKey = shop.ShopKey;
                            live.Key = resolvedKey;
                            if (!SaveStateLocked())
                            {
                                live.Snapshot.ShopKey = string.Empty;
                                live.Key = legacyKey;
                                return;
                            }
                        }
                    }
                }
                if (collision)
                {
                    DeferRecord(record, TimeSpan.FromHours(1), "恢复ShopKey后发现同订单任务冲突，保留队列等待人工复核");
                    return;
                }
                // ReloadStateForMutationLocked replaces the in-memory queue graph.
                // Use the exact snapshot that was durably rebound, not the obsolete
                // legacy object whose ShopKey was empty before the cross-process read.
                snapshot = record.Snapshot;
                Log.Info("旧版自动发货任务已在唯一店铺身份恢复后重新归属；后续仍须通过只读订单预检和原有防重屏障: shopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", shop.ShopKey));
            }
            else
            {
                try { shop = ShopContextLocator.ResolveRuntimeByShopId(snapshot.ShopKey); }
                catch (Exception ex)
                {
                    DeferRecord(record, RetryDelay, "无法恢复任务ShopKey：" + ex.Message);
                    return;
                }
            }
            if (shop == null || !string.Equals(shop.SellerNick, snapshot.Seller, StringComparison.Ordinal))
            {
                if (HasConfirmationIntent(record))
                {
                    // Once confirmation rights have been consumed, losing the runtime
                    // shop binding must not discard the only read-only reconciliation task.
                    // Preserve the durable barrier and retry identity recovery without
                    // opening another shop or issuing another confirmation.
                    DeferRecord(record, TimeSpan.FromHours(1),
                        "已消费确认权限但暂时无法验证原店铺身份；保留只读复核任务，禁止跨店执行");
                    Log.ErrorWithMaxCount("自动发货恢复发现原店铺身份暂不可验证；保留长期防重屏障和只读复核任务: seller="
                        + snapshot.Seller + ", orderId=" + snapshot.OrderId, 20);
                }
                else
                {
                    RemoveRecord(record, "任务ShopKey与卖家身份不匹配，尚未消费确认权限，已阻止跨店执行");
                }
                return;
            }

            var qn = ShopContextLocator.FindConnectedQnByShopId(snapshot.ShopKey);
            if (qn == null)
            {
                DeferRecord(record, RetryDelay, "当前ShopKey对应的权威千牛会话尚未连接");
                return;
            }

            var verificationOnly = record.ConfirmationIntentAt.HasValue
                || AutoDeliveryConfirmationLedger.HasIntent(snapshot.ShopKey, snapshot.Seller, snapshot.OrderId);
            AutoDeliveryAttemptResult result;
            try
            {
                // Keep identity/settings scoped without changing the globally active shop.
                // Read-only post-confirmation recovery must not rebind or focus another store.
                using (ShopSettingsScope.Enter(shop, false))
                {
                    var cfg = AutoDeliverySettings.Load(snapshot.Seller);
                    if (!verificationOnly && (cfg == null || !cfg.Enabled))
                    {
                        RemoveRecord(record, "功能已关闭且尚未消耗确认权限");
                        return;
                    }
                    result = await qn.TryExecuteVirtualGoodsAutoDeliveryAsync(
                        snapshot, verificationOnly, record.WorkerClaimId).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                result = verificationOnly ? AutoDeliveryAttemptResult.Uncertain("只读复核异常：" + ex.Message) : AutoDeliveryAttemptResult.Deferred("执行异常：" + ex.Message);
            }
            if (result == null) result = verificationOnly ? AutoDeliveryAttemptResult.Uncertain("只读复核未返回结果") : AutoDeliveryAttemptResult.Deferred("未返回执行结果");
            if (!IsWorkerClaimCurrent(record))
            {
                Log.Info("自动发货工作任务租约已转移；忽略旧工作进程结果，保留新持有者的任务状态: seller="
                    + snapshot.Seller + ", orderId=" + snapshot.OrderId);
                return;
            }

            switch (result.Outcome)
            {
                case AutoDeliveryAttemptOutcome.Completed:
                    if (!TryResolveConfirmationIntent(record, "completed"))
                    {
                        DeferRecord(record, TimeSpan.FromHours(1), "订单已核实完成，但防重账本终态未能持久化；保留只读复核任务");
                        break;
                    }
                    RemoveRecord(record, "已确认完成：" + result.Reason);
                    break;
                case AutoDeliveryAttemptOutcome.TerminalNoAction:
                    if (!TryResolveConfirmationIntent(record, "terminal:" + result.Reason))
                    {
                        DeferRecord(record, TimeSpan.FromHours(1), "订单无需执行，但防重账本终态未能持久化；保留只读复核任务");
                        break;
                    }
                    RemoveRecord(record, "订单无需再执行：" + result.Reason);
                    break;
                case AutoDeliveryAttemptOutcome.ConfirmationUncertain:
                    var stop = false;
                    lock (Sync)
                    {
                        var path = StatePath();
                        using (var lease = CrossProcessAtomicStateFile.Acquire(path, "VirtualGoodsAutoDeliveryQueue", 3000))
                        {
                            if (lease == null || !lease.Acquired)
                            {
                                MarkStateLoadFailed();
                                Log.ErrorWithMaxCount("自动发货不确定结果无法取得跨进程队列锁；保留长期确认屏障并暂停队列。", 10);
                                return;
                            }
                            if (!ReloadStateForMutationLocked(false)) return;
                            var live = FindLiveRecordLocked(record.Key);
                            if (!IsSameWorkerClaim(live, record)) return;
                            live.ConfirmationUncertainCount++;
                            if (live.ConfirmationUncertainCount >= 5)
                            {
                                live.NextAttemptAt = DateTime.Now.AddHours(1);
                                stop = true;
                                Log.Error("自动发货确认结果连续不确定，准备转人工复核；在账本终态持久化前保留只读队列屏障: seller=" + snapshot.Seller + ", buyer=" + snapshot.Buyer + ", orderId=" + snapshot.OrderId + ", reason=" + result.Reason);
                            }
                            else
                            {
                                live.WorkerClaimId = null;
                                live.NextAttemptAt = DateTime.Now.Add(UncertainRetryDelay);
                                Log.Info("自动发货确认后状态暂未确定，进入只读复核等待: seller=" + snapshot.Seller + ", orderId=" + snapshot.OrderId + ", uncertain=" + live.ConfirmationUncertainCount + "/5, next=" + live.NextAttemptAt.ToString("HH:mm:ss") + ", reason=" + result.Reason + ", repeatConfirm=false");
                            }
                            if (!SaveStateLocked()) return;
                        }
                    }
                    if (stop)
                    {
                        if (TryResolveConfirmationIntent(record, "manual_review_required"))
                            RemoveRecord(record, "确认结果连续不确定，已转人工复核；自动确认屏障继续保留");
                        else
                            DeferRecord(record, TimeSpan.FromHours(1), "人工复核状态未能持久化，保留只读防重屏障");
                    }
                    break;
                default:
                    if (IsSilentPreflightReason(result.Reason))
                        DeferRecord(record, SilentPreflightRetryDelay, result.Reason);
                    else if (IsConversationNavigationChurnReason(result.Reason))
                        DeferSellerNavigationRecords(record, ConversationNavigationRetryDelay, result.Reason);
                    else
                        DeferRecord(record, RetryDelay, result.Reason);
                    break;
            }
        }

        private static bool IsSilentPreflightReason(string reason)
        {
            return (reason ?? string.Empty).IndexOf("静默预检", StringComparison.Ordinal) >= 0;
        }

        private static bool IsConversationNavigationChurnReason(string reason)
        {
            reason = reason ?? string.Empty;
            return reason.IndexOf("右侧订单面板尚未找到唯一准确订单卡片", StringComparison.Ordinal) >= 0
                || reason.IndexOf("无法确认已切换到订单买家会话", StringComparison.Ordinal) >= 0
                || reason.IndexOf("执行前买家会话发生变化", StringComparison.Ordinal) >= 0;
        }

        private static void DeferSellerNavigationRecords(PendingRecord record, TimeSpan delay, string reason)
        {
            if (record == null || record.Snapshot == null)
            {
                DeferRecord(record, delay, reason);
                return;
            }
            var seller = (record.Snapshot.Seller ?? string.Empty).Trim();
            var next = DateTime.Now.Add(delay);
            var deferred = 0;
            lock (Sync)
            {
                var path = StatePath();
                using (var lease = CrossProcessAtomicStateFile.Acquire(path, "VirtualGoodsAutoDeliveryQueue", 3000))
                {
                    if (lease == null || !lease.Acquired)
                    {
                        MarkStateLoadFailed();
                        Log.ErrorWithMaxCount("自动发货批量退避无法取得跨进程队列锁；暂停队列写入。", 10);
                        return;
                    }
                    if (!ReloadStateForMutationLocked(false)) return;
                    foreach (var live in _state.Pending.Where(x => x != null && x.Snapshot != null
                        && !x.ConfirmationIntentAt.HasValue
                        && string.Equals((x.Snapshot.ShopKey ?? string.Empty).Trim(), (record.Snapshot.ShopKey ?? string.Empty).Trim(), StringComparison.Ordinal)
                        && string.Equals((x.Snapshot.Seller ?? string.Empty).Trim(), seller, StringComparison.Ordinal)))
                    {
                        var ownsClaim = IsSameWorkerClaim(live, record);
                        if (!string.IsNullOrWhiteSpace(live.WorkerClaimId) && !ownsClaim) continue;
                        if (live.NextAttemptAt < next) live.NextAttemptAt = next;
                        if (ownsClaim) live.WorkerClaimId = null;
                        deferred++;
                    }
                    if (!SaveStateLocked()) return;
                }
            }
            if (record.Attempts == 1 || record.Attempts % 8 == 0)
            {
                Log.Info("虚拟商品自动发货会话导航失败，已对同店铺待处理任务统一退避，避免多个候选订单反复切换前台买家: seller=" + seller + ", orderId=" + record.Snapshot.OrderId + ", deferred=" + deferred + ", retryAfterSeconds=" + (int)delay.TotalSeconds + ", reason=" + (reason ?? string.Empty));
            }
        }

        private static void DeferRecord(PendingRecord record, TimeSpan delay, string reason)
        {
            if (record == null) return;
            lock (Sync)
            {
                var path = StatePath();
                using (var lease = CrossProcessAtomicStateFile.Acquire(path, "VirtualGoodsAutoDeliveryQueue", 3000))
                {
                    if (lease == null || !lease.Acquired)
                    {
                        MarkStateLoadFailed();
                        Log.ErrorWithMaxCount("自动发货暂缓任务无法取得跨进程队列锁；暂停后续自动执行。", 10);
                        return;
                    }
                    if (!ReloadStateForMutationLocked(false)) return;
                    var live = FindLiveRecordLocked(record.Key);
                    if (!IsSameWorkerClaim(live, record)) return;
                    live.WorkerClaimId = null;
                    live.NextAttemptAt = DateTime.Now.Add(delay);
                    if (!SaveStateLocked()) return;
                }
            }
            if (record.Attempts == 1 || record.Attempts % 8 == 0) Log.Info("虚拟商品自动发货暂缓: seller=" + record.Snapshot.Seller + ", buyer=" + record.Snapshot.Buyer + ", orderId=" + record.Snapshot.OrderId + ", reason=" + (reason ?? string.Empty));
        }

        private static void RemoveRecord(PendingRecord record, string reason)
        {
            if (record == null || record.Snapshot == null) return;
            lock (Sync)
            {
                var path = StatePath();
                using (var lease = CrossProcessAtomicStateFile.Acquire(path, "VirtualGoodsAutoDeliveryQueue", 3000))
                {
                    if (lease == null || !lease.Acquired)
                    {
                        MarkStateLoadFailed();
                        Log.ErrorWithMaxCount("自动发货结束任务无法取得跨进程队列锁；保留任务和长期防重屏障。", 10);
                        return;
                    }
                    if (!ReloadStateForMutationLocked(false)) return;
                    var live = FindLiveRecordLocked(record.Key);
                    if (!IsSameWorkerClaim(live, record)) return;
                    _state.Pending.Remove(live);
                    if (!SaveStateLocked()) return;
                }
            }
            Log.Info("虚拟商品自动发货任务结束: seller=" + record.Snapshot.Seller + ", buyer=" + record.Snapshot.Buyer + ", orderId=" + record.Snapshot.OrderId + ", detail=" + (reason ?? string.Empty) + ", longLedgerPreserved=" + AutoDeliveryConfirmationLedger.HasIntent(record.Snapshot.ShopKey, record.Snapshot.Seller, record.Snapshot.OrderId));
        }

        private static bool HasConfirmationIntent(PendingRecord record)
        {
            if (record == null || record.Snapshot == null) return false;
            return record.ConfirmationIntentAt.HasValue
                || AutoDeliveryConfirmationLedger.HasIntent(
                    record.Snapshot.ShopKey, record.Snapshot.Seller, record.Snapshot.OrderId);
        }

        private static bool TryResolveConfirmationIntent(PendingRecord record, string resolution)
        {
            if (record == null || record.Snapshot == null) return false;
            if (record.ConfirmationIntentAt.HasValue)
                return AutoDeliveryConfirmationLedger.MarkResolved(
                    record.Snapshot.ShopKey, record.Snapshot.Seller, record.Snapshot.OrderId, resolution);

            // A successful/terminal silent preflight may finish an order before any confirm
            // intent was ever consumed. Resolve only an actual durable ledger record; a full
            // but readable ledger is not itself evidence that this order has an intent.
            bool hasIntent;
            if (!AutoDeliveryConfirmationLedger.TryGetIntent(
                record.Snapshot.ShopKey, record.Snapshot.Seller, record.Snapshot.OrderId, out hasIntent))
                return false;
            if (!hasIntent) return true;
            return AutoDeliveryConfirmationLedger.MarkResolved(
                record.Snapshot.ShopKey, record.Snapshot.Seller, record.Snapshot.OrderId, resolution);
        }

        private static PendingRecord FindLiveRecordLocked(string key)
        {
            return _state.Pending.FirstOrDefault(x => x != null && string.Equals(x.Key, key, StringComparison.Ordinal));
        }

        private static int PendingCount()
        {
            lock (Sync) { return _state == null || _state.Pending == null ? 0 : _state.Pending.Count; }
        }

        private static void CleanupExpiredLocked(DateTime now)
        {
            if (_state == null) _state = new StateDocument();
            if (_state.Pending == null) _state.Pending = new List<PendingRecord>();
            var expired = _state.Pending.Where(x => x == null || x.Snapshot == null || x.ExpiresAt <= now).ToList();
            foreach (var item in expired)
            {
                if (item != null && item.Snapshot != null)
                {
                    if (HasConfirmationIntent(item))
                    {
                        if (!TryResolveConfirmationIntent(item, "manual_review_required"))
                        {
                            // Keep the expired task as a read-only recovery barrier until
                            // its manual-review resolution is durably recorded in the ledger.
                            item.NextAttemptAt = now.AddHours(1);
                            Log.Error("自动发货人工复核状态未能持久化，保留只读队列屏障并稍后重试: seller="
                                + item.Snapshot.Seller + ", orderId=" + item.Snapshot.OrderId);
                            continue;
                        }
                        Log.Error("虚拟商品自动发货只读复核任务超过最大保留期，已转人工复核；长期防重账本继续阻止重复确认: seller="
                            + item.Snapshot.Seller + ", orderId=" + item.Snapshot.OrderId);
                    }
                    else if (item != null && item.Snapshot != null)
                    {
                        Log.Info("虚拟商品自动发货队列任务已过期并停止: seller="
                            + item.Snapshot.Seller + ", orderId=" + item.Snapshot.OrderId);
                    }
                }
                _state.Pending.Remove(item);
            }
        }

        private static DateTime ResolveAnchor(OrderSnapshot snapshot, DateTime fallback)
        {
            if (snapshot == null) return fallback;
            if (snapshot.EventType == OrderEventType.Paid)
            {
                if (snapshot.PaidAt.HasValue) return snapshot.PaidAt.Value;
                if (snapshot.EventTime != DateTime.MinValue) return snapshot.EventTime;
                if (snapshot.CreatedAt.HasValue) return snapshot.CreatedAt.Value;
            }
            else if (snapshot.EventType == OrderEventType.Created)
            {
                if (snapshot.CreatedAt.HasValue) return snapshot.CreatedAt.Value;
                if (snapshot.EventTime != DateTime.MinValue) return snapshot.EventTime;
                if (snapshot.PaidAt.HasValue) return snapshot.PaidAt.Value;
            }
            if (snapshot.EventTime != DateTime.MinValue) return snapshot.EventTime;
            if (snapshot.PaidAt.HasValue) return snapshot.PaidAt.Value;
            if (snapshot.CreatedAt.HasValue) return snapshot.CreatedAt.Value;
            return fallback;
        }

        private static string BuildKey(string shopKey, string seller, string orderId)
        {
            return (shopKey ?? string.Empty).Trim() + "#"
                + (seller ?? string.Empty).Trim().ToLowerInvariant() + "#" + (orderId ?? string.Empty).Trim();
        }

        private static string BuildLegacyKey(string seller, string orderId)
        {
            return "legacy#" + (seller ?? string.Empty).Trim().ToLowerInvariant()
                + "#" + (orderId ?? string.Empty).Trim();
        }

        private static string StatePath()
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QianniuAiBot", "data");
            Directory.CreateDirectory(root);
            return Path.Combine(root, "virtual-goods-auto-delivery-queue.json");
        }

        private static bool ReloadStateForMutationLocked(bool allowMissing)
        {
            if (_stateLoadFailed) return false;
            var path = StatePath();
            bool queueExists;
            if (!TryGetFilePresence(path, out queueExists))
            {
                MarkStateLoadFailed();
                return false;
            }
            if (!queueExists)
            {
                bool markerExists;
                if (!TryGetFilePresence(StateMarkerPath(), out markerExists) || markerExists)
                {
                    MarkStateLoadFailed();
                    Log.ErrorWithMaxCount("自动发货任务队列文件缺失但持久化标记仍存在；拒绝以空队列覆盖历史任务。", 10);
                    return false;
                }
                if (!allowMissing)
                {
                    MarkStateLoadFailed();
                    Log.ErrorWithMaxCount("自动发货任务队列在运行期间丢失；拒绝以空队列覆盖原任务状态。", 10);
                    return false;
                }
                _state = new StateDocument();
                return true;
            }

            bool loadedSuccessfully;
            var loaded = LoadState(out loadedSuccessfully);
            bool stillExists;
            if (!loadedSuccessfully || loaded == null || loaded.Pending == null
                || !TryGetFilePresence(path, out stillExists) || !stillExists)
            {
                MarkStateLoadFailed();
                Log.ErrorWithMaxCount("自动发货任务队列跨进程重新读取失败；暂停队列操作并保留原状态文件。", 10);
                return false;
            }
            _state = loaded;
            return true;
        }

        private static StateDocument LoadState(out bool loadedSuccessfully)
        {
            loadedSuccessfully = false;
            try
            {
                var path = StatePath();
                bool exists;
                if (!TryGetFilePresence(path, out exists)) return new StateDocument();
                if (!exists)
                {
                    loadedSuccessfully = true;
                    return new StateDocument();
                }
                var loaded = JsonConvert.DeserializeObject<StateDocument>(File.ReadAllText(path, Encoding.UTF8));
                if (loaded == null || (loaded.Schema != 1 && loaded.Schema != 2) || loaded.Pending == null)
                {
                    Log.ErrorWithMaxCount("自动发货任务队列结构无效；拒绝重置或覆盖现有任务文件。", 10);
                    return new StateDocument();
                }
                if (loaded.Schema == 1)
                {
                    foreach (var pending in loaded.Pending.Where(x => x != null && x.Snapshot != null))
                    {
                        var snapshot = pending.Snapshot;
                        try
                        {
                            var shop = ShopContextLocator.ResolveRuntimeBySellerNick(snapshot.Seller);
                            if (shop != null && string.Equals(shop.SellerNick, snapshot.Seller, StringComparison.Ordinal))
                                snapshot.ShopKey = shop.ShopKey;
                        }
                        catch
                        {
                            // Keep ambiguous legacy jobs unscoped; ProcessRecordAsync will not execute them.
                        }
                        pending.Key = string.IsNullOrWhiteSpace(snapshot.ShopKey)
                            ? BuildLegacyKey(snapshot.Seller, snapshot.OrderId)
                            : BuildKey(snapshot.ShopKey, snapshot.Seller, snapshot.OrderId);
                    }
                    loaded.Schema = 2;
                }
                else
                {
                    foreach (var pending in loaded.Pending.Where(x => x != null && x.Snapshot != null))
                    {
                        pending.Key = string.IsNullOrWhiteSpace(pending.Snapshot.ShopKey)
                            ? BuildLegacyKey(pending.Snapshot.Seller, pending.Snapshot.OrderId)
                            : BuildKey(pending.Snapshot.ShopKey, pending.Snapshot.Seller, pending.Snapshot.OrderId);
                    }
                }
                loadedSuccessfully = true;
                return loaded;
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("读取虚拟商品自动发货任务状态失败；暂停自动发货并保留原文件：" + ex.Message, 10);
                return new StateDocument();
            }
        }

        private static bool EnsureStateMarkerLocked()
        {
            bool exists;
            if (!TryGetFilePresence(StateMarkerPath(), out exists)) return false;
            if (exists) return true;
            string error;
            return CrossProcessAtomicStateFile.WriteAllTextAtomic(
                StateMarkerPath(), "schema=1", 3, 50, out error);
        }

        private static bool SaveStateLocked()
        {
            try
            {
                var path = StatePath();
                string error;
                if (!CrossProcessAtomicStateFile.WriteAllTextAtomic(
                    path, JsonConvert.SerializeObject(_state, Formatting.Indented), 3, 50, out error))
                    throw new IOException("原子保存失败：" + error);
                if (!EnsureStateMarkerLocked())
                    throw new IOException("自动发货队列已保存，但无法持久化初始化标记。");
                return true;
            }
            catch (Exception ex)
            {
                MarkStateLoadFailed();
                Log.ErrorWithMaxCount("保存虚拟商品自动发货任务状态失败；已暂停自动发货并保留长期确认防重屏障：" + ex.Message, 10);
                return false;
            }
        }

        private static OrderSnapshot CloneSnapshot(OrderSnapshot source)
        {
            if (source == null) return null;
            return JsonConvert.DeserializeObject<OrderSnapshot>(JsonConvert.SerializeObject(source));
        }

        private static void MergeSnapshot(OrderSnapshot target, OrderSnapshot incoming)
        {
            if (target == null || incoming == null) return;
            if (!string.IsNullOrWhiteSpace(incoming.Buyer)) target.Buyer = incoming.Buyer;
            if (!string.IsNullOrWhiteSpace(incoming.TradeStatus)) target.TradeStatus = incoming.TradeStatus;
            if (incoming.IsPaid.HasValue) target.IsPaid = incoming.IsPaid;
            if (incoming.CreatedAt.HasValue) target.CreatedAt = incoming.CreatedAt;
            if (incoming.PaidAt.HasValue) target.PaidAt = incoming.PaidAt;
            if (incoming.EventTime != DateTime.MinValue) target.EventTime = incoming.EventTime;
            target.EventType = incoming.EventType;
            if (!string.IsNullOrWhiteSpace(incoming.ItemTitle)) target.ItemTitle = incoming.ItemTitle;
            if (!string.IsNullOrWhiteSpace(incoming.SkuText)) target.SkuText = incoming.SkuText;
        }
    }

    public partial class QN
    {
        private enum AutoDeliveryPreflightKind
        {
            Deferred = 0,
            Candidate = 1,
            Completed = 2,
            Terminal = 3
        }

        private sealed class AutoDeliveryPreflightResult
        {
            public AutoDeliveryPreflightKind Kind { get; set; }
            public string Reason { get; set; }
        }

        private sealed class AutoDeliveryBuyerIdentityCacheEntry
        {
            public string SecurityBuyerUid { get; set; }
            public DateTime ExpiresAtUtc { get; set; }
        }

        private static readonly ConcurrentDictionary<Tuple<string, string, string>, AutoDeliveryBuyerIdentityCacheEntry> AutoDeliveryBuyerIdentityCache =
            new ConcurrentDictionary<Tuple<string, string, string>, AutoDeliveryBuyerIdentityCacheEntry>();
        private static readonly TimeSpan AutoDeliveryBuyerIdentityCacheTtl = TimeSpan.FromMinutes(20);
        private static readonly TimeSpan AutoDeliveryBuyerIdentityCacheSweepInterval = TimeSpan.FromMinutes(1);
        private const int AutoDeliveryBuyerIdentityCacheMaxEntries = 4096;
        private static readonly object AutoDeliveryBuyerIdentityCacheSync = new object();
        private static long _autoDeliveryBuyerIdentityLastSweepUtcTicks;

        private sealed class AutoDeliveryDomState
        {
            [JsonProperty("found")] public bool Found { get; set; }
            [JsonProperty("pending")] public bool Pending { get; set; }
            [JsonProperty("done")] public bool Done { get; set; }
            [JsonProperty("terminal")] public bool Terminal { get; set; }
            [JsonProperty("status")] public string Status { get; set; }
            [JsonProperty("shipButton")] public bool ShipButton { get; set; }
            [JsonProperty("clicked")] public bool Clicked { get; set; }
        }

        private sealed class AutoDeliveryModalState
        {
            [JsonProperty("found")] public bool Found { get; set; }
            [JsonProperty("noLogistics")] public bool NoLogistics { get; set; }
            [JsonProperty("confirm")] public bool Confirm { get; set; }
            [JsonProperty("selected")] public bool Selected { get; set; }
            [JsonProperty("clicked")] public bool Clicked { get; set; }
        }

        internal async Task<AutoDeliveryAttemptResult> TryExecuteVirtualGoodsAutoDeliveryAsync(
            OrderSnapshot snapshot, bool verificationOnly, string workerClaimId)
        {
            if (snapshot == null || !AutoDeliveryConfirmationLedger.IsSafeOrderId(snapshot.OrderId)) return AutoDeliveryAttemptResult.Terminal("订单号不是16-24位纯数字安全格式");
            if (!AutoDeliveryCoordinator.RenewWorkerClaim(
                snapshot.ShopKey, snapshot.Seller, snapshot.OrderId, workerClaimId))
                return AutoDeliveryAttemptResult.Deferred("自动发货工作任务租约已失效，拒绝继续执行");
            var seller = Seller == null ? string.Empty : (Seller.Nick ?? string.Empty).Trim();
            if (seller.Length == 0 || !DirectOrderIdentityResolver.IdentityEquals(seller, snapshot.Seller))
                return verificationOnly
                    ? AutoDeliveryAttemptResult.Uncertain("只读复核无法确认当前客服与任务店铺身份一致")
                    : AutoDeliveryAttemptResult.Deferred("当前客服与任务店铺不一致");
            ShopContext runtimeShop;
            try { runtimeShop = ShopContextLocator.ResolveRuntimeBySeller(this); }
            catch (Exception ex)
            {
                return verificationOnly
                    ? AutoDeliveryAttemptResult.Uncertain("只读复核无法验证当前千牛会话ShopKey：" + ex.Message)
                    : AutoDeliveryAttemptResult.Deferred("无法验证当前千牛会话ShopKey：" + ex.Message);
            }
            if (runtimeShop == null || string.IsNullOrWhiteSpace(snapshot.ShopKey)
                || !string.Equals(runtimeShop.ShopKey, snapshot.ShopKey, StringComparison.Ordinal))
                return verificationOnly
                    ? AutoDeliveryAttemptResult.Uncertain("只读复核发现当前千牛会话ShopKey与订单任务不一致")
                    : AutoDeliveryAttemptResult.Deferred("当前千牛会话ShopKey与订单任务不一致");

            // Pin every order-panel DOM operation to the exact authoritative CDP session that
            // resolved this ShopKey. A same-nickname store or a reconnect must never inherit a
            // pending order's irreversible confirmation click.
            var sourceClient = cdp;
            Func<bool> sourceSessionCurrent = () =>
                IsAutoDeliverySourceSessionCurrent(snapshot.ShopKey, sourceClient);
            if (!sourceSessionCurrent())
                return verificationOnly
                    ? AutoDeliveryAttemptResult.Uncertain("只读复核来源CDP会话已失效或不再拥有该ShopKey")
                    : AutoDeliveryAttemptResult.Deferred("来源CDP会话已失效或不再拥有该ShopKey");

            if (AutoDeliveryConfirmationLedger.HasIntent(snapshot.ShopKey, seller, snapshot.OrderId))
                verificationOnly = true;
            if (!verificationOnly && !AutoDeliverySettings.Load(seller).Enabled)
                return AutoDeliveryAttemptResult.Terminal("自动发货已关闭");
            if (cdp == null || rpa == null) return verificationOnly ? AutoDeliveryAttemptResult.Uncertain("只读复核时千牛控制通道尚未连接") : AutoDeliveryAttemptResult.Deferred("千牛控制通道尚未连接");

            if (_sendGate.CurrentCount < 1 || _incomingMessageGate.CurrentCount < 1 || _backgroundRecoveryGate.CurrentCount < 1)
                return verificationOnly ? AutoDeliveryAttemptResult.Uncertain("只读复核等待当前消息/发送任务完成") : AutoDeliveryAttemptResult.Deferred("当前正在处理消息、发送或后台恢复任务");

            // Phase A: this is deliberately before every input-box/current-buyer/OpenChat operation.
            // The trade/contact APIs execute inside the already-injected WebView but do not change the
            // visible Qianniu conversation. If evidence is absent or ambiguous we defer silently.
            var preflight = await TrySilentAutoDeliveryPreflightAsync(snapshot).ConfigureAwait(false);
            if (!sourceSessionCurrent())
                return verificationOnly
                    ? AutoDeliveryAttemptResult.Uncertain("静默预检期间来源CDP会话发生变化")
                    : AutoDeliveryAttemptResult.Deferred("静默预检期间来源CDP会话发生变化");
            if (!AutoDeliveryCoordinator.RenewWorkerClaim(
                snapshot.ShopKey, snapshot.Seller, snapshot.OrderId, workerClaimId))
                return AutoDeliveryAttemptResult.Deferred("静默预检期间自动发货工作租约已转移，取消后续前台操作");
            if (preflight.Kind == AutoDeliveryPreflightKind.Completed) return AutoDeliveryAttemptResult.Completed(preflight.Reason);
            if (preflight.Kind == AutoDeliveryPreflightKind.Terminal) return AutoDeliveryAttemptResult.Terminal(preflight.Reason);
            if (preflight.Kind != AutoDeliveryPreflightKind.Candidate) return verificationOnly ? AutoDeliveryAttemptResult.Uncertain(preflight.Reason) : AutoDeliveryAttemptResult.Deferred(preflight.Reason);
            if (verificationOnly)
                return AutoDeliveryAttemptResult.Uncertain("静默预检确认订单仍未发货，但确认权限此前已消费；保持只读，不切换前台买家且绝不再次确认发货");

            // Silent preflight can take several seconds. Recheck all conversation/send
            // gates after the network round-trip; a message or recovery task may have
            // started while the trade API was being queried.
            if (_incomingMessageGate.CurrentCount < 1
                || _backgroundRecoveryGate.CurrentCount < 1
                || _sendGate.CurrentCount < 1)
                return AutoDeliveryAttemptResult.Deferred("静默预检期间消息、发送或后台恢复任务已启动，取消本次前台切换");

            string activityReason;
            if (!BotActivityCoordinator.IsSafeToAutoFocus(seller, out activityReason, snapshot.ShopKey)) return AutoDeliveryAttemptResult.Deferred(activityReason);
            if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("绑定发货店铺前来源CDP会话已变化");
            if (!MultiShopRuntimeSessionCoordinator.EnsureShopBinding(runtimeShop))
                return AutoDeliveryAttemptResult.Deferred("当前ShopKey尚未成为活动店铺或千牛接待窗口绑定失败");
            if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("绑定发货店铺期间来源CDP会话已变化");
            if (!BotActivityCoordinator.IsSafeToAutoFocus(seller, out activityReason, snapshot.ShopKey))
                return AutoDeliveryAttemptResult.Deferred(activityReason);
            if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("检查客服输入框前来源CDP会话已变化");
            var input = await TryGetInputboxEmptyAsync().ConfigureAwait(false);
            if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("检查客服输入框期间来源CDP会话已变化");
            if (!input.Success) return AutoDeliveryAttemptResult.Deferred("暂时无法确认客服输入框状态");
            if (!input.Empty)
            {
                if (!(await rpa.IsKnownBotOwnedDraftAsync().ConfigureAwait(false))) BotActivityCoordinator.MarkHumanInteraction(seller, "自动发货前检测到客服输入内容", snapshot.ShopKey);
                return AutoDeliveryAttemptResult.Deferred("客服输入框存在未发送内容");
            }

            var expectedBuyer = (snapshot.Buyer ?? string.Empty).Trim();
            if (expectedBuyer.Length == 0) return AutoDeliveryAttemptResult.Terminal("订单缺少买家身份");
            if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("读取当前买家前来源CDP会话已变化");
            var currentBuyer = await TryGetCurrentBuyerAsync().ConfigureAwait(false);
            if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("读取当前买家期间来源CDP会话已变化");
            if (!BuyerIdentityAliasService.AreEquivalent(seller, currentBuyer, expectedBuyer))
            {
                if (!BotActivityCoordinator.IsSafeToAutoFocus(seller, out activityReason, snapshot.ShopKey)) return AutoDeliveryAttemptResult.Deferred(activityReason);
                if (_incomingMessageGate.CurrentCount < 1
                    || _backgroundRecoveryGate.CurrentCount < 1
                    || _sendGate.CurrentCount < 1)
                    return AutoDeliveryAttemptResult.Deferred("切换买家前检测到消息、发送或后台恢复任务已启动");
                Log.Info("虚拟商品自动发货静默预检已命中安全候选，现仅为实际发货切换一次目标买家: seller=" + seller + ", targetBuyer=" + expectedBuyer + ", currentBuyer=" + currentBuyer + ", orderId=" + snapshot.OrderId);
                if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("切换目标买家前来源CDP会话已变化");
                OpenChat(expectedBuyer);
                if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("切换目标买家期间来源CDP会话已变化");
                var focused = false;
                for (var attempt = 0; attempt < 24; attempt++)
                {
                    await Task.Delay(250).ConfigureAwait(false);
                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("等待买家会话切换期间来源CDP会话已变化");
                    currentBuyer = await TryGetCurrentBuyerAsync().ConfigureAwait(false);
                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("确认买家会话期间来源CDP会话已变化");
                    if (BuyerIdentityAliasService.AreEquivalent(seller, currentBuyer, expectedBuyer))
                    {
                        focused = true;
                        SetActiveConversationByNick(seller, currentBuyer, "virtualGoodsAutoDelivery");
                        break;
                    }
                }
                if (!focused) return AutoDeliveryAttemptResult.Deferred("无法确认已切换到订单买家会话");
            }

            if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("获取发送锁前来源CDP会话已变化");
            await _sendGate.WaitAsync().ConfigureAwait(false);
            // The send lock may have been contended while this task was navigating.
            // Revalidate both the durable cross-process claim and queued buyer work
            // before claiming the irreversible-action lease.
            if (!AutoDeliveryCoordinator.RenewWorkerClaim(
                snapshot.ShopKey, snapshot.Seller, snapshot.OrderId, workerClaimId))
            {
                _sendGate.Release();
                return AutoDeliveryAttemptResult.Deferred("取得发送锁后发现自动发货工作租约已转移，取消本次前台操作");
            }
            if (_incomingMessageGate.CurrentCount < 1 || _backgroundRecoveryGate.CurrentCount < 1)
            {
                _sendGate.Release();
                return AutoDeliveryAttemptResult.Deferred("取得发送锁后发现消息或后台恢复任务正在处理，取消本次确认");
            }
            // Capture a monotonic manual-interaction version immediately before entering
            // the delivery activity. The second safety check closes the gap after the
            // earlier focus check; later checks fence manual work that begins mid-flight.
            var humanInteractionVersion = BotActivityCoordinator.GetHumanInteractionVersion(
                seller, snapshot.ShopKey);
            if (!BotActivityCoordinator.IsSafeToAutoFocus(seller, out activityReason, snapshot.ShopKey))
            {
                _sendGate.Release();
                return AutoDeliveryAttemptResult.Deferred(activityReason);
            }
            using (BotActivityCoordinator.Begin("虚拟商品自动发货", seller, expectedBuyer, snapshot.ShopKey))
            {
                try
                {
                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("执行前来源CDP会话已变化");
                    currentBuyer = await TryGetCurrentBuyerAsync().ConfigureAwait(false);
                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("执行前读取买家期间来源CDP会话已变化");
                    if (!BuyerIdentityAliasService.AreEquivalent(seller, currentBuyer, expectedBuyer)) return AutoDeliveryAttemptResult.Deferred("执行前买家会话发生变化");
                    input = await TryGetInputboxEmptyAsync().ConfigureAwait(false);
                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("执行前读取输入框期间来源CDP会话已变化");
                    if (!input.Success || !input.Empty) return AutoDeliveryAttemptResult.Deferred("执行前客服输入框不为空或状态不可确认");

                    // Phase B: after the single committed navigation, wait briefly for the right-side
                    // order panel to render and then revalidate the exact order. Silent API evidence is
                    // never enough to authorize an irreversible click on its own.
                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("读取订单面板前来源CDP会话已变化");
                    var before = await WaitForOrderStateAsync(sourceClient, snapshot.OrderId, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("读取订单面板期间来源CDP会话已变化");
                    if (before == null || !before.Found) return AutoDeliveryAttemptResult.Deferred("当前买家右侧订单面板尚未找到唯一准确订单卡片");
                    if (before.Done) return AutoDeliveryAttemptResult.Completed("订单已显示为“" + (before.Status ?? "已发货") + "”");
                    if (before.Terminal) return AutoDeliveryAttemptResult.Terminal("订单当前状态为“" + (before.Status ?? "终态") + "”");
                    if (!before.Pending) return AutoDeliveryAttemptResult.Deferred("订单当前不是待发货状态：" + (before.Status ?? "状态未识别"));
                    if (!before.ShipButton) return AutoDeliveryAttemptResult.Deferred("已确认待发货订单，但未唯一找到该订单的“发货”动作");

                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("点击发货动作前来源CDP会话已变化");
                    var shipClick = await ReadOrderStateAsync(sourceClient, snapshot.OrderId, true).ConfigureAwait(false);
                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("点击发货动作期间来源CDP会话已变化");
                    if (shipClick == null || !shipClick.Found || !shipClick.Pending || !shipClick.ShipButton || !shipClick.Clicked) return AutoDeliveryAttemptResult.Deferred("发货动作点击前的二次订单校验未通过");

                    await Task.Delay(500).ConfigureAwait(false);
                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("读取发货弹窗前来源CDP会话已变化");
                    var noLogistics = await ReadModalStateAsync(sourceClient, "select", () =>
                        sourceSessionCurrent()
                        && BotActivityCoordinator.GetHumanInteractionVersion(seller, snapshot.ShopKey)
                            == humanInteractionVersion).ConfigureAwait(false);
                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("读取发货弹窗期间来源CDP会话已变化");
                    if (BotActivityCoordinator.GetHumanInteractionVersion(seller, snapshot.ShopKey)
                        != humanInteractionVersion)
                        return AutoDeliveryAttemptResult.Deferred("选择无需物流期间检测到人工操作，取消后续发货且未消费确认权限");
                    if (noLogistics == null || !noLogistics.Found || !noLogistics.NoLogistics || !noLogistics.Confirm || !noLogistics.Clicked) return AutoDeliveryAttemptResult.Uncertain("发货弹窗未能唯一确认“无需物流”和“确认发货”，已停止后续点击");
                    await Task.Delay(350).ConfigureAwait(false);
                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("核验无需物流选中状态前来源CDP会话已变化");
                    var selected = await ReadModalStateAsync(sourceClient, "verify").ConfigureAwait(false);
                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("核验无需物流选中状态期间来源CDP会话已变化");
                    if (selected == null || !selected.Found || !selected.NoLogistics || !selected.Confirm || !selected.Selected) return AutoDeliveryAttemptResult.Uncertain("已点击“无需物流”，但未读取到其选中状态；不会点击确认发货");

                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("持久化确认意图前来源CDP会话已变化");
                    var preConfirmInput = await TryGetInputboxEmptyAsync().ConfigureAwait(false);
                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Deferred("确认意图持久化前复核客服输入框期间来源CDP会话已变化");
                    if (!preConfirmInput.Success)
                        return AutoDeliveryAttemptResult.Deferred("确认意图持久化前无法确认客服输入框状态，取消发货确认");
                    if (!preConfirmInput.Empty)
                    {
                        if (!(await rpa.IsKnownBotOwnedDraftAsync().ConfigureAwait(false)))
                            BotActivityCoordinator.MarkHumanInteraction(seller, "确认发货前检测到客服输入内容", snapshot.ShopKey);
                        return AutoDeliveryAttemptResult.Deferred("确认发货前检测到客服输入内容，取消本次确认");
                    }
                    if (BotActivityCoordinator.GetHumanInteractionVersion(seller, snapshot.ShopKey)
                        != humanInteractionVersion)
                        return AutoDeliveryAttemptResult.Deferred("自动发货执行期间检测到人工操作，取消确认发货并保留未消费确认权限");
                    if (!AutoDeliveryCoordinator.TryPersistConfirmationIntent(
                        snapshot.ShopKey, snapshot.Seller, snapshot.OrderId, workerClaimId))
                        return AutoDeliveryAttemptResult.Uncertain("确认发货权限已被长期防重账本消费、工作租约已失效或无法安全持久化；不会点击确认发货");
                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Uncertain("确认意图已持久化，但来源CDP会话发生变化；保持只读复核且不再次确认");
                    if (BotActivityCoordinator.GetHumanInteractionVersion(seller, snapshot.ShopKey)
                        != humanInteractionVersion)
                        return AutoDeliveryAttemptResult.Uncertain("确认意图已持久化，但检测到人工操作；保持只读复核且绝不再次确认");
                    var finalConfirmInput = await TryGetInputboxEmptyAsync().ConfigureAwait(false);
                    if (!sourceSessionCurrent())
                        return AutoDeliveryAttemptResult.Uncertain("确认意图已持久化，但最终客服输入框复核期间来源CDP会话变化；保持只读复核");
                    if (!finalConfirmInput.Success)
                        return AutoDeliveryAttemptResult.Uncertain("确认意图已持久化，但无法确认客服输入框状态；保持只读复核且绝不再次确认");
                    if (!finalConfirmInput.Empty)
                    {
                        if (!(await rpa.IsKnownBotOwnedDraftAsync().ConfigureAwait(false)))
                            BotActivityCoordinator.MarkHumanInteraction(seller, "确认发货最终校验检测到客服输入内容", snapshot.ShopKey);
                        return AutoDeliveryAttemptResult.Uncertain("确认意图已持久化，但检测到客服输入内容；保持只读复核且绝不再次确认");
                    }
                    if (BotActivityCoordinator.GetHumanInteractionVersion(seller, snapshot.ShopKey)
                        != humanInteractionVersion)
                        return AutoDeliveryAttemptResult.Uncertain("确认意图已持久化，但最终复核期间发生人工操作；保持只读复核且绝不再次确认");
                    // The durable claim is renewed after the long preflight and immediately
                    // before the irreversible modal action. If another process reclaimed
                    // the task, this worker must not click even though the ledger intent exists.
                    if (!AutoDeliveryCoordinator.RenewWorkerClaim(
                        snapshot.ShopKey, snapshot.Seller, snapshot.OrderId, workerClaimId))
                        return AutoDeliveryAttemptResult.Uncertain("确认意图已持久化，但工作租约已转移；禁止点击确认并转入只读复核");
                    var confirm = await ReadModalStateAsync(sourceClient, "confirm", () =>
                        sourceSessionCurrent()
                        && BotActivityCoordinator.GetHumanInteractionVersion(seller, snapshot.ShopKey)
                            == humanInteractionVersion).ConfigureAwait(false);
                    if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Uncertain("确认动作期间来源CDP会话发生变化；保持只读复核且不再次确认");
                    if (confirm == null || !confirm.Found || !confirm.NoLogistics || !confirm.Confirm || !confirm.Selected || !confirm.Clicked) return AutoDeliveryAttemptResult.Uncertain("长期防重屏障已写入，但无法在“无需物流”仍选中的条件下唯一提交确认；后续只读复核");

                    Log.Info("虚拟商品自动发货已提交一次确认动作，开始只读核验真实订单状态: seller=" + seller + ", buyer=" + expectedBuyer + ", orderId=" + snapshot.OrderId + ", repeatConfirm=false");
                    for (var attempt = 0; attempt < 16; attempt++)
                    {
                        await Task.Delay(500).ConfigureAwait(false);
                        if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Uncertain("确认后订单复核期间来源CDP会话发生变化；等待恢复后只读复核");
                        var after = await ReadOrderStateAsync(sourceClient, snapshot.OrderId, false).ConfigureAwait(false);
                        if (!sourceSessionCurrent()) return AutoDeliveryAttemptResult.Uncertain("读取确认后订单状态期间来源CDP会话发生变化；等待恢复后只读复核");
                        if (after == null) continue;
                        if (after.Found && after.Done)
                        {
                            Log.Info("虚拟商品自动发货已真实确认: seller=" + seller + ", buyer=" + expectedBuyer + ", orderId=" + snapshot.OrderId + ", status=" + after.Status);
                            return AutoDeliveryAttemptResult.Completed("确认后的订单状态=" + after.Status);
                        }
                        if (after.Found && after.Terminal) return AutoDeliveryAttemptResult.Terminal("确认后订单进入状态=" + after.Status);
                    }
                    return AutoDeliveryAttemptResult.Uncertain("已点击确认发货，但8秒内尚未读到“已发货/交易成功/已完成”等确定状态；长期账本保证后续只读复核且绝不重复确认");
                }
                catch (Exception ex)
                {
                    Log.Info("虚拟商品自动发货执行异常: seller=" + seller + ", orderId=" + snapshot.OrderId + ", verificationOnly=" + verificationOnly + ", error=" + ex.Message);
                    return verificationOnly
                        ? AutoDeliveryAttemptResult.Uncertain("只读复核异常：" + ex.Message)
                        : AutoDeliveryAttemptResult.Deferred("执行异常：" + ex.Message);
                }
                finally { _sendGate.Release(); }
            }
        }

        private bool IsAutoDeliverySourceSessionCurrent(string shopKey, CDPClient sourceClient)
        {
            shopKey = (shopKey ?? string.Empty).Trim();
            if (shopKey.Length == 0 || sourceClient == null
                || sourceClient.IsInvalidated || sourceClient.IsShopIdentityRetired)
                return false;
            var sessionId = (sourceClient.SessionId ?? string.Empty).Trim();
            var server = MyWebSocketServer.WSocketSvrInst;
            if (sessionId.Length == 0 || server == null
                || !server.IsAuthoritativeShopSession(shopKey, sessionId)
                || !ReferenceEquals(cdp, sourceClient))
                return false;
            try
            {
                var shop = ShopContextLocator.ResolveRuntimeBySeller(this);
                return shop != null
                    && string.Equals(shop.ShopKey, shopKey, StringComparison.Ordinal)
                    && ReferenceEquals(ShopContextLocator.FindConnectedQnByShopId(shopKey, sessionId), this);
            }
            catch
            {
                return false;
            }
        }

        private async Task<AutoDeliveryPreflightResult> TrySilentAutoDeliveryPreflightAsync(OrderSnapshot snapshot)
        {
            var seller = Seller == null ? string.Empty : (Seller.Nick ?? string.Empty).Trim();
            var buyer = snapshot == null ? string.Empty : (snapshot.Buyer ?? string.Empty).Trim();
            var orderId = snapshot == null ? string.Empty : (snapshot.OrderId ?? string.Empty).Trim();
            var shopKey = snapshot == null ? string.Empty : (snapshot.ShopKey ?? string.Empty).Trim();
            if (shopKey.Length == 0 || seller.Length == 0 || buyer.Length == 0 || orderId.Length == 0)
                return Preflight(AutoDeliveryPreflightKind.Deferred, "静默预检缺少店铺、买家或订单号");

            string securityBuyerUid;
            try { securityBuyerUid = await ResolveAutoDeliverySecurityBuyerUidAsync(shopKey, seller, buyer).ConfigureAwait(false); }
            catch (Exception ex) { return Preflight(AutoDeliveryPreflightKind.Deferred, "静默预检解析买家身份失败：" + ex.Message); }
            if (string.IsNullOrWhiteSpace(securityBuyerUid)) return Preflight(AutoDeliveryPreflightKind.Deferred, "静默预检无法唯一解析买家加密身份，不切换聊天窗口");

            DbEntity.ZnkfTradeQueryResponse response;
            try { response = await GetBuyerTrades(securityBuyerUid, orderId).ConfigureAwait(false); }
            catch (Exception ex) { return Preflight(AutoDeliveryPreflightKind.Deferred, "静默预检交易查询失败：" + ex.Message); }
            return ClassifyAutoDeliveryPreflight(response, seller, buyer, orderId);
        }

        private static AutoDeliveryPreflightResult ClassifyAutoDeliveryPreflight(
            DbEntity.ZnkfTradeQueryResponse response, string seller, string buyer, string orderId)
        {
            var orders = response == null || response.data == null || response.data.orders == null ? new List<DbEntity.ZnkfTrade>() : response.data.orders.Where(x => x != null).ToList();
            var exact = orders.Where(x => TradeContainsExactOrder(x, orderId)).ToList();
            if (exact.Count == 0) return Preflight(AutoDeliveryPreflightKind.Deferred, "静默预检未找到准确订单，不切换聊天窗口");
            if (exact.Count != 1) return Preflight(AutoDeliveryPreflightKind.Deferred, "静默预检发现多个准确订单候选，拒绝切换聊天窗口");

            var trade = exact[0];
            var parentMatch = string.Equals((trade.bizOrderId ?? string.Empty).Trim(), orderId, StringComparison.Ordinal);
            var items = (trade.itemList ?? new List<DbEntity.ZnkfTradeItem>()).Where(x => x != null && (parentMatch || string.Equals((x.bizOrderId ?? string.Empty).Trim(), orderId, StringComparison.Ordinal) || string.Equals((x.subOrderId ?? string.Empty).Trim(), orderId, StringComparison.Ordinal))).ToList();
            // A parent trade may aggregate several child orders. Parent shipping
            // or closure cannot prove this exact child's outcome after a lost receipt.
            if (!parentMatch && items.Count != 1)
                return Preflight(AutoDeliveryPreflightKind.Deferred, "静默预检未找到唯一准确子订单，保留只读复核");
            if (parentMatch && trade.consignTime.HasValue)
                return Preflight(AutoDeliveryPreflightKind.Completed, "静默预检确认订单已有发货时间，无需切换聊天窗口");
            if ((parentMatch && trade.endTime.HasValue) || (!parentMatch && items[0].endTime.HasValue))
                return Preflight(AutoDeliveryPreflightKind.Terminal, "静默预检确认订单已结束，无需切换聊天窗口");
            if ((!parentMatch && (trade.consignTime.HasValue || trade.endTime.HasValue))
                || (parentMatch && items.Any(x => x.endTime.HasValue)))
                return Preflight(AutoDeliveryPreflightKind.Deferred, "父子订单状态不能证明目标订单已发货或结束，保留只读复核");
            if (trade.riskOrder || trade.underInquiry || items.Any(x => x.underInquiry)) return Preflight(AutoDeliveryPreflightKind.Deferred, "静默预检检测到风险/审核状态，保持后台等待且不切换聊天窗口");
            if (items.Any(x => x.refundStatus != 0)) return Preflight(AutoDeliveryPreflightKind.Deferred, "静默预检检测到退款状态，保持后台等待且不切换聊天窗口");
            var paid = trade.payTime.HasValue || items.Any(x => x.payTime.HasValue);
            if (!paid) return Preflight(AutoDeliveryPreflightKind.Deferred, "静默预检尚未取得已付款证据，不切换聊天窗口");

            Log.Info("虚拟商品自动发货静默预检命中候选: sellerRef=" + MyWebSocketServer.DiagnosticRef("seller", seller) + ", buyerRef=" + MyWebSocketServer.DiagnosticRef("buyer", buyer) + ", orderId=" + orderId + ", paid=true, consigned=false, terminal=false, foregroundChanged=false");
            return Preflight(AutoDeliveryPreflightKind.Candidate, "静默预检确认准确订单已付款且未发货，可进入一次前台最终复核");
        }

        private async Task<string> ResolveAutoDeliverySecurityBuyerUidAsync(string shopKey, string seller, string buyer)
        {
            var key = BuildAutoDeliveryBuyerIdentityCacheKey(shopKey, seller, buyer);
            if (key == null) return string.Empty;
            var sourceClient = cdp;
            if (!IsAutoDeliverySourceSessionCurrent(shopKey, sourceClient)) return string.Empty;
            var utcNow = DateTime.UtcNow;
            SweepExpiredAutoDeliveryBuyerIdentities(utcNow);
            AutoDeliveryBuyerIdentityCacheEntry cached;
            if (AutoDeliveryBuyerIdentityCache.TryGetValue(key, out cached) && cached != null && cached.ExpiresAtUtc > utcNow && !string.IsNullOrWhiteSpace(cached.SecurityBuyerUid)) return cached.SecurityBuyerUid;

            var response = await sourceClient.SearchBuyerUser(buyer).ConfigureAwait(false);
            if (!IsAutoDeliverySourceSessionCurrent(shopKey, sourceClient)) return string.Empty;
            var accounts = response == null || response.Data == null || response.Data.Data == null ? new List<DbEntity.Response.Account>() : response.Data.Data.Where(x => x != null).ToList();
            var matching = accounts.Where(x => string.Equals((x.Nick ?? string.Empty).Trim(), buyer, StringComparison.Ordinal) || BuyerIdentityAliasService.AreEquivalent(seller, (x.Nick ?? string.Empty).Trim(), buyer)).ToList();
            var secureIds = matching.Select(x => (x.EncryptAccountId ?? string.Empty).Trim()).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            if (secureIds.Count != 1)
            {
                Log.Info("虚拟商品自动发货买家身份解析暂缓: shopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", shopKey)
                    + ", sellerRef=" + MyWebSocketServer.DiagnosticRef("seller", seller)
                    + ", buyerRef=" + MyWebSocketServer.DiagnosticRef("buyer", buyer)
                    + ", searchAccounts=" + accounts.Count
                    + ", aliasMatches=" + matching.Count
                    + ", distinctEncryptedIds=" + secureIds.Count
                    + ", reason=" + (secureIds.Count == 0 ? "no-unique-encrypted-id" : "ambiguous-encrypted-id"));
                return string.Empty;
            }
            Log.Info("虚拟商品自动发货买家身份解析成功: shopRef="
                + MyWebSocketServer.DiagnosticRef("shop", shopKey)
                + ", sellerRef=" + MyWebSocketServer.DiagnosticRef("seller", seller)
                + ", buyerRef=" + MyWebSocketServer.DiagnosticRef("buyer", buyer)
                + ", searchAccounts=" + accounts.Count
                + ", aliasMatches=" + matching.Count
                + ", distinctEncryptedIds=1");
            RememberAutoDeliveryBuyerIdentity(key, secureIds[0], DateTime.UtcNow);
            return secureIds[0];
        }

        private static void SweepExpiredAutoDeliveryBuyerIdentities(DateTime utcNow)
        {
            if (utcNow.Ticks - Interlocked.Read(ref _autoDeliveryBuyerIdentityLastSweepUtcTicks)
                < AutoDeliveryBuyerIdentityCacheSweepInterval.Ticks) return;
            lock (AutoDeliveryBuyerIdentityCacheSync)
            {
                if (utcNow.Ticks - Interlocked.Read(ref _autoDeliveryBuyerIdentityLastSweepUtcTicks)
                    < AutoDeliveryBuyerIdentityCacheSweepInterval.Ticks) return;
                Interlocked.Exchange(ref _autoDeliveryBuyerIdentityLastSweepUtcTicks, utcNow.Ticks);
                foreach (var pair in AutoDeliveryBuyerIdentityCache)
                {
                    if (pair.Value == null || pair.Value.ExpiresAtUtc <= utcNow)
                    {
                        AutoDeliveryBuyerIdentityCacheEntry removed;
                        AutoDeliveryBuyerIdentityCache.TryRemove(pair.Key, out removed);
                    }
                }
            }
        }

        private static void RememberAutoDeliveryBuyerIdentity(
            Tuple<string, string, string> key, string securityBuyerUid, DateTime utcNow)
        {
            // Cache admission and expiry removal share a lock. A concurrent refresh
            // cannot be removed by the sweep, and hot entries need not be displaced.
            lock (AutoDeliveryBuyerIdentityCacheSync)
            {
                if (AutoDeliveryBuyerIdentityCache.Count >= AutoDeliveryBuyerIdentityCacheMaxEntries
                    && !AutoDeliveryBuyerIdentityCache.ContainsKey(key)) return;
                AutoDeliveryBuyerIdentityCache[key] = new AutoDeliveryBuyerIdentityCacheEntry
                    { SecurityBuyerUid = securityBuyerUid, ExpiresAtUtc = utcNow.Add(AutoDeliveryBuyerIdentityCacheTtl) };
            }
        }

        private static Tuple<string, string, string> BuildAutoDeliveryBuyerIdentityCacheKey(
            string shopKey, string seller, string buyer)
        {
            shopKey = (shopKey ?? string.Empty).Trim();
            seller = (seller ?? string.Empty).Trim().ToLowerInvariant();
            buyer = (buyer ?? string.Empty).Trim().ToLowerInvariant();
            if (shopKey.Length == 0 || seller.Length == 0 || buyer.Length == 0) return null;
            // Encrypted buyer IDs are issued in a concrete shop context. Nicknames
            // can be identical across shops and are not valid cache ownership.
            return Tuple.Create(shopKey, seller, buyer);
        }

        private static bool TradeContainsExactOrder(DbEntity.ZnkfTrade trade, string orderId)
        {
            if (trade == null) return false;
            orderId = (orderId ?? string.Empty).Trim();
            if (string.Equals((trade.bizOrderId ?? string.Empty).Trim(), orderId, StringComparison.Ordinal)) return true;
            return (trade.itemList ?? new List<DbEntity.ZnkfTradeItem>()).Any(x => x != null && (string.Equals((x.bizOrderId ?? string.Empty).Trim(), orderId, StringComparison.Ordinal) || string.Equals((x.subOrderId ?? string.Empty).Trim(), orderId, StringComparison.Ordinal)));
        }

        private static AutoDeliveryPreflightResult Preflight(AutoDeliveryPreflightKind kind, string reason)
        {
            return new AutoDeliveryPreflightResult { Kind = kind, Reason = reason ?? string.Empty };
        }

        private async Task<AutoDeliveryDomState> WaitForOrderStateAsync(CDPClient sourceClient, string orderId, TimeSpan maxWait)
        {
            var deadline = DateTime.UtcNow.Add(maxWait < TimeSpan.Zero ? TimeSpan.Zero : maxWait);
            AutoDeliveryDomState state = null;
            do
            {
                state = await ReadOrderStateAsync(sourceClient, orderId, false).ConfigureAwait(false);
                if (state != null && state.Found) return state;
                if (DateTime.UtcNow >= deadline) break;
                await Task.Delay(250).ConfigureAwait(false);
            } while (DateTime.UtcNow < deadline);
            return state;
        }

        private async Task<AutoDeliveryDomState> ReadOrderStateAsync(CDPClient sourceClient, string orderId, bool clickShip)
        {
            if (sourceClient == null || sourceClient.IsInvalidated || sourceClient.IsShopIdentityRetired)
                return null;
            var raw = await sourceClient.EvaluateExpressionAsync(BuildOrderStateExpression(orderId, clickShip), clickShip ? "唯一准确订单待发货校验并点击发货" : "读取唯一准确订单发货状态").ConfigureAwait(false);
            return ParseEvaluationResult<AutoDeliveryDomState>(raw);
        }

        private async Task<AutoDeliveryModalState> ReadModalStateAsync(CDPClient sourceClient, string action,
            Func<bool> mayDispatchMutation = null)
        {
            if (sourceClient == null || sourceClient.IsInvalidated || sourceClient.IsShopIdentityRetired)
                return null;
            var expression = BuildDeliveryModalExpression(action);
            if (action == "confirm" || action == "select")
            {
                // A preflight guard can become stale while queued behind another CDP call.
                // Both modal mutations must recheck ownership at transport dispatch.
                if (mayDispatchMutation == null) return null;
                var confirmed = await sourceClient.EvaluatePinnedSendExpressionAsync(
                    expression, action == "confirm" ? "确认无需物流发货" : "选择无需物流发货", dispatch =>
                    {
                        if (!mayDispatchMutation()) return false;
                        dispatch();
                        return true;
                    }).ConfigureAwait(false);
                if (confirmed == "__QNBOT_SEND_FENCE_REJECTED__") return null;
                return ParseEvaluationResult<AutoDeliveryModalState>(confirmed);
            }
            var raw = await sourceClient.EvaluateExpressionAsync(
                expression, action == "verify" ? "核验无需物流已选中" : "选择无需物流发货").ConfigureAwait(false);
            return ParseEvaluationResult<AutoDeliveryModalState>(raw);
        }

        private static T ParseEvaluationResult<T>(string raw) where T : class
        {
            var value = (raw ?? string.Empty).Trim();
            if (value.Length == 0) return null;
            for (var i = 0; i < 4; i++)
            {
                try
                {
                    var token = JToken.Parse(value);
                    if (token.Type == JTokenType.String) { value = token.ToString().Trim(); continue; }
                    var obj = token as JObject;
                    if (obj != null)
                    {
                        var nested = obj.SelectToken("result.value") ?? obj.SelectToken("value");
                        if (nested != null && nested.Type != JTokenType.Null) { value = nested.ToString().Trim(); continue; }
                    }
                    return token.ToObject<T>();
                }
                catch { break; }
            }
            try { return JsonConvert.DeserializeObject<T>(value); } catch { return null; }
        }

        private static string BuildOrderStateExpression(string orderId, bool clickShip)
        {
            var target = JsonConvert.SerializeObject((orderId ?? string.Empty).Trim());
            var click = clickShip ? "true" : "false";
            return @"(function(){
var target=" + target + @";
var doClick=" + click + @";
var statuses=['待发货','等待买家付款','待付款','已付款','已发货','交易成功','已完成','退款中','订单关闭','交易关闭','已关闭','已取消'];
function norm(v){return (v||'').replace(/\s+/g,' ').trim();}
function visible(e){if(!e||!e.getBoundingClientRect)return false;var r=e.getBoundingClientRect();if(r.width<1||r.height<1)return false;var s=e.ownerDocument.defaultView.getComputedStyle(e);return s&&s.display!=='none'&&s.visibility!=='hidden'&&s.opacity!=='0';}
function statusOf(t){for(var i=0;i<statuses.length;i++){if(t.indexOf(statuses[i])>=0)return statuses[i];}return '';}
function uniqueTargetOrder(t){var ids=t.match(/\d{16,24}/g)||[],seen={},keys=[];for(var i=0;i<ids.length;i++)seen[ids[i]]=1;for(var k in seen)if(Object.prototype.hasOwnProperty.call(seen,k))keys.push(k);return keys.length===1&&keys[0]===target;}
function clickable(e){var n=e;for(var i=0;n&&i<5;i++,n=n.parentElement){var tag=(n.tagName||'').toUpperCase(),role=(n.getAttribute&&n.getAttribute('role')||'').toLowerCase();if(tag==='BUTTON'||tag==='A'||role==='button')return n;}return null;}
function uniqueAction(root,text){var all=root.querySelectorAll('*'),hits=[];for(var i=0;i<all.length&&i<2000;i++){var e=all[i];if(!visible(e)||norm(e.innerText||e.textContent)!==text)continue;var c=clickable(e);if(c&&hits.indexOf(c)<0)hits.push(c);if(hits.length>1)return null;}return hits.length===1?hits[0]:null;}
function clickNode(e){if(!e)return false;try{e.click();return true;}catch(x){return false;}}
var best=null,bestText='';
function scan(doc,depth){if(!doc||depth>3)return;var root=doc.body||doc.documentElement;if(!root)return;try{var w=doc.createTreeWalker(root,4,null,false),n,count=0;while((n=w.nextNode())&&count++<16000){if((n.nodeValue||'').indexOf(target)<0)continue;var e=n.parentElement;for(var level=0;e&&level<11;level++,e=e.parentElement){var t=norm(e.innerText||e.textContent);if(t.indexOf(target)<0||t.length<20||t.length>5000||!uniqueTargetOrder(t))continue;var st=statusOf(t);if(!st)continue;if(!best||t.length<bestText.length){best=e;bestText=t;}}}}catch(x){}try{var fs=doc.querySelectorAll('iframe,frame');for(var j=0;j<fs.length&&j<12;j++){try{scan(fs[j].contentDocument,depth+1);}catch(x){}}}catch(x){}}
scan(document,0);
if(!best)return JSON.stringify({found:false,pending:false,done:false,terminal:false,status:'',shipButton:false,clicked:false});
var st=statusOf(bestText),pending=st==='待发货',done=(st==='已发货'||st==='交易成功'||st==='已完成'),terminal=(st==='退款中'||st==='订单关闭'||st==='交易关闭'||st==='已关闭'||st==='已取消');
var ship=uniqueAction(best,'发货'),clicked=false;
if(doClick&&pending&&ship)clicked=clickNode(ship);
return JSON.stringify({found:true,pending:pending,done:done,terminal:terminal,status:st,shipButton:!!ship,clicked:clicked});
})()";
        }

        private static string BuildDeliveryModalExpression(string action)
        {
            var select = string.Equals(action, "select", StringComparison.Ordinal) ? "true" : "false";
            var confirm = string.Equals(action, "confirm", StringComparison.Ordinal) ? "true" : "false";
            return @"(function(){
var doSelect=" + select + @";
var doConfirm=" + confirm + @";
function norm(v){return (v||'').replace(/\s+/g,' ').trim();}
function visible(e){if(!e||!e.getBoundingClientRect)return false;var r=e.getBoundingClientRect();if(r.width<1||r.height<1)return false;var s=e.ownerDocument.defaultView.getComputedStyle(e);return s&&s.display!=='none'&&s.visibility!=='hidden'&&s.opacity!=='0';}
function clickable(e){var n=e;for(var i=0;n&&i<6;i++,n=n.parentElement){var tag=(n.tagName||'').toUpperCase(),role=(n.getAttribute&&n.getAttribute('role')||'').toLowerCase();if(tag==='BUTTON'||tag==='A'||tag==='LABEL'||role==='button'||role==='radio')return n;}return null;}
function uniqueExact(root,text){var all=root.querySelectorAll('*'),hits=[];for(var i=0;i<all.length&&i<2400;i++){var e=all[i];if(!visible(e)||norm(e.innerText||e.textContent)!==text)continue;var c=clickable(e)||e;if(hits.indexOf(c)<0)hits.push(c);if(hits.length>1)return null;}return hits.length===1?hits[0]:null;}
function selectedState(e){var n=e;for(var i=0;n&&i<8;i++,n=n.parentElement){try{if(n.matches&&n.matches('input[type=radio],input[type=checkbox]')&&n.checked)return true;}catch(x){}try{var aria=(n.getAttribute&&n.getAttribute('aria-checked')||'').toLowerCase();if(aria==='true')return true;}catch(x){}try{var ds=(n.getAttribute&&n.getAttribute('data-state')||'').toLowerCase();if(ds==='checked'||ds==='selected')return true;}catch(x){}try{var input=n.querySelector&&n.querySelector('input[type=radio],input[type=checkbox]');if(input&&input.checked)return true;}catch(x){}try{var cls=(' '+(typeof n.className==='string'?n.className:'')+' ').toLowerCase();if(/(^|[\s_-])(checked|selected)([\s_-]|$)/.test(cls))return true;}catch(x){}}return false;}
function clickNode(e){if(!e)return false;try{e.click();return true;}catch(x){return false;}}
var modal=null,modalText='';
function consider(e){if(!e||!visible(e))return;var t=norm(e.innerText||e.textContent);if(t.length<20||t.length>5000||t.indexOf('无需物流')<0||t.indexOf('确认发货')<0)return;if(!modal||t.length<modalText.length){modal=e;modalText=t;}}
function scan(doc,depth){if(!doc||depth>3)return;var root=doc.body||doc.documentElement;if(!root)return;try{var w=doc.createTreeWalker(root,4,null,false),n,count=0;while((n=w.nextNode())&&count++<16000){var raw=norm(n.nodeValue);if(raw!=='无需物流'&&raw!=='确认发货')continue;var e=n.parentElement;for(var level=0;e&&level<10;level++,e=e.parentElement)consider(e);}}catch(x){}try{var fs=doc.querySelectorAll('iframe,frame');for(var j=0;j<fs.length&&j<12;j++){try{scan(fs[j].contentDocument,depth+1);}catch(x){}}}catch(x){}}
scan(document,0);
if(!modal)return JSON.stringify({found:false,noLogistics:false,confirm:false,selected:false,clicked:false});
var no=uniqueExact(modal,'无需物流'),ok=uniqueExact(modal,'确认发货'),clicked=false;
var selectedNo=!!no&&selectedState(no);
if(doSelect){if(no&&ok)clicked=clickNode(no);}else if(doConfirm){if(ok&&selectedNo)clicked=clickNode(ok);}
return JSON.stringify({found:true,noLogistics:!!no,confirm:!!ok,selected:selectedNo,clicked:clicked});
})()";
        }
    }
}
