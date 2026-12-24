from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_panel_settings_can_resolve_authenticated_shopkey_during_focus_handoff():
    panel = read("src/Bot/AssistWindow/Widget/RightPanel.xaml.cs")
    resolver = panel.split("internal ShopContext ResolvePanelShopContext()", 1)[1].split(
        "internal void RefreshSwitches()", 1
    )[0]
    assert "DeskSellerBindingRegistry.GetShopId(desk)" in resolver
    assert "ShopContextLocator.ResolveRuntimeByShopId(boundShopId)" in resolver
    assert "DeskSellerBindingRegistry.IsMappedToDeskForReadOnlyUi(desk, boundShop)" in resolver
    assert "var seller = (DeskSellerBindingRegistry.GetSeller(desk) ?? string.Empty).Trim();" in resolver
    assert resolver.index("GetShopId(desk)") < resolver.index("GetSeller(desk)")
    assert "if (seller.Length == 0) return null;" not in resolver


def test_focus_handoff_resolution_does_not_weaken_native_send_authorization():
    panel = read("src/Bot/AssistWindow/Widget/RightPanel.xaml.cs")
    registry = read("src/Bot/Automation/ChatDeskNs/DeskSellerBindingRegistry.cs")
    resolver = panel.split("internal ShopContext ResolvePanelShopContext()", 1)[1].split(
        "internal void RefreshSwitches()", 1
    )[0]
    assert "IsMappedToDeskForReadOnlyUi" in resolver
    assert "IsSellerForDesk" not in resolver
    assert "internal static bool IsSellerForDeskByShopId" in registry
    send_gate = registry.split("internal static bool IsSellerForDeskByShopId(Desk desk, string seller, string shopId)", 1)[1].split(
        "internal static bool IsBoundToDeskForReadOnlyUi", 1
    )[0]
    assert "desk.IsForeground" in send_gate
    assert "GetSeller(desk)" in send_gate


def test_bot_switch_is_enabled_by_verified_shop_context_not_webview_focus():
    panel = read("src/Bot/AssistWindow/Widget/RightPanel.xaml.cs")
    refresh = panel.split("internal void RefreshSwitches()", 1)[1].split(
        "private void rectWiden_MouseLeftButtonDown", 1
    )[0]
    assert "cboxPanelBotEnabled.IsEnabled = shop != null;" in refresh
    assert "cboxPanelAuto.IsEnabled = shop != null && botEnabled;" in refresh
    assert "ShopSettingsScope.Enter(shop, false)" in refresh
    assert "Params.Robot.CanUseRobotReal" in refresh
