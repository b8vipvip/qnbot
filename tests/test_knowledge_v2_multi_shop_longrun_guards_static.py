from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_shop_scoped_keyed_locks_retire_after_last_holder_and_settings_cache_is_swept():
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    assert "ConcurrentDictionary<string, ShopScopedLockEntry> BuildLocks" in public
    assert "ConcurrentDictionary<string, ShopScopedLockEntry> SettingsLocks" in public
    assert "entry.References++" in public
    assert "Monitor.Enter(entry.Gate, ref entered)" in public
    assert "Monitor.Exit(entry.Gate)" in public
    assert "ReleaseShopLockReference" in public
    assert "ICollection<KeyValuePair<string, ShopScopedLockEntry>>" in public
    assert "using (EnterShopLock(BuildLocks, shop.ShopKey))" in index
    incremental = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Incremental.cs")
    assert "using (EnterShopLock(BuildLocks, shopKey))" in incremental
    assert "using (EnterShopLock(BuildLocks, shop.ShopKey))" in incremental
    assert "using (EnterShopLock(BuildLocks, shop.ShopKey))" in public
    assert "using (EnterShopLock(SettingsLocks, shop.ShopKey))" in index
    settings = index.split("private static RuntimeSettings GetSettings", 1)[1].split(
        "private static ", 1
    )[0]
    assert "EnsureSnapshotCacheTimer();" in settings
    assert "TrimExpiredSettingsCache(DateTime.Now);" in index
    assert "ICollection<KeyValuePair<string, RuntimeSettings>>" in index


def test_multi_shop_coordinator_refresh_skips_overlapping_timer_callbacks():
    source = read("src/Bot/ChromeNs/MultiShopRuntimeSessionCoordinator.cs")
    refresh = source.split("private static void Refresh()", 1)[1].split(
        "private static void QueueActiveShopProbe", 1
    )[0]
    assert "Interlocked.CompareExchange(ref _refreshRunning, 1, 0)" in refresh
    assert "finally" in refresh
    assert "Interlocked.Exchange(ref _refreshRunning, 0)" in refresh


def test_cloud_sync_rejects_nickname_fallback_shop_identity_before_state_creation():
    cloud = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    queue = cloud.split("private static void Queue(ShopContext shop)", 1)[1].split(
        "internal static void QueueSync", 1
    )[0]
    manual = cloud.split("internal static async Task<bool> SyncNowAsync", 1)[1].split(
        "private static bool TryAcquireState", 1
    )[0]
    assert "if (!shop.HasStableSellerId)" in queue
    assert queue.index("if (!shop.HasStableSellerId)") < queue.index("States.GetOrAdd")
    assert "EvictStateForShop(shop.ShopKey)" in queue
    assert "if (!shop.HasStableSellerId)" in manual
    assert manual.index("if (!shop.HasStableSellerId)") < manual.index("States.GetOrAdd")
    assert "Nickname fallback ShopKeys" in queue


def test_sqlite_helper_reaps_idle_connections_for_every_shop_scoped_service():
    helper = read("src/BotLib/Db/Sqlite/SQLiteHelper.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    close = helper.split("public bool TryCloseIdleConnection(TimeSpan idle)", 1)[1].split(
        "private static int SweepIdleConnections", 1
    )[0]
    sweep = helper.split("private static int SweepIdleConnections", 1)[1].split(
        "internal static int SweepIdleConnectionsForTesting", 1
    )[0]
    assert "ConcurrentDictionary<long, WeakReference<SQLiteHelper>> LiveHelpers" in helper
    assert "new Timer(" in helper and "TimeSpan.FromMinutes(10)" in helper
    assert "LiveHelpers[helperId] = new WeakReference<SQLiteHelper>(this)" in helper
    assert "Monitor.TryEnter(_synObj)" in close
    assert "connection.Close();" in close
    assert "_conn = null;" in close
    assert "LiveHelpers.ToArray()" in sweep
    assert "helper.TryCloseIdleConnection(idle)" in sweep
    assert "TryGetTarget(out helper)" in sweep
    assert "SweepIdleConnectionsForTesting" in helper
    assert "GetConnectionCacheMetrics" in helper
    assert "CloseIdleDatabaseConnectionsForTesting" in repository


def test_per_shop_lock_registries_release_entries_after_the_last_operation_lease():
    registry = read("src/Bot/ShopScope/ShopScopedSettingsStore.cs")
    revision = read("src/Bot/Knowledge/KnowledgeEngineV2RevisionService.cs")
    settings = registry.split("internal sealed class ShopKeyLockRegistry", 1)[1]
    assert "ConcurrentDictionary<string, Entry>" in settings
    assert "Interlocked.Increment(ref entry.RefCount)" in settings
    assert "Monitor.Enter(entry.SyncRoot, ref entered)" in settings
    assert "Monitor.Exit(entry.SyncRoot)" in settings
    assert "Interlocked.Decrement(ref entry.RefCount)" in settings
    assert "ICollection<KeyValuePair<string, Entry>>" in settings
    assert "using (Locks.Enter(_shop.ShopKey))" in registry
    assert "OperationLocks.Enter(shop.ShopKey)" in revision
    assert "OperationLocks.GetOrAdd" not in revision




