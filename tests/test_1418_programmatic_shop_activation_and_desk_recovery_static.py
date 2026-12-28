from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_programmatic_open_chat_cannot_be_used_as_foreground_shop_evidence():
    args = read("src/Bot/ChromeNs/CDPEventArgs.cs")
    cdp = read("src/Bot/ChromeNs/CDPClient.cs")
    bridge = read("src/Bot/ShopScope/ShopScopedRuntimeBridge.cs")
    qn = read("src/Bot/ChromeNs/QN.cs")

    assert "public bool IsProgrammatic;" in args
    assert args.count("public bool IsProgrammatic;") == 2
    assert "ProgrammaticOpenChatUntilUtcTicks" in cdp
    assert "ProgrammaticOpenChatSessionUntilUtcTicks" in cdp
    assert "IsProgrammaticOpenChatSessionSwitch()" in cdp
    assert "MarkProgrammaticOpenChat(nick);" in cdp
    assert cdp.count("IsProgrammatic = IsProgrammaticOpenChatChange(buyerNick)") == 2

    open_chat = cdp.split("public void OpenChat(string nick)", 1)[1].split(
        "public void SendCoupon", 1
    )[0]
    assert "MarkProgrammaticOpenChat(nick);" in open_chat

    handler = bridge.split("private static void Qn_EvBuyerSwitched", 1)[1].split(
        "private static string GetForwardedInboundSourceSession", 1
    )[0]
    assert "if (e.IsProgrammatic)" in handler
    assert handler.index("if (e.IsProgrammatic)") < handler.index(
        "ActivateFromVerifiedConversationChange("
    )
    assert "不作为活动店铺焦点证明" in handler

    qn_handler = qn.split("private void Cdp_EvBuyerSwitched", 1)[1].split(
        "public static QN GetByShopIdentity", 1
    )[0]
    assert "if (!e.IsProgrammatic) CurQN = this;" in qn_handler

    seller_handler = qn.split("private void Cdp_EvSellerSwitched", 1)[1].split(
        "private Task ProcessIncomingMessageAsync", 1
    )[0]
    assert "if (!e.IsProgrammatic) CurQN = this;" in seller_handler


def test_exact_shop_desk_recovery_runs_before_cached_desk_lookup():
    qn = read("src/Bot/ChromeNs/QNRpa.cs")
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    reliable = read("src/Bot/ChromeNs/QNRpa.ReliableSend.cs")

    send = qn.split("private async Task<bool> OpenAndSendText(", 1)[1].split(
        "private async Task<bool> ", 1
    )[0]
    assert send.index("EnsureSellerDeskBinding(false)") < send.index("ResolveSellerDesk()")

    scan = reliable.split("private async Task<bool> RefreshChatControlsCoreAsync()", 1)[1]
    assert scan.index("EnsureSellerDeskBinding(false)") < scan.index("ResolveSellerDesk()")

    fallback = native.split("private bool TryPostSafeMainSendMouseMessage(", 1)[1].split(
        "private bool ", 1
    )[0]
    assert fallback.index("EnsureSellerDeskBinding(false)") < fallback.index("ResolveSellerDesk()")

    image_send = qn.split("private async Task<bool> OpenAndSendImageAsync(", 1)[1].split(
        "private async Task<bool> TrySendImageViaUiaAsync", 1
    )[0]
    assert image_send.index("EnsureSellerDeskBinding(false)") < image_send.index("ResolveSellerDesk()")

    cached_click = qn.split("private bool TryClickCachedSendButtonNow(", 1)[1].split(
        "private async Task<bool> ", 1
    )[0]
    assert cached_click.index("EnsureSellerDeskBinding(false)") < cached_click.index("ResolveSellerDesk()")

    focus_editor = qn.split("public bool FocusEditor()", 1)[1].split(
        "private void ", 1
    )[0]
    assert focus_editor.index("EnsureSellerDeskBinding(false)") < focus_editor.index("ResolveSellerDesk()")


def test_background_activation_requests_are_authority_checked_and_rate_limited():
    source = read("src/Bot/ChromeNs/QNRpa.MultiShopDeskBinding.cs")
    method = source.split("private void RequestSellerActivationForPendingSend", 1)[1].split(
        "internal bool EnsureSellerDeskBinding", 1
    )[0]
    assert "IsAuthoritativeShopSession(shopId, sessionId)" in method
    assert "SellerActivationRequestCooldown" in method
    assert "TryUpdate(key, now, previous)" in method
    assert "活动seller不一致" in method
    assert "WebView焦点证明已过期" in method
    assert "qn.CDP.IsInvalidated" in method



def test_pre_send_active_shop_mismatch_is_deferred_until_real_foreground_proof():
    binding = read("src/Bot/ChromeNs/QNRpa.MultiShopDeskBinding.cs")
    reliable = read("src/Bot/ChromeNs/QNRpa.ReliableSend.cs")
    qn = read("src/Bot/ChromeNs/QN.cs")

    defer = binding.split("internal bool TryDeferUntilTargetSellerActive", 1)[1].split(
        "internal async Task<bool> WaitForActiveSellerSessionAsync", 1
    )[0]
    assert "ValidateNativeSend(_qn, out reason)" in defer
    assert "SetSendDeferred(stage" in defer
    assert "未写入草稿、未执行物理发送" in defer
    assert "LastSendWasActiveSellerDeferred = true" in defer

    wait = binding.split("internal async Task<bool> WaitForActiveSellerSessionAsync", 1)[1].split(
        "internal bool EnsureSellerDeskBinding", 1
    )[0]
    assert "ValidateNativeSend(_qn, out reason)" in wait
    assert "EnsureSellerDeskBinding(false)" in wait
    assert "IsAuthoritativeShopSession(shopId, sessionId)" in wait
    assert "Task.Delay(250, cancellationToken)" in wait

    assert "LastSendWasActiveSellerDeferred" in reliable
    assert "LastSendWasActiveSellerDeferred = false" in reliable
    assert "recoveryWaitForActiveSeller = owner != null && owner.LastSendWasActiveSellerDeferred" in qn
    assert "WaitForActiveSellerSessionAsync(callerToken, remainingWait)" in qn
    assert "目标店铺前台证明恢复后" in qn


def test_programmatic_chat_active_event_cannot_seed_provisional_active_shop():
    coordinator = read("src/Bot/ChromeNs/MultiShopRuntimeSessionCoordinator.cs")
    handler = coordinator.split("private static void Qn_EvSellerSwitched", 1)[1].split(
        "private static void Qn_EvBuyerSwitched", 1
    )[0]
    assert "if (e != null && e.IsProgrammatic)" in handler
    assert handler.index("if (e != null && e.IsProgrammatic)") < handler.index(
        "ObserveChatDialogActive("
    )
    assert 'ReassertCurrent("programmatic-seller-switched")' in handler
