from pathlib import Path

import importlib.util
import hashlib
import json
import sqlite3
import threading
from concurrent.futures import ThreadPoolExecutor
import sys
import types
from contextlib import contextmanager

import pytest

ROOT=Path(__file__).resolve().parents[1]
SERVER=ROOT/"services/api-control-plane/knowledge_v2_sync.py"
BOOT=ROOT/"services/api-control-plane/bootstrap.py"
DOCKER=ROOT/"services/api-control-plane/Dockerfile"
WINDOWS=ROOT/"src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs"
PROPS=ROOT/"src/Bot/Directory.Build.props"

def read(p): return p.read_text(encoding="utf-8-sig")

def test_server_exposes_shopkey_tenant_v2_bridge():
    s=read(SERVER)
    assert "CREATE TABLE IF NOT EXISTS bot_knowledge_v2_state" in s
    assert "CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenants" in s
    assert "shop_key TEXT NOT NULL UNIQUE" in s
    assert "CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_state" in s
    assert "CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_clients" in s
    assert "def _knowledge_tenant(" in s
    assert '@router.get("/api/bot-web/knowledge-v2")' in s
    assert '@router.put("/api/bot-web/knowledge-v2")' in s
    assert '@router.post("/api/runtime/v1/bot-web/knowledge-v2-sync")' in s
    assert "Depends(bot_web_console._web_client)" in s
    assert "bot_web_console._runtime_client(request)" in s
    assert "_MAX_RECORDS = 100000" in s and "64 * 1024 * 1024" in s
    assert "_WEB_PAGE_RECORDS = 500" in s
    assert '@router.get("/api/bot-web/knowledge-v2/page")' in s
    assert "seen_ids=set()" in s
    assert "记录 ID 不允许重复" in s
    assert "math.isfinite(number)" in s
    assert "list_fields=(\"Entities\",\"Aliases\",\"Conditions\",\"Exclusions\",\"RequiredContext\",\"ProductIds\",\"EvidenceImageKnowledgeIds\",\"EvidenceImageMessageRefs\",\"EvidenceOrderRefs\")" in s
    assert "any(not isinstance(x,str) for x in value)" in s
    assert "Enabled 必须是布尔值" in s
    assert "标题和答案必须是非空文本" in s
    for secret in ("api_key","authorization","cookie","password"):
        assert ('"'+secret+'"') not in s.lower()

def test_first_runtime_report_seeds_state_and_stale_runtime_cannot_overwrite_web():
    s=read(SERVER)
    assert 'current["revision"] == 0 and payload.records is not None' in s
    assert 'current["revision"] > payload.revision' in s
    assert 'return _save(client_id,payload.records,"windows",expected_revision=0,requested_shop_key=shop_key)' in s
    assert 'return _save(client_id,payload.records,"windows",expected_revision=payload.revision,requested_shop_key=shop_key)' in s
    assert 'expected_revision=payload.expected_revision' in s
    assert 'raise_on_conflict=True' in s

def test_windows_bridge_reuses_shop_repository_and_existing_cloud_credentials():
    s=read(WINDOWS)
    assert "ShopControlPlaneConnectionStore" in s
    assert "IsEnabledForShop(shop)" in s
    assert "KnowledgeCloudSyncService.IsEnabledForShop" not in s
    assert '"/api/runtime/v1/bot-web/knowledge-v2-sync"' in s
    assert 'request.Headers.TryAddWithoutValidation("X-Shop-Key",shop.ShopId)' in s
    assert "KnowledgeEngineV2Repository.LoadAll" in s
    assert "KnowledgeEngineV2Repository.TryReplaceAllIfUnchanged" in s
    assert "ApiKey" not in s and "Cookie" not in s and "Password" not in s
    assert "KnowledgeV2CloudSyncService.cs" in read(PROPS)

def test_control_plane_packages_and_initializes_bridge():
    assert "import knowledge_v2_sync" in read(BOOT)
    assert "knowledge_v2_sync.install(control_plane, bot_web_console)" in read(BOOT)
    assert "knowledge_v2_sync.init_db()" in read(BOOT)
    assert "knowledge_v2_sync.py" in read(DOCKER)


def test_cloud_replay_preserves_record_updated_at_for_idempotent_poll():
    s=read(ROOT/"src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    part=s[s.index("private static KnowledgeV2Record CloneAndNormalize"):s.index("private static void NormalizeForSave")]
    assert "var updatedAt = clone.UpdatedAt;" in part
    assert "clone.UpdatedAt = updatedAt;" in part
    assert "clone.LastVerifiedAt = verifiedAt;" in part



def test_windows_v2_cloud_revision_and_fingerprint_survive_process_restart():
    s = read(WINDOWS)
    normalized = " ".join(s.split())
    assert 'private const string RevisionKey = "KnowledgeV2CloudRevision"' in s
    assert 'private const string FingerprintKey = "KnowledgeV2CloudFingerprint"' in s
    assert "States.GetOrAdd(shop.ShopKey, _ => LoadState(shop))" in normalized
    assert "new ShopScopedSettingsStore(shop, Paths)" in normalized
    assert "store.TryGetString(RevisionKey, out revisionText)" in normalized
    assert "store.MergeValues(new Dictionary<string,string>(StringComparer.Ordinal)" in normalized
    assert "{ RevisionKey, revision }" in normalized
    assert "{ FingerprintKey, fingerprint }" in normalized

def test_runtime_sync_save_uses_atomic_revision_compare_and_swap():
    s=read(SERVER)
    save=s[s.index("def _save("):s.index("@router.get(\"/api/bot-web/knowledge-v2\")")]
    runtime=s[s.index("def runtime_sync("):s.index("def web_smart_import(")]
    assert 'conn.execute("BEGIN IMMEDIATE")' in save
    assert 'expected_revision is not None and current["revision"] != expected_revision' in save
    assert 'expected_revision=0' in runtime
    assert 'expected_revision=payload.revision' in runtime
    assert runtime.index('current["revision"] > payload.revision') < runtime.index('expected_revision=payload.revision')
    assert 'return current' in save


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_web_put_summary_mode_avoids_returning_the_full_knowledge_corpus(tmp_path):
    module=_load_v2_cas_module(tmp_path)
    payload=module.KnowledgeV2WebInput(records=[_v2_cas_record("summary answer")],expected_revision=0)
    result=module.web_put(payload,response_mode="summary",client={"id":1})
    assert result["revision"]==1 and result["record_count"]==1
    assert "records" not in result


def test_web_v2_edits_use_compare_and_swap_to_prevent_stale_device_overwrites():
    server = read(SERVER)
    js = read(ROOT / "services/api-control-plane/static/bot-web-v2.js")
    html = read(ROOT / "services/api-control-plane/static/bot-web.html")
    model = server[
        server.index("class KnowledgeV2WebInput"):
        server.index("class KnowledgeV2SmartImportInput")
    ]
    save = server[
        server.index("def _save("):
        server.index('@router.get("/api/bot-web/knowledge-v2")')
    ]
    web_put = server[
        server.index('@router.put("/api/bot-web/knowledge-v2")'):
        server.index('@router.post("/api/runtime/v1/bot-web/knowledge-v2-sync")')
    ]

    assert "expected_revision: int" in model
    assert "raise_on_conflict=False" in save
    assert "raise_on_conflict" in save
    assert "status_code=409" in save
    assert '"code": "revision_conflict"' in save
    assert "expected_revision=payload.expected_revision" in web_put
    assert "raise_on_conflict=True" in web_put
    assert 'response_mode: str = "full"' in web_put
    assert 'if response_mode == "summary"' in web_put
    assert '"record_count"' in web_put
    assert "knowledgeV2Revision:0" in js
    assert "expected_revision:state.knowledgeV2EditRevision" in js
    assert "err.status===409" in js
    assert "await loadKnowledgeV2(false)" in js
    assert 'bot-web-v2.js?v=21' in html


class _V2CasFakeControlPlane:
    def __init__(self, path):
        self.path = path

    @contextmanager
    def db(self):
        conn = sqlite3.connect(str(self.path))
        conn.row_factory = sqlite3.Row
        try:
            yield conn
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    @staticmethod
    def iso_now():
        return "2026-11-22T08:00:00+00:00"


def _load_v2_cas_module(tmp_path):
    core = types.ModuleType("bot_web_console")
    core._web_client = lambda request=None: {"id": 1}
    core._runtime_client = lambda request=None: {"id": 1}
    sys.modules["bot_web_console"] = core

    name = "knowledge_v2_sync_revision_cas_under_test"
    spec = importlib.util.spec_from_file_location(name, ROOT / "services/api-control-plane/knowledge_v2_sync.py")
    module = importlib.util.module_from_spec(spec)
    assert spec and spec.loader
    sys.modules[name] = module
    spec.loader.exec_module(module)

    module._cp = _V2CasFakeControlPlane(tmp_path / "knowledge-v2.db")
    module.bot_web_console = core
    with module._cp.db() as conn:
        conn.execute("CREATE TABLE IF NOT EXISTS client_tokens (id INTEGER PRIMARY KEY)")
        conn.execute("INSERT OR IGNORE INTO client_tokens(id) VALUES(1),(2)")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_client_shop_binding(
            client_id INTEGER PRIMARY KEY,shop_key TEXT NOT NULL,seller TEXT NOT NULL DEFAULT '',
            bound_at TEXT NOT NULL DEFAULT '',updated_at TEXT NOT NULL DEFAULT '')""")
        conn.execute("INSERT OR IGNORE INTO bot_client_shop_binding(client_id,shop_key) VALUES(1,'shop-a'),(2,'shop-b')")
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS bot_commands(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                client_id INTEGER NOT NULL,
                command_type TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                status TEXT NOT NULL,
                result_json TEXT NOT NULL,
                error TEXT NOT NULL,
                created_at TEXT NOT NULL
            )
            """
        )
    module.init_db()
    return module


def _register_v2_tenant_devices(module, shop_key, devices, client_id=1):
    with module._cp.db() as conn:
        tenant_id, _ = module._knowledge_tenant(conn, client_id, shop_key)
        for device in devices:
            now = module._cp.iso_now()
            conn.execute("""INSERT OR REPLACE INTO bot_knowledge_v2_devices
                (client_id,shop_key,device_id,last_seen_at) VALUES(?,?,?,?)""",
                (client_id, shop_key, device, now))
            conn.execute("""INSERT INTO bot_knowledge_v2_tenant_devices
                (tenant_id,device_id,registered_client_id,last_seen_at) VALUES(?,?,?,?)
                ON CONFLICT(tenant_id,device_id) DO UPDATE SET
                registered_client_id=excluded.registered_client_id,last_seen_at=excluded.last_seen_at""",
                (tenant_id, device, client_id, now))
    return tenant_id