def test_knowledge_v2_cloud_baselines_have_a_global_lru_budget_and_safe_oversize_fallback():
    cloud = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    state = cloud.split("private sealed class State", 1)[1].split(
        "private static readonly ShopScopedPathProvider", 1
    )[0]
    trim = cloud.split("private static int TrimStateCacheCore", 1)[1].split(
        "private static State LoadState", 1
    )[0]
    load = cloud.split("private static State LoadState", 1)[1].split(
        "private static void PersistState", 1
    )[0]
    persist = cloud.split("private static void PersistState", 1)[1].split(
        "private static string RecordContentFingerprint", 1
    )[0]
    assert "MaxCachedCloudSyncStates = 32" in cloud
    assert "MaxCachedBaselineRecords = 100000" in cloud
    assert "MaxCachedBaselineBytes = 64L * 1024 * 1024" in cloud
    assert "MaxCachedBaselineRecordsPerShop = 40000" in cloud
    assert "MaxCachedBaselineBytesPerShop = 16L * 1024 * 1024" in cloud
    assert "LastAccessUtcTicks" in state
    assert "EvictStateIfCurrent(candidate.Item1, candidate.Item2)" in trim
    assert "if (!States.TryGetValue(candidate.Item1, out current))" in trim
    assert "EvictStateForShop(candidate.Item1)" not in trim
    assert "protectedShopKey" in trim
    evict = cloud.split("private static void EvictStateForShop", 1)[1].split(
        "private static void ReleaseStateAfterSync", 1
    )[0]
    assert "CompareExchange(ref state.Syncing" in evict
    exact_evict = evict.split("private static void EvictStateIfCurrent", 1)[1]
    assert exact_evict.index("!ReferenceEquals(current, state)") < exact_evict.index(
        "CompareExchange(ref state.Syncing"
    )
    assert "TryRemoveEvictedState" in evict
    assert "MaxBaselineJsonCharactersToLoad" in load
    assert "baseline_cache_skipped" in load
    assert "BaselineCacheSkipped = baselineCacheSkipped" in load
    assert "ShouldCacheBaseline" in persist
    assert "BaselineCacheSkipped = baselineCacheSkipped" in persist
    assert "state.Baseline.Count == 0 && !state.BaselineCacheSkipped" in cloud
    assert "TrimStateCache(shop.ShopKey)" in cloud
    assert "TrimStateCache(null)" in cloud
    assert "GetKnowledgeV2CloudSyncCacheMetrics" in cloud


def test_knowledge_v2_cloud_sync_bounds_concurrent_full_snapshot_materialization():
    cloud = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    acquire = cloud.split("private static bool TryAcquireState", 1)[1].split(
        "private static void EvictStateForShop", 1
    )[0]
    release = cloud.split("private static void ReleaseStateAfterSync", 1)[1].split(
        "private static void TryRemoveEvictedState", 1
    )[0]
    assert "MaxConcurrentCloudSyncs = 2" in cloud
    assert "new SemaphoreSlim(MaxConcurrentCloudSyncs, MaxConcurrentCloudSyncs)" in cloud
    assert "CloudSyncSlots.Wait(0)" in acquire
    assert "CloudSyncSlots.Release();" in acquire
    assert "CloudSyncSlots.Release();" in release
    assert "TrimStateCache(shop.ShopKey);" in cloud
    queue_all = cloud.split("private static void QueueAll()", 1)[1].split(
        "private static void Queue(ShopContext shop)", 1
    )[0]
    assert "Interlocked.Increment(ref _queueRotation)" in queue_all
    assert "profileList[(startIndex + profileOffset) % profileList.Count]" in queue_all
    assert '["maxConcurrentCloudSyncs"]=MaxConcurrentCloudSyncs' in cloud
    assert '["baselineCacheSkipped"]=state.BaselineCacheSkipped' in cloud


def test_conversation_mirror_cache_exposes_cross_shop_pressure_without_evicting_active_72h_context():
    context = read("src/Bot/ChromeNs/ConversationContextStore.cs")
    assert "SoftTimelineStateLimit = 256" in context
    assert "TimelineContextWindow = TimeSpan.FromHours(72)" in context
    assert "TimelineMaxIdle = TimeSpan.FromDays(8)" in context
    assert "GetTimelineCacheMetrics(" in context
    assert "SweepInactiveTimelinesForTesting()" in context
    assert "activeWindowStateCount" in context
    assert "estimatedBytes" in context
    assert "idle < TimelineContextWindow" in context


def test_global_sqlite_reaper_respects_all_service_operation_locks():
    helper = read("src/BotLib/Db/Sqlite/SQLiteHelper.cs")
    assert "public object ExternalOperationLock { get; set; }" in helper
    close = helper.split("public bool TryCloseIdleConnection(TimeSpan idle)", 1)[1].split(
        "private static int SweepIdleConnections", 1
    )[0]
    assert "Monitor.TryEnter(externalLock)" in close
    assert "Monitor.Exit(externalLock)" in close
    for path in (
        "src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs",
        "src/Bot/Knowledge/KnowledgeEngineV2RevisionService.cs",
        "src/Bot/Knowledge/KnowledgeEngineV2FeedbackService.cs",
        "src/Bot/Knowledge/KnowledgeEngineV2GovernanceAuditService.cs",
        "src/Bot/Knowledge/BuyerMessageArchiveService.cs",
    ):
        assert "ExternalOperationLock = state.Sync" in read(path)
