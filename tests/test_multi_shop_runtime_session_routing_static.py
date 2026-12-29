from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_scanner_discovers_every_qianniu_window_and_tracks_by_hwnd():
    finder = read("src/Bot/Automation/ChatDeskNs/Automators/QnAccountFinder.cs")
    scanner = read("src/Bot/ControllerNs/DeskScanner.cs")

    assert "GetOpenChatWnds()" in finder
    assert "HashSet<int>" in finder
    assert '"Qt5152QWindowIcon",\n                        null,' in finder
    assert "Desk.FindExistingByHwnd(chatWnd.Hwnd)" in scanner
    assert "foreach (var chatWnd in opened)" in scanner
    assert "foreach (var desk in Desk.Snapshot().ToList())" in scanner
    assert "Desk.Inst.ProcessId" not in scanner
    assert "GetOpenedSingleChatWnd" not in scanner


def test_desk_registry_resolves_scope_and_never_routes_instance_ui_through_last_desk():
    desk = read("src/Bot/Automation/ChatDeskNs/Desk.cs")
    binding = read("src/Bot/Automation/ChatDeskNs/DeskSellerBindingRegistry.cs")

    assert "ConcurrentDictionary<int, Desk> DesksByHwnd" in desk
    assert "FindExistingBySellerNick" in desk
    assert "FindExistingByHwnd" in desk
    assert "ShopSettingsScope.Current" in desk
    assert "QN.CurQN" in desk
    assert "DesksByHwnd[Hwnd.Handle] = this" in desk
    assert "DesksByHwnd.TryRemove" in desk
    assert "ShopIdToHwnd" in binding and "ActiveSellerByHwnd" in binding
    assert "MarkActiveSeller" in binding

    change_area = desk[desk.index("public void ChangeBuyer"):desk.index("public void SetActiveQn")]
    assert "inst.AssistWindow" not in change_area
    assert "var assist = AssistWindow" in change_area


def test_rpa_requires_active_seller_on_shared_native_window_in_multi_shop():
    binding = read("src/Bot/ChromeNs/QNRpa.MultiShopDeskBinding.cs")
    scope = read("src/Bot/ShopScope/ShopSettingsScope.cs")
    coordinator = read("src/Bot/ChromeNs/MultiShopRuntimeSessionCoordinator.cs")

    assert "DeskSellerBindingRegistry.FindSellerDeskByShopId(seller, shopId)" in binding
    assert "FlaUI.Core.Application.Attach(desk.ProcessId)" in binding
    assert "desks.Count == 1 && RuntimeShopCount() <= 1" in binding
    assert "DeskSellerBindingRegistry.IsSellerForDeskByShopId(desk, seller, shopId)" in binding
    assert "当前可见千牛输入框不属于目标seller" in binding
    assert "禁止跨客服写入/发送" in binding
    assert "MultiShopRuntimeSessionCoordinator.EnsureShopBinding(shop)" in scope
    assert "EvRecieveNewMessage += Qn_EvRecieveNewMessage" in coordinator
    assert "EnsureSellerDeskBinding(force)" in coordinator


def test_response_progress_cards_use_the_exact_shopkey_inside_the_dispatcher():
    tracker = read("src/Bot/ChromeNs/ResponseProgressTracker.cs")
    desk = read("src/Bot/Automation/ChatDeskNs/Desk.cs")
    robot = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.xaml.cs")

    observe = tracker.split("public static CtlConversation ObserveQuestion(", 1)[1].split(
        "public static void MarkContextualContinuationMerged(", 1
    )[0]
    assert "ScopeKey(seller, shopKey)" in observe
    assert "DeskSellerBindingRegistry.FindSellerDesk(seller, expectedShopKey)" in observe
    assert "ResolveRuntimeByShopId(expectedShopKey)" in observe
    assert "sellerDesk.AddConversationForShop(" in observe
    assert "FindExistingBySellerNick" not in observe
    assert "Desk.Inst" not in observe

    dispatch = desk.split("private CtlConversation AddConversationCore(", 1)[1].split(
        "public void SetActiveQn()", 1
    )[0]
    assert dispatch.index("DispatcherEx.xInvoke") < dispatch.index("IsBoundToDeskForReadOnlyUi(this, seller, shop.ShopKey)")
    assert dispatch.index("IsBoundToDeskForReadOnlyUi(this, seller, shop.ShopKey)") < dispatch.index("ShopSettingsScope.Enter(shop, false)")
    assert dispatch.index("ShopSettingsScope.Enter(shop, false)") < dispatch.index("CtlRobot.AddConversation(")
    assert "var scopedShop = ShopSettingsScope.Current;" in robot


