from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
BRIDGE = ROOT / "src" / "Bot" / "ChromeNs" / "BusinessInboundLivenessRecoveryBridge.cs"
PROPS = ROOT / "src" / "Directory.Build.props"


def source() -> str:
    return BRIDGE.read_text(encoding="utf-8-sig")


def test_bridge_is_compiled_and_bootstrapped():
    text = source()
    props = PROPS.read_text(encoding="utf-8-sig")
    assert "BusinessInboundLivenessRecoveryBridge.InitializeForApp()" in text
    assert "BusinessInboundLivenessRecoveryBridge.cs" in props
    assert "业务入站存活恢复已启动" in text


def test_runtime_hook_repairs_replaced_imsdk_object_without_stacking_same_target():
    text = source()
    assert "__qnbotBusinessLivenessImsdkTarget === window.imsdk" in text
    assert "__qnbotBusinessLivenessOnRef === window.imsdk.on" in text
    assert "target.on(['im.singlemsg.onReceiveNewMsg'], handler)" in text
    assert "target.invoke('im.singlemsg.GetNewMsg'" in text
    assert "emit('receiveNewMsg', res)" in text
    assert "business-inbound-hook-repaired" in text


def test_remote_history_fallback_reenters_single_normal_business_pipeline():
    text = source()
    assert 'InvokeOpportunisticRawAsync("im.singlemsg.GetRemoteHisMsg"' in text
    assert "IsRecoveredBuyerMessageForTarget" in text
    assert "_messageSafetyStartedAt.AddSeconds(-8).Ticks" in text
    assert "catchupFloor.Ticks" in text
    assert "_businessInboundHistoryProbeLedger.TryAccept(messageKey)" in text
    assert "processingTask = ProcessIncomingMessageAsync(message, out acceptedByPipeline)" in text
    assert "await processingTask.ConfigureAwait(false)" in text
    assert "business-event-gap-confirmed" in text
    assert "unseen-buyer-message-detected" in text
    assert "recovered-inbound-replay" in text


def test_recovery_uses_live_source_checkpoint_not_wall_clock_staleness_timeout():
    text = source()
    method = text.split("internal async Task ProbeActiveConversationForMissedInboundAsync()", 1)[1]
    assert "_latestBuyerMessageObserved.TryGetValue(recoveryKey, out observedAt)" in method
    assert "IncomingMessageSafety.GetSortValue(message) > observedAt.Ticks" in method
    assert "var missedCandidates = candidates" in method
    assert "foreach (var message in missedToReplay)" in method
    assert "DateTime.Now.AddSeconds(-2)" not in method
    assert "liveBusinessEventAgeSeconds" not in method
    assert "business-event-stale" not in method


def test_remote_history_fallback_catches_up_after_long_probe_gap():
    text = source()
    method = text.split("internal async Task ProbeActiveConversationForMissedInboundAsync()", 1)[1]
    assert "BusinessInboundNormalLookback = TimeSpan.FromMinutes(2)" in text
    assert "BusinessInboundMaxCatchupLookback = TimeSpan.FromMinutes(45)" in text
    assert "BusinessInboundCatchupOverlap = TimeSpan.FromSeconds(8)" in text
    assert "_lastBusinessInboundHistoryProbeCompletedAt" in text
    assert "lastCompletedAt.Subtract(BusinessInboundCatchupOverlap)" in method
    assert "probeStartedAt.Subtract(BusinessInboundMaxCatchupLookback)" in method
    assert "var historyCount = 100;" in method
    assert "count = historyCount" in method
    assert "business-inbound-probe-gap-detected" in method
    assert "DateTime.Now.AddMinutes(-2).Ticks" not in method
    assert "PersistBusinessInboundCheckpoint(shop, DateTime.Now)" in method
    assert "business-inbound-checkpoint-held-for-unanswered-turns" in method


def test_history_fallback_does_not_hijack_visible_chat():
    text = source()
    history_method = text.split("internal async Task ProbeActiveConversationForMissedInboundAsync()", 1)[1]
    assert "OpenChat(" not in history_method
    assert "Task.Delay(180)" in history_method
    assert "businessInboundLivenessStableProbe" in history_method

