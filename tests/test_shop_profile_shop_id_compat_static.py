from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def test_shop_profile_persists_canonical_shop_id_and_legacy_alias():
    source = (ROOT / "src/Bot/ShopScope/ShopProfile.cs").read_text(encoding="utf-8")
    assert '[JsonProperty("shop_id")]' in source
    assert '[JsonProperty("shop_key")]' in source
    assert "public string ShopId" in source
    assert "public string ShopKey" in source
    assert "get { return ShopId; }" in source
    assert "if (string.IsNullOrWhiteSpace(ShopId))" in source
    assert "ShopId,\n                Platform," in source


def test_shop_profile_registry_uses_shop_id_as_its_canonical_key():
    source = (ROOT / "src/Bot/ShopScope/ShopProfileStore.cs").read_text(encoding="utf-8")
    assert "x.ShopId, shop.ShopId" in source
    assert "ShopId = shop.ShopId" in source
    assert "OrderBy(x => x.ShopId, StringComparer.Ordinal)" in source
    assert "string.IsNullOrWhiteSpace(profile.ShopId)" in source
    assert "shopIds.Add(profile.ShopId)" in source
    assert "ShopId = source.ShopId" in source



def test_server_admin_contract_names_the_issued_secret_shop_access_key():
    source = (ROOT / "services/api-control-plane/bot_shop_authorization.py").read_text(encoding="utf-8")
    assert '"shop_access_key": shop_access_key' in source
    assert '"shop_key": shop_access_key' in source
    assert 'def _shop_access_key_hash(shop_access_key: str)' in source
    assert 'def resolve_shop_access_key(shop_access_key: str)' in source
    assert 'shop_access_key = "qns_" + secrets.token_urlsafe(32)' in source
    assert 'shop_key = "qns_" + secrets.token_urlsafe(32)' not in source
    assert "legacy response alias" in source


def test_runtime_auth_diagnostics_name_the_untrusted_header_shop_id():
    source = (ROOT / "services/api-control-plane/runtime_auth_failures.py").read_text(encoding="utf-8")
    assert '"claimed_shop_id": claimed_shop_id' in source
    assert '"claimed_shop_key": claimed_shop_id' in source
    assert "legacy claimed_shop_key" in source


def test_admin_console_distinguishes_shop_id_from_shop_access_key():
    app = (ROOT / "services/api-control-plane/static/app.js").read_text(encoding="utf-8")
    page = (ROOT / "services/api-control-plane/static/index.html").read_text(encoding="utf-8")
    assert '店铺身份 ID（ShopId）' in page
    assert '服务端授权密钥（ShopAccessKey）' in app
    assert 'navigator.clipboard.writeText(r.shop_access_key||r.shop_key)' in app
    assert '(r.shop_access_key||r.shop_key)' in app
    assert '内部身份 ID（数据隔离）' not in app
    assert 'ShopKey<input id="traceShopId"' not in page
    assert 'id="traceShopId"' in page
    assert 'ShopKey<input id="aiRequestShopKey"' not in page
    assert 'ShopAccessKey 是服务端签发的秘密凭证' in page


def test_ai_request_history_ui_sends_canonical_shop_id_filter():
    page = (ROOT / "services/api-control-plane/static/index.html").read_text(encoding="utf-8")
    script = (ROOT / "services/api-control-plane/static/ai-requests.js").read_text(encoding="utf-8")
    assert 'id="aiRequestShopId"' in page
    assert '["shop_id","aiRequestShopId"]' in script
    assert '["shop_key","aiRequestShopKey"]' not in script


def test_admin_console_uses_canonical_shop_id_for_authorization_provisioning():
    app = (ROOT / "services/api-control-plane/static/app.js").read_text(encoding="utf-8")
    assert 'const shopId=c.shop_id||c.shop_identity_key||"";' in app
    assert 'x=>(x.shop_id||x.shop_identity_key)===identity' in app
    assert 'JSON.stringify({shop_id:identity,name,seller})' in app
    assert 'JSON.stringify({shop_id:identity.trim(),name:name.trim(),seller})' in app
    assert 'JSON.stringify({shop_identity_key:' not in app