def test_each_attached_robot_is_resynchronized_from_its_active_qn():
    session = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MultiShopSession.cs")
    coordinator = read("src/Bot/ChromeNs/MultiShopRuntimeSessionCoordinator.cs")

    assert "DeskSellerBindingRegistry.IsBoundToDeskForReadOnlyUi(" in session
    assert "_desk, seller, shopKey)" in session
    assert "ReferenceEquals(_preQN, qn)" in session
    assert "_preQN = qn" in session
    assert "RefreshConversations();" in session
    assert "robot.SynchronizeSellerSession(qn)" in coordinator
    assert "DeskSellerBindingRegistry.FindSellerDeskByShopId(seller, shopId)" in coordinator


def test_new_multi_shop_sources_are_in_wpf_compile_graph():
    props = read("src/Bot/Directory.Build.props")
    for name in (
        "Automation\\ChatDeskNs\\DeskSellerBindingRegistry.cs",
        "ChromeNs\\MultiShopRuntimeSessionCoordinator.cs",
        "ChromeNs\\QNRpa.MultiShopDeskBinding.cs",
        "AssistWindow\\Widget\\Robot\\CtlRobot.MultiShopSession.cs",
    ):
        assert name in props

def test_background_buyer_liveness_probe_uses_exact_shop_scoped_desk_and_aliases():
    monitor = read("src/Bot/ChromeNs/QnRuntimeSafetyMonitor.cs")
    schedule = monitor[
        monitor.index("private static void ScheduleConversationProbe"):
        monitor.index("private static bool RejectNonBuyerProbe")
    ]
    desk_lookup = monitor[
        monitor.index("private static bool HasVerifiedReceptionDesk"):
        monitor.index("private static void RecordNoActiveChat")
    ]

    assert "ShopContextLocator.ResolveRuntimeBySeller(qn)" in schedule
    assert "HasVerifiedReceptionDesk(seller, shop.ShopId)" in schedule
    assert "ProbeCurrentConversationAsync(qn, shop.ShopId, sourceClient, sourceSessionId)" in schedule
    assert "FindSellerDesk(seller, shopKey)" in desk_lookup
    assert "ShopSettingsScope.Enter(shop, false)" in schedule
    assert "AreSameBuyer(seller, currentNick, firstNick)" in schedule
    assert "BuyerIdentityAliasService.ResolveInternalNick(seller, secondNick)" in schedule
    assert "FindSellerDesk(seller)" not in monitor
    assert "HasVerifiedReceptionDesk(seller)" not in monitor

def test_business_inbound_history_recovery_is_scoped_and_revalidates_source_session():
    source = read("src/Bot/ChromeNs/BusinessInboundLivenessRecoveryBridge.cs")
    method = source[
        source.index("internal async Task ProbeActiveConversationForMissedInboundAsync"):
        source.index("\n    }\n}", source.index("internal async Task ProbeActiveConversationForMissedInboundAsync"))
    ]

    assert "ShopContextLocator.ResolveRuntimeBySeller(this)" in method
    assert "ShopSettingsScope.Enter(shop, false)" in method
    assert "server.IsAuthoritativeShopSession(shop.ShopKey, client.SessionId)" in method
    assert method.count("ReferenceEquals(CDP, client)") >= 4
    assert "BuyerIdentityAliasService.ResolveInternalNick(seller, current.Nick)" in method
    assert "BuyerIdentityAliasService.AreEquivalent(seller, cachedBuyer, buyer)" in method
    assert "client.InvokeOpportunisticRawAsync(\"im.singlemsg.GetRemoteHisMsg\"" in method


def test_native_window_shop_identity_resolution_uses_canonical_shop_id_api():
    scanner = read("src/Bot/ControllerNs/DeskScanner.cs")
    assert "ResolveRuntimeByShopId(chatWnd.ShopKey)" in scanner
    assert "ResolveRuntimeByShopKey(" not in scanner


def test_shopkey_named_locator_methods_remain_compatibility_wrappers():
    locator = read("src/Bot/ShopScope/ShopContextLocator.cs")
    resolve = locator.split("public static ShopContext ResolveRuntimeByShopKey(", 1)[1].split("\n        }", 1)[0]
    connected = locator.split("public static QN FindConnectedQnByShopKey(", 1)[1].split("\n        }", 1)[0]
    assert "return ResolveRuntimeByShopId(shopKey);" in resolve
    assert "return FindConnectedQnByShopId(shopId, sessionId);" in connected
