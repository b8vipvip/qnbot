from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def test_knowledge_center_window_exposes_shop_id_as_canonical_scope():
    source = (ROOT / "src/Bot/Knowledge/KnowledgeCenterWindow.cs").read_text(encoding="utf-8-sig")
    assert "internal string RequestedShopId { get; set; }" in source
    assert "get { return RequestedShopId; }" in source
    assert "set { RequestedShopId = value; }" in source
    assert "ShowForSellerByShopId(" in source
    assert "ShopContextLocator.ResolveRuntimeByShopId(shopId)" in source
    assert "RequestedShopId = shop.ShopId" in source
    assert "KnowledgeCenterV2Context.ResolveShopId(window, seller)" in source
    assert "ShopContextLocator.ResolveRuntimeByShopId(shopId)" in source
    assert "ShowManagerAndLocateByShopId(" in source
    assert "RequestedShopKey = shop.ShopKey" not in source
    assert "ResolveRuntimeByShopKey(shopKey)" not in source


def test_knowledge_center_window_legacy_entrypoints_forward_the_same_shop_id():
    source = (ROOT / "src/Bot/Knowledge/KnowledgeCenterWindow.cs").read_text(encoding="utf-8-sig")
    assert "internal string RequestedShopKey" in source
    assert "internal static KnowledgeCenterWindow ShowForSeller(" in source
    assert "return ShowForSellerByShopId(owner, seller, shopKey);" in source
    assert "public static void ShowManagerAndLocate(" in source
    assert "ShowManagerAndLocateByShopId(owner, seller, buyer, question, answer, shopKey);" in source
