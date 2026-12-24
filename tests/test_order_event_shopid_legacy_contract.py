from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
ORDER = ROOT / "src/Bot/ChromeNs/OrderEventHub.cs"
CURSOR = ROOT / "src/Bot/ChromeNs/AutoDeliveryOrderEventSeed.cs"


def test_durable_order_snapshots_expose_shop_id_without_changing_json_schema():
    text = ORDER.read_text(encoding="utf-8")
    assert "public string ShopKey { get; set; }" in text
    assert "[JsonIgnore]\n        public string ShopId { get { return ShopKey; } set { ShopKey = value; } }" in text
    assert "snapshot.ShopKey = shop.ShopKey;" in text
    assert 'error = "ambient_shop_scope_mismatch"' in text


def test_auto_delivery_cursor_preserves_historical_identity_field():
    text = CURSOR.read_text(encoding="utf-8")
    assert "public string ShopKey { get; set; }" in text
    assert "[JsonIgnore]\n            public string ShopId { get { return ShopKey; } set { ShopKey = value; } }" in text
    assert "ResolveRuntimeBySellerNick(seller)" in text
    assert "legacy.ShopKey = shopKey;" in text
