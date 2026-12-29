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
    assert "ShopIdToHwnd" in registry
    assert "ActiveSellerByHwnd" in registry
    assert "同一ShopId不能绑定两个Desk" in registry
    assert "同一Desk不能绑定两个seller" not in registry
    assert "Desk.Create(new QnChatWnd(seller, hwnd, pid))" not in registry
    assert "BindForegroundSeller" in registry
    assert "MarkActiveSeller" in registry
    assert "共享千牛窗口活动ShopId已切换" in registry
    assert "DeskSellerBindingRegistry.FindSellerDeskByShopId(seller, shopId)" in rpa
    assert "desks.Count == 1 && RuntimeShopCount() <= 1" in rpa
    assert "ActiveShopSessionRegistry.ValidateNativeSend(_qn" in rpa
    assert "DeskSellerBindingRegistry.IsSellerForDeskByShopId(desk, seller, shopId)" in rpa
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
    assert "尚未能唯一确认对应的店铺身份" in settings
    assert "稳定 TargetId/ShopId 身份映射" in settings
    assert "不能仅凭昵称猜测" in settings


def test_attached_bot_ui_accepts_only_its_proven_seller():
    robot = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MultiShopSession.cs")
    props = read("src/Bot/Directory.Build.props")
    assert "DeskSellerBindingRegistry.IsBoundToDeskForReadOnlyUi(" in robot
    assert "_desk, seller, shopKey)" in robot
    assert "AssistWindow\\WndAssist.MultiShopAttached.cs" in props
    assert "Automation\\ChatDeskNs\\DeskSellerBindingRegistry.cs" in props


def test_settings_resolve_active_shopkey_after_desk_registration_race():
    registry = read("src/Bot/Automation/ChatDeskNs/DeskSellerBindingRegistry.cs")

    assert "TryGetActiveSessionForDeskByShopId" in registry
    assert "ActiveShopSessionRegistry.GetActiveShopId()" in registry
    assert "ActiveShopSessionRegistry.GetActiveSessionId()" in registry
    assert "ShopContextLocator.FindConnectedQnByShopId(activeShopId, sessionId)" in registry
    assert "ActiveShopSessionRegistry.IsActive(qn)" in registry
    assert "IsAuthenticatedShop(activeSeller, activeShopId)" in registry
    assert "if (!string.IsNullOrWhiteSpace(ActiveShopSessionRegistry.GetActiveShopId()))" in registry

    # The active focused session may be elected after the HWND was first registered.
    # Read-only settings must resolve that exact session without requiring a second
    # foreground transition, while stale cached sellers must not override it.
    get_seller = registry.split("internal static string GetSeller(Desk desk)", 1)[1].split(
        "internal static string GetShopKey(Desk desk)", 1
    )[0]
    assert get_seller.index("TryGetActiveSessionForDeskByShopId") < get_seller.index("ActiveSellerByHwnd.TryGetValue")



def test_shopkey_probe_exposes_precise_fail_closed_reasons_without_raw_identity_values():
    coordinator = read("src/Bot/ChromeNs/MultiShopRuntimeSessionCoordinator.cs")
    probe = coordinator[
        coordinator.index("private static async Task ProbeActiveShopAsync"):
        coordinator.index("private static void Subscribe")
    ]

    for status in (
        "no_cdp_candidates",
        "cdp_unavailable",
        "cdp_session_missing",
        "empty_probe_result",
        "seller_identity_missing",
        "seller_identity_mismatch",
        "target_id_mismatch",
        "webview_not_foreground",
        "multiple_focused_candidates",
        "no_unique_focused_visible_webview",
        "activation_rejected",
        "probe_exception",
    ):
        assert status in probe

    assert "RuntimeAcceptanceDiagnosticRef" in probe
    assert "sellerRef=" in probe
    assert "sessionRef=" in probe
    assert "loginIdPresent" in probe
    assert "loginIdType" in probe
    assert "conversationIdPresent" in probe
    assert "documentReadyState" in probe
    assert "focusedVisibleCount=" in probe

    # Diagnostics may expose presence/state, never raw seller, ShopKey, or CDP session values.
    assert '", expected=" + expectedSeller' not in probe
    assert '", actual=" + seller' not in probe
    assert '", session=" + sessionId' not in probe


def test_shopkey_probe_diagnostics_do_not_weaken_foreground_or_identity_gates():
    coordinator = read("src/Bot/ChromeNs/MultiShopRuntimeSessionCoordinator.cs")
    probe = coordinator[
        coordinator.index("private static async Task ProbeActiveShopAsync"):
        coordinator.index("private static void Subscribe")
    ]
    registry = coordinator[
        coordinator.index("internal static bool ActivateFromFocusedWebView"):
        coordinator.index("internal static bool ActivateFromVerifiedConversationChange")
    ]

    assert ".Where(x => x.Visible && x.Focused)" in probe
    assert "ActivateFromFocusedWebView(" in probe
    assert "expectedTargetId.Length > 0" in registry
    assert "targetId.Length == 0" in registry
    assert "OwnsAuthoritativeSession(qn, sessionId" not in registry
    assert "document.hasFocus" in coordinator
    assert "FocusProofMaxAge = TimeSpan.FromSeconds(5)" in coordinator