def test_user_facing_shop_scope_labels_use_canonical_shop_id():
    paths = [
        "src/Bot/Knowledge/StorePromptProfileUi.cs",
        "src/Bot/Knowledge/KnowledgeCenterHelpWindow.cs",
        "src/Bot/Options/CtlRobotOptions.xaml.cs",
        "src/Bot/Knowledge/KnowledgeCenterV2AiToolsUi.cs",
        "src/Bot/Options/FeatureSettingsOptionsControl.cs",
        "docs/KNOWLEDGE_CENTER_V2_USER_HELP.md",
    ]
    for path in paths:
        source = (ROOT / path).read_text(encoding="utf-8")
        assert "当前 ShopKey" not in source, path
        assert "当前ShopKey" not in source, path
        assert "精确 ShopKey" not in source, path
    assert "当前 ShopId" in (ROOT / paths[0]).read_text(encoding="utf-8")
    assert "`ShopId` 隔离" in (ROOT / paths[-1]).read_text(encoding="utf-8")


def test_knowledge_and_runtime_diagnostics_name_shop_id_not_legacy_shop_key():
    cases = {
        "src/Bot/Knowledge/KnowledgeAiService.cs": [
            "历史/智能导入必须在精确 ShopId 作用域内执行。",
        ],
        "src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs": [
            "Knowledge V2 云同步服务已启动：按 ShopId/客户端令牌隔离",
        ],
        "src/Bot/ChromeNs/MessageProcessingTraceService.cs": [
            "消息处理链路追踪已启动：按 ShopId 异步上传到控制台。",
            "消息处理追踪因异步 ShopId 作用域不匹配而拒绝写入",
            "消息处理追踪无法解析精确 ShopId，拒绝写入",
            "消息处理日志服务端确认与当前 ShopId 不匹配。",
        ],
        "src/Bot/ChromeNs/WeComAppBridgeClient.cs": [
            "企业微信应用人工回复桥接轮询已启动：按 ShopId 分别领取和回报人工回复。",
        ],
        "src/Bot/ChromeNs/HandoffRuleRemoteConfigService.cs": [
            "本机AI自动答复风险策略已启动：策略按 ShopId 独立保存",
        ],
    }
    legacy_labels = [
        "按 ShopKey/客户端令牌隔离",
        "按 ShopKey 异步上传",
        "异步ShopKey作用域不匹配",
        "精确ShopKey，拒绝写入",
        "当前ShopKey不匹配",
        "按 ShopKey 分别领取",
        "策略按 ShopKey 独立保存",
        "精确 ShopKey 作用域内执行",
    ]
    for path, expected in cases.items():
        source = (ROOT / path).read_text(encoding="utf-8")
        for label in expected:
            assert label in source, (path, label)
        for legacy in legacy_labels:
            assert legacy not in source, (path, legacy)


def test_history_scan_and_knowledge_errors_use_canonical_shop_id():
    cases = {
        "src/Bot/Knowledge/BuyerHistoryScanCheckpointStore.cs": [
            "当前店铺 ShopId 不可用，不能恢复历史扫描。",
        ],
        "src/Bot/Knowledge/ChatHistoryScanService.cs": [
            "当前店铺 ShopId 不可用，已阻止历史扫描。",
            "无法绑定当前 ShopId 的权威千牛会话",
            "千牛会话登录身份与扫描窗口 ShopId 不一致",
            "历史聊天扫描缺少 ShopId",
            "无法解析精确 ShopId",
            "千牛会话或 ShopId 已变化",
        ],
        "src/Bot/Knowledge/BuyerHistoryScanMessageMergeService.cs": [
            "未找到当前店铺的 ShopId，无法导入扫描数据。",
        ],
        "src/Bot/Knowledge/KnowledgeV2BotReplyManagementPage.cs": [
            "无法确认当前店铺 ShopId",
            "无法确认本店 ShopId",
        ],
        "src/Bot/Knowledge/KnowledgeV2ReceptionRulesPage.cs": [
            "当前店铺缺少稳定 ShopId",
            "接待规则操作缺少精确 ShopId",
            "接待规则操作的 Seller/ShopId 不匹配",
        ],
    }
    legacy_labels = [
        "当前店铺 ShopKey 不可用",
        "无法绑定当前 ShopKey",
        "扫描窗口 ShopKey 不一致",
        "历史聊天扫描缺少 ShopKey",
        "精确 ShopKey",
        "千牛会话或 ShopKey 已变化",
        "未找到当前店铺的 ShopKey",
        "无法确认当前店铺ShopKey",
        "无法确认本店ShopKey",
        "当前店铺缺少稳定 ShopKey",
        "接待规则操作缺少精确 ShopKey",
        "Seller/ShopKey 不匹配",
    ]
    for path, expected in cases.items():
        source = (ROOT / path).read_text(encoding="utf-8")
        for label in expected:
            assert label in source, (path, label)
        for legacy in legacy_labels:
            assert legacy not in source, (path, legacy)
