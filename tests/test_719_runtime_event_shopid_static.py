from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_runtime_event_flows_read_shop_context_through_canonical_shop_id():
    sources = (
        "src/Bot/ChromeNs/QN.RuntimeSafety.cs",
        "src/Bot/ChromeNs/QN.MessageRecovery.cs",
        "src/Bot/ChromeNs/BotActivityCoordinator.cs",
        "src/Bot/ChromeNs/DirectOrderEventBridge.cs",
        "src/Bot/ChromeNs/ManualVisualReplyLearningService.cs",
    )
    for path in sources:
        source = read(path)
        assert "shop.ShopKey" not in source, path
        assert "current.ShopKey" not in source, path

    runtime_safety = read(sources[0])
    activity = read(sources[2])
    manual_learning = read(sources[4])
    assert "ResolveRuntimeByShopId(shopKey)" in runtime_safety
    assert "ResolveRuntimeByShopId(snapshot.ShopKey)" in activity
    assert "FindConnectedQnByShopId(shopKey)" in activity
    assert "ResolveRuntimeByShopId(pending.ShopKey)" in manual_learning
