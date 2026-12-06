from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_raw_alias_observer_uses_exact_qn_shop_and_validates_message_endpoint():
    source = read("src/Bot/ChromeNs/BuyerIdentityAliasRuntimeBridge.cs")
    handler = source.split("private static void OnReceiveNewMessage", 1)[1].split(
        "private static void OnBuyerSwitched", 1
    )[0]

    assert "ShopContextLocator.ResolveRuntimeBySeller(qn)" in handler
    assert "using (ShopSettingsScope.Enter(shop))" in handler
    assert "DirectOrderIdentityResolver.IsMessageFromShop(message, shop)" in handler
    assert handler.index("DirectOrderIdentityResolver.IsMessageFromShop(message, shop)") < handler.index(
        "BuyerIdentityAliasService.ObserveMessage(shop.SellerNick, message)"
    )
    assert "ResolveRuntimeBySellerNick" not in handler


def test_buyer_switch_aliases_are_written_under_the_qn_owned_shopkey():
    source = read("src/Bot/ChromeNs/BuyerIdentityAliasRuntimeBridge.cs")
    buyer_switch = source.split("private static void OnBuyerSwitched", 1)[1].split(
        "private static void OnSellerSwitched", 1
    )[0]
    seller_switch = source.split("private static void OnSellerSwitched", 1)[1].split(
        "private static void ObserveConversation", 1
    )[0]
    observe = source.split("private static void ObserveConversation", 1)[1].split(
        "\n    }\n}", 1
    )[0]

    assert "sender as QN" in buyer_switch
    assert "sender as QN" in seller_switch
    assert "ShopContextLocator.ResolveRuntimeBySeller(qn)" in observe
    assert "using (ShopSettingsScope.Enter(shop))" in observe
    assert "buyer.TargetId" in observe
    assert "IdentityEquals(shop.SellerNick, seller.Nick)" in observe
