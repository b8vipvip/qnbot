from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_text_send_routes_through_native_first_pipeline_before_legacy_uia():
    qnrpa = read("src/Bot/ChromeNs/QNRpa.cs")
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    assert "TrySendTextNativeFirstAsync" in qnrpa
    assert "Action manualReplyObserver" in qnrpa
    assert "Action manualReplyObserver" in native
    assert "manualTakeoverCheck" not in qnrpa
    assert "manualTakeoverCheck" not in native
    assert "TryCancelForManualTakeover" not in qnrpa
    assert "TrySendTextViaUiaAsync" in native

def test_native_send_never_guesses_undocumented_imsdk_send_api_or_uses_enter():
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")

    assert "EvaluatePinnedSendExpressionAsync" in native
    assert "__QNBOT_DOM_SEND__:clicked:" in native
    assert "intelligentservice.SendSmartTipMsg" not in native
    assert "imsdk.invoke" not in native
    assert "keybd_event" not in native
    assert "PressEnter" not in native
    assert "Ctrl+Enter" not in native


def test_dom_discovery_requires_exact_send_label_and_rejects_dropdown_identity():
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")

    assert "s==='发送'||s==='發送'||s.toLowerCase()==='send'" in native
    assert "arrow|dropdown|drop-down|menu|more|chevron|downbutton|下拉|展开" in native
    assert "button,[role=button],[aria-label],[title]" in native


def test_hwnd_fallback_targets_same_verified_seller_root_and_left_safe_region():
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")

    # WindowFromPoint must inspect the seller window, not a Bot/settings window that happens
    # to cover the same screen coordinate when a diagnostic send is launched.
    assert "desk.BringTop();" in native
    assert "WindowFromPoint" in native
    assert native.index("desk.BringTop();") < native.index("WindowFromPoint(screenPoint)")
    assert "GetAncestor(target, GaRoot)" in native
    assert "expectedRoot = new IntPtr(desk.Hwnd.Handle)" in native
    assert "if (root != expectedRoot)" in native
    assert "arrowGuard = Math.Max(18, Math.Min(30, rect.Width / 3))" in native
    assert "PostMessage(target, WmLButtonDown" in native
    assert "PostMessage(target, WmLButtonUp" in native


def test_each_fallback_revalidates_exact_owned_draft_and_reports_integrity_mismatch():
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    guard = read("src/Bot/ChromeNs/QNRpa.PlatformSendGuard.cs")

    assert native.count("HasExpectedDraftFastAsync(text") >= 4
    # Real production logs proved echo-only confirmation can falsely return failure after Qianniu
    # already consumed the draft. Native actions must now use submission-aware confirmation.
    assert "WaitForTextSubmissionAcceptedAsync" in native
    assert "WaitForTextSendConfirmedAsync" not in native
    assert "稳定清空确认" in guard
    assert "提交后会话确认" in guard
    assert "targetHigherIntegrity=" in native
    assert "TokenIntegrityLevel" in native
    assert 'return "High"' in native
    assert "Windows输入权限诊断" in native


def test_native_send_helper_is_compiled_for_bot_and_wpf_temp_projects():
    props = read("src/Bot/Directory.Build.props")
    assert "ChromeNs\\QNRpa.NativeSend.cs" in props


