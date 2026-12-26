from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_knowledge_optimization_history_is_pinned_to_canonical_shop_id():
    source = read("src/Bot/Knowledge/KnowledgeCenterV2AiToolsUi.cs")
    assert "ResolveRuntimeByShopId(_shopKey)" in source
    assert "using (ShopSettingsScope.Enter(shop))" in source


def test_conversation_card_source_and_send_block_actions_keep_exact_shop_scope():
    source = read("src/Bot/AssistWindow/Widget/Robot/CtlConversation.xaml.cs")
    assert source.count("ResolveRuntimeByShopId(_shopKey)") == 2
    assert "ResolveRuntimeByShopKey(" not in source
    assert "using (ShopSettingsScope.Enter(shop))" in source


def test_reception_workflow_evidence_and_publish_require_exact_shop_id():
    source = read("src/Bot/ChromeNs/ReceptionWorkflowAgentService.cs")
    assert source.count("ResolveRuntimeByShopId(shopKey)") == 2
    assert "string.Equals(shop.ShopId, shopKey, StringComparison.Ordinal)" in source
    assert "using (ShopSettingsScope.Enter(shop))" in source
    assert "Seller/ShopKey不匹配，未发布" in source


def test_reception_workflow_runtime_state_is_shop_id_scoped_and_fail_closed():
    source = read("src/Bot/ChromeNs/ReceptionWorkflowRuntimeService.cs")
    method = source.split("private static ShopContext ResolveShop(", 1)[1].split("private static JObject EmptyDocument", 1)[0]
    assert "ResolveRuntimeByShopId(shopKey)" in method
    assert "string.Equals(shop.ShopId, shopKey, StringComparison.Ordinal)" in method
    assert "if (shopKey.Length == 0)" in method
