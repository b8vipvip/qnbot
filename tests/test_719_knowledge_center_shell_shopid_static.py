from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def test_knowledge_center_v2_shell_routes_all_internal_tenant_scope_by_shop_id():
    source = (ROOT / "src/Bot/Knowledge/KnowledgeCenterV2Ui.cs").read_text(encoding="utf-8-sig")
    shell = source.split("internal sealed class KnowledgeCenterV2Shell", 1)[1].split(
        "internal static class KnowledgeCenterV2Context", 1
    )[0]
    context = source.split("internal static class KnowledgeCenterV2Context", 1)[1].split(
        "internal static class KnowledgeV2ControlStyle", 1
    )[0]

    assert "private readonly string _shopId;" in shell
    assert "KnowledgeCenterV2Context.ResolveShopId(owner, _seller)" in shell
    assert "ShopContextLocator.ResolveRuntimeByShopId(_shopId)" in shell
    assert "shop.ShopId, _shopId" in shell
    assert "ShopId" in shell
    assert "ResolveRuntimeByShopKey(" not in shell
    assert "GetActiveShopKey()" not in shell
    assert "shop.ShopKey" not in shell
    assert "_shopKey" not in shell

    assert "RequireExactShopId(string seller, string shopId)" in context
    assert "ShopContextLocator.ResolveRuntimeByShopId(shopId)" in context
    assert "ShopContextLocator.FindConnectedQnByShopId(attached.ShopId)" in context
    assert "public static string ResolveShopId(Window owner, string seller)" in context
    # Explicit compatibility surfaces remain until older windows are retired.
    assert "knowledgeWindow.RequestedShopKey" in context
    assert "RequireExactShop(string seller, string shopKey)" in context
    assert "return RequireExactShopId(seller, shopKey);" in context
    assert "public static string ResolveShopKey(Window owner, string seller)" in context
    assert "return ResolveShopId(owner, seller);" in context