def test_dom_send_is_pinned_to_the_verified_authoritative_shop_session():
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    send = native[
        native.index("private async Task<bool> TrySendTextNativeFirstAsync"):
        native.index("private bool IsExpectedShopSessionCurrent")
    ]
    assert send.index("VerifyShopIdentityBeforeSendAsync(shopKey)") < send.index("TryTriggerSendViaCdpDomAsync")
    assert "TryTriggerSendViaCdpDomAsync(" in send
    assert "buyer, text, shopKey, watchdogId, sourceClient, physicalSendGuard," in send
    assert "attempt => { domAttempt = attempt; recordPhysicalAttempt?.Invoke(attempt); }" in send
    assert send.index("IsExpectedShopSessionCurrent(sourceClient, shopKey)") < send.index("TryTriggerSendViaCdpDomAsync")
    assert "SetSendIndeterminate(\"CDP页面发送后会话复核\"" in send
    assert "禁止重试" in send

    authority = native[
        native.index("private bool IsExpectedShopSessionCurrent"):
        native.index("private async Task<bool> TryTriggerSendViaCdpDomAsync")
    ]
    assert "ReferenceEquals(_qn.CDP, sourceClient)" in authority
    assert "sourceClient.IsInvalidated" in authority
    assert "sourceClient.IsShopIdentityRetired" in authority
    assert "server.IsAuthoritativeShopSession(expectedShopKey, sourceClient.SessionId)" in authority

    dom = native[
        native.index("private async Task<bool> TryTriggerSendViaCdpDomAsync"):
        native.index("private bool TryPostSafeMainSendMouseMessage")
    ]
    assert "sourceClient.EvaluatePinnedSendExpressionAsync" in dom
    assert "_qn.CDP.EvaluatePinnedSendExpressionAsync" not in dom
    assert "CreatePhysicalSendFence(preSendGuard," in dom and "captureAttempt: currentShopKey =>" in dom
    assert dom.index("string.Equals(currentShopKey, shopKey, StringComparison.Ordinal)") < dom.index(
        "SendDeliveryWatchdog.TryCapturePhysicalSendStarted("
    ) < dom.index("recordAttempt(captured)")
    assert "SellerNick, buyer, answer, shopKey, watchdogId, out captured)" in dom
    assert dom.index('"__QNBOT_DOM_SEND__:not_found"') < dom.index("TryResetRejectedPhysicalSend(physicalAttempt)")
    assert "MarkPhysicalSendRejected(" not in dom
    pinned = dom.split("sourceClient.EvaluatePinnedSendExpressionAsync", 1)[1]
    assert pinned.index("if (!IsExpectedShopSessionCurrent(sourceClient, shopKey)) return false;") < pinned.index(
        "return fence(() =>"
    )
    assert pinned.index("if (cancellationToken.IsCancellationRequested) return false;") < pinned.index(
        "return fence(() =>"
    ) < pinned.index("if (!cancellationToken.IsCancellationRequested) dispatch();")
    assert "CancellationToken cancellationToken" in dom


def test_native_send_treats_missing_draft_after_physical_action_as_indeterminate():
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    reliable = read("src/Bot/ChromeNs/QNRpa.ReliableSend.cs")
    assert "LastSendWasIndeterminate" in reliable
    assert "发送动作后草稿已不存在" in native
    assert "禁止重试" in native
    assert "SetSendIndeterminate" in native


def test_physical_send_click_lease_is_shop_scoped_and_survives_wait_timeout_until_worker_exits():
    source = read("src/Bot/ChromeNs/QNRpa.cs")
    assert "ActivePhysicalSendActions" in source
    assert "ConcurrentDictionary<string, Task<bool>>" in source
    assert "ActivePhysicalSendActionsSync" in source
    assert "ResolvePhysicalSendShopKey()" in source
    assert "ShopSettingsScope.Current" in source
    run_action = source.split("private async Task<bool> RunUiActionAsync", 1)[1].split(
        "private UiWorkerExecution StartUiWorker", 1
    )[0]
    assert "ActivePhysicalSendActions[shopKey] = execution.Task" in run_action
    assert "active.IsCompleted" in source
    assert "本店上一次物理发送按钮动作仍在后台执行" in source
    assert "物理发送按钮动作超时" in source
    timeout = run_action.split("var cancellationHr = RequestUiWorkerCancellation", 1)[1]
    assert "物理提交结果仍按不确定处理并禁止重试" in timeout
    assert "if (recovered) ReleasePhysicalSendAction(shopKey, execution.Task);" in timeout
    assert "else execution.Task.ContinueWith(" in timeout
    assert "completed => ReleasePhysicalSendAction(shopKey, execution.Task)" in timeout
    release = source.split("private static void ReleasePhysicalSendAction", 1)[1].split(
        "private async Task<bool> RunUiActionAsync", 1
    )[0]
    assert "ReferenceEquals(current, worker)" in release
    assert "发送按钮HWND安全消息" in source
    assert "发送按钮左侧UIA安全调用" in source
    assert "发送主按钮坐标点击" in source


