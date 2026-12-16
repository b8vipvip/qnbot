from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_uia_worker_enables_com_cancellation_and_keeps_lease_until_actual_exit():
    q = read("src/Bot/ChromeNs/QNRpa.cs")
    assert "CoEnableCallCancellation(IntPtr.Zero)" in q
    assert "CoCancelCall(unchecked((uint)threadId), UiWorkerCancelGraceMs)" in q
    assert "Task.Delay(UiWorkerCancelWaitMs)" in q
    assert "ReleaseUiMutationLease(execution.Task, stage, true)" in q
    assert "ReferenceEquals(_activeUiMutationTask, worker)" in q
    assert "旧任务仍隔离且禁止并发输入框操作" in q
    assert "Thread.Abort" not in q


def test_cdp_write_is_independent_of_uia_lease_and_native_send_owns_single_exact_read():
    q = read("src/Bot/ChromeNs/QNRpa.cs")
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    setter = q.split("private async Task<bool> TrySetPlainTextByCdpAsync", 1)[1].split(
        "private async Task<bool> OpenAndSendText", 1
    )[0]
    assert "RunUiMutationAsync" not in setter
    assert "CanStartComposerMutation" in setter
    assert "RememberOwnedDraft(buyer, text)" in setter
    assert "InsertPinnedTextAsync(buyer, text, dispatch =>" in setter
    assert "CDP写入后输入框状态确认" in setter
    assert "跳过重复UIA刷新" in setter
    assert "HasExpectedDraftFastAsync(text, 1000)" in native
    assert "Task.Delay(180)" not in q


def test_stale_draft_recovery_sweeps_other_buyers_only_when_composer_is_empty():
    q = read("src/Bot/ChromeNs/QNRpa.cs")
    assert "new Timer(_ => SweepPersistedDrafts(), null, 10000, 10000)" in q
    assert "var processedRows = 0;" in q
    assert "if (processedRows++ >= 1) break;" in q
    assert "跨买家草稿恢复前当前输入框检查" in q
    recovery = q.split("internal async Task ResumePersistedDraftAsync", 1)[1].split(
        "var openedBuyer", 1
    )[0]
    initial = recovery.index("跨买家草稿恢复前当前输入框检查")
    identity = recovery.index("VerifyShopIdentityBeforeSendAsync(row.ShopKey)", initial)
    recheck = recovery.index("打开历史草稿前二次输入框检查", identity)
    reject = recovery.index("if (!beforeOpen.Completed || !beforeOpen.IsEmpty)", recheck)
    protect = recovery.index("保护未发送内容", reject)
    stop = recovery.index("return;", protect)
    navigate = recovery.index("_qn.OpenChat(row.Buyer)", stop)
    assert initial < identity < recheck < reject < protect < stop < navigate
    assert "RestoreBuyerConversationAsync" in q


def test_busy_or_timed_out_ui_actions_are_deferred_without_same_call_retry():
    q = read("src/Bot/ChromeNs/QNRpa.ReliableSend.cs")
    n = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    qn = read("src/Bot/ChromeNs/QN.cs")
    assert "LastSendWasDeferred" in q
    assert "internal void SetSendDeferred(" in q
    assert "if (!ok && rpa.LastSendWasDeferred)" in qn
    assert "LastSendWasDeferred)) return false;" in n


def test_ai_budget_send_budget_and_absolute_watchdog_are_separate():
    qn = read("src/Bot/ChromeNs/QN.cs")
    ai = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    agent = read("src/Bot/ChromeNs/BuyerSessionAgent.cs")
    assert "ReliableSendBudgetSeconds = 45" in qn
    assert "sendBudget.CancelAfter(TimeSpan.FromSeconds(ReliableSendBudgetSeconds))" in qn
    assert "SendTextWithRetryCoreAsync" in qn
    assert "TotalAiBudgetSeconds = 120" in ai
    assert "PreSendValidationBudgetSeconds = 30" in ai
    assert "BuyerStreamingReplyPipeline.PreSendValidationBudgetSeconds" in agent
    assert "QN.ReliableSendBudgetSeconds * 3" in agent
    assert "QN.UiLeaseRecoveryBudgetSeconds + 10" in agent
