from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def canonical_block() -> str:
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    start = coordinator.index("internal static class CanonicalPreMergeDecisionService")
    end = coordinator.index("internal sealed class BuyerMessageBurstCoordinator", start)
    return coordinator[start:end]


def test_canonical_reply_policy_runs_before_merge_and_ai_dispatch():
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    canonical = canonical_block()
    worker = coordinator.split("private async Task RunAsync", 1)[1].split(
        "private void StartOwnedDispatch", 1
    )[0]
    owned = coordinator.split("private void StartOwnedDispatch", 1)[1].split(
        "private async Task ProcessPreMergeAsync", 1
    )[0]
    premerge = coordinator.split("private async Task ProcessPreMergeAsync", 1)[1].split(
        "private bool HasPendingBuyerMessages", 1
    )[0]

    assert "CanonicalPreMergeDecisionService.HandleAsync(" in premerge
    assert "EnqueueForMerge(item)" in premerge
    assert "StartOwnedDispatch(key, state, burst, lease);" in worker
    assert "DispatchScopedAsync(burst, lease)" in owned
    assert "不检查AI接口" in canonical
    assert "MyOpenAI" not in canonical
    assert "AiEndpointStore" not in canonical
    assert "SemaphoreSlim" not in canonical


def test_shop_scoped_reply_dispatch_remains_owned_by_same_buyer_coordinator():
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    enqueue = coordinator.split("public void Enqueue(BuyerMessageBurstItem item)", 1)[1].split(
        "private async Task RunAsync", 1
    )[0]
    worker = coordinator.split("private async Task RunAsync", 1)[1].split(
        "private void StartOwnedDispatch", 1
    )[0]
    owned = coordinator.split("private void StartOwnedDispatch", 1)[1].split(
        "private async Task ProcessPreMergeAsync", 1
    )[0]

    assert "state.PendingRules.Enqueue(item)" in enqueue
    assert "if (!state.WorkerRunning)" in enqueue
    assert "await ProcessPreMergeAsync(key, state, ruleItem)" in worker
    assert "StartOwnedDispatch(key, state, burst, lease);" in worker
    assert "state.InFlightDispatches.Add(task);" in owned
    assert "DispatchScopedAsync(burst, lease)" in owned
    assert "state.WorkerRunning = false;" in worker


def test_first_inquiry_is_sent_locally_and_committed_only_after_real_send():
    canonical = canonical_block()

    manual = canonical.index("var manualDecision = BotFeatureStore.EvaluateAutoReplyRule(question)")
    local_short = canonical.index("if (!manualRuleMatched && allowLocalShortReply)", manual)
    local_resolve = canonical.index("LocalShortReplyService.TryResolve(", local_short)
    resolve = canonical.index("FirstInquiryFixedReplyService.TryResolve(", local_resolve)
    invoke_send = canonical.index("var firstOutcome = await SendFixedAsync(", resolve)
    success = canonical.index("if (firstOutcome == CanonicalPreMergeOutcome.Consumed)", invoke_send)
    mark = canonical.index("FirstInquiryFixedReplyService.MarkDelivered(", success)
    failure = canonical.index("else", mark)
    release = canonical.index("FirstInquiryFixedReplyService.ReleaseReservation(", failure)
    failure_block = canonical[failure:canonical.index("private static bool HasNewerSubstantiveConversationTurn", failure)]
    sender = canonical.index("qn.SendTextWithRetryAsync(")

    assert manual < local_short < local_resolve < resolve < invoke_send < success < mark < failure < release
    assert sender > release
    assert "首条咨询固定回复" in canonical
    assert "ReleaseReservation(" in failure_block
    assert "return firstOutcome;" in failure_block
    assert "CanonicalPreMergeOutcome.Cancelled" in canonical


