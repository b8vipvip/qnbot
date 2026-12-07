from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SERVER = ROOT / "services" / "api-control-plane" / "bot_web_conversation_knowledge.py"
BOOTSTRAP = ROOT / "services" / "api-control-plane" / "bootstrap.py"
DOCKERFILE = ROOT / "services" / "api-control-plane" / "Dockerfile"
HTML = ROOT / "services" / "api-control-plane" / "static" / "bot-web.html"
JS = ROOT / "services" / "api-control-plane" / "static" / "bot-web-v2.js"
CSS = ROOT / "services" / "api-control-plane" / "static" / "bot-web-v2.css"
CLIENT = ROOT / "src" / "Bot" / "Knowledge" / "KnowledgeV2CloudSyncService.cs"
PROPS = ROOT / "src" / "Bot" / "Directory.Build.props"


def read(path: Path) -> str:
    return path.read_text(encoding="utf-8-sig")


def test_server_registers_conversation_and_knowledge_extension():
    bootstrap = read(BOOTSTRAP)
    dockerfile = read(DOCKERFILE)
    server = read(SERVER)
    assert "import bot_web_conversation_knowledge" in bootstrap
    assert "bot_web_conversation_knowledge.install(control_plane)" in bootstrap
    assert "bot_web_conversation_knowledge.init_db()" in bootstrap
    assert "bot_web_conversation_knowledge.py" in dockerfile
    assert "CREATE TABLE IF NOT EXISTS bot_conversation_reads" in server
    assert "CREATE TABLE IF NOT EXISTS bot_web_image_knowledge" in server
    assert "CREATE TABLE IF NOT EXISTS bot_knowledge_state" not in server
    assert "CREATE TABLE IF NOT EXISTS bot_knowledge_backups" not in server


def test_conversation_list_is_sorted_by_latest_message_and_supports_read_state():
    source = read(SERVER)
    assert '@router.get("/api/bot-web/conversations")' in source
    assert "SELECT seller,buyer,MAX(id) AS max_id" in source
    assert "ORDER BY m.occurred_at DESC,m.id DESC" in source
    assert "unread_count" in source
    assert '@router.get("/api/bot-web/conversation/messages")' in source
    assert '@router.post("/api/bot-web/conversation/read")' in source


def test_legacy_general_knowledge_routes_are_retired_and_v2_is_the_only_kb_api():
    source = read(SERVER)
    v2 = read(ROOT / "services" / "api-control-plane" / "knowledge_v2_sync.py")
    for route in (
        '@router.get("/api/bot-web/knowledge")',
        '@router.post("/api/bot-web/knowledge")',
        '@router.put("/api/bot-web/knowledge/{knowledge_id}")',
        '@router.delete("/api/bot-web/knowledge/{knowledge_id}")',
        '@router.post("/api/runtime/v1/bot-web/knowledge-sync")',
    ):
        assert route not in source
    assert "bot_knowledge_state" not in source
    assert "bot_knowledge_backups" not in source
    assert '@router.get("/api/bot-web/knowledge-v2")' in v2
    assert '@router.get("/api/bot-web/knowledge-v2/page")' in v2
    assert '@router.get("/api/bot-web/knowledge-v2/manifest")' in v2
    assert '@router.put("/api/bot-web/knowledge-v2")' in v2
    assert '@router.post("/api/runtime/v1/bot-web/knowledge-v2-sync")' in v2


def test_mobile_page_has_buyer_list_detail_long_press_and_knowledge_management():
    html = read(HTML)
    js = read(JS)
    css = read(CSS)
    assert 'id="conversationList"' in html
    assert 'id="chatMessageList"' in html
    assert 'data-page="knowledge"' in html
    assert 'id="knowledgeV2List"' in html
    assert 'id="knowledgeList"' not in html
    assert 'id="knowledgeExportBtn"' in html
    assert 'id="knowledgeMergeImportBtn"' in html
    assert 'id="knowledgeReplaceImportBtn"' in html
    assert 'id="knowledgeImportFile"' in html
    assert 'src="/static/bot-web-v2.js?v=20"' in html
    assert 'id="messageActionSheet"' in html
    assert "ORDER BY" not in js
    assert "bindLongPress" in js
    assert "saveKnowledgeAction" in js
    assert "inferKnowledgePair" in js
    assert "/api/bot-web/conversations" in js
    assert '"/api/bot-web/knowledge-v2/page?offset=0&limit=' in js
    assert '"/api/bot-web/knowledge"' not in js
    assert "/api/bot-web/knowledge-v2/export" in js
    assert "/api/bot-web/knowledge-v2/import" in js
    assert "replace_confirmed" in js
    assert "Windows 应用前会自动备份本店知识" in js
    assert ".conversation-item" in css
    assert ".knowledge-card" in css


def test_windows_client_requires_per_shop_opt_in_token_revision_and_backup():
    source = read(CLIENT)
    props = read(PROPS)
    ui = read(ROOT / "src" / "Bot" / "Options" / "ShopBindingOptionsControl.cs")
    assert "启用本店知识库云同步" in ui
    assert "KnowledgeCloudSyncEnabled" in source
    assert "/api/runtime/v1/bot-web/knowledge-v2-sync" in source
    assert "ShopControlPlaneConnectionStore" in source
    assert "ConcurrentDictionary<string, State>" in source
    assert '"X-Shop-Key"' in source
    assert "KnowledgeV2CloudRevision" in source
    assert "KnowledgeV2CloudFingerprint" in source
    assert "KnowledgeEngineV2Repository.LoadAll" in source
    assert "KnowledgeEngineV2Repository.TryReplaceAllIfUnchanged" in source
    assert "knowledge-v2-cloud-before-apply-" in source
    assert "Paths.GetBackupRoot(shop)" in source
    assert "KnowledgeV2CloudSyncService.cs" in props
    assert "ControlPlaneClientToken" not in source
    assert "BotFeatureStore.GetKnowledgeBase()" not in source
    assert "BotFeatureStore.SaveKnowledgeBase" not in source
