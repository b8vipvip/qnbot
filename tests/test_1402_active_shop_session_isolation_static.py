from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
COORDINATOR = ROOT / "src" / "Bot" / "ChromeNs" / "MultiShopRuntimeSessionCoordinator.cs"
RPA = ROOT / "src" / "Bot" / "ChromeNs" / "QNRpa.MultiShopDeskBinding.cs"
OPTIONS = ROOT / "src" / "Bot" / "Options" / "WndOption.xaml.cs"
BINDING = ROOT / "src" / "Bot" / "Options" / "ShopBindingOptionsControl.cs"


def text(path):
    return path.read_text(encoding="utf-8-sig")


def test_active_shop_uses_focused_webview_and_stable_identity():
    source = text(COORDINATOR)
    assert "ActiveShopSessionRegistry" in source
    assert "ActiveShopWebViewProbe" in source
    assert "document.hasFocus" in source
    assert "visibilityState" in source
    assert "ShopIdentityResolver.Resolve(qn.Seller).ShopId" in source
    assert "qn.Seller.TargetId" in source
    assert "CDP会话不一致" in source
    assert "TotalMilliseconds < 2500" in source
    assert "FocusProofMaxAge = TimeSpan.FromSeconds(5)" in source


def test_background_buyer_switch_cannot_elect_active_seller():
    source = text(COORDINATOR)
    start = source.index("private static void Qn_EvBuyerSwitched")
    end = source.index("private static void Qn_EvRecieveNewMessage", start)
    block = source[start:end]
    assert "ActivateFromFocusedWebView" not in block
    assert "ObserveChatDialogActive" not in block
    assert "BindForegroundSeller" not in block
    assert "ReassertCurrent" in block


def test_native_send_requires_active_seller_shop_and_session():
    source = text(RPA)
    assert "ActiveShopSessionRegistry.ValidateNativeSend(_qn" in source
    assert "多客服发送安全锁已阻止RPA" in source
    assert "DeskSellerBindingRegistry.IsSellerForDesk" in source


def test_settings_open_against_arbitrated_shop_not_stale_curqn():
    source = text(OPTIONS)
    assert "ActiveShopSessionRegistry.GetActiveSellerNick()" in source
    assert "当前页面仅修改本店配置" in source
    assert "requestedSeller" in source


def test_each_shop_uses_its_own_server_issued_shopkey_without_a_global_client_token():
    source = text(BINDING)
    connection = text(ROOT / "src" / "Bot" / "ShopScope" / "ShopControlPlaneConnectionStore.cs")
    tray = text(ROOT / "src" / "Bot" / "AssistWindow" / "NotifyIcon" / "MenuCreator" / "HelpMenuCreator.cs")
    assert "每个店铺使用服务端独立签发的高强度授权密钥（ShopAccessKey）" in source
    assert "_tokens.TryLoad" in connection
    assert "ProgramTokenStore.Save(token)" not in connection
    assert "客户端配置" in tray
    assert "服务端配置" in tray
    assert "店铺授权由各店铺 ShopAccessKey 独立完成" in tray



def test_expired_webview_focus_can_only_fall_back_to_exact_foreground_desk_binding():
    coordinator = text(COORDINATOR)
    native = coordinator[
        coordinator.index("internal static bool ValidateNativeSend"):
        coordinator.index("internal static void ReassertCurrent")
    ]
    assert "DeskSellerBindingRegistry.FindSellerDeskByShopId(seller, shopId)" in native
    assert "DeskSellerBindingRegistry.IsSellerForDeskByShopId(desk, seller, shopId)" in native
    assert "foregroundDeskProvesSeller" in native
    assert "if (!HasFreshFocusProofLocked() && !foregroundDeskProvesSeller)" in native
    assert "_activeTargetId" in native
    assert "OwnsAuthoritativeSession(qn, shopId, sessionId)" in native

def test_settings_header_uses_canonical_shop_id_not_legacy_shopkey_label():
    source = text(OPTIONS)
    assert '" · ShopId：" + _shop.ShopId' in source
    assert '"保存到本店独立配置（ShopId）：" + _shop.ShopId' in source
    assert '" · ShopKey：" + _shop.ShopKey' not in source
    assert '"保存到本店独立配置：" + _shop.ShopKey' not in source


def test_shop_context_locator_exposes_canonical_shop_id_resolvers_with_legacy_aliases():
    locator = text(ROOT / "src" / "Bot" / "ShopScope" / "ShopContextLocator.cs")
    context = text(ROOT / "src" / "Bot" / "ShopScope" / "ShopContext.cs")
    sessions = text(ROOT / "src" / "Bot" / "ChromeNs" / "MultiShopRuntimeSessionCoordinator.cs")
    assert "string shopId" in context
    assert "ShopId = Require(shopId, nameof(shopId))" in context
    assert "ResolveRuntimeByShopId(string shopId)" in locator
    assert "FindConnectedQnByShopId(string shopId" in locator
    assert "return ResolveRuntimeByShopId(shopKey)" in locator
    assert "return FindConnectedQnByShopId(shopId, sessionId)" in locator
    assert "GetActiveShopId()" in sessions
    assert "return GetActiveShopId()" in sessions
