"""Regression contracts for the 2026-11-06 12:14–12:48 stale-draft stall.

Field log: the Bot successfully wrote a preset reply by CDP, then
VerifyAnswerFreshness rejected it, and synchronous UIA cleanup inside
SetSendFailure held QN._sendGate for approximately 34m 37s.

Fail closed on all uncertain editor ownership; never let an abandoned COM
worker delete a newer operator draft or open a second concurrent mutation.
"""
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_stale_send_failure_setter_cannot_synchronously_enter_uia():
    source = read("src/Bot/ChromeNs/QNRpa.ReliableSend.cs")
    setter = source.split("internal void SetSendFailure(", 1)[1].split(
        "private static bool IsNonRetryableStaleAnswer", 1
    )[0]
    assert "LastSendWasCancelled = IsNonRetryableStaleAnswer(stage, detail);" in setter
    assert "ClearCancelledExactBotDraftIfPresent" not in setter
    assert "ClearCancelledExactBotDraftIfPresent" not in source
    assert "TryGetEditorText(" not in setter
    assert "FocusEditor(" not in setter
    assert "PressCtrlA(" not in setter
    assert "PressBackspace(" not in setter
    assert "草稿清理由有界发送收尾执行" in setter


def test_stale_draft_cleanup_is_bounded_and_owner_checked_after_focus():
    source = read("src/Bot/ChromeNs/QNRpa.cs")
    start = source.index("private async Task ClearExpectedDraftIfSafeAsync")
    end = source.index("private async Task<bool> ClearStaleComposerBeforeNewDraftAsync", start)
    method = source[start:end]
    assert "RecoveryId(current) != RecoveryId(owner)" in method
    assert "OwnedDraftRetention.Ticks" in method
    assert "ComputeDraftContentHash(expected.Trim())" in method
    assert "ReadCurrentBuyerForDraftCleanupAsync" in method
    assert "Task.WhenAny(read, Task.Delay(Math.Max(1, timeoutMs)))" in method
    assert "IsExpectedBuyer(buyer, currentBuyer)" in method
    assert "IsExpectedBuyer(buyer, buyerBeforeClear)" in method
    assert "cleanupDeadlineUtc" in method
    assert "RunUiMutationAsync(() =>" in method
    assert '}, "发送失败精确草稿有界清理", false, timeoutMs:' in method
    first_text = method.index("IsOwnedDraftForBuyer(buyer, currentText)")
    focus = method.index("!FocusEditor()", first_text)
    after_focus = method.index("IsOwnedDraftForBuyer(buyer, focusedText)", focus)
    ctrl_a = method.index("PressCtrlA();", after_focus)
    backspace = method.index("PressBackspace();", ctrl_a)
    assert first_text < focus < after_focus < ctrl_a < backspace
    assert "DateTime.UtcNow >= cleanupDeadlineUtc" in method
    assert "IsKnownBotOwnedDraftText" not in method  # cancelled replies set LastSendWasCancelled=true
    assert "DispatcherEx.xInvoke(" not in method


def test_ui_mutation_cleanup_preserves_original_stale_cancellation_reason():
    rpa = read("src/Bot/ChromeNs/QNRpa.cs")
    method = rpa.split("private async Task<bool> RunUiMutationAsync", 1)[1].split(
        "private async Task<bool> HasExpectedDraftFastAsync", 1
    )[0]
    assert "bool updateSendFailure = true" in method
    assert "if (updateSendFailure) SetSendFailure(stage," in method
    assert "Task.Delay(safeTimeout, cancellationToken)" in method
    assert "_activeUiMutationTask != null && !_activeUiMutationTask.IsCompleted" in method
    assert "RequestUiWorkerCancellation(execution, stage)" in method
    cancellation = rpa.split("private int RequestUiWorkerCancellation(", 1)[1].split(
        "private void ReleaseUiMutationLease(", 1
    )[0]
    assert "CoCancelCall(" in cancellation
    release = rpa.split("private void ReleaseUiMutationLease(", 1)[1].split(
        "private bool HasActivePhysicalSendAction(", 1
    )[0]
    assert "ReferenceEquals(_activeUiMutationTask, worker)" in release
    assert "旧任务仍隔离且禁止并发输入框操作" in method
    assert "Thread.Abort" not in method


def test_send_gate_is_released_and_wait_and_hold_are_diagnosed():
    qn = read("src/Bot/ChromeNs/QN.cs")
    region = qn.split("public async Task<bool> SendTextWithRetryAsync(", 1)[1].split(
        "private async Task<bool> WaitForSellerEchoGraceAsync", 1
    )[0]
    assert "await _sendGate.WaitAsync(cancellationToken)" in region
    assert "ReliableSendBudgetSeconds = 45" in qn
    assert "sendGateAcquiredAt = DateTime.UtcNow" in region
    assert "可靠发送等待锁耗时较长" in region
    assert "finally" in region
    assert "_sendGate.Release();" in region
    assert "可靠发送锁已释放" in region
    assert "rpa.LastSendWasCancelled" in region


def test_cancellation_keeps_real_send_and_buyer_integrity_checks():
    rpa = read("src/Bot/ChromeNs/QNRpa.cs")
    qn = read("src/Bot/ChromeNs/QN.cs")
    send = rpa.split("private async Task<bool> OpenAndSendText(", 1)[1]
    dispatch_guard = send.split("Func<bool> mayWrite = () =>", 1)[1].split(
        "Action manualReplyObserver", 1
    )[0]
    assert re.search(
        r'return VerifyAnswerFreshness\(\s*shopKey, buyer, text, attemptStartedAt,\s*'
        r'"发送前答案时效检查", preSendGuard\);',
        dispatch_guard,
    )
    assert re.search(
        r'TrySendTextNativeFirstAsync\(\s*buyer, text, sendStart, shopKey, watchdogId, manualReplyObserver, mayWrite, recordPhysicalAttempt, cancellationToken\)',
        send,
    )
    freshness = rpa.split("private bool VerifyAnswerFreshness(", 1)[1].split("private bool IsExpectedBuyer", 1)[0]
    assert "IsPreSendGuardSatisfied(preSendGuard, stage)" in freshness
    assert "CurrentDispatchGeneration(shopKey, SellerNick, buyer) > 0" in freshness
    assert "HasBuyerMessageAfter(SellerNick, buyer, attemptStartedAt)" in freshness
    assert "await ClearExpectedDraftIfSafeAsync(buyer, text, GetSendFailureReason())" in rpa
    assert "SendDeliveryWatchdog.CancelPending(\n                        SellerNick, buyer, text" in rpa
    assert "if (!ok && rpa.LastSendWasCancelled)" in qn
    assert "禁止重试" in qn


def test_live_send_gate_duration_is_visible_before_the_stalled_call_returns():
    qn = read("src/Bot/ChromeNs/QN.cs")
    monitor = read("src/Bot/ChromeNs/QnRuntimeSafetyMonitor.cs")
    assert "private long _sendGateHeldSinceUtcTicks;" in qn
    assert "internal long CurrentSendGateHeldSeconds" in qn
    assert "Interlocked.Exchange(ref _sendGateHeldSinceUtcTicks, sendGateAcquiredAt.Ticks)" in qn
    assert "Interlocked.Exchange(ref _sendGateHeldSinceUtcTicks, 0);" in qn
    assert '", sendGateHeldSeconds=" + QN.GetRuntimeSafetySnapshot()' in monitor
    assert "Select(q => q.CurrentSendGateHeldSeconds)" in monitor
