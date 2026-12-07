from pathlib import Path

ROOT=Path(__file__).resolve().parents[1]
HTML=ROOT/"services/api-control-plane/static/bot-web.html"
JS=ROOT/"services/api-control-plane/static/bot-web-v2.js"

def read(p): return p.read_text(encoding="utf-8-sig")

def test_mobile_exposes_native_knowledge_v2_editor():
    h=read(HTML); s=read(JS)
    assert '<button data-page="knowledge"><span>◆</span>知识中心</button>' in h
    assert "Knowledge Center V2" not in h
    assert 'id="addKnowledgeV2Btn"' in h
    assert 'id="knowledgeV2List"' in h
    assert 'id="knowledgeV2Dialog"' in h
    for field in ("knowledgeV2Type","knowledgeV2Intent","knowledgeV2Subject","knowledgeV2Predicate","knowledgeV2Entities","knowledgeV2Aliases","knowledgeV2Conditions","knowledgeV2Exclusions","knowledgeV2RequiredContext","knowledgeV2ProductIds","knowledgeV2Risk"):
        assert f'id="{field}"' in h
    assert 'src="/static/bot-web-v2.js?v=20"' in h
    assert 'const url="/api/bot-web/knowledge-v2/page?offset=0&limit="+pageSize' in s
    assert "const first=await api(url)" in s
    assert "async function loadMoreKnowledgeV2()" in s
    assert "async function ensureKnowledgeV2Complete()" in s
    assert 'api("/api/bot-web/knowledge-v2/manifest")' in s
    assert "refreshKnowledgeV2IfChanged()" in s
    assert "encodeURIComponent(q)" in s
    assert "state.knowledgeV2HasMore" in s
    assert 'api("/api/bot-web/knowledge-v2?response_mode=summary"' in s
    assert "knowledgeV2DisplayLimit:200" in s
    assert "knowledgeV2LoadMore" in s
    assert 'method:"PUT"' in s
    assert "SourceType:old.SourceType||\"web_manual\"" in s
    assert "CreatedAt:old.CreatedAt||now" in s
    assert "UpdatedAt:now" in s
    assert "confirm(\"确定删除这条文本知识吗？" in s

def test_mobile_v2_save_preserves_governance_counters_and_structured_policy_fields():
    s=read(JS)
    for field in ("Authority","Confidence","UseCount","AcceptedCount","CorrectionCount","WithdrawCount","Conditions","Exclusions","RequiredContext","ProductIds","RiskLevel","Enabled","Status"):
        assert field+":" in s
    assert "state.knowledgeV2.map(x=>x.Id===id?{...x,Enabled:false,Status:\"deleted\"" in s
    assert "等待 Windows 同步" in s


def test_mobile_bulk_status_uses_direct_lifecycle_without_candidate_approval_gate():
    operations=read(ROOT/"services/api-control-plane/static/bot-web-v2-operations.js")
    assert "选择中包含候选或其他非生产知识，不能批量启用" not in operations
    assert "Status is the lifecycle switch" in operations
    assert 'const type=x.Type==="learning_candidate"?"business_fact":x.Type;' in operations
    assert 'Status:"disabled"' in operations
    assert 'Status:"active"' in operations
    assert "source provenance is retained" in operations
    assert "no human-approval flag is forged" in operations