def _v2_cas_record(answer):
    return {
        "Id": "a",
        "Type": "general",
        "Title": "same question",
        "Intent": "general",
        "Subject": "device",
        "Predicate": "compatibility",
        "Entities": [],
        "Aliases": [],
        "Answer": answer,
        "ShortAnswer": "",
        "Conditions": [],
        "Exclusions": [],
        "RequiredContext": [],
        "ProductIds": [],
        "RiskLevel": "normal",
        "SourceType": "web_manual",
        "SourceId": "",
        "Authority": 0.92,
        "Confidence": 0.92,
        "Enabled": True,
        "Status": "active",
    }


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_stale_web_v2_editor_cannot_overwrite_newer_cloud_revision(tmp_path):
    from fastapi import HTTPException

    module = _load_v2_cas_module(tmp_path)
    first = module._save(1, [_v2_cas_record("windows answer")], "windows", expected_revision=0)
    assert first["revision"] == 1

    with pytest.raises(HTTPException) as conflict:
        module.web_put(
            module.KnowledgeV2WebInput(
                records=[_v2_cas_record("stale web answer")],
                expected_revision=0,
            ),
            client={"id": 1},
        )
    assert conflict.value.status_code == 409
    assert conflict.value.detail["code"] == "revision_conflict"
    assert conflict.value.detail["current_revision"] == 1
    assert module._state(1)["records"][0]["Answer"] == "windows answer"

    updated = module.web_put(
        module.KnowledgeV2WebInput(
            records=[_v2_cas_record("fresh web answer")],
            expected_revision=1,
        ),
        client={"id": 1},
    )
    assert updated["revision"] == 2
    assert updated["records"][0]["Answer"] == "fresh web answer"


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_stale_windows_v2_sync_returns_newer_web_revision_without_overwrite(tmp_path):
    module = _load_v2_cas_module(tmp_path)
    module._save(1, [_v2_cas_record("windows answer")], "windows", expected_revision=0)
    module._save(
        1,
        [_v2_cas_record("web answer")],
        "web",
        expected_revision=1,
        raise_on_conflict=True,
    )

    stale = module._save(1, [_v2_cas_record("stale windows answer")], "windows", expected_revision=1)
    assert stale["revision"] == 2
    assert stale["records"][0]["Answer"] == "web answer"
    assert module._state(1)["records"][0]["Answer"] == "web answer"


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_v2_runtime_settings_default_confidence_matches_windows(tmp_path):
    module = _load_v2_cas_module(tmp_path)
    payload = module.KnowledgeV2RuntimeSettingsInput(enabled=True)
    assert payload.direct_threshold == 0.82
    assert payload.min_confidence == 0.68


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
@pytest.mark.parametrize(
    "field,value",
    [
        ("Authority", float("nan")),
        ("Authority", float("inf")),
        ("Authority", float("-inf")),
        ("Confidence", float("nan")),
        ("Confidence", float("inf")),
        ("Confidence", float("-inf")),
        ("Authority", 1.01),
        ("Confidence", -0.01),
        ("Authority", 10**400),
        ("Confidence", -(10**400)),
    ],
)
def test_v2_record_numeric_metadata_must_be_finite_and_bounded(tmp_path, field, value):
    from fastapi import HTTPException

    module = _load_v2_cas_module(tmp_path)
    item = _v2_cas_record("answer")
    item[field] = value

    with pytest.raises(HTTPException) as caught:
        module._save(1, [item], "windows", expected_revision=0)

    assert caught.value.status_code == 400
    assert field in caught.value.detail
    assert module._state(1)["revision"] == 0


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_v2_record_ids_must_be_unique_within_a_cloud_snapshot(tmp_path):
    from fastapi import HTTPException

    module = _load_v2_cas_module(tmp_path)
    first = _v2_cas_record("first answer")
    second = _v2_cas_record("second answer")
    second["Id"] = first["Id"]

    with pytest.raises(HTTPException) as caught:
        module._save(1, [first, second], "windows", expected_revision=0)

    assert caught.value.status_code == 400
    assert "记录 ID 不允许重复" in caught.value.detail
    assert module._state(1)["revision"] == 0


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_v2_record_title_and_answer_must_be_text(tmp_path):
    from fastapi import HTTPException

    module = _load_v2_cas_module(tmp_path)
    item = _v2_cas_record("answer")
    item["Title"] = {"unexpected": "object"}

    with pytest.raises(HTTPException) as caught:
        module._save(1, [item], "windows", expected_revision=0)

    assert caught.value.status_code == 400
    assert "Title 必须是文本" in caught.value.detail
    assert module._state(1)["revision"] == 0


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
@pytest.mark.parametrize(
    "field,value",
    [
        ("Entities", {"not": "an array"}),
        ("Aliases", ["valid", 7]),
        ("Enabled", "false"),
        ("CreatedAt", 12345),
        ("EvidenceImageKnowledgeIds", {"not": "an array"}),
        ("EvidenceImageMessageRefs", ["valid", 7]),
        ("EvidenceOrderRefs", "order-ref"),
    ],
)
def test_v2_record_schema_rejects_malformed_typed_fields(tmp_path, field, value):
    from fastapi import HTTPException

    module = _load_v2_cas_module(tmp_path)
    item = _v2_cas_record("answer")
    item[field] = value

    with pytest.raises(HTTPException) as caught:
        module._save(1, [item], "windows", expected_revision=0)

    assert caught.value.status_code == 400
    assert module._state(1)["revision"] == 0


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_v2_sync_preserves_verified_image_and_order_evidence_links(tmp_path):
    module = _load_v2_cas_module(tmp_path)
    item = _v2_cas_record("answer")
    expected = {
        "EvidenceImageKnowledgeIds": ["image-knowledge-1"],
        "EvidenceImageMessageRefs": ["a" * 64],
        "EvidenceOrderRefs": ["order-ref:" + "b" * 64],
    }
    item.update(expected)

    validated = module._validate_records([item])
    assert validated[0] == item
    saved = module._save(1, [item], "windows", expected_revision=0)
    assert saved["revision"] == 1
    for field, values in expected.items():
        assert saved["records"][0][field] == values
        assert module._state(1)["records"][0][field] == values


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
@pytest.mark.parametrize(
    "field,value",
    [
        ("direct_threshold", float("nan")),
        ("direct_threshold", float("inf")),
        ("direct_threshold", float("-inf")),
        ("min_confidence", float("nan")),
        ("min_confidence", float("inf")),
        ("min_confidence", float("-inf")),
    ],
)
def test_v2_runtime_settings_reject_non_finite_thresholds_without_queueing(tmp_path, field, value):
    from fastapi import HTTPException

    module = _load_v2_cas_module(tmp_path)
    values = {
        "enabled": True,
        "mode": "production",
        "direct_threshold": 0.82,
        "min_confidence": 0.68,
    }
    values[field] = value
    payload = module.KnowledgeV2RuntimeSettingsInput(**values)

    with pytest.raises(HTTPException) as caught:
        module.web_v2_runtime_settings_save(payload, client={"id": 1})

    assert caught.value.status_code == 400
    assert "有限数值" in caught.value.detail
    with module._cp.db() as conn:
        queued = conn.execute("SELECT COUNT(*) FROM bot_commands").fetchone()[0]
    assert queued == 0


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_two_windows_syncing_from_the_same_revision_cannot_overwrite_the_winner(tmp_path):
    module = _load_v2_cas_module(tmp_path)
    barrier = threading.Barrier(2)

    def push(answer):
        barrier.wait(timeout=5)
        return module._save(
            1,
            [_v2_cas_record(answer)],
            "windows",
            expected_revision=0,
        )

    with ThreadPoolExecutor(max_workers=2) as executor:
        futures = [
            executor.submit(push, "device A answer"),
            executor.submit(push, "device B answer"),
        ]
        results = [future.result(timeout=10) for future in futures]

    state = module._state(1)
    assert state["revision"] == 1
    assert state["records"][0]["Answer"] in ("device A answer", "device B answer")
    # Both clients must receive the single committed winner, never a stale local write.
    assert all(result["revision"] == 1 for result in results)
    assert all(result["records"][0]["Answer"] == state["records"][0]["Answer"] for result in results)


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_runtime_sync_rejects_physical_deletion_and_accepts_same_id_tombstones(tmp_path):
    module = _load_v2_cas_module(tmp_path)
    first = _v2_cas_record("first answer")
    second = _v2_cas_record("second answer")
    second["Id"] = "b"
    initial = [first, second]
    seeded = module._save(1, initial, "windows", expected_revision=0)
    assert seeded["revision"] == 1

    # A damaged/partially restored local database must not erase a previously
    # synchronized cloud record by sending a shorter full-corpus snapshot.
    rejected = module.runtime_sync(
        module.KnowledgeV2SyncInput(revision=1, records=[first]),
        None,
        x_shop_key="shop-a",
    )
    assert rejected["revision"] == 1
    assert rejected["records"] == initial
    assert rejected["sync_warning"]["code"] == "missing_tombstones"
    assert rejected["sync_warning"]["missing_count"] == 1
    assert module._state(1)["records"] == initial

    # The supported delete path keeps the original ID and writes a disabled
    # tombstone, so the server can distinguish intentional deletion from data loss.
    tombstone = dict(second)
    tombstone["Enabled"] = False
    tombstone["Status"] = "deleted"
    accepted = module.runtime_sync(
        module.KnowledgeV2SyncInput(revision=1, records=[first, tombstone]),
        None,
        x_shop_key="shop-a",
    )
    assert accepted["revision"] == 2
    assert accepted["records"][1]["Id"] == "b"
    assert accepted["records"][1]["Enabled"] is False
    assert accepted["records"][1]["Status"] == "deleted"
    assert module._state(1)["revision"] == 2

    # A stale restored snapshot that still contains the same ID as an enabled
    # record must not resurrect a cloud tombstone at the same revision.
    stale_resurrection = module.runtime_sync(
        module.KnowledgeV2SyncInput(revision=2, records=initial),
        None,
        x_shop_key="shop-a",
    )
    assert stale_resurrection["revision"] == 2
    assert stale_resurrection["sync_warning"]["code"] == "cloud_delete_wins"
    assert stale_resurrection["sync_warning"]["conflict_count"] == 1
    assert module._state(1)["records"][1]["Status"] == "deleted"
    assert module._state(1)["records"][1]["Enabled"] is False