def test_business_inbound_checkpoint_is_persisted_encrypted_per_exact_shopkey_and_restored_after_restart():
    text = source()
    assert 'BusinessInboundCheckpointSettingKey = "BusinessInboundLastHistoryProbeUtcTicks"' in text
    assert "new ShopScopedSettingsStore(shop, new ShopScopedPathProvider())" in text
    assert "store.TryGetString(BusinessInboundCheckpointSettingKey, out raw)" in text
    assert "store.SetString(" in text
    assert "utcTicks.ToString(CultureInfo.InvariantCulture)" in text
    assert "EnsureBusinessInboundCheckpointLoaded(shop)" in text
    assert "_businessInboundCheckpointRestored" in text
    assert "var threshold = _businessInboundCheckpointRestored" in text
    assert "PersistBusinessInboundCheckpoint(shop, DateTime.Now)" in text


def test_restart_recovery_skips_buyer_messages_with_a_later_seller_reply_in_remote_history():
    text = source()
    assert "HasSellerReplyAfterRecoveredBuyer(" in text
    helper = text.split("private bool HasSellerReplyAfterRecoveredBuyer", 1)[1].split(
        "internal async Task RepairBusinessInboundHookAsync", 1
    )[0]
    assert "IsSellerMessage(message)" in helper
    assert "AreBuyerAliasesEquivalentInShop(seller, recipient, buyer)" in helper
    assert "IncomingMessageSafety.TryGetMessageTime" in helper
    assert "sellerSort <= buyerSort" in helper
    assert "sellerSort >= nextBurstStartTicks" in helper
    assert "nextBurstStartTicks" in helper
    assert "recipient.Length == 0" in helper
    assert "IsWithdrawalNotice(message, sellerText)" in helper
    assert "IsPlatformSystemTip(message, sellerText)" in helper
    assert "BuyerMessageBurstCoordinator.QuietDelayMilliseconds(" in helper
    assert "A later seller message only acknowledges this buyer turn if it appears before the" in helper
    method = text.split("internal async Task ProbeActiveConversationForMissedInboundAsync()", 1)[1]
    assert "business-inbound-recovery-skipped-already-answered" in method
    assert "var unanswered = candidates" in method
    assert "var missedToReplay = missedCandidates" in method


def test_durable_checkpoint_is_not_advanced_past_an_unanswered_or_inflight_buyer_turn():
    text = source()
    method = text.split("internal async Task ProbeActiveConversationForMissedInboundAsync()", 1)[1]
    assert "if (unanswered.Count == 0 && !replayFailed)" in method
    assert "Do not advance past an unanswered buyer turn" in method
    assert "if (!_businessInboundCheckpointRestored)" in method
    assert "PersistBusinessInboundCheckpoint(shop, safeBaseline)" in method
    assert "BusinessInboundMaxCatchupLookback = TimeSpan.FromMinutes(45)" in text


def test_one_seller_reply_closes_all_unanswered_fragments_in_the_same_buyer_burst():
    text = source()
    helper = text.split("private bool HasSellerReplyAfterRecoveredBuyer", 1)[1].split(
        "internal async Task RepairBusinessInboundHookAsync", 1
    )[0]
    assert "next distinct burst" in helper
    assert "nextBurstStartTicks" in helper
    assert "QuietDelayMilliseconds(" in helper
    assert "sellerSort >= nextBurstStartTicks" in helper
    assert "unanswered buyer messages in the same burst" in helper


def test_later_seller_reply_after_a_distinct_buyer_burst_does_not_acknowledge_older_turn():
    text = source()
    helper = text.split("private bool HasSellerReplyAfterRecoveredBuyer", 1)[1].split(
        "internal async Task RepairBusinessInboundHookAsync", 1
    )[0]
    assert "nextBurstStartTicks = pair.Value.Ticks" in helper
    assert "sellerSort >= nextBurstStartTicks" in helper
    assert "sellerSort <= buyerSort" in helper
    assert "targetFound" in helper


def test_recovery_uses_the_same_adaptive_quiet_delay_and_simulated_historical_time_as_live_burst():
    coordinator = (ROOT / "src" / "Bot" / "ChromeNs" / "BuyerMessageBurstCoordinator.cs").read_text(encoding="utf-8-sig")
    safety = (ROOT / "src" / "Bot" / "ChromeNs" / "IncomingMessageSafety.cs").read_text(encoding="utf-8-sig")
    assert "QuietDelayMilliseconds(items, startedAt, DateTime.Now)" in coordinator
    assert "DateTime now)" in coordinator
    assert "now - startedAt >= TimeSpan.FromSeconds(4)" in coordinator
    assert "AdaptiveReplyTimingService.AdjustDelay(" in coordinator
    assert "internal static bool TryGetMessageTime(" in safety


