from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_markerless_seller_echo_requires_physical_send_fence():
    watchdog = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    bridge = read("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")
    eligibility = watchdog.split("private static bool CanConfirmPendingEcho", 1)[1].split(
        "public static bool ConfirmDelivery", 1
    )[0]
    confirm = watchdog.split("public static bool ConfirmDelivery", 1)[1].split(
        "public static bool IsKnownBotAnswer", 1
    )[0]
    assert "pending.Started" in eligibility
    assert "pending.PhysicalAttemptStarted" in eligibility
    assert "CanConfirmPendingEcho(pair.Value)" in confirm
    assert "CanConfirmPendingEcho(pending)" in confirm
    assert "BotMessageSuffixService.IsBotAuthoredEcho(text)" in bridge


def test_feedback_cache_has_periodic_ttl_and_global_lru_reclamation():
    source = read("src/Bot/Knowledge/KnowledgeEngineV2FeedbackService.cs")
    assert "MaxAggregateCacheShops = 32" in source
    assert "MaxPendingFeedbackReplies = 2048" in source
    assert "EnsureRuntimeCacheTimer();" in source
    assert "new Timer(" in source
    assert "TrimRuntimeCaches(DateTime.UtcNow, MaxAggregateCacheShops)" in source
    trim = source.split("private static int TrimRuntimeCaches(", 1)[1].split(
        "internal static int TrimRuntimeCachesForTesting", 1
    )[0]
    assert "ExpiresUtc > nowUtc" in trim
    assert "LastAccessUtcTicks" in trim
    assert "ICollection<KeyValuePair<string, AggregateCache>>" in trim
    assert "TrimPendingReplies(DateTime.Now, MaxPendingFeedbackReplies, true)" in trim
    pending_trim = source.split("private static int TrimPendingReplies", 1)[1].split(
        "private static void CleanupPending", 1
    )[0]
    assert "ICollection<KeyValuePair<string, PendingReply>>" in pending_trim
    assert "GetCacheMetrics" in source


def test_manual_learning_dedup_is_atomic_and_bounded_to_its_window():
    source = read("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    queue = source.split("private static void QueueManualAnswerComparison", 1)[1].split(
        "private static async Task CompareManualAnswerAsync", 1
    )[0]
    claim = source.split("private static bool TryClaimManualComparison", 1)[1].split(
        "private static void CleanupManualComparisons", 1
    )[0]
    cleanup = source.split("private static void CleanupManualComparisons", 1)[1].split(
        "private static void Cleanup()", 1
    )[0]
    assert "CleanupManualComparisons(comparisonNow)" in queue
    assert "TryClaimManualComparison(comparisonKey, comparisonNow)" in queue
    assert "ManualComparisons.TryUpdate(key, now, existing)" in claim
    assert "ManualComparisons.TryAdd(key, now)" in claim
    assert "ManualComparisonDedupMinutes = 10" in source
    assert "MaxManualComparisons = 8192" in source
    assert "MaxManualComparisons" in cleanup
    assert "now.AddHours(-2)" not in source


def test_feedback_cache_counts_are_included_in_knowledge_v2_runtime_diagnostics():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    assert "FeedbackStoreCount" in index
    assert "FeedbackAggregateCacheCount" in index
    assert "FeedbackPendingReplyCount" in index
    assert "KnowledgeEngineV2FeedbackService.GetCacheMetrics(" in index
