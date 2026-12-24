from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_bidirectional_configuration_modules_follow_the_consistency_standard():
    standard = read("docs/CONFIG_SYNC_CONSISTENCY_STANDARD.md")

    ai_server = read("services/api-control-plane/bot_web_ai_model_settings.py")
    ai_client = read("src/Bot/ChromeNs/BotWebAiModelSettingsSyncService.cs")
    endpoint_store = read("src/Bot/Options/CtlRobotOptions.xaml.cs")
    ai_web = read("services/api-control-plane/static/bot-web-ai-model-settings.js")
    assert "def _reconcile_desired(" in ai_server
    assert "conflicts_json" in ai_server
    assert 'conn.execute("BEGIN IMMEDIATE")' in ai_server
    assert "bot_shop_authorization.request_shop_id(request)" in ai_server
    assert "_require_shop_scope(conn, client_id, shop_id)" in ai_server
    assert 'request.Headers.TryAddWithoutValidation("X-Shop-Key", state.Shop.ShopKey)' in ai_client
    assert 'ApplyDesiredSettings(desired, payload["current_settings"] as JObject)' in ai_client
    assert "WasUnchanged(live, sent," in ai_client
    assert "UpdateEndpoints(Func<List<AiEndpointConfig>, bool> update)" in endpoint_store
    assert "JSON.stringify(conflicts, null, 2)" in ai_web

    store_server = read("services/api-control-plane/store_rule_sync.py")
    store_client = read("src/Bot/Knowledge/StoreRuleCloudSyncService.cs")
    assert "windows_profile_json" in store_server
    assert "def _merge_rule_profiles(" in store_server
    assert "conflicts_json" in store_server
    assert "expected_revision: int" in store_server
    assert 'conn.execute("BEGIN IMMEDIATE")' in store_server
    assert "bot_shop_authorization.request_shop_id(request)" in store_server
    assert "_require_shop_scope(conn, client_id, shop_id)" in store_server
    assert "latestLocalHash" in store_client
    assert "跳过旧响应" in store_client
    assert 'request.Headers.TryAddWithoutValidation("X-Shop-Id", shop.ShopId)' in store_client
    assert 'request.Headers.TryAddWithoutValidation("X-Shop-Key", shop.ShopId)' in store_client
    assert "shop.ShopKey" not in store_client

    auto_server = read("services/api-control-plane/bot_web_auto_reply_rules.py")
    auto_client = read("src/Bot/ChromeNs/BotWebAutoReplyRulesSyncService.cs")
    auto_web = read("services/api-control-plane/static/bot-web-auto-reply-rules.js")
    assert "previous_current" in auto_server
    assert "def _append_conflicts(" in auto_server
    assert "conflicts_json" in auto_server
    assert "expected_revision" in auto_server
    assert 'conn.execute("BEGIN IMMEDIATE")' in auto_server
    assert "JToken.DeepEquals(latestCurrent, sentCurrent)" in auto_client
    assert "跳过旧响应" in auto_client
    assert "expected_revision: Number(rulesState.revision || 0)" in auto_web
    assert "rulesState.conflicts" in auto_web

    knowledge_server = read("services/api-control-plane/knowledge_v2_sync.py")
    knowledge_client = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    image_client = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    assert "expected_revision" in knowledge_server
    assert "revision_conflict" in knowledge_server
    assert "TryReplaceAllIfUnchanged" in knowledge_client
    assert "SyncDirty" in image_client
    assert "CloudRevision" in image_client
    assert "VisualImageKnowledgeSyncTombstone" in image_client

    assert "Local save during an in-flight request" in standard
    assert "Two shops use the same endpoint/rule IDs" in standard
    assert "Both sides change the same field differently" in standard
    assert "Client schema upgrade/downgrade" in standard


def test_remote_control_settings_are_explicitly_classified_as_cloud_owned():
    standard = read("docs/CONFIG_SYNC_CONSISTENCY_STANDARD.md")
    settings_ack = read("services/api-control-plane/bot_web_settings_ack.py")
    bot_enabled = read("src/Bot/ChromeNs/BotWebBotEnabledSyncService.cs")
    handoff = read("src/Bot/ChromeNs/HandoffRuleRemoteConfigService.cs")
    reception = read("src/Bot/ChromeNs/ShopReceptionConfigService.cs")
    assert "Bot total switch" in standard
    assert "Bot Web console controls" in standard
    assert "SERVER_ONLY_SETTING_KEYS" in settings_ack
    assert "X-Shop-Key" in bot_enabled
    assert "不再访问服务端规则接口" in handoff
    assert "PathForShop" in reception
    assert "ShopId" in reception
    assert "shop.ShopKey" not in reception