def test_windows_cloud_sync_recovers_missing_tombstone_snapshot_from_cloud():
    service = read(WINDOWS)
    sync = service[
        service.index("private static async Task SyncOnce"):
        service.index("private static State LoadState")
    ]
    recovery = sync[
        sync.index("if(missingTombstones && cloudRevision == state.Revision)"):
        sync.index("if(cloudRevision<state.Revision)")
    ]
    assert 'root["sync_warning"] as JObject' in sync
    assert '["code"], "missing_tombstones"' in sync
    assert '["code"], "cloud_delete_wins"' in sync
    assert "MergeCloudAndLocal(records, latestLocal, preserveLocalOnly: true, baseline: state.Baseline)" in recovery
    assert "Backup(shop, latestLocal, cloudRevision)" in recovery
    assert recovery.index("Backup(shop, latestLocal, cloudRevision)") < recovery.index("TryReplaceAllIfUnchanged")
    assert "local_changed_during_tombstone_recovery" in recovery
    assert 'PersistState(shop, state, cloudRevision, cloudFingerprint, records, (string)root["transport_digest"])' in recovery

@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_feedback_two_devices_retry_and_paginate_without_duplicate_counts(tmp_path):
    from fastapi import HTTPException
    import uuid
    m=_load_v2_cas_module(tmp_path)
    def event(kind="sent"):
        return {"Id":uuid.uuid4().hex,"KnowledgeId":"a","EventType":kind,"UtcTicks":m._feedback_now_ticks()}
    a,b=event(),event("accepted")
    first=m.runtime_feedback_sync(m.KnowledgeV2FeedbackInput(events=[a]),None,"shop-a")
    second=m.runtime_feedback_sync(m.KnowledgeV2FeedbackInput(events=[a,b]),None,"shop-a")
    assert len(second["events"])==2
    assert m.web_feedback({"id":1})["items"]["a"]["sent"]==1
    assert m.web_feedback({"id":1})["items"]["a"]["accepted"]==1
    latest=m.runtime_feedback_sync(m.KnowledgeV2FeedbackInput(epoch=first["epoch"],cursor=first["cursor"]),None,"shop-a")
    assert latest["events"]==[b]
    assert m.runtime_feedback_sync(m.KnowledgeV2FeedbackInput(epoch=latest["epoch"],cursor=latest["cursor"]),None,"shop-a")["events"]==[]
    with pytest.raises(HTTPException) as wrong:
        m.runtime_feedback_sync(m.KnowledgeV2FeedbackInput(events=[a]),None,"shop-b")
    assert wrong.value.status_code==403
    with pytest.raises(HTTPException) as clash:
        m.runtime_feedback_sync(m.KnowledgeV2FeedbackInput(events=[dict(a,EventType="correction")]),None,"shop-a")
    assert clash.value.status_code==409
    more=[event() for _ in range(200)]
    m.runtime_feedback_sync(m.KnowledgeV2FeedbackInput(events=more),None,"shop-a")
    page=m.runtime_feedback_sync(m.KnowledgeV2FeedbackInput(),None,"shop-a")
    assert len(page["events"])==200 and page["has_more"]
    tail=m.runtime_feedback_sync(m.KnowledgeV2FeedbackInput(epoch=page["epoch"],cursor=page["cursor"]),None,"shop-a")
    assert len(tail["events"])==2 and not tail["has_more"]
    assert m.web_feedback({"id":1})["items"]["a"]["sent"]==201

@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_feedback_local_history_loss_at_highwater_rewinds_and_replays_pages(tmp_path):
    import uuid

    m = _load_v2_cas_module(tmp_path)
    device = "a" * 32
    _register_v2_tenant_devices(m, "shop-a", [device])
    events = [{
        "Id": uuid.uuid4().hex,
        "KnowledgeId": "a",
        "EventType": "sent",
        "UtcTicks": m._feedback_now_ticks(),
    } for _ in range(201)]

    first = m.runtime_feedback_sync(
        m.KnowledgeV2FeedbackInput(events=events[:200]), None, "shop-a"
    )
    second = m.runtime_feedback_sync(
        m.KnowledgeV2FeedbackInput(epoch=first["epoch"], cursor=first["cursor"],
                                   events=events[200:]), None, "shop-a"
    )
    assert second["cursor"] == 201

    # Simulate one missing local event while the client still claims the server
    # high-water cursor. The server must rewind and return the first page again.
    reset = m.runtime_feedback_sync(
        m.KnowledgeV2FeedbackInput(epoch=second["epoch"], cursor=second["cursor"],
                                   device_id=device, local_event_count=200,
                                   local_event_digest="0" * 64),
        None, "shop-a",
    )
    assert reset["reset_required"] is True
    assert reset["reset_reason"] == "local_history_missing_at_highwater"
    assert reset["cursor"] == 200 and len(reset["events"]) == 200 and reset["has_more"]

    tail = m.runtime_feedback_sync(
        m.KnowledgeV2FeedbackInput(epoch=reset["epoch"], cursor=reset["cursor"],
                                   device_id=device),
        None, "shop-a",
    )
    assert len(tail["events"]) == 1
    assert tail["events"][0]["Id"] == events[-1]["Id"]



@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_feedback_server_rollback_resubmits_local_events_with_old_acknowledgements(tmp_path):
    import uuid

    m = _load_v2_cas_module(tmp_path)
    device = "b" * 32
    _register_v2_tenant_devices(m, "shop-a", [device])
    events = [{
        "Id": uuid.uuid4().hex,
        "KnowledgeId": "a",
        "EventType": "sent",
        "UtcTicks": m._feedback_now_ticks(),
    } for _ in range(201)]
    first = m.runtime_feedback_sync(
        m.KnowledgeV2FeedbackInput(events=events[:200]), None, "shop-a"
    )
    second = m.runtime_feedback_sync(
        m.KnowledgeV2FeedbackInput(epoch=first["epoch"], cursor=first["cursor"],
                                   events=events[200:]), None, "shop-a"
    )
    assert second["cursor"] == 201

    # Simulate restoring an older server database without changing its epoch.
    with m._cp.db() as conn:
        tenant_id = int(conn.execute(
            "SELECT tenant_id FROM bot_knowledge_v2_tenants WHERE shop_key='shop-a'"
        ).fetchone()["tenant_id"])
        conn.execute(
            "DELETE FROM bot_knowledge_v2_tenant_feedback WHERE tenant_id=? AND event_id=?",
            (tenant_id, events[-1]["Id"]),
        )

    replay = m.runtime_feedback_sync(
        m.KnowledgeV2FeedbackInput(epoch=second["epoch"], cursor=second["cursor"],
                                   device_id=device, local_event_count=201,
                                   local_event_digest="0" * 64),
        None, "shop-a",
    )
    assert replay["reset_required"] is True
    assert replay["resubmit_local_events"] is True
    assert replay["reset_reason"] == "local_history_ahead_of_server"
    assert replay["cursor"] == 200 and len(replay["events"]) == 200



@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_web_delete_preserves_tombstone_and_rejects_resurrection(tmp_path):
    from fastapi import HTTPException
    module=_load_v2_cas_module(tmp_path)
    record=_v2_cas_record("answer")
    module._save(1,[record],"windows",expected_revision=0)
    result=module.web_put(module.KnowledgeV2WebInput(records=[],expected_revision=1),client={"id":1})
    assert result["records"][0]["Id"]==record["Id"]
    assert result["records"][0]["Status"]=="deleted" and result["records"][0]["Enabled"] is False
    with pytest.raises(HTTPException) as exc:
        module.web_put(module.KnowledgeV2WebInput(records=[record],expected_revision=2),client={"id":1})
    assert exc.value.status_code==409
    js=read(ROOT/"services/api-control-plane/static/bot-web-v2.js")
    assert "knowledgeV2EditRevision!==state.knowledgeV2Revision" in js
    assert "expected_revision:state.knowledgeV2EditRevision" in js
    assert "/api/bot-web/knowledge-v2/feedback" in js

@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_web_v2_nullable_status_and_normalized_tombstones(tmp_path):
    from fastapi import HTTPException
    m = _load_v2_cas_module(tmp_path)
    record = dict(_v2_cas_record("answer"), Status=None)
    m._save(1, [record], "windows", expected_revision=0)
    saved = m.web_put(m.KnowledgeV2WebInput(records=[dict(record, Answer="edited")], expected_revision=1), {"id": 1})
    assert saved["revision"] == 2 and saved["records"][0]["Answer"] == "edited"
    tombstone = dict(record, Status=" Deleted ", Enabled=False)
    m._save(1, [tombstone], "windows", expected_revision=2)
    for incoming in (record, dict(record, Enabled=False), dict(record, Status="active")):
        with pytest.raises(HTTPException) as exc:
            m.web_put(m.KnowledgeV2WebInput(records=[incoming], expected_revision=3), {"id": 1})
        assert exc.value.status_code == 409
    assert m._state(1)["records"] == [tombstone]
    result = m.web_put(m.KnowledgeV2WebInput(records=[], expected_revision=3), {"id": 1})
    assert result["revision"] == 3 and result["records"] == [tombstone]
    restored = m._merge_web_package([tombstone], [record], "replace")
    assert restored == [tombstone]

@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_v2_web_packages_and_backups_are_cas_guarded_and_do_not_restore_deleted_ids(tmp_path):
    from fastapi import HTTPException
    m=_load_v2_cas_module(tmp_path)
    original=_v2_cas_record("first")
    m._save(1,[original],"windows",expected_revision=0)
    pkg=m.web_v2_export({"id":1})
    assert pkg["SchemaVersion"]==2 and pkg["Records"]==[original]
    conflicting=dict(original,Answer="changed")
    payload=m.KnowledgeV2PackageInput(expected_revision=1,mode="merge",package=dict(pkg,Records=[conflicting]))
    merged=m.web_v2_import(payload,{"id":1})
    assert len(merged["records"])==2
    assert any(x["Status"]=="candidate" and not x["Enabled"] for x in merged["records"])
    with pytest.raises(HTTPException) as stale:
        m.web_v2_import(payload,{"id":1})
    assert stale.value.status_code==409
    m.web_put(m.KnowledgeV2WebInput(records=[],expected_revision=2),{"id":1})
    backups=m.web_v2_backups(client={"id":1})["backups"]
    prior=next(x for x in backups if x["revision"]==1)
    restored=m.web_v2_restore(prior["id"],m.KnowledgeV2RestoreInput(expected_revision=3,restore_confirmed=True),{"id":1})
    assert all(x["Status"]=="deleted" for x in restored["records"])

def test_web_v2_editor_and_packages_do_not_call_legacy_knowledge_api():
    js=read(ROOT/"services/api-control-plane/static/bot-web-v2.js")
    html=read(ROOT/"services/api-control-plane/static/bot-web.html")
    assert 'openKnowledgeV2Dialog(null,p.question,p.answer)' in js
    assert 'api("/api/bot-web/knowledge-v2/export")' in js
    assert 'api("/api/bot-web/knowledge-v2/import"' in js
    assert '/api/bot-web/knowledge/' not in js
    assert '/api/bot-web/knowledge?' not in js
    assert 'id="knowledgeDialog"' not in html
    render=js.split("function renderKnowledgeV2(",1)[1].split("function openKnowledgeV2Dialog",1)[0]
    assert 'esc(quality)' in render

