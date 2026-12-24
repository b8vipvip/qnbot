from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def test_readonly_settings_entry_uses_exact_shop_context_and_native_desk_mapping():
    source = (ROOT / "src" / "Bot" / "AssistWindow" / "Widget" / "RightPanel.SettingsEntry.cs").read_text(encoding="utf-8-sig")
    registry = (ROOT / "src" / "Bot" / "Automation" / "ChatDeskNs" / "DeskSellerBindingRegistry.cs").read_text(encoding="utf-8-sig")

    assert "QnAccountFinder.ResolveShopIdForWindow(" in source
    assert "ShopContextLocator.ResolveRuntimeByShopId(shopId)" in source
    assert "DeskSellerBindingRegistry.BindResolvedSeller(" in source
    assert "DeskSellerBindingRegistry.IsMappedToDeskForReadOnlyUi(desk, shopContext)" in source
    assert "WndOption.MyShow(shopContext, Wnd)" in source

    # Read-only settings can use a durable exact ShopId->HWND binding while the
    # focused WebView/CDP probe is temporarily unavailable. This must not alter
    # active-session arbitration or weaken native send checks.
    readonly = registry.split("internal static bool IsMappedToDeskForReadOnlyUi", 1)[1].split(
        "internal static bool IsSellerForDesk", 1
    )[0]
    assert "IsAuthenticatedShop(shop.SellerNick, shop.ShopId)" in readonly
    assert "ShopIdToHwnd.TryGetValue(shop.ShopId, out mappedHwnd)" in readonly
    assert "mappedHwnd == desk.Hwnd.Handle" in readonly
    assert "desk.IsForeground" not in readonly
    assert "ActiveShopSessionRegistry" not in readonly

    native_send = (ROOT / "src" / "Bot" / "ChromeNs" / "QNRpa.MultiShopDeskBinding.cs").read_text(encoding="utf-8-sig")
    assert "ValidateNativeSend(_qn" in native_send
    assert "IsSellerForDeskByShopId(desk, seller, shopId)" in native_send
