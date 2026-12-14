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

def test_agent_timeline_suffix_fallback_reenters_exact_shop_scope():
    bridge = read("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")
    start = bridge.index("bool botEcho;")
    end = bridge.index("var result = Agent.RecordEvent(", start)
    block = bridge[start:end]
    assert "using (ShopSettingsScope.Enter(shop))" in block
    assert "BotMessageSuffixService.IsBotAuthoredEcho(text)" in block
    assert "if (botEcho)\n                    SendDeliveryWatchdog.ConfirmObservedSellerEcho(seller, buyer, text, shopKey, message, receivedAt);" in block


def test_feedback_history_and_cloud_sync_do_not_materialize_full_event_tables():
    source = read("src/Bot/Knowledge/KnowledgeEngineV2FeedbackService.cs")
    sections = [
        ["public static List<KnowledgeV2FeedbackEventRow> GetRecentEvents", "private static void AppendEvent"],
        ["private static ConcurrentDictionary<string, Aggregate> GetAggregates", "private static void TouchAggregateCache"],
        ["internal static JObject BuildCloudFeedbackRequest", "internal static bool ApplyCloudFeedbackResponse"],
        ["internal static bool ApplyCloudFeedbackResponse", "internal static List<KnowledgeV2FeedbackEventRow> ExportEvents"],
        ["internal static int MergeBackupEvents", "private static HashSet<string> ReadAckIdsByIds"],
    ]
    for start, end in sections:
        section = source.split(start, 1)[1].split(end, 1)[0]
        assert "ReadRecords<KnowledgeV2FeedbackEventRow>" not in section


def test_observed_seller_echo_keeps_one_receipt_stamp_across_qn_queue():
    event_args = read("src/Bot/ChromeNs/CDPEventArgs.cs").split(
        "public class RecieveNewMessageEventArgs", 1
    )[1].split("public class MessageNotifyEventArgs", 1)[0]
    assert "internal DateTime ReceivedAt { get; } = DateTime.Now;" in event_args

    producer = read("src/Bot/ChromeNs/CDPClient.cs").split(
        "private void RecieveNewMessage(string msg)", 1
    )[1].split("private void BuyerSwitched", 1)[0]
    assert "EvRecieveNewMessage(this, new RecieveNewMessageEventArgs" in producer
    qn = read("src/Bot/ChromeNs/QN.cs").split(
        "private async void Cdp_EvRecieveNewMessage", 1
    )[1]
    assert qn.index("await _incomingMessageGate.WaitAsync();") < qn.index("observer(this, e);")

    bridge = read("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")
    assert 'ObservePayload(qn, e.Message, "foreground", e.ReceivedAt)' in bridge
    payload = bridge.split("private static void ObservePayload", 1)[1].split(
        "private static void ObserveMessage", 1
    )[0]
    assert "DateTime receivedAt" in payload
    assert "ObserveMessage(qn, message, source, receivedAt);" in payload
    assert "DateTime.Now" not in payload

    for path in (
        "src/Bot/ChromeNs/QnRuntimeSafetyMonitor.cs",
        "src/Bot/Knowledge/KnowledgeCenterWindow.cs",
    ):
        source = read(path)
        assert "var receivedAt = e.ReceivedAt;" in source
        assert "var receivedAt = DateTime.Now;" not in source

    evidence = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs").split(
        "private sealed class ObservedSellerEcho", 1
    )[1].split("private static bool ConfirmDeliveryCore", 1)[0]
    assert "ReceivedAt >= physicalStart" in evidence
    assert "SourceUpperBound >= physicalStart" in evidence