@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_remote_v2_operations_are_shop_bound_confirmed_and_exclusive(tmp_path):
    from fastapi import HTTPException
    m=_load_v2_cas_module(tmp_path)
    with m._cp.db() as conn:
        conn.execute("ALTER TABLE bot_commands ADD COLUMN completed_at TEXT")
    _register_v2_tenant_devices(m, "shop-a", ["a" * 32])
    with pytest.raises(HTTPException):
        m.web_v2_operation(m.KnowledgeV2OperationInput(action="history_scan"),{"id":1})
    with pytest.raises(HTTPException):
        m.web_v2_operation(m.KnowledgeV2OperationInput(action="rollback",confirmed=True),{"id":1})
    task=m.web_v2_operation(m.KnowledgeV2OperationInput(action="history_scan",confirmed=True,device_id="a"*32),{"id":1})
    with pytest.raises(HTTPException) as busy:
        m.web_v2_operation(m.KnowledgeV2OperationInput(action="revision_list",device_id="a"*32),{"id":1})
    assert busy.value.status_code==409
    assert m.web_v2_operation_status(task["command_id"],{"id":1})["status"]=="pending"
    assert m.web_v2_operation_cancel(task["command_id"],{"id":1})["status"]=="cancelled"
    assert m.web_v2_operation(m.KnowledgeV2OperationInput(action="history_status",device_id="a"*32),{"id":1})["command_id"]!=task["command_id"]

@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_atomic_operations_require_version_confirmation_and_hide_old_shop_history(tmp_path):
    from fastapi import HTTPException
    m=_load_v2_cas_module(tmp_path)
    with m._cp.db() as conn:
        conn.execute("ALTER TABLE bot_commands ADD COLUMN completed_at TEXT")
    _register_v2_tenant_devices(m, "shop-a", ["a" * 32])
    with pytest.raises(HTTPException) as batch_unconfirmed:
        m.web_v2_operation(m.KnowledgeV2OperationInput(action="atomic_conflict_batch",fact_key="scope",
            atom_id="a"*64,fingerprint="b"*64,device_id="a"*32),{"id":1})
    assert batch_unconfirmed.value.status_code==400
    with pytest.raises(HTTPException) as invalid_batch:
        m.web_v2_operation(m.KnowledgeV2OperationInput(action="atomic_conflict_batch",confirmed=True,
            fact_key="scope",atom_id="bad",fingerprint="b"*64,device_id="a"*32),{"id":1})
    assert invalid_batch.value.status_code==400
    args=dict(action="atomic_revise",knowledge_id="fact",atom_id="a"*64,fingerprint="b"*64,
              replacement_value="30元",device_id="a"*32)
    with pytest.raises(HTTPException) as exc:
        m.web_v2_operation(m.KnowledgeV2OperationInput(**args),{"id":1})
    assert exc.value.status_code==400
    with pytest.raises(HTTPException) as exc:
        m.web_v2_operation(m.KnowledgeV2OperationInput(**{**args,"confirmed":True,"fingerprint":"bad"}),{"id":1})
    assert exc.value.status_code==400
    task=m.web_v2_operation(m.KnowledgeV2OperationInput(**args,confirmed=True),{"id":1})
    cid=task["command_id"]
    with m._cp.db() as conn:
        tenant_a = conn.execute("SELECT tenant_id FROM bot_knowledge_v2_tenants WHERE shop_key='shop-a'").fetchone()["tenant_id"]
        conn.execute("DELETE FROM bot_knowledge_v2_tenant_clients WHERE tenant_id=? AND client_id=1", (tenant_a,))
        conn.execute("DELETE FROM bot_knowledge_v2_tenant_devices WHERE tenant_id=? AND registered_client_id=1", (tenant_a,))
        conn.execute("DELETE FROM bot_knowledge_v2_devices WHERE client_id=1 AND shop_key='shop-a'")
        conn.execute("UPDATE bot_client_shop_binding SET shop_key='shop-b' WHERE client_id=1")
    _register_v2_tenant_devices(m, "shop-b", ["b" * 32])
    assert m.web_v2_operations({"id":1})["items"]==[]
    for handler in (m.web_v2_operation_status,m.web_v2_operation_cancel,m.web_v2_operation_abandon):
        with pytest.raises(HTTPException) as exc:
            handler(cid,{"id":1})
        assert exc.value.status_code==404
    new=m.web_v2_operation(m.KnowledgeV2OperationInput(action="atomic_history",knowledge_id="fact",device_id="b"*32),{"id":1})
    assert new["command_id"]!=cid


def test_remote_v2_operations_claim_before_dispatch_and_guard_results():
    s=read(ROOT/"services/api-control-plane/bot_web_console.py")
    claim=s.split("def _command_rows(",1)[1].split("def _decode_message_attachment",1)[0]
    assert 'conn.execute("BEGIN IMMEDIATE")' in claim
    assert "payload[\"claim\"]=secrets.token_hex(24)" in claim
    assert "shop_id: str = \"\"" in claim
    assert 'payload.get("shop_key")!=shop_id' in claim
    assert "bound_shop_id != shop_id" in claim
    assert "status='running'" in claim and "status='pending'" in claim
    assert "secrets.compare_digest(expected,supplied)" in s
    assert "knowledge_v2_operation_cancel" in claim