def test_recovery_simulates_quiet_delay_at_previous_message_time_before_testing_next_fragment_gap():
    text = source()
    helper = text.split("private bool HasSellerReplyAfterRecoveredBuyer", 1)[1].split(
        "internal async Task RepairBusinessInboundHookAsync", 1
    )[0]
    assert "groupItems, groupStartedAt, previousBuyerTime" in helper
    assert "var gapMs = (pair.Value - previousBuyerTime).TotalMilliseconds;" in helper
    assert "Simulate that timestamp" in helper
    assert "next item's arrival time" in helper
    assert "otherwise a fragment arriving just after the" in helper


def test_normal_liveness_probe_history_window_covers_a_full_coalesced_buyer_burst():
    method = source().split("internal async Task ProbeActiveConversationForMissedInboundAsync()", 1)[1]
    coordinator = (ROOT / "src" / "Bot" / "ChromeNs" / "BuyerMessageBurstCoordinator.cs").read_text(encoding="utf-8-sig")
    assert "var historyCount = 100;" in method
    assert "count = historyCount" in method
    assert "MaxBurstMessageCount = 40" in coordinator
    assert "20-row history response can silently omit" in method
    assert "then let an answered tail advance the durable checkpoint" in method


def test_post_switch_background_history_fetch_also_covers_full_buyer_burst():
    recovery = (ROOT / "src" / "Bot" / "ChromeNs" / "QN.MessageRecovery.cs").read_text(encoding="utf-8-sig")
    method = recovery.split("private async Task<bool> RecoverMissedBuyerMessagesAsync(", 1)[1]
    assert "count = 100" in method
    assert "post-switch fetch can truncate" in method
    coordinator = (ROOT / "src" / "Bot" / "ChromeNs" / "BuyerMessageBurstCoordinator.cs").read_text(encoding="utf-8-sig")
    assert "MaxBurstMessageCount = 40" in coordinator


def test_all_inbound_recovery_and_order_echo_history_reads_cover_a_full_buyer_burst():
    first = (ROOT / "src" / "Bot" / "ChromeNs" / "FirstInquiryStreamingGuard.cs").read_text(encoding="utf-8-sig")
    bulk = (ROOT / "src" / "Bot" / "ChromeNs" / "BulkListManagementUiBridge.cs").read_text(encoding="utf-8-sig")
    delivery = (ROOT / "src" / "Bot" / "ChromeNs" / "QN.DeliveryVerification.cs").read_text(encoding="utf-8-sig")
    first_probe = first.split("private async Task<bool> TryRecoverFirstInquiryFromNotificationAsync", 1)[1]
    bulk_probe = bulk.split("private static async Task<bool> RecoverConversationAsync", 1)[1]
    delivery_probe = delivery.split("internal async Task<RemoteSellerEchoVerification> VerifySellerEchoInRemoteHistoryAsync", 1)[1]
    assert "count = 100" in first_probe
    assert "count = 100" in bulk_probe
    assert "count = RemoteOrderHistoryPageSize" in delivery_probe
    assert "private const int RemoteOrderHistoryPageSize = 100;" in delivery
    coordinator = (ROOT / "src" / "Bot" / "ChromeNs" / "BuyerMessageBurstCoordinator.cs").read_text(encoding="utf-8-sig")
    assert "MaxBurstMessageCount = 40" in coordinator


def test_liveness_probe_releases_unaccepted_claim_and_holds_checkpoint_for_retry():
    text = source()
    method = text.split("internal async Task ProbeActiveConversationForMissedInboundAsync()", 1)[1]

    assert "_businessInboundHistoryProbeLedger.TryAccept(messageKey)" in method
    assert "_businessInboundHistoryProbeLedger.TryRelease(messageKey);" in method
    assert "var replayFailed = false;" in method
    assert "replayFailed = true;" in method
    assert "if (unanswered.Count == 0 && !replayFailed)" in method
    assert "replayFailed=" in method


def test_remote_history_malformed_or_empty_response_never_advances_checkpoint():
    text = source()
    method = text.split(
        "internal async Task ProbeActiveConversationForMissedInboundAsync()", 1
    )[1]
    malformed = method.index("reason=invalid_result_or_msgs_shape, checkpoint=held")
    empty = method.index("business-inbound-history-empty")
    loaded = method.index("business-inbound-history-loaded")
    candidates = method.index("var candidates = messages")
    empty_candidates = method.index("if (candidates.Count == 0)")
    persist_empty_candidates = method.index("PersistBusinessInboundCheckpoint(shop, DateTime.Now)", empty_candidates)

    assert "var historyResult = history[\"result\"] as JObject;" in method
    assert "historyResult[\"msgs\"] as JArray" in method
    assert "checkpoint=held" in method
    assert malformed < loaded < candidates
    assert empty < loaded
    assert "if (messages.Count == 0)" in method
    assert method.index("if (messages.Count == 0)") < loaded
    assert method.index("return;", method.index("if (messages.Count == 0)")) < loaded
    assert empty_candidates < persist_empty_candidates
    assert "reason=response_null, checkpoint=held" in method