def test_timed_out_physical_send_action_never_falls_through_to_second_click():
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    uia = read("src/Bot/ChromeNs/QNRpa.cs")
    hwnd = native.index("var hwndPosted = await RunUiActionAsync")
    hwnd_guard = native.index("if (!hwndPosted && (LastSendWasIndeterminate || LastSendWasCancelled || LastSendWasDeferred)) return false;", hwnd)
    hwnd_fallback = native.index('if (!await RevalidateNativeFallbackDraftAsync(buyer, text, "安全UIA回退前确认")', hwnd_guard)
    safe = native.index("var safeUiaInvoked = await RunUiActionAsync", hwnd_fallback)
    safe_guard = native.index("if (!safeUiaInvoked && (LastSendWasIndeterminate || LastSendWasCancelled || LastSendWasDeferred)) return false;", safe)
    assert hwnd < hwnd_guard < hwnd_fallback < safe < safe_guard

    click = uia.index("var clicked = await RunUiActionAsync")
    click_guard = uia.index("if (!clicked && (LastSendWasIndeterminate || LastSendWasCancelled || LastSendWasDeferred)) return false;", click)
    assert click < click_guard
    assert "SetSendIndeterminate(\"发送主按钮坐标点击后确认\"" in uia
    assert "SetSendIndeterminate(\"发送按钮左侧UIA安全调用后确认\"" in uia


def test_safe_uia_candidate_scan_never_retries_after_deferred_dispatch():
    source = read("src/Bot/ChromeNs/QNRpa.cs")
    traversal, outcome = source.split("private bool TryInvokeCachedSendButtonNow(", 1)[1].split(
        "private bool ShouldStopUiSendFallback()", 1
    )
    outcome, candidate = outcome.split("private bool TryInvokeSafeMainSendCandidate(", 1)
    assert "LastSendWasCancelled || LastSendWasIndeterminate || LastSendWasDeferred" in outcome
    stop = "if (ShouldStopUiSendFallback()) return false;"
    hit = traversal.index("TryInvokeSafeMainSendCandidate(candidate,")
    parent = traversal.index("candidate = candidate.Parent", hit)
    desc = traversal.index("_sendMessageButton.FindAllDescendants()", parent)
    child = traversal.index("TryInvokeSafeMainSendCandidate(child,", desc)
    assert hit < traversal.index(stop, hit) < parent < traversal.index(stop, parent) < desc
    assert traversal.index(stop, child) < traversal.index('Log.Info("未找到', child)
    props = candidate.index("var automationId = candidate.AutomationId")
    invoke = candidate.index('DispatchPhysicalSend(preSendGuard, "UIA主按钮回退"', props)
    assert props < candidate.index(stop, props) < invoke


def test_hwnd_no_submission_uses_only_the_attempt_captured_at_dispatch():
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    qnrpa = read("src/Bot/ChromeNs/QNRpa.cs")
    hwnd = native.split("private bool TryPostSafeMainSendMouseMessage(", 1)[1].split(
        "private static IntPtr ResolveTargetInsideVerifiedSellerRoot(", 1
    )[0]
    assert hwnd.index("string.Equals(currentShopKey, shopKey, StringComparison.Ordinal)") < hwnd.index(
        "SendDeliveryWatchdog.TryCapturePhysicalSendStarted("
    ) < hwnd.index("recordAttempt(captured)")
    assert "SellerNick, buyer, answer, shopKey, watchdogId, out captured)" in hwnd
    assert 'if (down || up)\n                    SetSendIndeterminate("HWND部分投递"' in hwnd
    assert "else if (!SendDeliveryWatchdog.TryResetRejectedPhysicalSend(physicalAttempt))" in hwnd
    assert "MarkPhysicalSendRejected(" not in hwnd
    dispatch = qnrpa.split("private bool DispatchPhysicalSend(", 1)[1].split(
        "private bool IsPreSendGuardSatisfied(", 1
    )[0]
    assert "CreatePhysicalSendFence(preSendGuard, stage, captureAttempt)" in dispatch
    assert dispatch.index("lock (_uiMutationLock)") < dispatch.index("fence(() =>")