def test_web_operations_ui_uses_selected_device_and_atomic_bulk_revision():
    web=read(ROOT/"services/api-control-plane/static/bot-web-v2-operations.js")
    html=read(ROOT/"services/api-control-plane/static/bot-web.html")
    windows=read(ROOT/"src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    repo=read(ROOT/"src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    for action in ("history_status","history_scan","history_resume","revision_generate","revision_apply","revision_reject","conflict_list","conflict_resolve","rollback_list","rollback"):
        assert action in web and action in windows
    assert "device_id:selected" in web
    assert "v2Ops.checkpointDevice===$(" in web
    assert 'expected_revision:expected' in web and "v2BulkIds.clear()" in web
    assert 'Status:"deleted"' in web
    assert "knowledgeV2BulkDelete" in html
    assert "knowledge_v2_operation_cancel" in windows
    assert 'EditorRecordFingerprint(before) != EditorRecordFingerprint(applied)' in repo
    assert "expectedRevisionId" in repo

@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_remote_operation_claims_once_across_two_devices_and_rejects_unclaimed_results(tmp_path):
    m=_load_v2_cas_module(tmp_path)
    spec=importlib.util.spec_from_file_location("bot_web_console_claim_test",ROOT/"services/api-control-plane/bot_web_console.py")
    console=importlib.util.module_from_spec(spec)
    spec.loader.exec_module(console)
    console._cp=m._cp
    with m._cp.db() as conn:
        conn.execute("ALTER TABLE bot_commands ADD COLUMN completed_at TEXT")
    _register_v2_tenant_devices(m, "shop-a", ["a" * 32, "b" * 32])
    task=m.web_v2_operation(m.KnowledgeV2OperationInput(action="history_scan",confirmed=True,device_id="a"*32),{"id":1})
    assert console._command_rows(1,"shop-a","b"*32)==[]
    barrier=threading.Barrier(2)
    def claim():
        barrier.wait(timeout=5)
        return console._command_rows(1,"shop-a","a"*32)
    with ThreadPoolExecutor(max_workers=2) as pool:
        futures=[pool.submit(claim),pool.submit(claim)]
        rows=[row for future in futures for row in future.result(timeout=10)]
    assert len(rows)==1
    command=rows[0];cid=command["id"];claim_token=command["payload"]["claim"]
    console._apply_command_results(1,[{"id":cid,"success":True,"result":{"forged":True}}])
    assert m.web_v2_operation_status(cid,{"id":1})["status"]=="running"
    console._apply_command_results(1,[{"id":cid,"claim":claim_token,"phase":"running","success":True,"result":{"messages":150}}])
    assert m.web_v2_operation_status(cid,{"id":1})["result"]["messages"]==150
    assert m.web_v2_operation_cancel(cid,{"id":1})["status"]=="cancel_requested"
    assert console._command_rows(1,"shop-a","b"*32)==[]
    assert console._command_rows(1,"shop-a","a"*32)[0]["type"]=="knowledge_v2_operation_cancel"
    console._apply_command_results(1,[{"id":cid,"claim":claim_token,"phase":"cancelled","success":False,"result":{}}])
    assert m.web_v2_operation_status(cid,{"id":1})["status"]=="cancelled"
    console._apply_command_results(1,[{"id":cid,"claim":claim_token,"success":True,"result":{"duplicate":True}}])
    assert m.web_v2_operation_status(cid,{"id":1})["status"]=="cancelled"

@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_feedback_convergence_requires_two_registered_persisted_device_receipts(tmp_path):
    import hashlib,uuid,base64
    from datetime import datetime,timezone
    m=_load_v2_cas_module(tmp_path)
    m._cp.iso_now=lambda:datetime.now(timezone.utc).isoformat()
    _register_v2_tenant_devices(m, "shop-a", ["a" * 32, "b" * 32])
    event={"Id":uuid.uuid4().hex,"KnowledgeId":"a","EventType":"sent","UtcTicks":m._feedback_now_ticks()}
    canonical="\n".join((event["Id"],base64.b64encode(event["KnowledgeId"].encode()).decode(),event["EventType"],str(event["UtcTicks"])))
    digest=hashlib.sha256(canonical.encode()).hexdigest()
    initial=m.runtime_feedback_sync(m.KnowledgeV2FeedbackInput(events=[event],device_id="a"*32,local_event_count=1,local_event_digest=digest),None,"shop-a")
    assert not m.web_v2_devices({"id":1})["two_device_nonempty_convergence"]
    def prove(device,digest):
        return m.runtime_feedback_sync(m.KnowledgeV2FeedbackInput(epoch=initial["epoch"],cursor=initial["cursor"],device_id=device,
            local_event_count=1,local_event_digest=digest),None,"shop-a")
    prove("a"*32,digest);prove("b"*32,"0"*64)
    assert m.web_v2_devices({"id":1})["verified_devices"]==1
    prove("b"*32,digest)
    proof=m.web_v2_devices({"id":1})
    assert proof["verified_devices"]==2 and proof["two_device_nonempty_convergence"]
    m.runtime_feedback_sync(m.KnowledgeV2FeedbackInput(events=[dict(event,Id=uuid.uuid4().hex)]),None,"shop-a")
    assert not m.web_v2_devices({"id":1})["two_device_nonempty_convergence"]

def test_remote_knowledge_job_receipts_survive_restart_without_replaying_mutations():
    source=read(ROOT/"src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    assert "ProtectedData.Protect(plain" in source
    assert "ProtectedData.Unprotect(encrypted" in source
    assert "CrossProcessAtomicStateFile.WriteAllTextAtomic(path" in source
    start=source.split("private static void StartKnowledgeOperation(",1)[1].split("private static async Task<JObject> ExecuteKnowledgeOperationAsync",1)[0]
    assert start.index("WriteKnowledgeJournal(path, journalScope, receipt)") < start.index("Task.Run(async")
    assert "WriteKnowledgeJournal(job.JournalPath, job.JournalScope, result)" in start
    assert 'result["phase"] = completed ? "completed" : "interrupted"' in source
    assert "RecoverInterruptedKnowledgeOperation(state, id, result, scope, claim)" in source
    assert "EnsureKnowledgeResultDurable(x.Value, journalScope)" in source
    assert "ReferenceEquals(current, pair.Value)" in source
    assert "ThenBy(x => x.Key).Take(100)" in source
    assert "File.Delete(path)" in source

def test_remote_result_acknowledgement_is_claim_specific_and_idempotent():
    console=read(ROOT/"services/api-control-plane/bot_web_console.py")
    client=read(ROOT/"src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    assert '"knowledge_result_receipts": knowledge_receipts' in console
    assert "secrets.compare_digest(expected,supplied)" in console
    assert 'knowledge_receipts.append({"id":command_id,"claim":supplied})' in console
    assert 'elif phase=="interrupted":' in console
    assert 'knowledgeReceipts = root["knowledge_result_receipts"] as JArray' in client
    assert 'x.Value<long?>("id") == pair.Key && (string)x["claim"] == claim' in client


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_revision_history_two_devices_isolated_idempotent_and_never_replays_corpus(tmp_path):
    from fastapi import HTTPException
    import json
    module = _load_v2_cas_module(tmp_path)
    row={"Id":"a"*32,"KnowledgeId":"a","MessageRecordId":"revision-candidate:example",
         "Action":"apply","PreviousJson":json.dumps(_v2_cas_record("before")),
         "CurrentJson":json.dumps(_v2_cas_record("after")),"CreatedAtTicks":638000000000000000}
    send=module.runtime_revision_sync
    model=module.KnowledgeV2RevisionHistoryInput
    first=send(model(rows=[row],device_id="a"*32),None,"shop-a")
    assert first["ack_ids"]==[row["Id"]]
    assert first["source_devices"][row["Id"]]==["a"*32]
    assert first["first_reported_by"][row["Id"]]=="a"*32
    other=send(model(epoch=first["epoch"],cursor=0,device_id="b"*32),None,"shop-a")
    assert other["rows"]==[row]
    assert other["source_devices"][row["Id"]]==["a"*32,"b"*32]
    assert other["first_reported_by"][row["Id"]]=="a"*32
    status=module.web_revision_sync_status({"id":1})
    assert status["revision_source_devices"]==2
    assert status["first_reported_revision_count"]==1
    assert status["first_reported_device_count"]==1
    resent=send(model(epoch=other["epoch"],cursor=other["cursor"],rows=[row],device_id="b"*32),None,"shop-a")
    assert resent["first_reported_by"][row["Id"]]=="a"*32
    with pytest.raises(HTTPException) as conflict:
        send(model(rows=[dict(row,Action="rollback")]),None,"shop-a")
    assert conflict.value.status_code==409
    with pytest.raises(HTTPException) as isolated:
        send(model(),None,"shop-b")
    assert isolated.value.status_code==403
    assert module._state(1)["records"]==[]

    # Simulate restoring a backup retaining its epoch but missing history.
    with module._cp.db() as conn:
        conn.execute("DELETE FROM bot_knowledge_v2_tenant_revision_history WHERE tenant_id=(SELECT tenant_id FROM bot_knowledge_v2_tenants WHERE shop_key='shop-a')")
    reset=send(model(epoch=other["epoch"],cursor=other["cursor"]),None,"shop-a")
    assert reset["epoch"]==other["epoch"] and reset["cursor"]==0
    assert reset["reset_required"] is True
    # If a restore loses the history row but keeps its origin receipt, the
    # same ID cannot be rebound to different immutable revision contents.
    with pytest.raises(HTTPException) as origin_conflict:
        send(model(epoch=reset["epoch"],cursor=0,rows=[dict(row,MessageRecordId="reused-id")],
                   device_id="b"*32),None,"shop-a")
    assert origin_conflict.value.status_code==409
    recovered=send(model(epoch=reset["epoch"],cursor=reset["cursor"],rows=[row],device_id="b"*32),None,"shop-a")
    assert recovered["reset_required"] is False and recovered["rows"]==[row]
    assert recovered["first_reported_by"][row["Id"]]=="a"*32
    assert module._state(1)["records"]==[]



@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_sqlite_snapshot_sync_accepts_5001_records_and_preserves_cas(tmp_path):
    module=_load_v2_cas_module(tmp_path)
    records=[dict(_v2_cas_record("answer"),Id=f"r-{i}") for i in range(5001)]
    saved=module._save(1,records,"windows",expected_revision=0)
    assert saved["revision"]==1 and len(saved["records"])==5001
    assert len(module._state(1)["records"])==5001
    stale=module._save(1,[records[0]],"windows",expected_revision=0)
    assert stale["revision"]==1 and len(stale["records"])==5001


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_revision_convergence_requires_two_registered_persisted_matching_receipts(tmp_path):
    import json
    from datetime import datetime, timezone
    module = _load_v2_cas_module(tmp_path)
    module._cp.iso_now=lambda: datetime.now(timezone.utc).isoformat()
    _register_v2_tenant_devices(module, "shop-a", ["a" * 32, "b" * 32])
    row={"Id":"c"*32,"KnowledgeId":"a","MessageRecordId":"test","Action":"apply",
        "PreviousJson":json.dumps(_v2_cas_record("before")),"CurrentJson":json.dumps(_v2_cas_record("after")),
        "CreatedAtTicks":638000000000000000}
    model=module.KnowledgeV2RevisionHistoryInput
    send=module.runtime_revision_sync
    first=send(model(rows=[row]),None,"shop-a")
    with module._cp.db() as conn:
        tenant_id=int(conn.execute("SELECT tenant_id FROM bot_knowledge_v2_tenants WHERE shop_key='shop-a'").fetchone()["tenant_id"])
        count,digest,cursor=module._revision_digest(conn,tenant_id,"shop-a")
    def prove(device,proof):
        return send(model(epoch=first["epoch"],cursor=cursor,device_id=device,
            local_revision_count=count,local_revision_digest=proof),None,"shop-a")
    prove("a"*32,digest)
    prove("b"*32,"0"*64)
    assert module.web_revision_sync_status({"id":1})["verified_devices"]==1
    prove("b"*32,digest)
    proof=module.web_revision_sync_status({"id":1})
    assert proof["two_device_nonempty_convergence"]
    assert proof["revision_history_digest"]==digest
    assert proof["revision_highwater"]==cursor
    assert proof["revision_action_counts"]=={"apply":1}
    send(model(rows=[dict(row,Id="d"*32,Action="rollback")]),None,"shop-a")
    next_proof=module.web_revision_sync_status({"id":1})
    assert not next_proof["two_device_nonempty_convergence"]
    assert next_proof["revision_history_digest"]!=digest
    assert next_proof["revision_action_counts"]=={"apply":1,"rollback":1}


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_paged_v2_upload_atomic_cas_tombstones_over_50000_and_survives_restart(tmp_path):
    from fastapi import HTTPException
    module=_load_v2_cas_module(tmp_path)
    model=module.KnowledgeV2PagedSyncInput
    def send(operation, **kwargs):
        return module.runtime_paged_sync(model(operation=operation,**kwargs),None,"shop-a")
    first=send("manifest")
    base=dict(revision=first["revision"],digest=first["digest"],upload_id="a"*32)
    rows=[dict(_v2_cas_record("answer"),Id=f"r-{i}",Title=f"knowledge {i}"+(" needle" if i==49999 else "")) for i in range(50001)]
    pages=[rows[i:i+128] for i in range(0,len(rows),128)]
    send("begin",**base,batch_count=len(pages),delta_count=len(rows),record_count=len(rows))
    send("append",**base,batch_index=0,records=pages[0])
    send("append",**base,batch_index=0,records=pages[0])
    with pytest.raises(HTTPException):
        send("commit",**base)
    assert module._state(1)["revision"]==0
    restart_after=len(pages)//2
    for i,page in enumerate(pages[1:restart_after],1):
        send("append",**base,batch_index=i,records=page)

    # A new application/module instance sees the durable staging rows and can
    # finish the exact same upload without replaying or publishing partial data.
    module=_load_v2_cas_module(tmp_path)
    model=module.KnowledgeV2PagedSyncInput
    for i,page in enumerate(pages[restart_after:],restart_after):
        send("append",**base,batch_index=i,records=page)
    result=send("commit",**base)
    assert result["committed"] and result["revision"]==1 and result["record_count"]==50001
    # A 50k+ change set is too large for the bounded delta cache; clients
    # must fall back to the pinned snapshot rather than allocate an unbounded delta.
    unavailable=send("delta_manifest",revision=result["revision"],digest=result["digest"],
        base_revision=first["revision"],base_digest=first["digest"])
    assert not unavailable["available"]
    # The Web management reader must page the same 50k+ snapshot without
    # materializing the entire JSON array and must pin all pages to one revision.
    web_first=module.web_get_page(offset=0,limit=500,expected_revision=result["revision"],client={"id":1})
    assert web_first["total_count"]==50001 and len(web_first["records"])<=500
    assert web_first["next_offset"]>0 and web_first["has_more"]
    web_last=module.web_get_page(offset=50000,limit=500,expected_revision=result["revision"],client={"id":1})
    assert len(web_last["records"])==1 and not web_last["has_more"]
    web_search=module.web_get_page(offset=0,limit=500,q="NEEDLE",expected_revision=result["revision"],client={"id":1})
    assert web_search["total_count"]==1 and web_search["records"][0]["Id"]=="r-49999"
    with pytest.raises(HTTPException):
        module.web_get_page(offset=0,limit=500,q="x"*201,client={"id":1})
    with pytest.raises(HTTPException):
        module.web_get_page(offset=0,limit=500,expected_revision=0,client={"id":1})
    actual=[]
    offset=0
    while offset<result["record_count"]:
        page=send("page",revision=result["revision"],digest=result["digest"],offset=offset)
        assert len(page["records"])<=128 and page["next_offset"]>offset
        actual.extend(page["records"])
        offset=page["next_offset"]
    assert len(actual)==len(rows) and {x["Id"] for x in actual}=={x["Id"] for x in rows}
    base2=dict(revision=result["revision"],digest=result["digest"],upload_id="b"*32)
    send("begin",**base2,batch_count=1,delta_count=1,record_count=len(rows))
    deleted=dict(rows[0],Enabled=False,Status="deleted")
    send("append",**base2,batch_index=0,records=[deleted])
    second=send("commit",**base2)
    assert len(module._state(1)["records"])==50001
    available=send("delta_manifest",revision=second["revision"],digest=second["digest"],
        base_revision=result["revision"],base_digest=result["digest"])
    assert available["available"] and available["delta_count"]==1
    delta=send("delta_page",revision=second["revision"],digest=second["digest"],
        base_revision=result["revision"],base_digest=result["digest"],offset=0)
    assert len(delta["records"])==1
    assert delta["records"][0]["Id"]=="r-0" and delta["records"][0]["Status"]=="deleted"
    with pytest.raises(HTTPException):
        send("page",revision=result["revision"],digest=result["digest"],offset=0)
    base3=dict(revision=second["revision"],digest=second["digest"],upload_id="c"*32)
    send("begin",**base3,batch_count=1,delta_count=1,record_count=len(rows))
    send("append",**base3,batch_index=0,records=[rows[0]])
    rejected=send("commit",**base3)
    assert not rejected["committed"] and rejected["sync_warning"]["code"]=="cloud_delete_wins"
    assert module._state(1)["revision"]==2
    base4=dict(revision=second["revision"],digest=second["digest"],upload_id="d"*32)
    send("begin",**base4,batch_count=1,delta_count=1,record_count=len(rows))
    send("append",**base4,batch_index=0,records=[dict(rows[1],Answer="unpublished")])
    assert send("abort",**base4)["aborted"]
    with pytest.raises(HTTPException):
        send("commit",**base4)
    assert module._state(1)["revision"]==2


def test_paged_manifest_and_page_decode_are_bounded_to_sqlite_json_each():
    server=read(SERVER)
    snapshot=server[server.index("def _paged_snapshot("):server.index("def _paged_json_array_query(")]
    page=server[server.index("def _paged_state_page("):server.index("def _paged_state_all(")]
    assert "json_array_length" in snapshot
    assert "SELECT revision,digest,length(records_json)" in snapshot
    assert "substr(records_json" in snapshot
    assert "json.loads(encoded)" not in snapshot
    assert "json_each(state.records_json)" in page
    assert "json.loads(row[\"value\"])" in page
    assert ".fetchall()" not in page
    assert 'def _paged_json_array_query(query, value_expr="value")' in server
    assert '@router.get("/api/bot-web/knowledge-v2/manifest")' in server
    assert "_paged_state_count(conn, tenant_id, q)" in server
    delta_page=server[server.index("def _paged_delta_page("):server.index("def _paged_state_count(")]
    assert "json_each(delta.records_json)" in delta_page
    assert ".fetchall()" not in delta_page
    assert "digest TEXT NOT NULL DEFAULT ''" in server
    assert "ALTER TABLE bot_knowledge_v2_state ADD COLUMN digest" in server
    assert "digest=excluded.digest" in server
    runtime=server[server.index("def runtime_paged_sync("):server.index('@router.post("/api/runtime/v1/bot-web/knowledge-v2-sync")')]
    assert "_paged_snapshot(conn,tenant_id)" in runtime
    assert "_paged_state_page(conn, tenant_id, payload.offset, _PAGE_RECORDS)" in runtime
    assert "_paged_delta_page(" in runtime
    assert "_paged_state_all(conn,tenant_id,record_count)" in runtime
    assert "records_json=_paged_snapshot" not in runtime
    state_page=server[server.index("def _paged_state_page("):server.index("def _paged_state_all(")]
    assert "json_each(state.records_json)" in state_page
    state_all=server[server.index("def _paged_state_all("):server.index("def _paged_manifest(")]
    assert "json_each(state.records_json)" in state_all
    assert "_paged_state_all(conn,tenant_id,record_count)" in server
    assert "records = {}" in state_all
    assert 'record_id = item.get("Id")' in state_all
    assert "record_id in records" in state_all
    assert "return records" in state_all
    assert "_store_paged_delta_rows(conn,tenant_id,revision,digest,changed_rows if not delta_overflow else None,target_digest)" in runtime
    assert "def _store_paged_delta_rows(" in server
    commit = runtime[runtime.index("current=_paged_state_all"):runtime.index("_store_paged_delta_rows(conn,tenant_id,revision,digest,changed_rows if not delta_overflow else None,target_digest)")]
    assert "merged=current" in commit
    assert "merged=dict(current)" not in commit
    assert "changed_rows.append(row)" in commit
    assert "delta_overflow=True" in commit
    assert "encoder=json.JSONEncoder(ensure_ascii=False,separators=(\",\",\":\"),sort_keys=True)" in commit
    assert "stream=io.StringIO()" in commit
    assert "for index,row in enumerate(merged.values())" in commit
    assert "encoder.iterencode(row)" in commit
    assert "encoded_bytes+=len(chunk)" in commit
    assert "hasher.update(chunk)" in commit
    assert "target_digest=hasher.hexdigest()" in commit
    assert "rows=list(merged.values())" not in runtime
    assert "for start in range(0,len(encoded),262144)" not in runtime
    assert "target_digest=hashlib.sha256(encoded.encode" not in commit
    assert "len(encoded.encode(\"utf-8\"))" not in commit
    assert ".fetchall()" not in state_page
    route=server[server.index('def web_get_page('):server.index('@router.put("/api/bot-web/knowledge-v2")')]
    assert "_paged_state_page(conn, tenant_id, offset, limit, q)" in route
    assert 'SELECT revision,records_json' not in route
    assert 'row["records_json"]' not in route
    assert "_MAX_PAGED_RECORDS = 100000" in server
    client=read(WINDOWS)
    assert "count > 100000" in client


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_paged_download_delta_pins_base_and_target_for_legacy_and_paged_writes(tmp_path):
    from fastapi import HTTPException
    module=_load_v2_cas_module(tmp_path)
    model=module.KnowledgeV2PagedSyncInput
    def send(operation, **kwargs):
        return module.runtime_paged_sync(model(operation=operation,**kwargs),None,"shop-a")
    rows=[dict(_v2_cas_record("answer"),Id=f"r-{i}") for i in range(200)]
    module._save(1,rows,"windows",expected_revision=0)
    base=send("manifest")
    replacement=dict(rows[0],Answer="updated")
    module._save(1,[replacement]+rows[1:],"web",expected_revision=1)
    target=send("manifest")
    args=dict(revision=target["revision"],digest=target["digest"],
              base_revision=base["revision"],base_digest=base["digest"])
    assert send("delta_manifest",**args)["delta_count"]==1
    page=send("delta_page",**args)
    assert page["records"]==[replacement] and page["next_offset"]==1
    assert not send("delta_manifest",**dict(args,base_digest="0"*64))["available"]
    upload=dict(revision=target["revision"],digest=target["digest"],upload_id="e"*32)
    send("begin",**upload,batch_count=1,delta_count=1,record_count=200)
    tombstone=dict(rows[1],Enabled=False,Status="deleted")
    send("append",**upload,batch_index=0,records=[tombstone])
    next_manifest=send("commit",**upload)
    args2=dict(revision=next_manifest["revision"],digest=next_manifest["digest"],
               base_revision=target["revision"],base_digest=target["digest"])
    assert send("delta_page",**args2)["records"]==[tombstone]
    assert not send("delta_manifest",**dict(args2,base_revision=base["revision"],base_digest=base["digest"]))["available"]
    with pytest.raises(HTTPException):
        send("delta_page",**args)


def test_paged_upload_refreshes_stage_expiry_after_each_successful_batch(tmp_path):
    pytest.importorskip("fastapi")
    from types import SimpleNamespace
    module=_load_v2_cas_module(tmp_path)
    clock=[1000.0]
    module.time=SimpleNamespace(time=lambda: clock[0])
    model=module.KnowledgeV2PagedSyncInput
    def send(operation, **kwargs):
        return module.runtime_paged_sync(model(operation=operation,**kwargs),None,"shop-a")
    manifest=send("manifest")
    base=dict(revision=manifest["revision"],digest=manifest["digest"],upload_id="e"*32)
    rows=[dict(_v2_cas_record("answer"),Id=f"ttl-{i}") for i in range(2)]
    send("begin",**base,batch_count=2,delta_count=2,record_count=2)
    clock[0]=2000.0
    send("append",**base,batch_index=0,records=[rows[0]])
    with module._cp.db() as conn:
        expiry=conn.execute("SELECT expires FROM bot_knowledge_v2_upload WHERE upload_id=?",(base["upload_id"],)).fetchone()["expires"]
    assert expiry > 2800.0
    # This is later than the original begin-time expiry but earlier than the
    # refreshed expiry. The second batch must still find the staged upload.
    clock[0]=3000.0
    send("append",**base,batch_index=1,records=[rows[1]])
    result=send("commit",**base)
    assert result["committed"] and result["record_count"]==2


def test_revision_history_tracks_first_reporter_separately_from_replica_receipts():
    server=read(SERVER)
    repository=read(ROOT/"src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    assert "bot_knowledge_v2_tenant_revision_origins" in server
    assert '"first_reported_by":first_reported_by' in server
    assert "INSERT OR IGNORE INTO bot_knowledge_v2_tenant_revision_origins" in server
    assert "is_new_revision=prior_history is None" in server
    assert "origin_device=device_id if is_new_revision else \"\"" in server
    assert "first_reported_by_device_id<>''" in server
    assert 'response["first_reported_by"] as JObject' in repository
    assert 'key + ":first-reported-by:" + property.Name' in repository
    assert "修订首个报告设备凭证发生变化" in repository


def test_first_reporter_receipt_is_bound_to_exact_immutable_revision_payload():
    server=read(SERVER)
    assert "row_digest TEXT NOT NULL DEFAULT ''" in server
    assert "hashlib.sha256(encoded.encode(\"utf-8\")).hexdigest()" in server
    assert "修订首报凭证与修订内容不一致" in server
    assert 'ALTER TABLE bot_knowledge_v2_revision_origins ADD COLUMN row_digest' in server



@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_long_revision_chain_upload_and_download_resume_across_sync_passes(tmp_path):
    import json
    import hashlib
    import base64
    from datetime import datetime, timezone
    module = _load_v2_cas_module(tmp_path)
    module._cp.iso_now = lambda: datetime.now(timezone.utc).isoformat()
    devices = ["a" * 32, "b" * 32]
    _register_v2_tenant_devices(module, "shop-a", devices)
    model = module.KnowledgeV2RevisionHistoryInput
    records = []
    for index in range(105):
        records.append({
            "Id": f"{index + 1:032x}",
            "KnowledgeId": "a",
            "MessageRecordId": f"message-{index}",
            "Action": "apply",
            "PreviousJson": json.dumps(_v2_cas_record(f"before-{index}"), ensure_ascii=False),
            "CurrentJson": json.dumps(_v2_cas_record(f"after-{index}"), ensure_ascii=False),
            "CreatedAtTicks": 638000000000000000 + index,
        })

    # The Windows sync worker sends at most four 20-row batches per timer pass.
    epoch = ""
    cursor = 0
    acknowledged = []
    for pass_number, start in enumerate((0, 80)):
        pass_end = min(start + 80, len(records))
        for batch_start in range(start, pass_end, 20):
            batch = records[batch_start:min(batch_start + 20, pass_end)]
            response = module.runtime_revision_sync(
                model(epoch=epoch, cursor=cursor, rows=batch, device_id=devices[0]),
                None, "shop-a",
            )
            epoch, cursor = response["epoch"], response["cursor"]
            assert response["ack_ids"] == [row["Id"] for row in batch]
            assert len(response["rows"]) <= 20
            acknowledged.extend(response["ack_ids"])
        assert len(acknowledged) == pass_end
        if pass_number == 0:
            assert pass_end == 80 and len(records) - pass_end == 25

    assert len(set(acknowledged)) == 105
    assert cursor == 105

    # A second device resumes download from its durable cursor without replaying
    # the active corpus; every revision is returned once across bounded pages.
    def history_digest(rows):
        canonical = []
        for row in sorted(rows, key=lambda item: item["Id"]):
            encode = lambda value: base64.b64encode(value.encode("utf-8")).decode("ascii")
            canonical.append("\n".join([
                row["Id"], encode(row["KnowledgeId"]), encode(row["MessageRecordId"]),
                encode(row["Action"]), encode(row["PreviousJson"]), encode(row["CurrentJson"]),
                str(row["CreatedAtTicks"]),
            ]))
        return hashlib.sha256("\n".join(canonical).encode("utf-8")).hexdigest()

    download_cursor = 0
    downloaded_rows = []
    while True:
        response = module.runtime_revision_sync(
            model(epoch=epoch, cursor=download_cursor, device_id=devices[1],
                  local_revision_count=len(downloaded_rows),
                  local_revision_digest=history_digest(downloaded_rows)),
            None, "shop-a",
        )
        assert response["reset_required"] is False
        assert len(response["rows"]) <= 20
        downloaded_rows.extend(response["rows"])
        download_cursor = response["cursor"]
        if not response["has_more"]:
            break
    downloaded = [row["Id"] for row in downloaded_rows]
    assert len(downloaded) == 105
    assert len(set(downloaded)) == 105
    assert set(downloaded) == {row["Id"] for row in records}

    final_digest = history_digest(records)
    for device in devices:
        verified = module.runtime_revision_sync(
            model(epoch=epoch, cursor=105, device_id=device,
                  local_revision_count=105, local_revision_digest=final_digest),
            None, "shop-a",
        )
        assert verified["reset_required"] is False
    assert module.web_revision_sync_status({"id": 1})["two_device_nonempty_convergence"]


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_revision_history_partial_server_loss_rewinds_ack_and_recovers_missing_rows(tmp_path):
    import json
    import base64
    import hashlib
    from datetime import datetime, timezone
    module = _load_v2_cas_module(tmp_path)
    module._cp.iso_now = lambda: datetime.now(timezone.utc).isoformat()
    device = "c" * 32
    tenant_id = _register_v2_tenant_devices(module, "shop-a", [device])
    records = [{
        "Id": f"{index + 1:032x}",
        "KnowledgeId": "a",
        "MessageRecordId": f"message-{index}",
        "Action": "apply",
        "PreviousJson": json.dumps(_v2_cas_record(f"before-{index}"), ensure_ascii=False),
        "CurrentJson": json.dumps(_v2_cas_record(f"after-{index}"), ensure_ascii=False),
        "CreatedAtTicks": 638000000000000000 + index,
    } for index in range(3)]
    model = module.KnowledgeV2RevisionHistoryInput
    first = module.runtime_revision_sync(
        model(rows=records, device_id=device), None, "shop-a"
    )
    assert first["cursor"] == 3

    # Simulate a partial server restore: an older row is missing, but the
    # maximum sequence and device cursor remain unchanged.
    with module._cp.db() as conn:
        conn.execute(
            """DELETE FROM bot_knowledge_v2_tenant_revision_history
               WHERE tenant_id=? AND revision_id=?""",
            (tenant_id, records[1]["Id"]),
        )

    canonical = []
    for row in sorted(records, key=lambda item: item["Id"]):
        encode = lambda value: base64.b64encode(value.encode("utf-8")).decode("ascii")
        canonical.append("\n".join([
            row["Id"], encode(row["KnowledgeId"]), encode(row["MessageRecordId"]),
            encode(row["Action"]), encode(row["PreviousJson"]), encode(row["CurrentJson"]),
            str(row["CreatedAtTicks"]),
        ]))
    local_digest = hashlib.sha256("\n".join(canonical).encode("utf-8")).hexdigest()
    zero_cursor_proof = module.runtime_revision_sync(
        model(epoch=first["epoch"], cursor=0, device_id="d" * 32,
              local_revision_count=3, local_revision_digest=local_digest),
        None, "shop-a",
    )
    assert zero_cursor_proof["reset_required"] is True
    assert zero_cursor_proof["reset_reason"] == "local_history_ahead_of_server"

    proof = module.runtime_revision_sync(
        model(epoch=first["epoch"], cursor=first["cursor"], device_id=device,
              local_revision_count=3, local_revision_digest=local_digest),
        None, "shop-a",
    )
    assert proof["reset_required"] is True
    assert proof["reset_reason"] == "local_history_ahead_of_server"
    assert proof["cursor"] == first["cursor"]

    # The client clears its acknowledgements and re-uploads the immutable rows.
    restored = module.runtime_revision_sync(
        model(epoch=first["epoch"], cursor=proof["cursor"], rows=records, device_id=device),
        None, "shop-a",
    )
    assert restored["ack_ids"] == [row["Id"] for row in records]
    with module._cp.db() as conn:
        count, digest, highwater = module._revision_digest(conn, tenant_id, "shop-a")
    assert count == 3
    assert highwater > first["cursor"]
    assert digest == local_digest

    verified = module.runtime_revision_sync(
        model(epoch=first["epoch"], cursor=restored["cursor"], device_id=device,
              local_revision_count=3, local_revision_digest=local_digest),
        None, "shop-a",
    )
    assert verified["reset_required"] is False
    assert module.web_revision_sync_status({"id": 1})["verified_devices"] == 1




@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_revision_history_loss_with_retained_highwater_cursor_forces_full_replay(tmp_path):
    import hashlib
    import json

    module = _load_v2_cas_module(tmp_path)
    device = "e" * 32
    _register_v2_tenant_devices(module, "shop-a", [device])
    records = [{
        "Id": f"{index + 1:032x}",
        "KnowledgeId": "a",
        "MessageRecordId": f"highwater-loss-{index}",
        "Action": "apply",
        "PreviousJson": json.dumps(_v2_cas_record(f"before-{index}"), ensure_ascii=False),
        "CurrentJson": json.dumps(_v2_cas_record(f"answer-{index}"), ensure_ascii=False),
        "CreatedAtTicks": 638000000000000000 + index,
    } for index in range(3)]
    model = module.KnowledgeV2RevisionHistoryInput
    first = module.runtime_revision_sync(
        model(rows=records, device_id=device), None, "shop-a"
    )
    assert first["cursor"] == 3

    # A normally lagging client with a lower cursor should simply receive the
    # missing server page; it must not be forced into an unnecessary rewind.
    local_digest = hashlib.sha256(b"partial-local-history").hexdigest()
    behind = module.runtime_revision_sync(
        model(epoch=first["epoch"], cursor=0, device_id=device,
              local_revision_count=2, local_revision_digest=local_digest),
        None, "shop-a",
    )
    assert behind["reset_required"] is False
    assert [row["Id"] for row in behind["rows"]] == [row["Id"] for row in records]

    # Simulate local database loss after the device had already persisted the
    # server high-water cursor. The count proof must override that stale cursor.
    lost = module.runtime_revision_sync(
        model(epoch=first["epoch"], cursor=first["cursor"], device_id=device,
              local_revision_count=2, local_revision_digest=local_digest),
        None, "shop-a",
    )
    assert lost["reset_required"] is True
    assert lost["reset_reason"] == "local_history_missing_at_highwater"
    assert [row["Id"] for row in lost["rows"]] == [row["Id"] for row in records]
    assert lost["cursor"] == first["cursor"]



def test_revision_history_client_accepts_proof_triggered_rewind_at_zero_cursor():
    source = read(ROOT / "src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    start = source.index("private static bool ApplyRevisionSyncResponseCore")
    end = source.index("private static void AppendRevisionAtomicProjection", start)
    method = source[start:end]
    assert "request.Value<long?>(\"local_revision_count\") ?? 0L" in method
    assert "resetRequired &&" in method
    assert "Clear only this endpoint/shop's acknowledgements" in method



@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_registered_tenant_device_cannot_be_taken_over_by_another_shop_token(tmp_path):
    from fastapi import HTTPException
    module = _load_v2_cas_module(tmp_path)
    device_id = "e" * 32
    model = module.KnowledgeV2RevisionHistoryInput

    first = module.runtime_revision_sync(
        model(device_id=device_id), None, "shop-a"
    )
    with module._cp.db() as conn:
        tenant_id = int(conn.execute(
            "SELECT tenant_id FROM bot_knowledge_v2_tenants WHERE shop_key='shop-a'"
        ).fetchone()["tenant_id"])
        conn.execute("UPDATE bot_client_shop_binding SET shop_key='shop-a' WHERE client_id=2")

    module.bot_web_console._runtime_client = lambda request=None: {"id": 2}
    with pytest.raises(HTTPException) as takeover:
        module.runtime_revision_sync(
            model(epoch=first["epoch"], cursor=first["cursor"], device_id=device_id),
            None, "shop-a",
        )
    assert takeover.value.status_code == 409
    with module._cp.db() as conn:
        owner = conn.execute(
            "SELECT registered_client_id FROM bot_knowledge_v2_tenant_devices WHERE tenant_id=? AND device_id=?",
            (tenant_id, device_id),
        ).fetchone()
    assert owner["registered_client_id"] == 1


def test_runtime_and_web_device_registration_keep_first_client_owner():
    runtime = read(ROOT / "services/api-control-plane/knowledge_v2_sync.py")
    console = read(ROOT / "services/api-control-plane/bot_web_console.py")
    for source in (runtime, console):
        assert "设备ID已绑定本店的其他客户端，拒绝接管设备授权" in source
        assert "WHERE registered_client_id=excluded.registered_client_id" in source



@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_revoked_device_must_reprove_revision_convergence_when_re_registered(tmp_path):
    from datetime import datetime, timezone
    import json
    module = _load_v2_cas_module(tmp_path)
    module._cp.iso_now = lambda: datetime.now(timezone.utc).isoformat()
    device = "f" * 32
    row = {
        "Id": "1" * 32,
        "KnowledgeId": "a",
        "MessageRecordId": "re-register",
        "Action": "apply",
        "PreviousJson": json.dumps(_v2_cas_record("before")),
        "CurrentJson": json.dumps(_v2_cas_record("after")),
        "CreatedAtTicks": 638000000000000000,
    }
    model = module.KnowledgeV2RevisionHistoryInput
    first = module.runtime_revision_sync(model(rows=[row], device_id=device), None, "shop-a")
    with module._cp.db() as conn:
        tenant_id = int(conn.execute(
            "SELECT tenant_id FROM bot_knowledge_v2_tenants WHERE shop_key='shop-a'"
        ).fetchone()["tenant_id"])
        count, digest, highwater = module._revision_digest(conn, tenant_id, "shop-a")
    verified = module.runtime_revision_sync(
        model(epoch=first["epoch"], cursor=highwater, device_id=device,
              local_revision_count=count, local_revision_digest=digest),
        None, "shop-a",
    )
    assert verified["reset_required"] is False
    assert module.web_revision_sync_status({"id": 1})["verified_devices"] == 1

    # Simulate a revoked authorization row whose old receipt was not removed by
    # a legacy cleanup path. Re-registering must invalidate that orphaned proof.
    with module._cp.db() as conn:
        conn.execute(
            "DELETE FROM bot_knowledge_v2_tenant_devices WHERE tenant_id=? AND device_id=?",
            (tenant_id, device),
        )
    rejoined = module.runtime_revision_sync(
        model(epoch=first["epoch"], cursor=highwater, device_id=device),
        None, "shop-a",
    )
    assert rejoined["reset_required"] is False
    assert module.web_revision_sync_status({"id": 1})["verified_devices"] == 0
    with module._cp.db() as conn:
        receipt = conn.execute(
            "SELECT 1 FROM bot_knowledge_v2_tenant_revision_receipts WHERE tenant_id=? AND device_id=?",
            (tenant_id, device),
        ).fetchone()
    assert receipt is None


def test_runtime_and_web_device_registration_invalidate_orphaned_convergence_receipts():
    runtime = read(ROOT / "services/api-control-plane/knowledge_v2_sync.py")
    console = read(ROOT / "services/api-control-plane/bot_web_console.py")
    for source in (runtime, console):
        assert "if not prior_device:" in source
        assert "DELETE FROM bot_knowledge_v2_tenant_revision_receipts" in source
        assert "DELETE FROM bot_knowledge_v2_tenant_feedback_receipts" in source


def test_revision_and_feedback_sync_cursors_are_clamped_non_negative():
    repository = read(ROOT / "src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    feedback = read(ROOT / "src/Bot/Knowledge/KnowledgeEngineV2FeedbackService.cs")
    assert 'Math.Max(0L, checkpoint.Value<long?>("cursor") ?? 0L)' in repository
    assert 'Math.Max(0L, cursor == null ? 0L : cursor.Cursor)' in feedback


def test_knowledge_v2_uses_canonical_shop_id_helpers_with_legacy_sql_columns():
    source = read(SERVER)
    assert "def _feedback_shop_id_binding(conn, runtime_principal_id, requested_shop_id=None):" in source
    assert "def _tenant_id_for_shop_id(conn, shop_id):" in source
    assert "_feedback_shop_id_binding(conn, client_id, requested_shop_key)" in source
    assert "_tenant_id_for_shop_id(conn, shop_id)" in source
    assert 'WHERE shop_key=?' in source
    assert 'INSERT INTO bot_knowledge_v2_tenants(shop_key,created_at,updated_at)' in source
    assert 'def _feedback_binding(conn, client_id, requested=None):' in source
    assert 'def _tenant_id_for_shop(conn, shop_key):' in source


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_strategy_history_sync_is_tenant_scoped_idempotent_and_cursor_paged(tmp_path):
    module = _load_v2_cas_module(tmp_path)
    device = "a" * 32
    policy_json = json.dumps({"Version": 1, "Scope": "general", "StrategyScope": "shop_default", "StrategyTargetId": "", "MinConfidence": 0.7}, separators=(",", ":"))
    row = {
        "Id": "strategy-rule:1",
        "RuleId": "strategy-rule",
        "Scope": "shop_default",
        "TargetId": "",
        "Revision": 1,
        "PolicyJson": policy_json,
        "PolicyHash": hashlib.sha256(policy_json.encode("utf-8")).hexdigest(),
        "Enabled": True,
        "UpdatedBy": "ui-acceptance",
        "UpdatedAtTicks": 638000000000000000,
    }
    model = module.KnowledgeV2StrategySyncInput
    first = module.runtime_strategy_sync(model(device_id=device, rows=[row]), None, "shop-a")
    assert first["rows"] == [row]
    assert first["ack_ids"] == [row["Id"]]
    assert first["cursor"] > 0

    replay = module.runtime_strategy_sync(
        model(epoch=first["epoch"], cursor=first["cursor"], device_id=device, rows=[row]),
        None, "shop-a",
    )
    assert replay["rows"] == []
    assert replay["ack_ids"] == [row["Id"]]

    # A second client bound to the same ShopId must receive the first device's immutable history.
    with module._cp.db() as conn:
        conn.execute("INSERT OR IGNORE INTO client_tokens(id) VALUES(3)")
        conn.execute("UPDATE bot_client_shop_binding SET shop_key='shop-a' WHERE client_id=2")
        conn.execute("INSERT OR REPLACE INTO bot_client_shop_binding(client_id,shop_key) VALUES(3,'shop-b')")
    module.bot_web_console._runtime_client = lambda request=None: {"id": 2}
    second_device = module.runtime_strategy_sync(model(device_id="b" * 32), None, "shop-a")
    assert second_device["rows"] == [row]
    assert second_device["cursor"] == first["cursor"]

    # A separately authorized tenant must not see another ShopId's strategy history.
    module.bot_web_console._runtime_client = lambda request=None: {"id": 3}
    other_shop = module.runtime_strategy_sync(model(device_id="d" * 32), None, "shop-b")
    assert other_shop["rows"] == []


@pytest.mark.skipif(importlib.util.find_spec("fastapi") is None, reason="server dependencies are not installed")
def test_strategy_history_sync_rejects_hash_tampering_and_event_id_reuse(tmp_path):
    from fastapi import HTTPException
    module = _load_v2_cas_module(tmp_path)
    device = "c" * 32
    policy_json = '{"Version":1,"Scope":"general","StrategyScope":"shop_default","StrategyTargetId":"","MinConfidence":0.7}'
    row = {
        "Id": "strategy-rule:1", "RuleId": "strategy-rule", "Scope": "shop_default",
        "TargetId": "", "Revision": 1, "PolicyJson": policy_json,
        "PolicyHash": "0" * 64, "Enabled": True, "UpdatedBy": "ui-acceptance",
        "UpdatedAtTicks": 638000000000000000,
    }
    model = module.KnowledgeV2StrategySyncInput
    with pytest.raises(HTTPException) as invalid:
        module.runtime_strategy_sync(model(device_id=device, rows=[row]), None, "shop-a")
    assert invalid.value.status_code == 400

    row["PolicyHash"] = hashlib.sha256(policy_json.encode("utf-8")).hexdigest()
    module.runtime_strategy_sync(model(device_id=device, rows=[row]), None, "shop-a")
    mismatched_scope = dict(row, PolicyJson='{"Version":1,"Scope":"general","StrategyScope":"product","StrategyTargetId":"123"}')
    mismatched_scope["PolicyHash"] = hashlib.sha256(mismatched_scope["PolicyJson"].encode("utf-8")).hexdigest()
    with pytest.raises(HTTPException) as scope_error:
        module.runtime_strategy_sync(model(device_id=device, rows=[mismatched_scope]), None, "shop-a")
    assert scope_error.value.status_code == 400
    conflicting = dict(row, PolicyJson='{"Version":1,"Scope":"general","StrategyScope":"shop_default","StrategyTargetId":"","MinConfidence":0.8}')
    conflicting["PolicyHash"] = hashlib.sha256(conflicting["PolicyJson"].encode("utf-8")).hexdigest()
    with pytest.raises(HTTPException) as conflict:
        module.runtime_strategy_sync(model(device_id=device, rows=[conflicting]), None, "shop-a")
    assert conflict.value.status_code == 409


def test_strategy_history_sync_contract_is_registered_and_shop_scoped():
    source = read(SERVER)
    assert "class KnowledgeV2StrategySyncInput(BaseModel):" in source
    assert 'CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_strategy_history' in source
    assert 'CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_strategy_receipts' in source
    assert '@router.post("/api/runtime/v1/bot-web/knowledge-v2-strategy-sync")' in source
    assert 'uuid.uuid5(uuid.UUID(hex=seed),f"strategy:{tenant_id}:{shop_key}")' in source
    assert "hashlib.sha256(policy_json.encode(\"utf-8\")).hexdigest()!=policy_hash" in source


def test_windows_strategy_history_sync_uses_tenant_endpoint_and_revision_conflict_guards():
    repository = read(ROOT / "src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    cloud = read(WINDOWS)
    assert "BuildStrategySyncRequest" in repository
    assert "ApplyStrategySyncResponse" in repository
    assert "projectedRules" in repository
    assert "row.Revision > current.Revision" in repository
    assert "两个设备修改了同一策略版本，需先解决版本冲突" in repository
    assert "KnowledgeV2StrategyRuleHistoryRow" in repository
    assert '"/api/runtime/v1/bot-web/knowledge-v2-strategy-sync"' in cloud
    assert "SyncStrategyHistoryOnce(shop, url, token, state)" in cloud
    assert "KnowledgeEngineV2Repository.ApplyStrategySyncResponse" in cloud


def test_strategy_sync_validates_policy_schema_and_reads_only_current_shop_history():
    repository = read(ROOT / "src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    assert "where ShopId = ?" in repository
    assert "shop.ShopId, ackPrefix, epoch" in repository
    assert "where ShopId = ? and not exists" in repository
    assert "StrategyPolicySnapshotValid(row.PolicyJson, row.Scope, row.TargetId)" in repository
    assert "policy.IsValid()" in repository
    assert "policy.StrategyTargetId ?? string.Empty" in repository
