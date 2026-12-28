from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
RPA = ROOT / "src" / "Bot" / "ChromeNs" / "QNRpa.MultiShopDeskBinding.cs"


def test_inactive_seller_send_waits_for_authoritative_foreground_proof_without_weakening_gate():
    text = RPA.read_text(encoding="utf-8-sig")

    assert "RequestSellerActivationForPendingSend" in text
    assert "多客服发送等待目标店铺前台证明" in text
    assert "SellerActivationRequestCooldown" in text
    assert "IsAuthoritativeShopSession(shopId, sessionId)" in text

    # Desk/readiness probes must not navigate a background seller. Only an actual
    # pre-send deferral may issue a rate-limited openChat request for its exact session.
    ensure = text.split("internal bool EnsureSellerDeskBinding", 1)[1].split(
        "internal bool IsSellerDeskBindingReady", 1
    )[0]
    assert "RequestSellerActivationForPendingSend" not in ensure

    defer = text.split("internal bool TryDeferUntilTargetSellerActive", 1)[1].split(
        "internal async Task<bool> WaitForActiveSellerSessionAsync", 1
    )[0]
    assert "ValidateNativeSend(_qn, out reason)" in defer
    assert "RequestSellerActivationForPendingSend(SellerNick, reason);" in defer
    assert "SetSendDeferred(stage" in defer

    # Programmatic application.openChat is not foreground proof. The reply remains
    # deferred until a real focused-WebView/native-Desk proof is observed.
    cdp = (ROOT / "src" / "Bot" / "ChromeNs" / "CDPClient.cs").read_text(encoding="utf-8-sig")
    bridge = (ROOT / "src" / "Bot" / "ShopScope" / "ShopScopedRuntimeBridge.cs").read_text(encoding="utf-8-sig")
    assert "IsProgrammatic = IsProgrammaticOpenChatChange(buyerNick)" in cdp
    assert "if (e.IsProgrammatic)" in bridge

def test_readiness_probe_does_not_switch_visible_seller():
    text = RPA.read_text(encoding="utf-8-sig")
    start = text.index("internal bool IsSellerDeskBindingReady")
    readiness = text[start:]
    assert "ValidateNativeSend" in readiness
    assert "RequestSellerActivationForPendingSend" not in readiness
    assert "OpenChat(" not in readiness

def test_physical_send_revalidates_exact_shop_session_and_target_buyer_after_generation():
    coordinator = (ROOT / "src" / "Bot" / "ChromeNs" / "MultiShopRuntimeSessionCoordinator.cs").read_text(encoding="utf-8-sig")
    native = (ROOT / "src" / "Bot" / "ChromeNs" / "QNRpa.NativeSend.cs").read_text(encoding="utf-8-sig")
    validate = coordinator.split(
        "internal static bool ValidateNativeSend(QN qn, string expectedBuyer, out string reason)",
        1,
    )[1].split("internal static void ReassertCurrent", 1)[0]
    send = native.split(
        "private async Task<bool> TrySendTextNativeFirstAsync(",
        1,
    )[1].split("private async Task<bool> RevalidateNativeFallbackDraftAsync", 1)[0]

    assert "qn.Buyer == null" in validate
    assert "BuyerIdentityAliasService.AreEquivalent(seller, currentBuyer, expectedBuyer)" in validate
    assert "当前买家会话与待发送目标不一致或缺失" in validate
    assert "Func<bool> physicalSendGuard = () =>" in send
    assert "RuntimeShopCount() <= 1" in send
    assert "ResolveShopKey()" in send
    assert "ActiveShopSessionRegistry.ValidateNativeSend(_qn, buyer, out identityReason)" in send
    assert "sourceClient, physicalSendGuard" in send
    assert "physicalSendGuard, buyer, text, shopKey" in send
    assert "TryInvokeCachedSendButtonNow(physicalSendGuard" in send
    assert "manualReplyObserver, physicalSendGuard, recordPhysicalAttempt" in send
