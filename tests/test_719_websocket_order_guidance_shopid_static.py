from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_order_guidance_ledger_resolves_and_returns_canonical_shop_id():
    source = read("src/Bot/ChromeNs/OrderGuidanceDeliveryGuard.cs")
    method = source.split("private static string ResolveShopKey(", 1)[1].split(
        "private static bool Same(", 1
    )[0]
    assert "ResolveRuntimeByShopId(requestedShopKey)" in method
    assert "string.IsNullOrWhiteSpace(shop.ShopId)" in method
    assert "current.ShopId, shop.ShopId" in method
    assert "return shop.ShopId;" in method


def test_websocket_recovery_and_page_lifecycle_use_shop_id_owner_lookup():
    server = read("src/Bot/ChromeNs/MyWebSocketServer.cs")
    lifecycle = read("src/Bot/ChromeNs/WebSocketPageLifecycleGuard.cs")
    assert "FindConnectedQnByShopId(" in server
    assert "FindConnectedQnByShopKey(" not in server
    assert "FindConnectedQnByShopId(shopKey)" in lifecycle
    assert "FindConnectedQnByShopKey(" not in lifecycle


def test_duplicate_inbound_recovery_uses_shop_id_to_choose_authoritative_target():
    source = read("src/Bot/ChromeNs/DuplicateCdpInboundRecoveryBridge.cs")
    assert "FindConnectedQnByShopId(shopKey)" in source
    assert "server.IsAuthoritativeShopSession(shopKey, target.SessionId)" in source
    assert "FindExistingBySellerNick" not in source
