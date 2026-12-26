from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_reply_deduplication_fallback_and_workflow_guards_resolve_shop_id():
    source = read("src/Bot/ChromeNs/ReplyDeduplicationService.cs")
    assert source.count("ResolveRuntimeByShopId(shopKey)") == 3
    assert "string.Equals(shop.ShopId, shopKey, StringComparison.Ordinal)" in source
    assert "string.Equals(shop.ShopId, (shopKey ?? string.Empty).Trim(), StringComparison.Ordinal)" in source
    assert "using (ShopSettingsScope.Enter(shop))" in source
    assert "BuildBlockedResult(" in source


def test_message_processing_trace_resolves_requested_and_durable_shop_ids():
    source = read("src/Bot/ChromeNs/MessageProcessingTraceService.cs")
    assert "ResolveRuntimeByShopId(normalizedShopKey)" in source
    assert "ResolveRuntimeByShopId(row.ShopKey)" in source
    assert "string.Equals(shop.ShopId, normalizedShopKey, StringComparison.Ordinal)" in source
    assert "string.Equals(shop.ShopId, row.ShopKey, StringComparison.Ordinal)" in source
    assert "currentShop.ShopId" in source


def test_visual_image_knowledge_uses_shop_id_for_reads_and_writes():
    source = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    assert source.count("ResolveRuntimeByShopId(shopKey)") == 2
    assert "return Load(shop.ShopId, shop.SellerNick).Count > 0;" in source
    assert "string.Equals(shop.ShopId, shopKey, StringComparison.Ordinal)" in source
    assert "GetImageDirectory(ShopContext shop)" in source
