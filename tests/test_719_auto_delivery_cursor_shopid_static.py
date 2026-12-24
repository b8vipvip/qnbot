from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def test_auto_delivery_cursor_uses_shop_id_in_memory_and_keeps_legacy_json_name():
    source = (ROOT / "src/Bot/ChromeNs/AutoDeliveryOrderEventSeed.cs").read_text(encoding="utf-8-sig")
    assert '[JsonProperty("ShopKey")]' in source
    assert "public string ShopId { get; set; }" in source
    assert "[JsonIgnore]" in source
    assert "public string ShopKey { get { return ShopId; } set { ShopId = value; } }" in source
    assert "GetCursorLocked(string shopId, string seller)" in source
    assert "ResolveRuntimeByShopId(shopId)" in source
    assert "x.Snapshot.ShopId" in source
    assert "cursor.ShopId = shopId;" in source
    assert "ShopId = shopId," in source


def test_auto_delivery_cursor_keeps_fail_closed_unique_seller_migration():
    source = (ROOT / "src/Bot/ChromeNs/AutoDeliveryOrderEventSeed.cs").read_text(encoding="utf-8-sig")
    assert "ResolveRuntimeBySellerNick(seller)" in source
    assert "unique.ShopId, shopId" in source
    assert "false -> true begins exactly at now" in source
    assert "_cursorStateUnavailable" in source
