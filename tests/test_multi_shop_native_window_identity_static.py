from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_qianniu_reception_discovery_does_not_require_one_exact_window_title():
    finder = read("src/Bot/Automation/ChatDeskNs/Automators/QnAccountFinder.cs")
    assert '"Qt5152QWindowIcon",\n                        null,' in finder
    assert "IsReceptionCandidate" in finder
    assert "GetWindowRectangle" in finder
    assert "rect.Width < 560 || rect.Height < 380" in finder
    assert "MatchUniqueSellerFromTitle" in finder
    assert "current Qianniu can host several logged-in sellers in one AliWorkbench process" in finder
    assert "Never guess between two online shops" in finder


def test_shared_hwnd_registry_allows_multiple_sellers_but_one_active_seller():
    registry = read("src/Bot/Automation/ChatDeskNs/DeskSellerBindingRegistry.cs")
    rpa = read("src/Bot/ChromeNs/QNRpa.MultiShopDeskBinding.cs")
    assert "ShopToHwnd" in registry
    assert "ActiveSellerByHwnd" in registry
    assert "同一ShopKey不能绑定两个Desk" in registry
    assert "同一Desk不能绑定两个seller" not in registry
    assert "Desk.Create(new QnChatWnd(seller, hwnd, pid))" not in registry
    assert "BindForegroundSeller" in registry
    assert "MarkActiveSeller" in registry
    assert "共享千牛窗口活动ShopKey已切换" in registry
    assert "DeskSellerBindingRegistry.FindSellerDesk(seller, shopKey)" in rpa
    assert "desks.Count == 1 && RuntimeShopCount() <= 1" in rpa
    assert "ActiveShopSessionRegistry.ValidateNativeSend(_qn" in rpa
    assert "DeskSellerBindingRegistry.IsSellerForDesk(desk, seller, shopKey)" in rpa
    assert "当前可见千牛输入框不属于目标seller" in rpa
    assert "禁止跨客服写入/发送" in rpa


def test_focused_webview_not_background_buyer_switch_owns_shared_desk():
    coordinator = read("src/Bot/ChromeNs/MultiShopRuntimeSessionCoordinator.cs")
    scanner = read("src/Bot/ControllerNs/DeskScanner.cs")
    settings = read("src/Bot/AssistWindow/Widget/RightPanel.SettingsEntry.cs")

    assert "ActiveShopWebViewProbe" in coordinator
    assert "document.hasFocus" in coordinator
    assert "ActivateFromFocusedWebView" in coordinator
    seller_handler = coordinator.split("private static void Qn_EvSellerSwitched", 1)[1].split(
        "private static void Qn_EvBuyerSwitched", 1
    )[0]
    buyer_handler = coordinator.split("private static void Qn_EvBuyerSwitched", 1)[1].split(
        "private static void Qn_EvRecieveNewMessage", 1
    )[0]
    receive_handler = coordinator.split("private static void Qn_EvRecieveNewMessage", 1)[1].split(
        "private static void EnsureQn", 1
    )[0]
    assert "ObserveChatDialogActive" in seller_handler
    assert "BindForegroundSeller" not in buyer_handler
    assert "ActivateFromFocusedWebView" not in buyer_handler
    assert "BindForegroundSeller" not in receive_handler

    assert "DeskSellerBindingRegistry.BindResolvedSeller" in scanner
    assert "EnsureVisibleForMultiShopAttachedMode" in scanner
    assert "DeskSellerBindingRegistry.GetSeller(desk)" in settings
    assert "唯一确认对应的店铺身份" in settings
    assert "稳定 TargetId/ShopKey" in settings
    assert "只允许当前活动客服使用当前可见输入框" in settings


def test_attached_bot_ui_accepts_only_its_proven_seller():
    robot = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MultiShopSession.cs")
    props = read("src/Bot/Directory.Build.props")
    assert "DeskSellerBindingRegistry.IsBoundToDeskForReadOnlyUi(" in robot
    assert "_desk, seller, shopKey)" in robot
    assert "AssistWindow\\WndAssist.MultiShopAttached.cs" in props
    assert "Automation\\ChatDeskNs\\DeskSellerBindingRegistry.cs" in props


def test_settings_resolve_active_shopkey_after_desk_registration_race():
    registry = read("src/Bot/Automation/ChatDeskNs/DeskSellerBindingRegistry.cs")

    assert "TryGetActiveSessionForDesk" in registry
    assert "ActiveShopSessionRegistry.GetActiveShopKey()" in registry
    assert "ActiveShopSessionRegistry.GetActiveSessionId()" in registry
    assert "ShopContextLocator.FindConnectedQnByShopKey(activeShopKey, sessionId)" in registry
    assert "ActiveShopSessionRegistry.IsActive(qn)" in registry
    assert "IsAuthenticatedShop(activeSeller, activeShopKey)" in registry
    assert "if (!string.IsNullOrWhiteSpace(ActiveShopSessionRegistry.GetActiveShopKey()))" in registry

    # The active focused session may be elected after the HWND was first registered.
    # Read-only settings must resolve that exact session without requiring a second
    # foreground transition, while stale cached sellers must not override it.
    get_seller = registry.split("internal static string GetSeller(Desk desk)", 1)[1].split(
        "internal static string GetShopKey(Desk desk)", 1
    )[0]
    assert get_seller.index("TryGetActiveSessionForDesk") < get_seller.index("ActiveSellerByHwnd.TryGetValue")



def test_native_desk_window_resolves_exact_shopkey_even_when_seller_nick_is_shared():
    finder = read("src/Bot/Automation/ChatDeskNs/Automators/QnAccountFinder.cs")
    resolver = finder[
        finder.index("public static string ResolveShopKeyForWindow"):
        finder.index("public static string ResolveSellerNameForWindow")
    ]
    runtime_qns = finder[
        finder.index("private static IList<QN> GetRuntimeQns"):
        finder.index("private static string MatchUniqueSellerFromTitle")
    ]

    assert "SellerTokens(qn).Any(token => ContainsIdentity(nativeWindowTitle, token))" in resolver
    assert "ResolveShopKeyForQn" in resolver
    assert "ShopContextLocator.ResolveRuntimeBySeller(qn)" in resolver
    assert "Distinct(StringComparer.Ordinal)" in resolver
    assert "ambiguous_title_shopkey" in resolver
    assert "ambiguous_process_shopkey" in resolver
    assert 'candidate.ShopKey' in finder
    assert 'ShopKey = (shopKey ?? string.Empty).Trim()' in finder
    assert '? "shop:"' in finder
    assert ".GroupBy(candidate => candidate.Seller" not in finder
    assert ".GroupBy(qn => qn.Seller.Nick.Trim()" not in runtime_qns
    assert ".GroupBy(qn => qn.Seller.Nick.Trim()" not in finder


def test_settings_entry_uses_exact_shopkey_not_seller_nickname_lookup():
    settings = read("src/Bot/AssistWindow/Widget/RightPanel.SettingsEntry.cs")
    assert "DeskSellerBindingRegistry.GetShopKey(desk)" in settings
    assert "QnAccountFinder.ResolveShopKeyForWindow(" in settings
    assert "DeskSellerBindingRegistry.BindResolvedSeller(" in settings
    assert '"settings-window-shopkey-identity", shopKey' in settings
    assert "ShopContextLocator.FindConnectedQnByShopKey(shopKey)" in settings
    assert "QN.FindExistingBySellerNick(seller)" not in settings
    assert "ShopKey/TargetId" in settings or "TargetId/ShopKey" in settings