def test_inbound_history_probe_logs_missing_live_conversation_identity_and_ccode():
    text = source()
    method = text.split(
        "internal async Task ProbeActiveConversationForMissedInboundAsync()", 1
    )[1]
    assert "reason=conversation_identity_unavailable" in method
    assert "reason=conversation_ccode_unavailable" in method
    assert "DiagnosticRef(\"shop\", shop.ShopKey)" in method
    assert "DiagnosticRef(\"session\", client.SessionId)" in method


def test_recovery_requires_explicit_normal_pipeline_acceptance_before_consuming_probe_claim():
    bridge = source()
    qn = (ROOT / "src" / "Bot" / "ChromeNs" / "QN.cs").read_text(encoding="utf-8-sig")
    replay = bridge.split(
        "var replayFailed = false;", 1
    )[1].split("if (unanswered.Count == 0 && !replayFailed)", 1)[0]

    assert "ProcessIncomingMessageAsync(message, out acceptedByPipeline)" in replay
    assert "if (!acceptedByPipeline)" in replay
    assert "_businessInboundHistoryProbeLedger.TryRelease(messageKey);" in replay
    assert "replayFailed = true;" in replay
    assert "reason=normal_pipeline_did_not_accept, checkpoint=held" in replay
    assert "private Task ProcessIncomingMessageAsync(QNChatMessage message, out bool acceptedByPipeline)" in qn
    assert "return ProcessIncomingMessageAsync(message, out acceptedByPipeline);" in qn
    assert "acceptedByPipeline = true;" in qn
    assert "acceptedByPipeline = false;" in qn


def test_normal_pipeline_marks_acceptance_only_after_dedupe_or_explicit_disposition():
    qn = (ROOT / "src" / "Bot" / "ChromeNs" / "QN.cs").read_text(encoding="utf-8-sig")
    method = qn.split(
        "private Task ProcessIncomingMessageAsync(QNChatMessage message, out bool acceptedByPipeline)", 1
    )[1].split("private async Task ProcessBuyerBurstAsync", 1)[0]

    assert method.index("acceptedByPipeline = false;") < method.index("NonBuyerConversationGuard.ShouldBlockMessage")
    dedupe = method.index("if (!_handledBuyerMessageDeduplicator.TryAccept(businessMessageKey))")
    assert dedupe < method.index("acceptedByPipeline = true;", dedupe)
    order_block = method.split("if (OrderPlacedAutoReplyService.TryCreatePlan", 1)[1].split("var decision", 1)[0]
    assert "if (orderPlan != null) acceptedByPipeline = true;" in order_block
    assert "return orderPlan == null" in order_block
    assert "acceptedByPipeline = true;" in method[method.index("if (!Params.Robot.CanUseRobotReal)"):]
    assert "acceptedByPipeline = true;" in method[method.index("if (visionDecision.Kind == VisionDecisionKind.Skip"):]
    assert method.index("_buyerMessageBurstCoordinator.Enqueue(") < method.rindex("acceptedByPipeline = true;")
    assert "if (businessClaimed)" in method
    assert "TryRelease(businessMessageKey)" in method


def test_timer_driven_business_inbound_recovery_yields_to_live_cdp_traffic():
    text = source()
    repair = text.split(
        "internal async Task RepairBusinessInboundHookAsync",
        1,
    )[1].split(
        "internal async Task ProbeActiveConversationForMissedInboundAsync",
        1,
    )[0]
    probe = text.split(
        "internal async Task ProbeActiveConversationForMissedInboundAsync",
        1,
    )[1]
    assert "EvaluateExpressionOpportunisticAsync" in repair
    assert "OpportunisticProbeGateBusy" in repair
    assert probe.count("InvokeOpportunisticRawAsync") == 3
    assert "im.uiutil.GetCurrentConversationID" in probe
    assert "im.singlemsg.GetRemoteHisMsg" in probe
    assert probe.count("OpportunisticProbeGateBusy") >= 3
    assert "business-inbound-probe-deferred" in probe
    assert "business-inbound-history-deferred" in probe
    assert "checkpoint=held" in probe
