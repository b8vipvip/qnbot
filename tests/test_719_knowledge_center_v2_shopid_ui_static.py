from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_knowledge_center_v2_context_exposes_canonical_shop_id_helpers():
    source = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    assert "RequireExactShopId(string seller, string shopId)" in source
    assert "ResolveRuntimeByShopId(shopId)" in source
    assert "string.Equals(shop.ShopId, shopId, StringComparison.Ordinal)" in source
    assert "ResolveShopId(Window owner, string seller)" in source
    assert "return attached.ShopId;" in source
    assert "ShopIdentityResolver.Resolve(current.Seller).ShopId" in source
    assert "ResolveRuntimeBySellerNick(seller).ShopId" in source
    # Historical aliases remain explicitly source-compatible.
    assert "RequireExactShop(string seller, string shopKey)" in source
    assert "return RequireExactShopId(seller, shopKey);" in source
    assert "ResolveShopKey(Window owner, string seller)" in source
    assert "return ResolveShopId(owner, seller);" in source


def test_knowledge_center_v2_pages_keep_private_scope_as_shop_id():
    files = (
        "src/Bot/Knowledge/KnowledgeCenterV2QualityUi.cs",
        "src/Bot/Knowledge/KnowledgeCenterV2RevisionUi.cs",
        "src/Bot/Knowledge/KnowledgeCenterV2OperationsPages.cs",
        "src/Bot/Knowledge/KnowledgeV2SandboxConversation.cs",
        "src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs",
    )
    for path in files:
        source = read(path)
        assert "_shopId" in source, path
        assert "_shopKey" not in source, path
        assert "ResolveRuntimeByShopKey(_shopId)" not in source, path
        assert "shop.ShopKey" not in source, path


def test_knowledge_center_v2_preserves_historical_package_wire_fields():
    operations = read("src/Bot/Knowledge/KnowledgeCenterV2OperationsPages.cs")
    assert "public string SourceShopKey { get; set; }" in operations
    assert "ShopKey = _shopId" in operations
    assert "SourceShopKey = _shopId" in operations
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert "按ShopKey共享" in records or "按ShopId共享" in records