def test_native_window_identity_prefers_targetid_and_never_collapses_same_nickname():
    finder = read("src/Bot/Automation/ChatDeskNs/Automators/QnAccountFinder.cs")
    target = finder.index("var targetMatches = qns")
    display = finder.index("var displayMatches = qns")
    nick = finder.index("var nickMatches = qns")
    process = finder.index("var processMatches = GetReceptionCandidateCount(pid) == 1")
    assert target < display < nick < process
    assert "ShopContextLocator.ResolveRuntimeBySeller(qn)" in finder
    assert ".GroupBy(qn => qn.Seller.Nick.Trim()" not in finder
    assert '"unresolved:" + candidate.Pid + ":" + candidate.Hwnd' in finder
    assert '"shop:" + candidate.ShopKey' in finder


def test_desk_scanner_and_settings_entry_keep_exact_shopkey_end_to_end():
    qn_window = read("src/Bot/Automation/ChatDeskNs/Automators/QnChatWnd.cs")
    scanner = read("src/Bot/ControllerNs/DeskScanner.cs")
    settings = read("src/Bot/AssistWindow/Widget/RightPanel.SettingsEntry.cs")
    finder = read("src/Bot/Automation/ChatDeskNs/Automators/QnAccountFinder.cs")
    assert "public readonly string ShopKey" in qn_window
    assert "new QnChatWnd(" in finder and "candidate.ShopKey" in finder
    assert '"native-window-shopkey-identity", chatWnd.ShopKey' in scanner
    assert "DeskSellerBindingRegistry.GetShopId(desk)" in settings
    assert "QN.FindExistingBySellerNick(seller)" not in settings
    assert "WndOption.MyShow(shopContext, Wnd)" in settings
    assert "WndOption.MyShow(seller, Wnd)" not in settings

def test_settings_entry_uses_exact_read_only_desk_scope_without_fabricating_focus_proof():
    settings = read("src/Bot/AssistWindow/Widget/RightPanel.SettingsEntry.cs")
    assert "ShopContextLocator.ResolveRuntimeByShopId(shopId)" in settings
    assert "DeskSellerBindingRegistry.IsMappedToDeskForReadOnlyUi(desk, shopContext)" in settings
    assert "WndOption.MyShow(shopContext, Wnd)" in settings
    assert "ActivateFromFocusedWebView(" not in settings
    assert "ActiveShopSessionRegistry.ReassertCurrent(" not in settings
    assert "settings-visible-desk" not in settings
    assert "伪造活动 WebView 焦点" in settings
    assert "settings_scope_desk_mapping_missing" in settings

def test_read_only_settings_mapping_requires_authenticated_exact_shopkey_and_same_hwnd():
    registry = read("src/Bot/Automation/ChatDeskNs/DeskSellerBindingRegistry.cs")
    method = registry.split(
        "internal static bool IsMappedToDeskForReadOnlyUi(Desk desk, ShopContext shop)",
        1,
    )[1].split("internal static bool IsSellerForDesk", 1)[0]
    assert "desk == null || !desk.IsAlive || desk.Hwnd == null" in method
    assert "string.IsNullOrWhiteSpace(shop.ShopId)" in method
    assert "IsAuthenticatedShop(shop.SellerNick, shop.ShopId)" in method
    assert "ShopIdToHwnd.TryGetValue(shop.ShopId, out mappedHwnd)" in method
    assert "mappedHwnd == desk.Hwnd.Handle" in method


def test_active_shop_identity_probe_runs_on_each_qn_physical_cdp_page():
    cdp = read("src/Bot/ChromeNs/CDPClient.cs")
    coordinator = read("src/Bot/ChromeNs/MultiShopRuntimeSessionCoordinator.cs")
    method = cdp.split(
        "internal Task<string> EvaluatePhysicalPageIdentityExpressionAsync",
        1,
    )[1].split("internal Task<string> EvaluateExpressionAsync", 1)[0]
    probe = coordinator.split(
        "private static async Task<ActiveShopProbe> ProbeOneAsync",
        1,
    )[1].split("private static void LogProbeDiagnostic", 1)[0]

    assert "allowRetiredIdentityRead: true" in method
    assert "SendExecuteAndWaitCoreAsync(" in method
    assert "failFastWhenGateBusy: true" in method
    assert "ResolvePreferredRuntimeClient" not in method
    assert "EvaluatePhysicalPageIdentityExpressionAsync(expression, \"ActiveShopWebViewProbe\")" in probe
    assert "seller_identity_mismatch" in probe
    assert "target_id_mismatch" in probe
    assert "ActivateFromFocusedWebView" not in probe


def test_physical_page_identity_probe_is_read_only_and_does_not_weaken_send_gate():
    cdp = read("src/Bot/ChromeNs/CDPClient.cs")
    coordinator = read("src/Bot/ChromeNs/MultiShopRuntimeSessionCoordinator.cs")
    method = cdp.split(
        "internal Task<string> EvaluatePhysicalPageIdentityExpressionAsync",
        1,
    )[1].split("internal Task<string> EvaluateExpressionAsync", 1)[0]
    validate = coordinator.split(
        "internal static bool ValidateNativeSend(QN qn, string expectedBuyer, out string reason)",
        1,
    )[1].split("internal static void ReassertCurrent", 1)[0]

    assert "EvaluateExpressionAsync" not in method
    assert "allowRetiredIdentityRead: true" in method
    assert "OwnsAuthoritativeSession(qn, shopId, sessionId)" in validate
    assert "HasFreshFocusProofLocked()" in validate
    assert "foregroundDeskProvesSeller" in validate