def test_off_hours_reply_is_a_fixed_local_rule_not_ai_dependent():
    canonical = canonical_block()

    assert "cfg.EnableWorkHours" in canonical
    assert "cfg.OffHoursFixedText" in canonical
    assert "IsInsideWorkHours" in canonical
    assert '"下班自动回复"' in canonical
    off_hours_start = canonical.index("private static bool TryResolveOffHours")
    off_hours_end = canonical.index("private static bool TryParseClock", off_hours_start)
    off_hours_block = canonical[off_hours_start:off_hours_end]
    assert "EvaluateAutoReplyRule" not in off_hours_block
    assert "MyOpenAI" not in canonical


def test_old_reflection_guard_no_longer_rewraps_runtime_handler():
    guard = read("src/Bot/ChromeNs/FirstInquiryStreamingGuard.cs")

    assert "_firstInquiryStreamingGuardBootstrap" in guard
    assert "BuyerMessageBurstCoordinator" in guard
    assert "new Timer" not in guard
    assert "BindingFlags" not in guard
    assert '"_handler"' not in guard
    assert "handlerField.SetValue" not in guard
    assert "不再动态重包消息handler" in guard

def test_indeterminate_first_greeting_keeps_reservation_and_never_falls_through_to_ai():
    canonical = canonical_block()
    first = canonical.split("var firstReserved =", 1)[1].split(
        "private static bool HasNewerSubstantiveConversationTurn", 1
    )[0]
    assert "CanonicalPreMergeOutcome.Indeterminate" in first
    assert "var sendIsIndeterminate = firstOutcome == CanonicalPreMergeOutcome.Indeterminate;" in first
    assert "if (sendIsIndeterminate)" in first
    assert "保留首条资格占位等待回显核验" in first
    assert "if (!failedBeforeSend)" in first
    assert "ResponseProgressTracker.FailTurn(" in first


def test_manual_greeting_skips_only_duplicate_greeting_and_keeps_automatic_turn():
    agent = read("src/Bot/ChromeNs/BuyerSessionAgent.cs")
    bridge = read("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    burst = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    record = agent[
        agent.index("public BuyerSessionEventResult RecordEvent"):
        agent.index("public void Cancel(", agent.index("public BuyerSessionEventResult RecordEvent"))
    ]
    gate = pipeline[
        pipeline.index("public static bool ShouldSend("):
        pipeline.index("internal static class ShopScopedReplyCircuitBreaker")
    ]
    send = burst[
        burst.index("private static async Task<CanonicalPreMergeOutcome> SendFixedAsync"):
        burst.index("private static bool TryResolveOffHours")
    ]
    assert "kind != BuyerSessionEventKind.SellerHumanReply" in record
    assert "ResponseProgressTracker.MarkManualIntervention" in bridge
    assert "HasOnlyGreetingHumanReplies" in send
    assert "skipFirstInquiryGreeting = true" in send
    assert "SellerHumanReply" not in gate
    assert "SupersedeRegex.IsMatch(latest)" in gate
    assert "不继续调用视觉/文本AI" not in burst


def test_late_delivery_confirmation_commits_first_inquiry_dedupe_after_indeterminate_send():
    progress = read("src/Bot/ChromeNs/ResponseProgressTracker.cs")
    method = progress.split("private static void MarkDeliveryConfirmedCore", 1)[1].split(
        "public static void MarkDeliveryTimedOut", 1
    )[0]
    assert 'string.Equals(ui.Source, "首条咨询固定回复", StringComparison.Ordinal)' in method
    assert "FirstInquiryFixedReplyService.MarkDelivered(seller, buyer, shopKey)" in method


def test_indeterminate_premerge_send_is_terminal_failed_and_offhours_deduped():
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    premerge = coordinator.split("private async Task ProcessPreMergeAsync", 1)[1].split(
        "private bool HasPendingBuyerMessages", 1
    )[0]
    assert "if (outcome == CanonicalPreMergeOutcome.Indeterminate)" in premerge
    assert "BuyerSessionAgentState.Failed" in premerge
    assert "canonical_pre_merge_send_indeterminate" in premerge

    canonical = canonical_block()
    assert "else if (outcome == CanonicalPreMergeOutcome.Indeterminate)" in canonical
    assert "OffHoursDeliveredUntil[buyerKey] = DateTime.Now.AddMinutes(OffHoursRepeatMinutes)" in canonical


