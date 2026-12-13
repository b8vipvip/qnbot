from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "src" / "Bot" / "ChromeNs" / "QNRpa.NativeSend.cs"
PLATFORM = ROOT / "src" / "Bot" / "ChromeNs" / "QNRpa.PlatformSendGuard.cs"
RELIABLE = ROOT / "src" / "Bot" / "ChromeNs" / "QNRpa.ReliableSend.cs"
RPA = ROOT / "src" / "Bot" / "ChromeNs" / "QNRpa.cs"
QN = ROOT / "src" / "Bot" / "ChromeNs" / "QN.cs"
WATCHDOG = ROOT / "src" / "Bot" / "ChromeNs" / "SendDeliveryWatchdog.cs"


def read(path: Path) -> str:
    return path.read_text(encoding="utf-8-sig")


def test_native_send_accepts_verified_submission_instead_of_echo_only_retry():
    native = read(NATIVE)
    platform = read(PLATFORM)
    assert "WaitForTextSubmissionAcceptedAsync" in native
    assert '"CDP页面发送按钮", 1700' in native
    assert '"发送按钮HWND安全消息", 1800' in native
    assert '"发送按钮左侧UIA安全调用（原生前置）", 1800' in native
    assert "WaitForTextSendConfirmedAsync" not in native
    assert "SetSendIndeterminate" in native
    assert "禁止重试" in native
    assert "禁止因实时回显缺失重新写入同一文本" in platform
    first_empty = platform.index("emptyObserved = true")
    stable_empty = platform.index("稳定清空确认", first_empty)
    buyer_check = platform.index("提交后会话确认", stable_empty)
    watchdog_mark = platform.index("TryRecordNativeSubmissionEvidence", buyer_check)
    success = platform.index("发送提交确认成功", watchdog_mark)
    assert first_empty < stable_empty < buyer_check < watchdog_mark < success
    assert "VerifyCurrentBuyerWithoutNavigationAsync" in platform
    echo = platform.split("private bool TryAcceptCapturedSellerDelivery(", 1)[1].split(
        "private bool TryRecordNativeSubmissionEvidence(", 1
    )[0]
    assert "IsCapturedPhysicalSendDelivered(attempt)" in echo
    assert "TryRecordNativeSubmissionEvidence(" not in echo


def test_service_attitude_reminder_returns_to_edit_clears_owned_draft_and_never_continues():
    text = read(PLATFORM)
    assert "服务态度提醒" in text
    assert "返回修改" in text
    assert "继续发送" in text
    assert "GetBoundedServiceAttitudeReadProbeAsync" in text
    assert "_serviceAttitudeReadProbeTask" in text
    assert "Task.WhenAny(" in text
    assert "绝不会自动点击“继续发送”" in text
    assert "result.Continued = false;" in text
    assert "WithdrawServiceAttitudeBlockedSendAsync" in text
    assert "detected.ReturnModifyButton.AsButton().Invoke()" in text
    assert "ClearExpectedDraftIfSafeAsync(" in text
    assert "警告撤回：服务态度提醒返回修改后清空" in text
    assert "服务态度提醒撤回后输入框确认" in text
    assert "SetSendCancellation(\"警告撤回\"" in text
    assert "detected.ContinueButton.AsButton().Invoke()" not in text
    assert "千牛服务态度提醒已自动点击“继续发送”" not in text
    assert "ArmLateServiceAttitudeContinuationWatch" in text
    assert "Task.Delay(650)" in text
    assert "迟到服务态度提醒单次监控" in text
    assert "for (var attempt = 0; attempt < 8; attempt++)" not in text


