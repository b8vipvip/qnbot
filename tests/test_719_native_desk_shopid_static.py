from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_native_desk_registry_uses_shop_id_for_internal_maps_and_resolution():
    source = read("src/Bot/Automation/ChatDeskNs/DeskSellerBindingRegistry.cs")
    for token in (
        "ShopIdToHwnd",
        "ActiveShopIdByHwnd",
        "ResolveUniqueShopId",
        "TryGetActiveSessionForDeskByShopId",
        "FindSellerDeskByShopId",
        "IsSellerForDeskByShopId",
        "BindResolvedSellerByShopId",
        "ShopContextLocator.ResolveRuntimeByShopId(shopId)",
        "ShopContextLocator.FindConnectedQnByShopId(activeShopId, sessionId)",
        "ActiveShopSessionRegistry.GetActiveShopId()",
    ):
        assert token in source
    assert "shop.ShopKey" not in source
    assert "ResolveRuntimeByShopKey" not in source


def test_native_desk_legacy_method_names_are_only_shop_id_compatibility_wrappers():
    source = read("src/Bot/Automation/ChatDeskNs/DeskSellerBindingRegistry.cs")
    assert "FindSellerDesk(string seller, string shopKey)" in source
    assert "return FindSellerDeskByShopId(seller, shopKey);" in source
    assert "GetShopKey(Desk desk)" in source
    assert "return GetShopId(desk);" in source
    assert "ResolveMappedShopKeyForReadOnlyUi(Desk desk)" in source
    assert "return ResolveMappedShopIdForReadOnlyUi(desk);" in source
    assert "IsSellerForDesk(Desk desk, string seller, string shopKey)" in source
    assert "return IsSellerForDeskByShopId(desk, seller, shopKey);" in source
    assert "BindResolvedSeller(\n            Desk desk, string seller, string evidence, string shopKey" in source
    assert "return BindResolvedSellerByShopId(desk, seller, evidence, shopKey, allowRebind);" in source


def test_multi_shop_rpa_and_coordinator_use_canonical_shop_id():
    rpa = read("src/Bot/ChromeNs/QNRpa.MultiShopDeskBinding.cs")
    coordinator = read("src/Bot/ChromeNs/MultiShopRuntimeSessionCoordinator.cs")
    assert "_sellerDeskBoundShopId" in rpa
    assert "ResolveShopId()" in rpa
    assert "DeskSellerBindingRegistry.FindSellerDeskByShopId(seller, shopId)" in rpa
    assert "DeskSellerBindingRegistry.BindResolvedSellerByShopId(" in rpa
    assert "DeskSellerBindingRegistry.IsSellerForDeskByShopId(" in rpa
    assert "ResolveRuntimeBySeller(_qn).ShopId" in rpa
    assert "_sellerDeskBoundShopKey" not in rpa
    assert "ResolveShopKey()" in rpa
    assert "return ResolveShopId();" in rpa
    ensure = coordinator.split("internal static bool EnsureShopBinding(ShopContext shop)", 1)[1].split(
        "private static void Refresh()", 1
    )[0]
    assert "shop.ShopId" in ensure
    assert "FindConnectedQnByShopId(shop.ShopId)" in ensure
