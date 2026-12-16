from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_ui_lease_deferral_waits_outside_send_gate_then_revalidates_generation():
    qn = read("src/Bot/ChromeNs/QN.cs")
    wrapper = qn.split(
        "private async Task<bool> SendTextWithRetryAsync(string buyer, string text, int retryCount,",
        1,
    )[1].split("private async Task<bool> SendTextWithRetryCoreAsync", 1)[0]
    core = qn.split("private async Task<bool> SendTextWithRetryCoreAsync", 1)[1]

    assert "LastSendWasUiLeaseBusy" not in wrapper
    assert "owner => recoveryRpa = owner" in wrapper
    assert "recoveryRpa == null || attemptIndeterminate || callerToken.IsCancellationRequested" in wrapper
    assert "onUiLeaseDeferred?.Invoke(rpa)" in core
    assert core.count("onUiLeaseDeferred?.Invoke(rpa)") == 1
    deferred = core.split("var ok = await SendTextCoreAsync(", 1)[1].split("if (!ok && rpa.LastSendWasCancelled)", 1)[0]
    assert "if (rpa.LastSendWasUiLeaseBusy)" in deferred
    assert "onUiLeaseDeferred?.Invoke(rpa)" in deferred
    assert "WaitForUiMutationIdleAsync(callerToken, remainingWait)" in wrapper
    assert "IsPreSendGuardSatisfied(preSendGuard, \"UIA租约释放后恢复\")" in wrapper
    assert "UiLeaseRecoveryBudgetSeconds" in wrapper
    assert "maxUiLeaseRecoveryAttempts = 2" in wrapper
    # The core owns and releases _sendGate before returning the deferred result.
    assert "ReleaseSendGate(ref sendGateHeld" in core
    assert wrapper.index("SendTextWithRetryCoreAsync(") < wrapper.index("WaitForUiMutationIdleAsync(")


def test_absolute_generation_watchdog_includes_the_ui_lease_recovery_window():
    qn = read("src/Bot/ChromeNs/QN.cs")
    agent = read("src/Bot/ChromeNs/BuyerSessionAgent.cs")
    assert "UiLeaseRecoveryBudgetSeconds = 20 * 60" in qn
    assert "QN.ReliableSendBudgetSeconds * 3" in agent
    assert "QN.UiLeaseRecoveryBudgetSeconds + 10" in agent


def test_ui_lease_wait_reports_the_blocking_owner_and_waits_for_real_release():
    q = read("src/Bot/ChromeNs/QNRpa.cs")
    assert "_activeUiMutationStage" in q
    assert "_activeUiMutationStartedUtc" in q
    assert "DescribeActiveUiMutationLeaseLocked()" in q

    wait = q.split("internal async Task<bool> WaitForUiMutationIdleAsync", 1)[1].split(
        "private void ReleaseUiMutationLease", 1
    )[0]
    assert "_activeUiMutationTask == null && !_cdpComposerWriteInProgress" in wait
    assert "Task.Delay(150, cancellationToken)" in wait
    assert "Task.Delay(100, cancellationToken)" in wait
    assert "activeStage=" in q
    assert "activeMs=" in q
    assert "threadId=" in q


def test_late_old_uia_worker_cannot_clear_or_invalidate_a_newer_lease():
    q = read("src/Bot/ChromeNs/QNRpa.cs")
    release = q.split("private void ReleaseUiMutationLease", 1)[1].split(
        "private bool HasActivePhysicalSendAction", 1
    )[0]
    assert "if (ReferenceEquals(_activeUiMutationTask, worker))" in release
    assert release.index("if (invalidateControls) InvalidateChatControls();") < release.index("released = true;")
    assert "UIA旧操作已结束，但租约已转交给新操作" in release


def test_only_no_dispatch_ui_lease_collisions_are_marked_resumable():
    q = read("src/Bot/ChromeNs/QNRpa.cs")
    open_send = q.split("private async Task<bool> OpenAndSendText", 1)[1].split(
        "private static bool IsUiMutationLeaseBusyFailure", 1
    )[0]
    reliable = read("src/Bot/ChromeNs/QNRpa.ReliableSend.cs")

    assert "physicalAttemptStarted" in open_send
    assert "System.Threading.Volatile.Read(ref physicalAttemptStarted) == 0" in open_send
    assert "LastSendWasDeferred" in open_send
    assert "!LastSendWasCancelled" in open_send
    assert "!LastSendWasIndeterminate" in open_send
    assert "IsUiMutationLeaseBusyFailure(LastSendFailureReason)" in open_send
    assert "LastSendWasUiLeaseBusy = true" in open_send
    assert "LastSendWasUiLeaseBusy { get; private set; }" in reliable
    assert "LastSendWasUiLeaseBusy = false;" in reliable


def test_segmented_message_does_not_replay_already_delivered_segments():
    qn = read("src/Bot/ChromeNs/QN.cs")
    segments = qn.split("const string segmentToken", 1)[1].split(
        "text = BotMessageSuffixService.Apply", 1
    )[0]
    assert "segmentIndex == 0 ? onUiLeaseDeferred : null" in segments