def test_stale_answer_is_non_retryable_before_reliable_retry_loop():
    reliable = read(RELIABLE)
    rpa = read(RPA)
    qn = read(QN)
    assert "买家已发送更新消息，旧答案不会发送" in rpa
    assert "旧答案发送/重试已取消" in rpa
    assert "IsNonRetryableStaleAnswer" in reliable
    assert 'IndexOf("买家已发送更新消息"' in reliable
    assert 'IndexOf("旧答案不会发送"' in reliable
    assert "LastSendWasCancelled = IsNonRetryableStaleAnswer" in reliable
    assert "可靠发送层必须立即停止重试" in reliable
    send = qn.index("var ok = await SendTextCoreAsync(buyer, text, preSendGuard, cancellationToken, bindDeliveryProof)")
    cancel = qn.index("if (!ok && rpa.LastSendWasCancelled)", send)
    retry = qn.index("自动发送失败，准备重试第", cancel)
    assert send < cancel < retry
    retry_action = qn.index("ok = await SendTextCoreAsync(buyer, text, preSendGuard, cancellationToken, bindDeliveryProof)", retry)
    retry_cancel = qn.index("if (!ok && rpa.LastSendWasCancelled)", retry_action)
    assert retry < retry_action < retry_cancel


def test_delivery_watchdog_keeps_echo_as_best_proof_but_never_false_fails_verified_submission():
    watchdog = read(WATCHDOG)
    assert "MarkSubmissionAccepted" in watchdog
    assert "SubmissionAcceptedTicks" in watchdog
    assert "SubmissionEvidence" in watchdog
    assert "Interlocked.Exchange(ref pending.SubmissionAcceptedTicks" in watchdog
    assert "Interlocked.Read(ref pending.SubmissionAcceptedTicks)" in watchdog
    assert "HasRecentBotEcho" in watchdog
    assert "已通过卖家消息回显确认真实发送" in watchdog
    accepted = watchdog.index("if (submissionTicks > 0)")
    success = watchdog.index("[本店发送回显缺失但提交已确认]", accepted)
    ambiguous = watchdog.index("if (terminalUnattributedEcho)", accepted + 1)
    failure = watchdog.index("ReplyQualityMetricsService.RecordSendResult", ambiguous)
    assert watchdog.index("return;", ambiguous) < failure
    anomaly = watchdog.index("SendFailureAnomalyService.Queue", failure)
    assert accepted < success < failure < anomaly
    assert "不生成发送失败异常，不触发同文本重发" in watchdog
    assert "KnownBotAnswers[AnswerKey(seller, buyer, answer, shopKey)]" in watchdog


def test_native_submission_proof_is_scoped_to_the_captured_dispatch():
    native = read(NATIVE)
    platform = read(PLATFORM)
    watchdog = read(WATCHDOG)
    for method, token in (("CDP页面发送按钮", "domAttempt"),
                          ("发送按钮HWND安全消息", "hwndAttempt"),
                          ("发送按钮左侧UIA安全调用（原生前置）", "uiaAttempt")):
        call = native.split('sendStart, "' + method + '"', 1)[1].split("ConfigureAwait", 1)[0]
        assert "shopKey, " + token in call

    selected = watchdog.split("internal static bool MarkSubmissionAccepted(CapturedPhysicalSend", 1)[1].split(
        "public static int CancelPending", 1
    )[0]
    assert selected.index("lock (pending.Sync)") < selected.index(
        "pending.PhysicalAttemptGeneration != attempt.Generation"
    ) < selected.index("if (pending.Terminal != 0) return pending.TerminalDelivered;")
    assert "!ReferenceEquals(current, pending)" in selected
    assert "KnownBotAnswers.TryGetValue" not in selected
    assert "if (stored) pending.TerminalDelivered = delivered;" in watchdog

    recorder = platform.split("private bool TryRecordNativeSubmissionEvidence", 1)[1].split(
        "private void ArmLateServiceAttitudeContinuationWatch", 1
    )[0]
    assert "if (SendDeliveryWatchdog.MarkSubmissionAccepted(attempt, evidence)) return true;" in recorder
    assert 'SetSendIndeterminate("提交归属复核"' in recorder