def test_canonical_fixed_send_returns_indeterminate_only_after_a_physical_send_attempt():
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    method = coordinator.split("private static async Task<CanonicalPreMergeOutcome> SendFixedAsync", 1)[1].split(
        "private static bool TryResolveOffHours", 1
    )[0]
    assert "var physicalSendAttempted = false;" in method
    assert "physicalSendAttempted = true;" in method
    assert "physicalSendAttempted && qn.Rpa != null && qn.Rpa.LastSendWasIndeterminate" in method
    assert "CanonicalPreMergeOutcome.Indeterminate" in method

def test_canonical_fixed_reply_progress_fails_when_send_is_not_confirmed():
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    method = coordinator.split("private static async Task<CanonicalPreMergeOutcome> SendFixedAsync", 1)[1].split(
        "private static bool TryResolveOffHours", 1
    )[0]
    assert "var sendSucceeded = false;" in method
    assert "var physicalSendAttempted = false;" in method
    assert "sendSucceeded = ok;" in method
    assert "else if (sendSucceeded)" in method
    assert "ResponseProgressTracker.Complete(" in method
    assert "ResponseProgressTracker.Fail(" in method
    assert "答案已生成，但实际发送未确认：" in method


def test_legacy_deterministic_fixed_reply_progress_fails_when_send_is_not_confirmed():
    deterministic = read("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")
    method = deterministic.split("private static async Task<bool> SendFixedAsync", 1)[1].split(
        "public static async Task<bool> TryHandleAsync", 1
    )[0]
    assert "var sendSucceeded = false;" in method
    assert "var sendCancelled = false;" in method
    assert "sendSucceeded = ok;" in method
    assert "else if (sendSucceeded)" in method
    assert "ResponseProgressTracker.Complete(" in method
    assert "ResponseProgressTracker.Fail(" in method


def test_legacy_text_path_commits_first_inquiry_only_after_send_success_and_holds_uncertain_reservation():
    qn = read("src/Bot/ChromeNs/QN.cs")
    method = qn.split("private async Task ProcessTextBurstAsync", 1)[1].split(
        "private async Task ProcessVisionBurstAsync", 1
    )[0]
    assert "var sendIsIndeterminate = !sendOk && rpa != null && rpa.LastSendWasIndeterminate;" in method
    assert "if (usedFirstInquiryFixedReply)" in method
    assert "FirstInquiryFixedReplyService.MarkDelivered(" in method
    assert "if (sendIsIndeterminate)" in method
    assert "保留首条资格占位等待回显核验" in method
    assert "FirstInquiryFixedReplyService.ReleaseReservation(" in method


def test_cancellation_racing_a_physical_fixed_send_preserves_indeterminate_classification():
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    canonical_send = coordinator.split("private static async Task<CanonicalPreMergeOutcome> SendFixedAsync", 1)[1].split(
        "private static bool TryResolveOffHours", 1
    )[0]
    cancelled = canonical_send.split("catch (OperationCanceledException)", 1)[1].split(
        "catch (Exception ex)", 1
    )[0]
    assert "physicalSendAttempted && qn.Rpa != null && qn.Rpa.LastSendWasIndeterminate" in cancelled
    assert "return CanonicalPreMergeOutcome.Indeterminate;" in cancelled
    assert "sendCancelled = true;" in cancelled

    deterministic = read("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")
    legacy_send = deterministic.split("private static async Task<bool> SendFixedAsync", 1)[1].split(
        "public static async Task<bool> TryHandleAsync", 1
    )[0]
    legacy_cancelled = legacy_send.split("catch (OperationCanceledException)", 1)[1].split(
        "catch (Exception ex)", 1
    )[0]
    assert "qn.Rpa.LastSendWasIndeterminate" in legacy_cancelled
    assert "sendFailureReason = qn.Rpa.GetSendFailureReason()" in legacy_cancelled
