from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_order_reply_plans_resolve_and_compare_canonical_shop_id():
    source = read("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    assert "ResolveRuntimeByShopId(shopKey)" in source
    assert "FindConnectedQnByShopId(shopKey)" in source
    assert "shopKey = shop.ShopId;" in source
    assert "string.Equals(shop.ShopId, plan.ShopKey, StringComparison.Ordinal)" in source
    assert "ShopSettingsScope.Current.ShopId, shop.ShopId" in source


# Serialized ShopKey names are retained for compatibility; runtime ownership is ShopId.
def test_ai_unavailable_fallback_cooldown_state_is_partitioned_by_shop_id():
    source = read("src/Bot/ChromeNs/AiUnavailableFallbackThrottleService.cs")
    assert "ResolveRuntimeByShopId(shopKey)" in source
    assert "string.Equals(shop.ShopId, (shopKey ?? string.Empty).Trim(), StringComparison.Ordinal)" in source
    assert "TryLoad(path, shop.ShopId, out state)" in source
    assert "TrySave(path, shop.ShopId, state, out saveError)" in source
    assert "ShopKey = shop.ShopId" in source


def test_conversation_history_range_read_rejects_nonmatching_shop_id():
    source = read("src/Bot/ChromeNs/BotConversationHistoryStore.cs")
    method = source.split("public static bool TryLoadRangeComplete(", 1)[1]
    assert "ResolveRuntimeByShopId(shopKey)" in method
    assert "shop == null || !string.Equals(shop.ShopId, shopKey, StringComparison.Ordinal)" in method
    assert "using (ShopSettingsScope.Enter(shop))" in method
