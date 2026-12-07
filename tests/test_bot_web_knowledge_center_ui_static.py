from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_windows_knowledge_center_names_match_the_new_information_architecture():
    window = read("src/Bot/Knowledge/KnowledgeCenterWindow.cs")
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    legacy_options = read("src/Bot/Options/CtlRobotOptions.xaml.cs")
    settings_options = read("src/Bot/Options/WndOption.xaml.cs")
    assert 'Title = "智能知识中心";' in window
    assert 'Nav("知识管理"' in ui
    assert 'new KnowledgeV2HubTab("知识", "文本知识"' in ui
    assert 'default: return "文本知识";' in records
    assert 'SelectNav("知识")' in ui
    assert 'Header = "智能知识中心"' in legacy_options
    assert "打开智能知识中心" in legacy_options
    assert 'AddFeaturePage("回复与通知", "智能知识中心"' in settings_options


def test_web_knowledge_center_contains_management_and_reception_test_workspaces():
    page = read("services/api-control-plane/static/bot-web.html")
    assert '<button data-page="knowledge"><span>◆</span>知识中心</button>' in page
    assert 'id="knowledgeManageViewTab"' in page
    assert 'id="knowledgeReceptionViewTab"' in page
    assert 'id="knowledgeTextWorkspace"' in page
    assert 'id="knowledgeImageWorkspace" hidden' in page
    assert 'id="knowledgeV2Operations" hidden' in page
    assert 'id="knowledgeV2AdvancedSettings" hidden' in page
    assert 'id="knowledgeV2SmartImportTools" hidden' in page
    assert 'id="receptionTestQuestion"' in page
    assert 'id="receptionTestDevice"' in page
    assert 'id="receptionTestResult"' in page
    assert 'id="receptionTestEnableAi"' in page
    assert 'id="receptionTestNewSession"' in page
    assert 'id="receptionTestEvent"' in page
    assert 'id="receptionTestOrderId"' in page
    assert 'id="receptionTestAmount"' in page
    assert 'id="receptionTestProduct"' in page
    assert 'maxlength="3000"' in page


def test_settings_are_grouped_and_mobile_layout_respects_safe_areas():
    page = read("services/api-control-plane/static/bot-web.html")
    css = read("services/api-control-plane/static/bot-web-v2.css")
    assert 'class="settings-page-head"' in page
    assert 'class="settings-group" open' in page
    assert "settings-groups" in page
    assert "@media (max-width: 720px)" in css
    assert "100dvh" in css
    assert "env(safe-area-inset-bottom)" in css
    assert "env(safe-area-inset-top)" in css
    assert ".app{width:100%;height:100vh;min-height:100vh;display:flex;flex-direction:column;overflow:hidden;padding-bottom:0;height:100dvh;min-height:0}" in css
    assert "grid-template-columns:minmax(0,1fr)" in css
    assert ".app{width:100%;height:100vh;min-height:100vh;display:flex;flex-direction:column;overflow:hidden;padding-bottom:0;height:100dvh;min-height:0}" in css
    assert "main{flex:1 1 auto;min-height:0;overflow-y:auto" in css
    assert ".knowledge-search-toolbar{display:grid;grid-template-columns:minmax(0,1fr) 88px" in css
    assert "-webkit-appearance:none" in css
    assert ".settings-group .switch-row input[type=checkbox]:checked::before" in css
    assert ".knowledge-bulk-toolbar{display:grid;grid-template-columns:repeat(5,minmax(0,1fr))" in css
    assert "dialog.knowledge-dialog{position:fixed;inset:auto 0 0" in css
    assert "mobileSettingsGroups.forEach" in read("services/api-control-plane/static/bot-web-v2.js")


def test_web_reception_test_uses_the_shop_registered_online_windows_sandbox():
    server = read("services/api-control-plane/knowledge_v2_sync.py")
    client = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    engine = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    ui = read("services/api-control-plane/static/bot-web-v2-operations.js")
    assert '"reception_test"' in server
    assert 'question: str = ""' in server
    assert 'if action=="reception_test":' in server
    assert 'if len(payload.question.strip())>3000 or (not payload.event_scene and not payload.question.strip()):' in server
    assert 'last_seen < datetime.now(timezone.utc)-timedelta(seconds=90)' in server
    assert 'case "reception_test":' in client
    sandbox = read("src/Bot/Knowledge/KnowledgeV2SandboxConversation.cs")
    assert "KnowledgeV2SandboxConversation.RunWebSandboxAsync" in client
    assert "ResolveSandbox(_seller, _syntheticBuyer, message)" in sandbox
    assert "GenerateAiPreview" in sandbox
    assert '["outbound_message_sent"] = false' in sandbox
    assert '["order_mutated"] = false' in sandbox
    assert '["knowledge_mutated"] = false' in sandbox
    assert 'history: list[dict[str, Any]] = []' in server
    assert "use_ai: bool = True" in server
    assert "first_inquiry_used: bool = False" in server
    assert "order_dedup_keys: list[str] = []" in server
    assert "firstInquiryUsed" in sandbox
    assert "nextFirstInquiryUsed" in sandbox
    assert "orderDedupKeys" in sandbox
    assert 'if (!sandbox && message.Length > 0)' in engine
    assert 'startV2Operation("reception_test",{question,event_scene:eventScene,order_id,amount,product,history,use_ai:useAi,first_inquiry_used:receptionTestFirstInquiryUsed,order_dedup_keys:receptionTestOrderDedupKeys},false,device)' in ui
    assert "receptionTestFirstInquiryUsed=data.first_inquiry_used===true" in ui
    assert "receptionTestOrderDedupKeys.push(data.order_dedup_key)" in ui
    assert 'Preview(eventScene, scenes, question' in sandbox
    assert '["is_event"] = isOrder' in sandbox
    assert "loadReceptionTestDevices" in ui
    assert "receptionTestHistory" in ui
    assert 'if(target.querySelector(".empty"))target.replaceChildren()' in ui
    assert 'if(resultList.querySelector(".empty"))resultList.replaceChildren()' in ui
    assert 'use_ai:useAi' in ui


def test_web_knowledge_center_operation_script_is_syntax_checked_by_ci():
    workflow = read(".github/workflows/api-control-plane-ci.yml")
    assert "node --check services/api-control-plane/static/bot-web-v2.js" in workflow
    assert "node --check services/api-control-plane/static/bot-web-v2-operations.js" in workflow