def test_preferred_uia_fallback_can_reset_only_the_attempt_captured_in_its_ui_action():
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    qnrpa = read("src/Bot/ChromeNs/QNRpa.cs")
    preferred = native.split("CapturedPhysicalSend uiaAttempt = null;", 1)[1].split(
        '"物理/UIA兼容回退前"', 1
    )[0]
    assert preferred.index("RunUiActionAsync(") < preferred.index(
        "string.Equals(currentShopKey, shopKey, StringComparison.Ordinal)"
    ) < preferred.index("TryCapturePhysicalSendStarted(")
    assert "SellerNick, buyer, text, shopKey, watchdogId, out captured)" in preferred
    assert preferred.index("uiaAttempt = captured") < preferred.index(
        "TryStopForLateSellerEchoBeforeFallback("
    ) < preferred.index("TryResetRejectedPhysicalSend(uiaAttempt)")
    assert "MarkPhysicalSendRejected(" not in preferred

    traversal, candidate = qnrpa.split("private bool TryInvokeCachedSendButtonNow(", 1)[1].split(
        "private bool TryInvokeSafeMainSendCandidate(", 1
    )
    assert traversal.count("arrowGuard, preSendGuard, captureAttempt, cancellationToken, getPhysicalAttempt)") == 2
    assert "captureAttempt, cancellationToken, getPhysicalAttempt))" in candidate.split(
        "private static bool IsSafeMainSendInvokeCandidate", 1
    )[0]


def test_cdp_transport_rejection_retires_only_its_checkpoint():
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    start = native.index("private async Task<bool> TryTriggerSendViaCdpDomAsync")
    rejection = native.index('if (response == "__QNBOT_SEND_FENCE_REJECTED__")', start)
    not_found_check = native.index('response.IndexOf("__QNBOT_DOM_SEND__:not_found"', rejection)
    block = native[rejection:not_found_check]
    retire = "physicalAttempt != null && !SendDeliveryWatchdog.TryCancelRejectedPhysicalSend(physicalAttempt)"
    assert retire in block
    assert block.index(retire) < block.index('SetSendIndeterminate("CDP未投递检查点撤销失败"')
    assert block.index("SetSendIndeterminate") < block.index("SetSendCancellation")
    assert "TryResetRejectedPhysicalSend" not in block
    tail = native[not_found_check:native.index("private bool TryPostSafeMainSendMouseMessage", not_found_check)]
    assert tail.index("SetSendIndeterminate") < tail.index("TryResetRejectedPhysicalSend(physicalAttempt)")


def test_windows_text_fallback_checks_token_after_wait_and_checkpoint():
    qnrpa = read("src/Bot/ChromeNs/QNRpa.cs")
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    body = qnrpa.split("private bool DispatchPhysicalSend(", 1)[1].split(
        "private bool IsPreSendGuardSatisfied(", 1
    )[0]
    guard = "if (cancellationToken.IsCancellationRequested)"
    assert body.count(guard) == 2
    fence = body.index("var allowed = fence(() =>")
    assert body.index("lock (_uiMutationLock)") < body.index(guard) < fence
    assert fence < body.rindex(guard) < body.index("dispatch();")
    assert body.index("if (allowed && !cancelledBeforeDispatch)") < body.index(
        "TryCancelRejectedPhysicalSend(exactAttempt)"
    ) < body.index("SetSendIndeterminate")
    assert "cancellationToken: cancellationToken, getPhysicalAttempt: () => physicalAttempt" in native
    assert "}, cancellationToken, () => uiaAttempt)" in native
    assert "TryClickCachedSendButtonNow()" in qnrpa  # Unticketed image send is unchanged.
