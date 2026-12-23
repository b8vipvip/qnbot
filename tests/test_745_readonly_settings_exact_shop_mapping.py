from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_readonly_settings_can_resolve_exact_authenticated_shop_mapping_during_cdp_probe_gap():
    registry = read("src/Bot/Automation/ChatDeskNs/DeskSellerBindingRegistry.cs")
    settings = read("src/Bot/AssistWindow/Widget/RightPanel.SettingsEntry.cs")
    resolver = registry.split(
        "internal static string ResolveMappedShopKeyForReadOnlyUi",
        1,
    )[1].split(
        "internal static bool IsMappedToDeskForReadOnlyUi",
        1,
    )[0]

    assert "ShopToHwnd.TryGetValue" in resolver
    assert "mappedHwnd == desk.Hwnd.Handle" in resolver
    assert "IsAuthenticatedShopForReadOnlyDesk" in resolver
    assert "ResolveRuntimeByShopKey(shopKey)" in resolver
    assert "ResolveMappedShopKeyForReadOnlyUi(desk)" in settings
    assert "seller nickname" in resolver.lower() or "seller nickname" in registry.lower()


def test_readonly_settings_resolution_does_not_change_native_send_gate():
    registry = read("src/Bot/Automation/ChatDeskNs/DeskSellerBindingRegistry.cs")
    settings = read("src/Bot/AssistWindow/Widget/RightPanel.SettingsEntry.cs")
    assert "IsSellerForDesk" in registry
    assert "ValidateNativeSend" not in settings
    assert "WndOption.MyShow(shopContext, Wnd)" in settings
    assert "ResolveMappedShopKeyForReadOnlyUi(desk)" in settings
