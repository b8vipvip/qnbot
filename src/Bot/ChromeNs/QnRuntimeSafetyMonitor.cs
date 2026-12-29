using Bot.Automation.ChatDeskNs;
using Bot.ChatRecord;
using BotLib;
using Bot.ShopScope;
using DbEntity;
using DbEntity.Response;
using Newtonsoft.Json;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Bot.ChromeNs
{
    internal static class QnRuntimeSafetyMonitor
    {
        private const int ConversationProbeIntervalMilliseconds = 2500;
        private const int HeartbeatIntervalSeconds = 60;

        private static readonly ConditionalWeakTable<QN, object> Subscribed =
            new ConditionalWeakTable<QN, object>();
        private static readonly ConditionalWeakTable<QN, object> VersionGuardLogged =
            new ConditionalWeakTable<QN, object>();
        private static readonly object QnMarkerSync = new object();
        private static readonly TimeSpan QnStateSweepInterval = TimeSpan.FromMinutes(1);
        private static long _lastQnStateSweepUtcTicks;
        private static readonly ConcurrentDictionary<QN, DateTime> NextConversationProbeAt =
            new ConcurrentDictionary<QN, DateTime>();
        private static readonly ConcurrentDictionary<QN, byte> ConversationProbeRunning =
            new ConcurrentDictionary<QN, byte>();
        private static readonly ConcurrentDictionary<QN, int> ConsecutiveProbeFailures =
            new ConcurrentDictionary<QN, int>();
        private sealed class BuyerSourceSortState
        {
            public readonly long Sort;
            public readonly DateTime LastSeenUtc;

            public BuyerSourceSortState(long sort, DateTime lastSeenUtc)
            {
                Sort = sort;
                LastSeenUtc = lastSeenUtc;
            }
        }

        // Ordering evidence is only needed to reject delayed seller echoes. Retain a
        // bounded recent window instead of one permanent key for every buyer ever seen.
        private const int MaxLatestBuyerSourceSortEntries = 10000;
        private static readonly TimeSpan LatestBuyerSourceSortRetention = TimeSpan.FromHours(6);
        private static readonly TimeSpan LatestBuyerSourceSortSweepInterval = TimeSpan.FromMinutes(5);
        private static readonly ConcurrentDictionary<string, BuyerSourceSortState> LatestBuyerSourceSort =
            new ConcurrentDictionary<string, BuyerSourceSortState>(StringComparer.Ordinal);
        private static long _lastBuyerSourceSortSweepUtcTicks;

        private static Timer _timer;
        private static int _started;
        private static long _lastHeartbeatUtcTicks;
        private static int _lastSampledGen2Collections;
        private static Timer _systemResourceTimer;
        private static int _systemResourceSampling;
        private static int _refreshRunning;
        private static int _lastSystemGen2 = -1;
        private static long _lastSystemSampleTimestamp;
        private static long _lastIdle, _lastKernel, _lastUser;
        private static bool _hasSystemCpuBaseline;
        private const int SystemSamplePeriodMs = 10000;

        // Memory pressure may shed only reconstructible, completed optional work.
        // Never force GC, delete durable files, or evict active conversation/send state.
        private const long CriticalAvailablePhysicalBytes = 128L * 1024L * 1024L;
        private const long ElevatedAvailablePhysicalBytes = 256L * 1024L * 1024L;
        private const long RecoveryAvailablePhysicalBytes = 384L * 1024L * 1024L;
        private const int CriticalMemoryLoadPercent = 95;
        private const int ElevatedMemoryLoadPercent = 90;
        private const int RecoveryMemoryLoadPercent = 85;
        private const int CriticalEnterSamples = 2;
        private const int ElevatedEnterSamples = 3;
        private const int RecoverySamples = 3;
        private static int _memoryPressureLevel;
        private static int _memoryPressureCriticalSamples;
        private static int _memoryPressureElevatedSamples;
        private static int _memoryPressureRecoverySamples;

        internal static int MemoryPressureLevel
        {
            get { return Volatile.Read(ref _memoryPressureLevel); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            public uint Length, MemoryLoad;
            public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile,
                TotalVirtual, AvailVirtual, AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        private static void SampleSystemResources()
        {
            if (Interlocked.Exchange(ref _systemResourceSampling, 1) != 0) return;
            try
            {
                var now = Stopwatch.GetTimestamp();
                var previous = Interlocked.Exchange(ref _lastSystemSampleTimestamp, now);
                var lagMs = previous == 0 ? 0L : Math.Max(0L,
                    (long)((now - previous) * 1000.0 / Stopwatch.Frequency) - SystemSamplePeriodMs);
                var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
                var memoryOk = GlobalMemoryStatusEx(ref memory);
                long idle, kernel, user;
                double cpu = -1;
                if (GetSystemTimes(out idle, out kernel, out user))
                {
                    if (_hasSystemCpuBaseline)
                    {
                        var total = (kernel - _lastKernel) + (user - _lastUser);
                        if (total > 0 && idle >= _lastIdle)
                            cpu = Math.Max(0, Math.Min(100, 100.0 * (total - (idle - _lastIdle)) / total));
                    }
                    _lastIdle = idle; _lastKernel = kernel; _lastUser = user;
                    _hasSystemCpuBaseline = true;
                }
                int workers, io, maxWorkers, maxIo;
                ThreadPool.GetAvailableThreads(out workers, out io);
                ThreadPool.GetMaxThreads(out maxWorkers, out maxIo);
                var gen2 = GC.CollectionCount(2);
                var previousGen2 = Interlocked.Exchange(ref _lastSystemGen2, gen2);
                long processPrivateBytes = -1, processWorkingSetBytes = -1, managedHeapBytes = -1;
                try
                {
                    using (var process = Process.GetCurrentProcess())
                    {
                        process.Refresh();
                        processPrivateBytes = process.PrivateMemorySize64;
                        processWorkingSetBytes = process.WorkingSet64;
                        managedHeapBytes = GC.GetTotalMemory(false);
                    }
                }
                catch (Exception processError)
                {
                    Log.ErrorWithMaxCount("采集Bot进程内存归属指标失败: " + processError.GetType().Name, 5);
                }
                if (memoryOk)
                    UpdateMemoryPressureState(memory.MemoryLoad, (long)memory.AvailPhys,
                        (long)memory.TotalPhys, processPrivateBytes, processWorkingSetBytes, managedHeapBytes);
                Log.Info("Windows系统资源采样: cpuPercent=" + cpu.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                    + ", memoryLoadPercent=" + (memoryOk ? (long)memory.MemoryLoad : -1L)
                    + ", availablePhysicalMiB=" + (memoryOk ? (long)(memory.AvailPhys / 1048576) : -1L)
                    + ", totalPhysicalMiB=" + (memoryOk ? (long)(memory.TotalPhys / 1048576) : -1L)
                    + ", availableCommitMiB=" + (memoryOk ? (long)(memory.AvailPageFile / 1048576) : -1L)
                    + ", gen2Delta=" + (previousGen2 < 0 ? -1 : Math.Max(0, gen2 - previousGen2))
                    + ", processPrivateMiB=" + (processPrivateBytes < 0 ? -1 : processPrivateBytes / 1048576)
                    + ", processWorkingSetMiB=" + (processWorkingSetBytes < 0 ? -1 : processWorkingSetBytes / 1048576)
                    + ", managedHeapMiB=" + (managedHeapBytes < 0 ? -1 : managedHeapBytes / 1048576)
                    + ", memoryPressure=" + MemoryPressureLevelName(Volatile.Read(ref _memoryPressureLevel))
                    + ", timerLagMs=" + lagMs
                    + ", threadPoolBusy=" + (maxWorkers - workers)
                    + ", ioPoolBusy=" + (maxIo - io));
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Windows系统资源采样失败: " + ex.GetType().Name, 5);
            }
            finally { Volatile.Write(ref _systemResourceSampling, 0); }
        }

        private static void UpdateMemoryPressureState(
            long memoryLoadPercent, long availablePhysicalBytes, long totalPhysicalBytes,
            long processPrivateBytes, long processWorkingSetBytes, long managedHeapBytes)
        {
            if (totalPhysicalBytes <= 0 || availablePhysicalBytes < 0) return;

            var critical = memoryLoadPercent >= CriticalMemoryLoadPercent
                || availablePhysicalBytes <= CriticalAvailablePhysicalBytes;
            var elevated = critical || memoryLoadPercent >= ElevatedMemoryLoadPercent
                || availablePhysicalBytes <= ElevatedAvailablePhysicalBytes;
            var recovered = memoryLoadPercent >= 0
                && memoryLoadPercent <= RecoveryMemoryLoadPercent
                && availablePhysicalBytes >= RecoveryAvailablePhysicalBytes;

            var current = Volatile.Read(ref _memoryPressureLevel);
            var next = current;
            if (current == 0)
            {
                _memoryPressureRecoverySamples = 0;
                _memoryPressureCriticalSamples = critical ? _memoryPressureCriticalSamples + 1 : 0;
                _memoryPressureElevatedSamples = elevated ? _memoryPressureElevatedSamples + 1 : 0;
                if (_memoryPressureCriticalSamples >= CriticalEnterSamples) next = 2;
                else if (_memoryPressureElevatedSamples >= ElevatedEnterSamples) next = 1;
            }
            else if (current == 1)
            {
                _memoryPressureCriticalSamples = critical ? _memoryPressureCriticalSamples + 1 : 0;
                _memoryPressureRecoverySamples = recovered ? _memoryPressureRecoverySamples + 1 : 0;
                if (_memoryPressureCriticalSamples >= CriticalEnterSamples) next = 2;
                else if (_memoryPressureRecoverySamples >= RecoverySamples) next = 0;
            }
            else
            {
                _memoryPressureRecoverySamples = recovered ? _memoryPressureRecoverySamples + 1 : 0;
                if (_memoryPressureRecoverySamples >= RecoverySamples) next = 0;
            }

            if (next == current) return;
            if (Interlocked.CompareExchange(ref _memoryPressureLevel, next, current) != current) return;
            _memoryPressureCriticalSamples = 0;
            _memoryPressureElevatedSamples = 0;
            _memoryPressureRecoverySamples = 0;
            var processPrivateSharePercent = processPrivateBytes > 0 && totalPhysicalBytes > 0
                ? (long)Math.Round(100.0 * processPrivateBytes / totalPhysicalBytes) : -1L;
            var managedHeapShareOfPrivatePercent = managedHeapBytes >= 0 && processPrivateBytes > 0
                ? (long)Math.Round(100.0 * managedHeapBytes / processPrivateBytes) : -1L;
            var attributionHint = processPrivateBytes < 0
                ? "process_metrics_unavailable"
                : processPrivateSharePercent >= 35
                    ? "qnbot_process_private_share_material"
                    : "qnbot_process_not_dominant_child_processes_not_measured";
            Log.Info("Windows内存压力状态变化: previous=" + MemoryPressureLevelName(current)
                + ", current=" + MemoryPressureLevelName(next)
                + ", memoryLoadPercent=" + memoryLoadPercent
                + ", availablePhysicalMiB=" + (availablePhysicalBytes / 1048576)
                + ", totalPhysicalMiB=" + (totalPhysicalBytes / 1048576)
                + ", processPrivateMiB=" + (processPrivateBytes / 1048576)
                + ", processPrivateSharePercent=" + processPrivateSharePercent
                + ", processWorkingSetMiB=" + (processWorkingSetBytes / 1048576)
                + ", managedHeapMiB=" + (managedHeapBytes / 1048576)
                + ", managedHeapShareOfPrivatePercent=" + managedHeapShareOfPrivatePercent
                + ", attributionHint=" + attributionHint
                + ", action=bounded_optional_work_shedding"
                + ", degradation=" + (next == 0 ? "none" : next >= 2
                    ? "trim_reconstructible_cloud_sync_and_completed_image_records_skip_ocr_prewarm"
                    : "trim_reconstructible_cloud_sync_and_completed_image_records_skip_ocr_prewarm"));
            if (next > 0)
            {
                try
                {
                    // Only shed reconstructible Knowledge V2 cloud-sync baseline
                    // cache. Conversation timelines, durable message/checkpoint
                    // data, active sends and shop identity state are never touched.
                    var cloudStates = Bot.Knowledge.KnowledgeV2CloudSyncService.TrimStateCacheForMemoryPressure(next);
                    var imageRecords = VisionImageCacheService.TrimCompletedRecordsForMemoryPressure(next);
                    Log.Info("内存压力可重建缓存降级完成: level=" + MemoryPressureLevelName(next)
                        + ", cloudSyncStates=" + cloudStates
                        + ", completedImageRecords=" + imageRecords
                        + ", activeImageTasks=preserved, durableImageFiles=preserved, activeTimelines=preserved");
                }
                catch (Exception trimError)
                {
                    Log.ErrorWithMaxCount("内存压力下清理可重建云同步缓存失败: "
                        + trimError.GetType().Name, 5);
                }
            }
        }

        private static string MemoryPressureLevelName(int level)
        {
            return level >= 2 ? "critical" : level == 1 ? "elevated" : "normal";
        }

        public static void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0) return;
            BuyerIdentityAliasUiBridge.Start();
            OrderNotificationTraceBridge.Start();
            _timer = new Timer(_ => Refresh(), null, 0, 500);
            _systemResourceTimer = new Timer(_ => SampleSystemResources(), null, 0, SystemSamplePeriodMs);
            Log.Info("千牛发送、当前买家与人工回复观察安全监控已启动：人工回复只作为学习证据，不取消Bot任务。" );
        }

        private static void Refresh()
        {
            if (Interlocked.Exchange(ref _refreshRunning, 1) != 0) return;
            try
            {
                var sessions = QN.GetRuntimeSafetySnapshot();
                foreach (var qn in sessions)
                {
                    if (qn == null) continue;
                    try
                    {
                        if (qn.CDP == null || qn.CDP.IsInvalidated || qn.CDP.IsShopIdentityRetired) continue;
                        NormalizeUnknownVersion(qn);
                        lock (QnMarkerSync)
                        {
                            object marker;
                            if (!Subscribed.TryGetValue(qn, out marker))
                            {
                                var subscriptionAttempted = false;
                                try
                                {
                                    subscriptionAttempted = true;
                                    qn.EvRecieveNewMessage += Qn_EvRecieveNewMessage;
                                    Subscribed.Add(qn, new object());
                                }
                                catch
                                {
                                    if (subscriptionAttempted) { try { qn.EvRecieveNewMessage -= Qn_EvRecieveNewMessage; } catch { } }
                                    throw;
                                }
                            }
                        }
                        ScheduleConversationProbe(qn);
                    }
                    catch (Exception ex)
                    {
                        Log.ErrorWithMaxCount("跳过异常千牛会话的安全监控并继续处理其他店铺：" + ex.Message, 10);
                    }
                }
                try { CleanupRetiredQnState(sessions); }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("清理已退役千牛安全监控状态失败：" + ex.Message, 10);
                }
                try { WriteHeartbeatIfDue(); }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("写入千牛运行时安全心跳失败：" + ex.Message, 10);
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("刷新千牛运行时安全监控失败：" + ex.Message, 5);
            }
            finally { Volatile.Write(ref _refreshRunning, 0); }
        }

        private static void CleanupRetiredQnState(IEnumerable<QN> sessions)
        {
            var now = DateTime.UtcNow;
            var previous = Interlocked.Read(ref _lastQnStateSweepUtcTicks);
            if (previous > 0 && now.Ticks - previous < QnStateSweepInterval.Ticks) return;
            if (Interlocked.CompareExchange(ref _lastQnStateSweepUtcTicks, now.Ticks, previous) != previous) return;

            var alive = new HashSet<QN>((sessions ?? Enumerable.Empty<QN>())
                .Where(x => x != null && x.CDP != null && !x.CDP.IsInvalidated && !x.CDP.IsShopIdentityRetired));
            foreach (var qn in NextConversationProbeAt.Keys)
            {
                if (alive.Contains(qn)) continue;
                DateTime ignored;
                NextConversationProbeAt.TryRemove(qn, out ignored);
            }
            foreach (var qn in ConsecutiveProbeFailures.Keys)
            {
                if (alive.Contains(qn)) continue;
                int ignored;
                ConsecutiveProbeFailures.TryRemove(qn, out ignored);
            }
        }

        private static bool IsCurrentShopAuthority(QN qn, string shopKey, CDPClient client, string sessionId)
        {
            var server = MyWebSocketServer.WSocketSvrInst;
            return qn != null && client != null && ReferenceEquals(qn.CDP, client)
                && !client.IsInvalidated && !client.IsShopIdentityRetired
                && string.Equals(client.ShopKey, shopKey, StringComparison.Ordinal)
                && string.Equals(client.SessionId, sessionId, StringComparison.Ordinal)
                && server != null && server.IsAuthoritativeShopSession(shopKey, sessionId);
        }

        private static void ScheduleConversationProbe(QN qn)
        {
            if (qn == null || qn.CDP == null || qn.CDP.IsInvalidated || qn.CDP.IsShopIdentityRetired
                || qn.Seller == null || string.IsNullOrWhiteSpace(qn.Seller.Nick))
            {
                return;
            }

            if (qn.IsReliableSendBusy) return;
            var now = DateTime.UtcNow;
            DateTime next;
            if (NextConversationProbeAt.TryGetValue(qn, out next) && next > now) return;
            NextConversationProbeAt[qn] = now.AddMilliseconds(ConversationProbeIntervalMilliseconds);
            if (ConversationProbeRunning.ContainsKey(qn)) return;
            var seller = (qn.Seller.Nick ?? string.Empty).Trim();
            ShopContext shop;
            try { shop = ShopContextLocator.ResolveRuntimeBySeller(qn); }
            catch (Exception ex)
            {
                Log.Info("当前买家主动探测无法确认来源ShopKey，已跳过: " + ex.Message);
                return;
            }
            if (shop == null || string.IsNullOrWhiteSpace(shop.ShopId)
                || !string.Equals(shop.SellerNick, seller, StringComparison.Ordinal))
                return;
            var sourceClient = qn.CDP;
            var sourceSessionId = sourceClient == null ? string.Empty : sourceClient.SessionId;
            if (!IsCurrentShopAuthority(qn, shop.ShopId, sourceClient, sourceSessionId)) return;
            if (!HasVerifiedReceptionDesk(seller, shop.ShopId))
            {
                RecordNoActiveChat(qn, seller, "未检测到当前ShopKey对应的千牛接待聊天窗口，暂停买家探测");
                return;
            }

            if (qn.IsReliableSendBusy || !ConversationProbeRunning.TryAdd(qn, 0)) return;

            Task.Run(async () =>
            {
                try
                {
                    if (!qn.IsReliableSendBusy)
                        await ProbeCurrentConversationAsync(qn, shop.ShopId, sourceClient, sourceSessionId);
                }
                catch (Exception ex)
                {
                    RecordProbeFailure(qn, ex.Message);
                }
                finally
                {
                    byte ignored;
                    ConversationProbeRunning.TryRemove(qn, out ignored);
                }
            });
        }

        private static async Task ProbeCurrentConversationAsync(
            QN qn, string expectedShopKey, CDPClient sourceClient, string sourceSessionId)
        {
            var seller = qn.Seller == null ? string.Empty : (qn.Seller.Nick ?? string.Empty).Trim();
            if (seller.Length == 0 || !IsCurrentShopAuthority(qn, expectedShopKey, sourceClient, sourceSessionId)) return;

            ShopContext shop;
            try { shop = ShopContextLocator.ResolveRuntimeBySeller(qn); }
            catch (Exception ex)
            {
                Log.Info("当前买家主动探测执行前ShopKey已失效，已跳过: " + ex.Message);
                return;
            }
            if (shop == null
                || !string.Equals(shop.ShopId, expectedShopKey, StringComparison.Ordinal)
                || !string.Equals(shop.SellerNick, seller, StringComparison.Ordinal)
                || !IsCurrentShopAuthority(qn, expectedShopKey, sourceClient, sourceSessionId))
                return;

            // Alias resolution must use this QN's exact ShopKey. Seller nickname alone is
            // ambiguous when two stores share the same customer-service account name.
            using (ShopSettingsScope.Enter(shop, false))
            {
                if (!HasVerifiedReceptionDesk(seller, shop.ShopId))
                {
                    RecordNoActiveChat(qn, seller, "当前ShopKey接待聊天窗口已离开，暂停买家探测");
                    return;
                }

                if (!IsCurrentShopAuthority(qn, expectedShopKey, sourceClient, sourceSessionId)) return;
                var firstRaw = await sourceClient.InvokeOpportunisticRawAsync(
                    "im.uiutil.GetCurrentConversationID").ConfigureAwait(false);
                if (string.Equals(firstRaw, CDPClient.OpportunisticProbeGateBusy, StringComparison.Ordinal))
                {
                    Log.Info("当前买家会话探测因CDP业务通道忙而延期，本轮不占用命令队列: shopRef="
                        + MyWebSocketServer.DiagnosticRef("shop", expectedShopKey));
                    return;
                }
                if (!IsCurrentShopAuthority(qn, expectedShopKey, sourceClient, sourceSessionId)) return;
                var first = string.IsNullOrWhiteSpace(firstRaw)
                    ? null : JsonConvert.DeserializeObject<ConversationResponse>(firstRaw);
                var firstNick = ReadConversationNick(first);
                if (firstNick.Length == 0)
                {
                    RecordNoActiveChat(qn, seller, "接待窗口在线，但当前没有选中的买家会话");
                    return;
                }

                var currentNick = qn.Buyer == null ? string.Empty : (qn.Buyer.Nick ?? string.Empty).Trim();
                if (RejectNonBuyerProbe(qn, seller, first, currentNick, "first_read")) return;
                if (AreSameBuyer(seller, currentNick, firstNick))
                {
                    RecordProbeSuccess(qn, seller, firstNick, false);
                    return;
                }

                await Task.Delay(220);
                if (!IsCurrentShopAuthority(qn, expectedShopKey, sourceClient, sourceSessionId)) return;
                var secondRaw = await sourceClient.InvokeOpportunisticRawAsync(
                    "im.uiutil.GetCurrentConversationID").ConfigureAwait(false);
                if (string.Equals(secondRaw, CDPClient.OpportunisticProbeGateBusy, StringComparison.Ordinal))
                {
                    Log.Info("当前买家会话稳定性复核因CDP业务通道忙而延期，本轮不占用命令队列: shopRef="
                        + MyWebSocketServer.DiagnosticRef("shop", expectedShopKey));
                    return;
                }
                if (!IsCurrentShopAuthority(qn, expectedShopKey, sourceClient, sourceSessionId)) return;
                var second = string.IsNullOrWhiteSpace(secondRaw)
                    ? null : JsonConvert.DeserializeObject<ConversationResponse>(secondRaw);
                var secondNick = ReadConversationNick(second);
                if (secondNick.Length == 0)
                {
                    RecordNoActiveChat(qn, seller, "当前会话切换中，第二次探测暂时为空");
                    return;
                }
                if (RejectNonBuyerProbe(qn, seller, second, currentNick, "stable_read")) return;
                if (!AreSameBuyer(seller, firstNick, secondNick))
                {
                    RecordProbeFailure(qn, "当前会话连续两次读取不稳定: first=" + firstNick + ", second=" + secondNick);
                    return;
                }

                var resolved = BuyerIdentityAliasService.ResolveInternalNick(seller, secondNick);
                qn.SetActiveConversationByNick(seller, resolved, "runtimeConversationProbe");
                Log.Info("当前买家由主动探测修正: seller=" + seller
                    + ", previous=" + currentNick + ", current=" + resolved);
                RecordProbeSuccess(qn, seller, resolved, true);
            }
        }

        private static bool RejectNonBuyerProbe(
            QN qn,
            string seller,
            ConversationResponse response,
            string cachedBuyer,
            string stage)
        {
            if (qn == null || response == null || response.Result == null) return false;
            string reason;
            if (!NonBuyerConversationGuard.ShouldBlockConversation(qn.Seller, response.Result, out reason)) return false;

            int failures;
            ConsecutiveProbeFailures.TryRemove(qn, out failures);
            BotConnectionDiagnostics.RecordCdpStatus(
                true,
                "当前选中的是非买家会话，保持已验证买家不变",
                seller,
                cachedBuyer);
            Log.Info("当前买家主动探测识别到非买家会话，保持已验证buyer不变: seller="
                + seller + ", cachedBuyer=" + (cachedBuyer ?? string.Empty)
                + ", stage=" + stage + ", reason=" + reason);
            return true;
        }

        private static bool HasVerifiedReceptionDesk(string seller, string shopKey)
        {
            seller = (seller ?? string.Empty).Trim();
            shopKey = (shopKey ?? string.Empty).Trim();
            if (seller.Length == 0 || shopKey.Length == 0) return false;
            try
            {
                var desk = DeskSellerBindingRegistry.FindSellerDesk(seller, shopKey);
                return desk != null && desk.IsAlive;
            }
            catch
            {
                return false;
            }
        }

        private static void RecordNoActiveChat(QN qn, string seller, string reason)
        {
            int failures;
            ConsecutiveProbeFailures.TryRemove(qn, out failures);
            var buyer = qn == null || qn.Buyer == null ? string.Empty : (qn.Buyer.Nick ?? string.Empty).Trim();
            BotConnectionDiagnostics.RecordCdpStatus(true,
                reason ?? "当前没有活动买家会话",
                seller,
                buyer);
            if (failures > 0)
            {
                Log.Info("当前买家主动探测故障计数已清除：当前没有需要探测的活动聊天会话。seller="
                    + seller + ", previousFailures=" + failures);
            }
        }

        private static string ReadConversationNick(ConversationResponse response)
        {
            return response == null || response.Result == null
                ? string.Empty
                : (response.Result.Nick ?? string.Empty).Trim();
        }

        private static bool AreSameBuyer(string seller, string left, string right)
        {
            left = (left ?? string.Empty).Trim();
            right = (right ?? string.Empty).Trim();
            if (left.Length == 0 || right.Length == 0) return false;
            if (string.Equals(left, right, StringComparison.Ordinal)) return true;
            return BuyerIdentityAliasService.AreEquivalent(seller, left, right);
        }

        private static void RecordProbeSuccess(QN qn, string seller, string buyer, bool corrected)
        {
            int failures;
            ConsecutiveProbeFailures.TryRemove(qn, out failures);
            BotConnectionDiagnostics.RecordCdpStatus(true,
                corrected ? "主动探测已修正当前买家" : "当前买家主动探测正常",
                seller,
                buyer);
            BotConnectionDiagnostics.RecordBuyerSeller(seller, buyer);
            if (failures > 0)
            {
                Log.Info("当前买家主动探测已恢复: seller=" + seller
                    + ", buyer=" + buyer + ", previousFailures=" + failures);
            }
        }

        private static void RecordProbeFailure(QN qn, string reason)
        {
            var failures = ConsecutiveProbeFailures.AddOrUpdate(qn, 1, (_, count) => count + 1);
            var seller = qn == null || qn.Seller == null ? string.Empty : (qn.Seller.Nick ?? string.Empty).Trim();
            var buyer = qn == null || qn.Buyer == null ? string.Empty : (qn.Buyer.Nick ?? string.Empty).Trim();
            if (failures >= 2)
            {
                BotConnectionDiagnostics.RecordCdpStatus(false,
                    "当前买家主动探测连续失败" + failures + "次，等待注入/CDP恢复",
                    seller,
                    buyer);
            }
            if (failures == 1 || failures == 3 || failures % 10 == 0)
            {
                Log.Error("当前买家主动探测失败: seller=" + seller
                    + ", cachedBuyer=" + buyer + ", failures=" + failures
                    + ", reason=" + (reason ?? string.Empty));
            }
        }

        private static void WriteHeartbeatIfDue()
        {
            var nowTicks = DateTime.UtcNow.Ticks;
            var previous = Interlocked.Read(ref _lastHeartbeatUtcTicks);
            if (previous != 0
                && new TimeSpan(nowTicks - previous).TotalSeconds < HeartbeatIntervalSeconds)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _lastHeartbeatUtcTicks, nowTicks, previous) != previous) return;

            SweepLatestBuyerSourceSortIfDue(DateTime.UtcNow);
            try
            {
                var snapshot = BotConnectionDiagnostics.GetSnapshot();
                var age = snapshot == null || snapshot.LastUpdateTime == DateTime.MinValue
                    ? -1
                    : Math.Max(0, (long)(DateTime.Now - snapshot.LastUpdateTime).TotalSeconds);
                Log.Info("Bot运行心跳: ws=" + (snapshot == null ? string.Empty : snapshot.WebSocketStatus)
                    + ", injection=" + (snapshot == null ? string.Empty : snapshot.InjectionStatus)
                    + ", qn=" + (snapshot == null ? string.Empty : snapshot.QnParamStatus)
                    + ", seller=" + (snapshot == null ? string.Empty : snapshot.Seller)
                    + ", buyer=" + (snapshot == null ? string.Empty : snapshot.Buyer)
                    + ", diagnosticsAgeSeconds=" + age);
                // Low-frequency, privacy-free counters allow comparing idle memory
                // growth with active QN subscriptions without forcing a GC cycle.
                try
                {
                    using (var process = Process.GetCurrentProcess())
                    {
                        process.Refresh();
                        var gen2Collections = GC.CollectionCount(2);
                        var previousGen2 = Interlocked.Exchange(
                            ref _lastSampledGen2Collections, gen2Collections);
                        Log.Info("Bot资源采样: workingSetMiB=" + (process.WorkingSet64 / 1048576)
                            + ", privateMiB=" + (process.PrivateMemorySize64 / 1048576)
                            + ", managedHeapMiB=" + (GC.GetTotalMemory(false) / 1048576)
                            + ", gen0Collections=" + GC.CollectionCount(0)
                            + ", gen1Collections=" + GC.CollectionCount(1)
                            + ", gen2Collections=" + gen2Collections
                            + ", gen2SinceLastSample=" + Math.Max(0, gen2Collections - previousGen2)
                            + ", handles=" + process.HandleCount
                            + ", threads=" + process.Threads.Count
                            + ", sendGateHeldSeconds=" + QN.GetRuntimeSafetySnapshot()
                                .Where(q => q != null).Select(q => q.CurrentSendGateHeldSeconds)
                                .DefaultIfEmpty(0L).Max()
                            + ", pendingCancelledAi=" + BuyerStreamingReplyPipeline.UnfinishedAnswerTasksAfterCancel
                            + ", cancelledAiTasksTotal=" + BuyerStreamingReplyPipeline.AnswerTasksOutlivedCancellation
                            + ", monitoredQn=" + QN.GetRuntimeSafetySnapshot().Count
                            + ", activeWs=" + (snapshot == null ? 0 : snapshot.WebSocketSessionCount)
                            + ", timelineStates=" + ConversationContextStore.CachedTimelineCount
                            + ", workingMemory=" + Bot.Knowledge.KnowledgeEngineV2Service.CachedWorkingMemoryCount
                            + ", imageRecords=" + VisionImageCacheService.CachedRecordCount
                            + ", wsGuardSessionRefs=" + WebSocketPageLifecycleGuard.TrackedSessionCount
                            + ", shopRegistryWrites=" + Bot.ShopScope.ShopProfileStore.RegistryWriteCount
                            + ", shopSnapshotHits=" + BotWebConsoleSyncService.ShopSnapshotCacheHits
                            + ", shopSnapshotRefreshes=" + BotWebConsoleSyncService.ShopSnapshotRefreshes
                            + ", aliasUiNoopSkips=" + BuyerIdentityAliasUiBridge.UnchangedAliasMergeSkips
                            + ", buyerSortEntries=" + LatestBuyerSourceSort.Count);
                    }
                }
                catch (Exception metricsError)
                {
                    Log.ErrorWithMaxCount("采集Bot资源计数器失败：" + metricsError.GetType().Name, 5);
                }
            }
            catch (Exception ex)
            {
                Log.Info("Bot运行心跳写入失败: " + ex.Message);
            }
        }

        private static void NormalizeUnknownVersion(QN qn)
        {
            var value = (qn.QnVersion ?? string.Empty).Trim();
            Version parsed;
            var normalized = value.TrimEnd('N', 'n');
            if (!string.IsNullOrWhiteSpace(value) && Version.TryParse(normalized, out parsed)) return;

            qn.QnVersion = "999.999.999N";
            var shouldLog = false;
            lock (QnMarkerSync)
            {
                object marker;
                if (!VersionGuardLogged.TryGetValue(qn, out marker))
                {
                    VersionGuardLogged.Add(qn, new object());
                    shouldLog = true;
                }
            }
            if (shouldLog)
                Log.Info("千牛版本为空或无法解析，已强制启用可靠RPA发送链路，禁止误走SendSmartTipMsg。original=" + value);
        }

        private static void Qn_EvRecieveNewMessage(object sender, RecieveNewMessageEventArgs e)
        {
            var qn = sender as QN;
            if (qn == null || e == null || string.IsNullOrWhiteSpace(e.Message)) return;
            var receivedAt = e.ReceivedAt;
            try
            {
                var response = JsonConvert.DeserializeObject<ChatResponse>(e.Message);
                if (response == null || response.result == null) return;
                ShopContext shop;
                try { shop = ShopContextLocator.ResolveRuntimeBySeller(qn); }
                catch { return; }
                if (shop == null || string.IsNullOrWhiteSpace(shop.ShopId)
                    || string.IsNullOrWhiteSpace(shop.SellerNick)) return;
                var seller = shop.SellerNick.Trim();
                var qnSeller = qn.Seller == null ? string.Empty : (qn.Seller.Nick ?? string.Empty).Trim();
                if (qnSeller.Length > 0 && !DirectOrderIdentityResolver.IdentityEquals(qnSeller, seller)) return;
                var shopKey = shop.ShopId;

                using (ShopSettingsScope.Enter(shop))
                {
                foreach (var message in response.result.Where(x => x != null))
                {
                    if (!DirectOrderIdentityResolver.IsMessageFromShop(message, shop)) continue;
                    var from = (message.fromid.nick ?? string.Empty).Trim();
                    var to = (message.toid.nick ?? string.Empty).Trim();
                    var fromIsSeller = DirectOrderIdentityResolver.IdentityEquals(from, seller);
                    var toIsSeller = DirectOrderIdentityResolver.IdentityEquals(to, seller);
                    if (fromIsSeller == toIsSeller) continue;

                    // Only a role- and account-verified event may update the alias map
                    // or per-shop buyer ordering state.
                    BuyerIdentityAliasService.ObserveMessage(seller, message);

                    if (!fromIsSeller)
                    {
                        var incomingBuyer = BuyerIdentityAliasService.ResolveInternalNick(seller, from);
                        if (!string.IsNullOrWhiteSpace(incomingBuyer))
                            RecordBuyerSourceSort(seller, incomingBuyer, message, shopKey);
                        continue;
                    }

                    var buyer = BuyerIdentityAliasService.ResolveInternalNick(seller, to);
                    if (string.IsNullOrWhiteSpace(buyer)
                        || DirectOrderIdentityResolver.IdentityEquals(buyer, seller)) continue;

                    var texts = ExtractMessageTextCandidates(message);
                    if (texts.Length == 0) continue;
                    var text = SelectPreferredMessageText(texts);

                    if (TryConfirmBotDelivery(seller, buyer, texts, shopKey, message, receivedAt))
                    {
                        continue;
                    }

                    var botAuthoredText = texts.FirstOrDefault(IsExplicitBotAuthoredReply);
                    if (!string.IsNullOrWhiteSpace(botAuthoredText))
                    {
                        // A suffix establishes authorship, not delivery of the current send.
                        // Keep the historical echo out of the human path without advancing delivery.
                        Log.Info("卖家消息多字段命中Bot署名，未判定人工回复: seller=" + seller
                            + ", buyer=" + buyer
                            + ", variants=" + texts.Length
                            + ", reply=" + Short(botAuthoredText, 120));
                        continue;
                    }

                    if (IsSellerReplyOlderThanLatestBuyerTurn(seller, buyer, message, shopKey))
                    {
                        Log.Info("延迟到达的客服旧回复早于买家最新一轮消息，仅作为历史学习证据: seller="
                            + seller + ", buyer=" + buyer + ", reply=" + Short(text, 120));
                        continue;
                    }

                    // Human-reply progress/trace observation is owned by
                    // BuyerSessionAgentRuntimeBridge, which shares canonical seller-message
                    // identity with the Bot mirror. This monitor remains a delivery verifier;
                    // observing the same human message here would create a second trace row.
                }
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("分析卖家消息以判断人工回复来源失败：" + ex.Message, 10);
            }
        }

        private static void RecordBuyerSourceSort(string seller, string buyer, QNChatMessage message, string shopKey)
        {
            var texts = ExtractMessageTextCandidates(message);
            var text = texts.Length == 0 ? string.Empty : SelectPreferredMessageText(texts);
            if (ConversationContextStore.IsPlatformSystemTip(message, text)
                || ConversationContextStore.IsWithdrawalNotice(message, text))
            {
                return;
            }

            var sort = IncomingMessageSafety.GetSortValue(message);
            if (sort <= 0) return;
            var key = BuyerOrderKey(seller, buyer, shopKey);
            var now = DateTime.UtcNow;
            LatestBuyerSourceSort.AddOrUpdate(
                key,
                _ => new BuyerSourceSortState(sort, now),
                (_, previous) => new BuyerSourceSortState(
                    Math.Max(previous == null ? 0 : previous.Sort, sort),
                    now));
            SweepLatestBuyerSourceSortIfDue(now);
        }

        private static void SweepLatestBuyerSourceSortIfDue(DateTime now)
        {
            var previousTicks = Interlocked.Read(ref _lastBuyerSourceSortSweepUtcTicks);
            if (previousTicks != 0
                && now.Ticks - previousTicks < LatestBuyerSourceSortSweepInterval.Ticks
                && LatestBuyerSourceSort.Count <= MaxLatestBuyerSourceSortEntries)
            {
                return;
            }
            if (Interlocked.CompareExchange(
                    ref _lastBuyerSourceSortSweepUtcTicks,
                    now.Ticks,
                    previousTicks) != previousTicks)
            {
                return;
            }

            var exactEntries = (ICollection<KeyValuePair<string, BuyerSourceSortState>>)LatestBuyerSourceSort;
            var snapshot = LatestBuyerSourceSort.ToArray();
            foreach (var pair in snapshot)
            {
                if (pair.Value != null
                    && now - pair.Value.LastSeenUtc <= LatestBuyerSourceSortRetention)
                {
                    continue;
                }
                // ICollection.Remove compares both key and value, so a concurrent refresh
                // cannot be removed using an older sweep snapshot.
                exactEntries.Remove(pair);
            }

            if (LatestBuyerSourceSort.Count <= MaxLatestBuyerSourceSortEntries) return;
            snapshot = LatestBuyerSourceSort.ToArray();
            var excess = snapshot.Length - (MaxLatestBuyerSourceSortEntries * 3 / 4);
            foreach (var pair in snapshot
                .Where(x => x.Value != null)
                .OrderBy(x => x.Value.LastSeenUtc)
                .Take(Math.Max(0, excess)))
            {
                exactEntries.Remove(pair);
            }
        }

        private static bool IsSellerReplyOlderThanLatestBuyerTurn(
            string seller,
            string buyer,
            QNChatMessage sellerMessage,
            string shopKey)
        {
            var sellerSort = IncomingMessageSafety.GetSortValue(sellerMessage);
            if (sellerSort <= 0) return false;

            BuyerSourceSortState buyerState;
            if (!LatestBuyerSourceSort.TryGetValue(
                    BuyerOrderKey(seller, buyer, shopKey),
                    out buyerState)
                || buyerState == null
                || buyerState.Sort <= 0
                || DateTime.UtcNow - buyerState.LastSeenUtc > LatestBuyerSourceSortRetention)
            {
                return false;
            }
            var buyerSort = buyerState.Sort;
            return buyerSort > sellerSort;
        }

        private static string BuyerOrderKey(string seller, string buyer, string shopKey)
        {
            seller = (seller ?? string.Empty).Trim();
            shopKey = (shopKey ?? string.Empty).Trim();
            buyer = BuyerIdentityAliasService.ResolveInternalNick(seller, buyer);
            return shopKey + "#" + seller.ToLowerInvariant() + "#"
                + (buyer ?? string.Empty).Trim().ToLowerInvariant();
        }

        private static string[] ExtractMessageTextCandidates(QNChatMessage message)
        {
            var originalText = string.Empty;
            try
            {
                if (message != null && message.originalData != null)
                {
                    originalText = (message.originalData.text ?? string.Empty).Trim();
                }
            }
            catch
            {
            }

            var summaryText = message == null
                ? string.Empty
                : (message.summary ?? string.Empty).Trim();

            return new[] { originalText, summaryText }
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        private static string SelectPreferredMessageText(string[] texts)
        {
            if (texts == null || texts.Length == 0) return string.Empty;
            return texts.FirstOrDefault(IsExplicitBotAuthoredReply)
                ?? texts.FirstOrDefault()
                ?? string.Empty;
        }

        private static bool TryConfirmBotDelivery(string seller, string buyer, string[] texts, string shopKey,
            QNChatMessage message, DateTime receivedAt)
        {
            if (texts == null) return false;

            foreach (var candidate in texts)
            {
                if (SendDeliveryWatchdog.ConfirmObservedSellerEcho(seller, buyer, candidate, shopKey, message, receivedAt)) return true;
            }
            foreach (var candidate in texts)
            {
                if (SendDeliveryWatchdog.IsKnownBotAnswer(seller, buyer, candidate, shopKey)) return true;
            }
            return false;
        }

        private static bool IsExplicitBotAuthoredReply(string value)
        {
            return BotMessageSuffixService.IsBotAuthoredEcho(value);
        }

        private static string Short(string value, int max)
        {
            value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return value.Length <= max ? value : value.Substring(0, max) + "...";
        }
    }
}