def test_legacy_uia_confirmation_requires_the_exact_captured_attempt():
    rpa = read(RPA)
    platform = read(PLATFORM)
    native = read(NATIVE)
    compat = rpa.split("private async Task<bool> TrySendTextViaUiaAsync", 1)[1].split(
        "public async Task SendImageAsync", 1
    )[0]
    assert compat.index("TryCapturePhysicalSendStarted(") < compat.index("legacyAttempt = captured;")
    assert compat.count("shopKey, legacyAttempt).ConfigureAwait(false)") == 3
    assert "ResolveShopKeyForDeliveryWatchdog()" not in compat
    assert 'if (legacyAttempt != null)\n                    SetSendIndeterminate(' in compat
    wait = platform.split("private async Task<bool> WaitForTextSubmissionAcceptedAsync(", 1)[1].split(
        "private bool TryRecordNativeSubmissionEvidence(", 1
    )[0]
    assert "CapturedPhysicalSend attempt = null" not in wait
    assert wait.index("if (attempt == null)") < wait.index("HasRecentBotEcho")
    assert wait.index("if (attempt == null)") < wait.index("ProbeInputboxEmptyAsync")
    assert "TryAcceptCapturedSellerDelivery(attempt, buyer, method)" in wait
    assert "unattributedEchoObserved = true" in wait
    assert "TryRecordNativeSubmissionEvidence(attempt, submissionEvidence)" in wait
    assert "MarkSubmissionAccepted(SellerNick, buyer, text," not in platform
    tail = native.split("var uiResult = await TrySendTextViaUiaAsync(", 1)[1].split(
        "private async Task<bool> RevalidateNativeFallbackDraftAsync", 1
    )[0]
    assert "WaitForTextSubmissionAcceptedAsync(" not in tail
    assert 'SetSendIndeterminate("UIA兼容发送后提交确认"' in tail


def test_modern_inner_confirmation_separates_owned_receipt_stable_clear_and_unattributed_echo():
    platform = read(PLATFORM)
    native = read(NATIVE)
    wait = platform.split("private async Task<bool> WaitForTextSubmissionAcceptedAsync(", 1)[1].split(
        "private bool TryAcceptCapturedSellerDelivery(", 1
    )[0]
    confirm = platform.split("private bool TryAcceptCapturedSellerDelivery(", 1)[1].split(
        "private bool TryRecordNativeSubmissionEvidence(", 1
    )[0]
    raw = wait.index("_qn.HasRecentBotEcho(buyer, text, sendStart)")
    assert "unattributedEchoObserved = true;" in wait[raw:wait.index("ProbeInputboxEmptyAsync", raw)]
    assert wait.count("TryAcceptCapturedSellerDelivery(attempt, buyer, method)") == 2
    assert wait.index("VerifyShopIdentityBeforeSendAsync(shopKey)") < wait.index("TryRecordNativeSubmissionEvidence(attempt, submissionEvidence)")
    assert wait.index("VerifyCurrentBuyerWithoutNavigationAsync(") < wait.index("TryRecordNativeSubmissionEvidence(attempt, submissionEvidence)")
    assert 'if (unattributedEchoObserved)\n            {\n                SetSendIndeterminate(' in wait
    assert "IsCapturedPhysicalSendDelivered(attempt)" in confirm
    assert "MarkSubmissionAccepted(" not in confirm

    fallback = native.split("private bool TryStopForLateSellerEchoBeforeFallback(", 1)[1].split(
        "private bool IsExpectedShopSessionCurrent", 1
    )[0]
    assert fallback.index("TryAcceptCapturedSellerDelivery(attempt, buyer, stage)") < fallback.index("accepted = true") < fallback.index("HasRecentBotEcho(")
    assert "accepted = true" not in fallback[fallback.index("HasRecentBotEcho("):]
    assert "SetSendIndeterminate(" in fallback
