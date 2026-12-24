from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_runtime_shop_context_consumers_use_canonical_shop_id_properties():
    paths = (
        "src/Bot/ShopScope/ShopScopedRuntimeBridge.cs",
        "src/Bot/ChromeNs/BotWebAutoReplyRulesSyncService.cs",
        "src/Bot/ChromeNs/RecentVisualContextService.cs",
        "src/Bot/ChromeNs/VisionOcrPriorityService.cs",
        "src/Bot/ChromeNs/LocalOcrService.cs",
        "src/Bot/ShopScope/ShopScopedParamBridge.cs",
    )
    for path in paths:
        source = read(path)
        assert ".ShopKey" not in source, path
        assert "ResolveRuntimeByShopKey(" not in source, path
        assert ".ShopId" in source, path
