from pathlib import Path
ROOT = Path(__file__).resolve().parents[1] / "src" / "Bot" / "ChromeNs"
def read(name):
    return (ROOT / name).read_text(encoding="utf-8-sig")

def test_cancel_token_reaches_editor_and_actual_cdp_dispatch():
    qn = read("QN.cs")
    rpa = read("QNRpa.cs")
    cdp = read("CDPClient.cs")
    assert "SendTextCoreAsync(buyer, text, preSendGuard, cancellationToken, bindLegacyDeliveryProof)" in qn
    assert "TrySetPlainTextByCdpAsync(buyer, text, mayWrite, cancellationToken)" in rpa
    assert "client.InsertPinnedTextAsync(buyer, text, dispatch =>" in rpa
    assert "cancellationToken.IsCancellationRequested || !mayWrite()" in rpa
    assert "IsExpectedShopSessionCurrent(client, writeShopKey)" in rpa
    assert "CanStartComposerMutation(\"CDP写入派发门禁\")" in rpa
    assert "EvaluatePinnedSendExpressionAsync(cmd, \"Invoke:application.insertText2Inputbox\", dispatchFence)" in cdp
    assert "if (writeAttempted)" in rpa
    assert "SetSendCancellation(\"自动发送取消\"" in rpa

def test_verified_write_has_no_fixed_sleep_and_cancel_cleanup_is_bounded():
    rpa = read("QNRpa.cs")
    method = rpa.split("private async Task<bool> TrySetPlainTextByCdpAsync", 1)[1].split("private async Task<bool> OpenAndSendText", 1)[0]
    assert "Task.Delay(260)" not in method
    written_probe = method.index("var writtenProbe = await ProbeInputboxEmptyAsync(")
    assert '"CDP写入后输入框状态确认", CdpQuickProbeTimeoutMs' in method[written_probe:]
    assert "if (!writtenProbe.Completed || writtenProbe.IsEmpty)" in method[written_probe:]
    assert "跳过重复UIA刷新" in method
    assert "Task.Delay(80)" not in rpa.split("private async Task<bool> OpenAndSendText", 1)[1]
    assert "expedited ? 3000 : 10000" in rpa
    assert 'PersistDraftRecovery(recovery, "cleanup_pending", reason, expedited ? 1 : 15, true)' in rpa
    assert "if (_activeUiMutationTask != null && !_activeUiMutationTask.IsCompleted) return;" in rpa

def test_expired_write_guard_rechecked_after_guard_execution():
    rpa = read("QNRpa.cs")
    assert "RunUiMutationAsync(async () =>" not in rpa
    assert ".GetAwaiter().GetResult()" not in rpa
    fence = rpa.split("response = await client.InsertPinnedTextAsync(buyer, text, dispatch =>", 1)[1].split(
        "}).ConfigureAwait(false);", 1
    )[0]
    guard = "if (cancellationToken.IsCancellationRequested || !mayWrite()"
    initial = fence.index(guard)
    reserve = fence.index("reservedWrite = true;", initial)
    unlocked = fence.index("}", reserve)
    final = fence.index(guard, unlocked)
    stale = fence.index("!IsExpectedShopSessionCurrent(client, writeShopKey)) return false;", final)
    assert initial < reserve < unlocked < final < stale < fence.index("dispatch();", stale)
    assert "VerifyAnswerFreshness(" in rpa


def test_exact_draft_and_cancelled_cleanup_share_safe_ownership_rules():
    rpa = read("QNRpa.cs")
    fast = rpa.split("private async Task<bool> HasExpectedDraftFastAsync", 1)[1].split("private async Task<bool> WaitForTextSendConfirmedAsync", 1)[0]
    assert "HasExpectedDraft(text)" in fast
    assert "HasOwnedRecentDraft" not in fast
    assert "ProbeInputboxEmptyAsync" not in fast
    assert "ClearBlockedDraftImmediately" not in read("QNRpa.ReliableSend.cs")
    assert "Math.Max(1, Math.Min(1500, (int)(cleanupDeadlineUtc - DateTime.UtcNow).TotalMilliseconds))" in rpa

def test_background_probes_are_not_reentrant_and_seller_echo_uses_native_subsecond_time():
    monitor = read("QnRuntimeSafetyMonitor.cs")
    assert "Interlocked.Exchange(ref _refreshRunning, 1)" in monitor
    assert "finally { Volatile.Write(ref _refreshRunning, 0); }" in monitor
    assert "gen2Delta=" in monitor
    store = read("ConversationContextStore.cs")
    assert 'role == "assistant" && nativeSendTime != 0' in store
    assert "t.NativeSendTimeTicks == nativeSendTime" in store
    assert "time.Ticks % TimeSpan.TicksPerSecond == 0" in store
