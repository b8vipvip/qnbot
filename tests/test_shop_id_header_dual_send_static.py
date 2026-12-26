from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def test_windows_runtime_callers_send_canonical_and_legacy_shop_scope_headers():
    sources = [
        "src/Bot/ChromeNs/MyOpenAI.cs",
        "src/Bot/ChromeNs/WeComAppBridgeClient.cs",
        "src/Bot/ShopScope/ShopTokenBindingService.cs",
        "src/Bot/ChromeNs/BotWebBotEnabledSyncService.cs",
        "src/Bot/Knowledge/StoreRuleCloudSyncService.cs",
        "src/Bot/ChromeNs/HandoffPolicyLegacyMigrationService.cs",
        "src/Bot/Options/CtlRobotOptions.ControlPlane.cs",
        "src/Bot/ChromeNs/BotWebConsoleSyncService.cs",
        "src/Bot/ShopScope/ShopApiDiagnosticsService.cs",
        "src/Bot/ChromeNs/RechargeStatusAutoQueryService.cs",
        "src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs",
        "src/Bot/ChromeNs/MessageProcessingTraceService.cs",
        "src/Bot/Knowledge/ClientDataCloudBackupService.cs",
        "src/Bot/Options/CtlRobotOptions.ApiManagement.cs",
        "src/Bot/ChromeNs/BotWebAutoReplyRulesSyncService.cs",
        "src/Bot/ChromeNs/BotWebAiModelSettingsSyncService.cs",
        "src/Bot/ChromeNs/ManualRechargeAssistantService.cs",
        "src/Bot/ChromeNs/ConditionalBusinessAdviceService.cs",
    ]
    for relative in sources:
        source = (ROOT / relative).read_text(encoding="utf-8")
        if '"X-Shop-Key"' in source:
            assert '"X-Shop-Id"' in source, relative
            assert '"X-Shop-Key"' in source, relative


def test_server_parser_rejects_conflicting_canonical_and_legacy_shop_headers():
    source = (ROOT / "services/api-control-plane/bot_shop_authorization.py").read_text(encoding="utf-8")
    assert 'request.headers.get("x-shop-id")' in source
    assert 'request.headers.get("x-shop-key")' in source
    assert "canonical != legacy" in source


def test_web_console_and_knowledge_v2_cloud_requests_use_canonical_shop_id_headers():
    web = (ROOT / "src/Bot/ChromeNs/BotWebConsoleSyncService.cs").read_text(encoding="utf-8")
    knowledge = (ROOT / "src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs").read_text(encoding="utf-8")
    for header in ("X-Shop-Id", "X-Shop-Key"):
        assert f'request.Headers.TryAddWithoutValidation("{header}", state.Shop.ShopId)' in web
        assert f'request.Headers.TryAddWithoutValidation("{header}", shop.ShopId)' in knowledge
        assert f'request.Headers.TryAddWithoutValidation("{header}", state.Shop.ShopKey)' not in web
        assert f'request.Headers.TryAddWithoutValidation("{header}", shop.ShopKey)' not in knowledge
    transfer = web[
        web.index("private static async Task<HttpResponseMessage> SendImageTransferRequestAsync"):
        web.index("private static async Task UploadImageKnowledgeChunkedAsync")
    ]
    assert "state.Shop.ShopId" in transfer
    assert "ShopId 与当前店铺上下文不一致" in transfer
    assert 'request.Headers.TryAddWithoutValidation("X-Shop-Key", state.Shop.ShopId)' in transfer
