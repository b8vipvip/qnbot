from __future__ import annotations

import importlib.util
import hashlib
import json
import sqlite3
import sys
import types
from contextlib import contextmanager
from pathlib import Path

import pytest


ROOT = Path(__file__).resolve().parents[3]
MODULE_PATH = ROOT / "services" / "api-control-plane" / "knowledge_v2_sync.py"
HAS_FASTAPI = importlib.util.find_spec("fastapi") is not None
needs_server_deps = pytest.mark.skipif(not HAS_FASTAPI, reason="server dependencies are not installed in Windows static CI")


class FakeControlPlane:
    def __init__(self, path: Path):
        self.path = path

    @contextmanager
    def db(self):
        conn = sqlite3.connect(str(self.path))
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA foreign_keys=ON")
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
        return "2026-12-01T00:00:00+00:00"


def load_module(tmp_path: Path):
    core = types.ModuleType("bot_web_console")
    core._cp = FakeControlPlane(tmp_path / "knowledge-v2.db")
    core._now = lambda: "2026-12-01T00:00:00+00:00"
    core._web_client = lambda request=None: {"id": 1}
    core._runtime_client = lambda request=None: {"id": 1}
    previous_core = sys.modules.get("bot_web_console")
    sys.modules["bot_web_console"] = core
    try:
        name = "knowledge_v2_sync_import_export_under_test"
        spec = importlib.util.spec_from_file_location(name, MODULE_PATH)
        module = importlib.util.module_from_spec(spec)
        assert spec and spec.loader
        sys.modules[name] = module
        spec.loader.exec_module(module)
    finally:
        if previous_core is None:
            sys.modules.pop("bot_web_console", None)
        else:
            sys.modules["bot_web_console"] = previous_core
    module._cp = core._cp
    module.bot_web_console = core

    with core._cp.db() as conn:
        conn.executescript(
            """
            CREATE TABLE client_tokens (id INTEGER PRIMARY KEY);
            INSERT INTO client_tokens(id) VALUES(1),(2);
            CREATE TABLE bot_client_shop_binding (
                client_id INTEGER PRIMARY KEY, shop_key TEXT NOT NULL,
                seller TEXT NOT NULL DEFAULT '', bound_at TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL DEFAULT ''
            );
            INSERT INTO bot_client_shop_binding(client_id,shop_key) VALUES(1,'shop-a'),(2,'shop-b');
            """
        )
    module.init_db()
    return module, core


def item(item_id: str, title: str, answer: str):
    return {
        "Id": item_id,
        "Type": "business_fact",
        "Title": title,
        "Intent": "general",
        "Subject": "商品",
        "Predicate": "support",
        "Entities": ["商品"],
        "Aliases": [],
        "Answer": answer,
        "ShortAnswer": answer,
        "Conditions": [],
        "Exclusions": [],
        "RequiredContext": [],
        "ProductIds": [],
        "RiskLevel": "normal",
        "SourceType": "test",
        "SourceId": "fixture",
        "Authority": 0.9,
        "Confidence": 0.9,
        "UseCount": 0,
        "AcceptedCount": 0,
        "CorrectionCount": 0,
        "WithdrawCount": 0,
        "Enabled": True,
        "Status": "active",
        "CreatedAt": "2026-12-01T00:00:00+00:00",
        "UpdatedAt": "2026-12-01T00:00:00+00:00",
        "LastVerifiedAt": "2026-12-01T00:00:00+00:00",
    }


def package(rows):
    return {
        "SchemaVersion": 2,
        "ExportedAt": "2026-12-01T00:00:00+00:00",
        "Records": rows,
        "Settings": None,
        "FeedbackEvents": None,
    }


@needs_server_deps
def test_legacy_revision_history_does_not_gain_a_false_first_reporter(tmp_path):
    module, _ = load_module(tmp_path)
    row = {
        "Id": "d" * 32,
        "KnowledgeId": "knowledge-legacy",
        "MessageRecordId": "legacy-message",
        "Action": "apply",
        "PreviousJson": json.dumps({"Id": "knowledge-legacy", "Answer": "before"}),
        "CurrentJson": json.dumps({"Id": "knowledge-legacy", "Answer": "after"}),
        "CreatedAtTicks": 638000000000000000,
    }
    encoded = json.dumps(row, ensure_ascii=False, sort_keys=True, separators=(",", ":"))
    with module._cp.db() as conn:
        tenant_id = int(conn.execute(
            "SELECT tenant_id FROM bot_knowledge_v2_tenants WHERE shop_key='shop-a'"
        ).fetchone()["tenant_id"])
        conn.execute(
            "INSERT INTO bot_knowledge_v2_revision_history(client_id,shop_key,revision_id,row_json) VALUES(1,?,?,?)",
            ("shop-a", row["Id"], encoded),
        )
        conn.execute(
            "INSERT INTO bot_knowledge_v2_revision_sources(client_id,shop_key,revision_id,device_id,seen_at) VALUES(1,?,?,?,?)",
            ("shop-a", row["Id"], "a" * 32, module._cp.iso_now()),
        )
        module._migrate_legacy_shop_data(conn, tenant_id, "shop-a")

    response = module.runtime_revision_sync(
        module.KnowledgeV2RevisionHistoryInput(rows=[row], device_id="b" * 32),
        None,
        "shop-a",
    )
    assert response["source_devices"][row["Id"]] == ["a" * 32, "b" * 32]
    assert row["Id"] not in response["first_reported_by"]

    with module._cp.db() as conn:
        origin = conn.execute(
            """SELECT first_reported_by_device_id,first_reported_at,row_digest
               FROM bot_knowledge_v2_tenant_revision_origins
               WHERE tenant_id=? AND revision_id=?""",
            (tenant_id,row["Id"]),
        ).fetchone()
    assert origin["first_reported_by_device_id"] == ""
    assert origin["first_reported_at"] == ""
    assert origin["row_digest"] == hashlib.sha256(encoded.encode("utf-8")).hexdigest()
    status = module.web_revision_sync_status({"id": 1})
    assert status["first_reported_revision_count"] == 0
    assert status["first_reported_device_count"] == 0



@needs_server_deps
def test_manual_editor_create_revision_is_accepted_and_replicated(tmp_path):
    from fastapi import HTTPException

    module, _ = load_module(tmp_path)
    row = {
        "Id": "f" * 32,
        "KnowledgeId": "manual-created",
        "MessageRecordId": "knowledge-center-editor",
        "Action": "create",
        "PreviousJson": "",
        "CurrentJson": json.dumps(item("manual-created", "人工新增知识", "人工标准答案")),
        "CreatedAtTicks": 638000000000000000,
    }
    response = module.runtime_revision_sync(
        module.KnowledgeV2RevisionHistoryInput(rows=[row], device_id="a" * 32),
        None,
        "shop-a",
    )
    assert response["ack_ids"] == [row["Id"]]
    assert any(x["Id"] == row["Id"] and x["Action"] == "create" for x in response["rows"])

    with module._cp.db() as conn:
        stored = conn.execute(
            "SELECT row_json FROM bot_knowledge_v2_tenant_revision_history WHERE tenant_id=(SELECT tenant_id FROM bot_knowledge_v2_tenants WHERE shop_key='shop-a') AND revision_id=?",
            (row["Id"],),
        ).fetchone()
    assert json.loads(stored["row_json"])["Action"] == "create"

    invalid = dict(row, Id="e" * 32, Action="unknown")
    with pytest.raises(HTTPException) as rejected:
        module._revision_rows([invalid])
    assert rejected.value.status_code == 400

    forged_create = dict(row, Id="d" * 32, PreviousJson=json.dumps(item("manual-created", "旧快照", "旧答案")))
    with pytest.raises(HTTPException) as rejected_create:
        module._revision_rows([forged_create])
    assert rejected_create.value.status_code == 400



@needs_server_deps
def test_web_knowledge_v2_pages_are_revision_pinned_and_search_excludes_tombstones(tmp_path):
    from fastapi import HTTPException

    module, _ = load_module(tmp_path)
    records = [item(f"page-{i}", f"问题{i}", f"答案{i}") for i in range(1205)]
    records[777]["Title"] = "特殊关键词命中记录"
    records[800]["Title"] = "特殊关键词已删除记录"
    records[800]["Status"] = "deleted"
    records[800]["Enabled"] = False
    saved = module._save(1, records, "windows", expected_revision=0)
    assert saved["revision"] == 1

    first = module.web_get_page(offset=0, limit=500, client={"id": 1})
    second = module.web_get_page(offset=500, limit=500, expected_revision=1, client={"id": 1})
    third = module.web_get_page(offset=1000, limit=500, expected_revision=1, client={"id": 1})
    assert len(first["records"]) == 500 and first["next_offset"] == 500 and first["has_more"]
    assert len(second["records"]) == 500 and second["next_offset"] == 1000 and second["has_more"]
    assert len(third["records"]) == 205 and third["next_offset"] == 1205 and not third["has_more"]
    ids = [row["Id"] for page in (first, second, third) for row in page["records"]]
    assert len(ids) == 1205 and len(set(ids)) == 1205

    matched = module.web_get_page(offset=0, limit=500, q="特殊关键词", client={"id": 1})
    assert matched["total_count"] == 1
    assert [row["Id"] for row in matched["records"]] == ["page-777"]
    manifest = module.web_v2_manifest(client={"id": 1})
    assert manifest["revision"] == 1 and manifest["record_count"] == 1205

    with pytest.raises(HTTPException) as stale:
        module.web_get_page(offset=500, limit=500, expected_revision=0, client={"id": 1})
    assert stale.value.status_code == 409


@needs_server_deps
def test_v2_export_merge_replace_and_backups_are_client_isolated(tmp_path):
    from fastapi import HTTPException

    module, _ = load_module(tmp_path)
    module._save(1, [item("a", "问题A", "答案A")], "windows", expected_revision=0)
    manifest = module.web_v2_manifest(client={"id": 1})
    assert manifest["revision"] == 1 and manifest["record_count"] == 1
    with module._cp.db() as conn:
        tenant_id = int(conn.execute(
            "SELECT tenant_id FROM bot_knowledge_v2_tenants WHERE shop_key='shop-a'"
        ).fetchone()["tenant_id"])
        conn.execute("UPDATE bot_knowledge_v2_tenant_state SET digest='' WHERE tenant_id=?", (tenant_id,))
    with module._cp.db() as conn:
        revision, digest, count = module._paged_snapshot(conn, tenant_id)
        stored = conn.execute("SELECT digest,records_json FROM bot_knowledge_v2_tenant_state WHERE tenant_id=?", (tenant_id,)).fetchone()
        assert revision == 1 and count == 1
        assert digest == hashlib.sha256(stored["records_json"].encode("utf-8")).hexdigest()
        assert stored["digest"] == digest
    exported = module.web_v2_export(client={"id": 1})
    assert exported["SchemaVersion"] == 2
    assert exported["Records"][0]["Title"] == "问题A"

    merged = module.web_v2_import(
        module.KnowledgeV2PackageInput(
            expected_revision=1,
            mode="merge",
            package=package([
                item("a", "问题A", "答案A-更新"),
                item("b", "问题B", "答案B"),
            ]),
        ),
        client={"id": 1},
    )
    assert merged["revision"] == 2
    assert {row["Id"] for row in merged["records"]} >= {"a", "b"}
    conflict = next(row for row in merged["records"] if row.get("SourceType") == "cloud_sync_conflict_candidate")
    assert conflict["SourceId"] == "a"

    backups = module.web_v2_backups(limit=20, client={"id": 1})["backups"]
    assert len(backups) == 1
    assert backups[0]["revision"] == 1

    with pytest.raises(HTTPException) as blocked:
        module.web_v2_import(
            module.KnowledgeV2PackageInput(
                expected_revision=2,
                mode="replace",
                package=package([item("c", "问题C", "答案C")]),
            ),
            client={"id": 1},
        )
    assert blocked.value.status_code == 400

    replaced = module.web_v2_import(
        module.KnowledgeV2PackageInput(
            expected_revision=2,
            mode="replace",
            replace_confirmed=True,
            package=package([item("c", "问题C", "答案C")]),
        ),
        client={"id": 1},
    )
    assert replaced["revision"] == 3
    assert [row["Id"] for row in replaced["records"] if row["Status"] != "deleted"] == ["c"]
    assert {row["Id"] for row in replaced["records"] if row["Status"] == "deleted"} >= {"a", "b"}
    assert len(module.web_v2_backups(limit=20, client={"id": 1})["backups"]) == 2

    module._save(2, [item("z", "店铺二", "答案")], "windows", expected_revision=0)
    assert module.web_v2_export(client={"id": 2})["Records"][0]["Id"] == "z"
    assert module.web_v2_export(client={"id": 1})["Records"][0]["Id"] == "c"


@needs_server_deps
def test_v2_import_rejects_duplicate_ids_and_non_v2_packages(tmp_path):
    from fastapi import HTTPException

    module, _ = load_module(tmp_path)
    with pytest.raises(HTTPException) as duplicate:
        module.web_v2_import(
            module.KnowledgeV2PackageInput(
                expected_revision=0,
                mode="merge",
                package=package([
                    item("x", "问题X", "答案1"),
                    item("x", "问题Y", "答案2"),
                ]),
            ),
            client={"id": 1},
        )
    assert duplicate.value.status_code == 400

    invalid = package([item("a", "问题A", "答案A")])
    invalid["SchemaVersion"] = 1
    with pytest.raises(HTTPException) as schema:
        module.web_v2_import(
            module.KnowledgeV2PackageInput(expected_revision=0, mode="merge", package=invalid),
            client={"id": 1},
        )
    assert schema.value.status_code == 400


@needs_server_deps
def test_v2_backup_restore_requires_confirmation_and_is_client_isolated(tmp_path):
    from fastapi import HTTPException

    module, _ = load_module(tmp_path)
    module._save(1, [item("a", "初始问题", "初始答案")], "windows", expected_revision=0)
    module._save(1, [item("a", "初始问题", "初始答案"), item("b", "新增问题", "新增答案")], "web", expected_revision=1)
    backup = module.web_v2_backups(limit=20, client={"id": 1})["backups"][0]
    assert backup["revision"] == 1

    with pytest.raises(HTTPException) as blocked:
        module.web_v2_restore(
            backup["id"],
            module.KnowledgeV2RestoreInput(expected_revision=2, restore_confirmed=False),
            client={"id": 1},
        )
    assert blocked.value.status_code == 400

    with pytest.raises(HTTPException) as isolated:
        module.web_v2_restore(
            backup["id"],
            module.KnowledgeV2RestoreInput(expected_revision=2, restore_confirmed=True),
            client={"id": 2},
        )
    assert isolated.value.status_code == 404

    restored = module.web_v2_restore(
        backup["id"],
        module.KnowledgeV2RestoreInput(expected_revision=2, restore_confirmed=True),
        client={"id": 1},
    )
    assert restored["restored_from_revision"] == 1
    assert restored["revision"] == 3
    restored_by_id = {row["Id"]: row for row in restored["records"]}
    assert restored_by_id["a"]["Status"] == "active"
    assert restored_by_id["b"]["Status"] == "deleted"
    backups = module.web_v2_backups(limit=20, client={"id": 1})["backups"]
    assert backups[0]["revision"] == 2
    assert backups[0]["reason"] == "before_web_write"



@needs_server_deps
def test_two_client_tokens_on_same_shopkey_share_one_authoritative_revision(tmp_path):
    from fastapi import HTTPException

    module, _ = load_module(tmp_path)
    with module._cp.db() as conn:
        conn.execute("DELETE FROM bot_knowledge_v2_tenant_clients WHERE client_id=2")
        conn.execute("UPDATE bot_client_shop_binding SET shop_key='shop-a' WHERE client_id=2")
        tenant_a, _ = module._knowledge_tenant(conn, 1, "shop-a")
        tenant_b, _ = module._knowledge_tenant(conn, 2, "shop-a")
        assert tenant_a == tenant_b

    first = module._save(1, [item("shared", "共享知识", "版本A")], "windows",
                         expected_revision=0, requested_shop_key="shop-a")
    assert first["revision"] == 1
    from_second_token = module._state(2, "shop-a")
    assert from_second_token["revision"] == 1
    assert from_second_token["records"][0]["Answer"] == "版本A"

    second = module._save(2, [item("shared", "共享知识", "版本B")], "windows",
                          expected_revision=1, requested_shop_key="shop-a")
    assert second["revision"] == 2
    assert module._state(1, "shop-a")["records"][0]["Answer"] == "版本B"

    with pytest.raises(HTTPException) as stale:
        module._save(1, [item("shared", "共享知识", "陈旧版本")], "web",
                     expected_revision=1, raise_on_conflict=True, requested_shop_key="shop-a")
    assert stale.value.status_code == 409


@needs_server_deps
def test_legacy_per_token_snapshots_are_archived_and_merged_into_shop_tenant(tmp_path):
    module, _ = load_module(tmp_path)
    with module._cp.db() as conn:
        conn.execute("DELETE FROM bot_knowledge_v2_tenant_clients WHERE client_id=2")
        conn.execute("UPDATE bot_client_shop_binding SET shop_key='shop-a' WHERE client_id=2")
        tenant_id = int(conn.execute(
            "SELECT tenant_id FROM bot_knowledge_v2_tenants WHERE shop_key='shop-a'"
        ).fetchone()["tenant_id"])
        first = [item("legacy-shared", "同一知识", "设备A版本")]
        second = [item("legacy-shared", "同一知识", "设备B版本")]
        conn.execute("""INSERT INTO bot_knowledge_v2_state
            (client_id,revision,records_json,updated_at,updated_by,digest) VALUES(1,4,?,?,?,?)""",
            (json.dumps(first, ensure_ascii=False), module._cp.iso_now(), "windows",
             hashlib.sha256(json.dumps(first, ensure_ascii=False).encode("utf-8")).hexdigest()))
        conn.execute("""INSERT INTO bot_knowledge_v2_state
            (client_id,revision,records_json,updated_at,updated_by,digest) VALUES(2,7,?,?,?,?)""",
            (json.dumps(second, ensure_ascii=False), module._cp.iso_now(), "windows",
             hashlib.sha256(json.dumps(second, ensure_ascii=False).encode("utf-8")).hexdigest()))
        module._migrate_legacy_shop_data(conn, tenant_id, "shop-a")

    with module._cp.db() as conn:
        state = conn.execute(
            "SELECT revision,records_json FROM bot_knowledge_v2_tenant_state WHERE tenant_id=?",
            (tenant_id,),
        ).fetchone()
        archived = conn.execute(
            "SELECT COUNT(*) AS n FROM bot_knowledge_v2_tenant_migration_archive WHERE shop_key='shop-a'"
        ).fetchone()["n"]
        legacy_count = conn.execute(
            "SELECT COUNT(*) AS n FROM bot_knowledge_v2_state WHERE client_id IN (1,2)"
        ).fetchone()["n"]
    records = json.loads(state["records_json"])
    assert state["revision"] == 8
    assert len(records) == 2
    assert any(row["Id"] == "legacy-shared" for row in records)
    assert any(row.get("SourceType") == "cloud_sync_conflict_candidate" for row in records)
    assert archived == 2
    assert legacy_count == 0


@needs_server_deps
def test_paged_upload_race_rejects_stale_device_and_preserves_both_changes_after_rebase(tmp_path):
    from concurrent.futures import ThreadPoolExecutor
    from threading import Barrier
    from fastapi import HTTPException

    module, core = load_module(tmp_path)
    # Two synthetic devices share shop-a; a third shop remains independent.
    with module._cp.db() as conn:
        conn.execute("INSERT INTO client_tokens(id) VALUES(3)")
        conn.execute("INSERT INTO bot_client_shop_binding(client_id,shop_key) VALUES(3,'shop-a')")
    core._runtime_client = lambda request: {"id": request.state.fixture_client_id}
    anchor = item("anchor", "Initial", "Visible")
    foreign = item("other", "Other shop", "Independent")
    module._save(1, [anchor], "windows", expected_revision=0, requested_shop_key="shop-a")
    third = module._save(2, [foreign], "windows", expected_revision=0, requested_shop_key="shop-b")
    changes = {1: item("device-a", "Change A", "A"), 3: item("device-b", "Change B", "B")}
    uploads = {1: "a" * 32, 3: "b" * 32}

    def request(device, op, **fields):
        fake_request = types.SimpleNamespace(
            state=types.SimpleNamespace(fixture_client_id=device),
            headers={"x-shop-key": "shop-a"},
        )
        return module.runtime_paged_sync(
            module.KnowledgeV2PagedSyncInput(operation=op, **fields),
            fake_request, x_shop_key="shop-a",
        )

    def stage(device, upload_id, manifest, record_count):
        base = {key: manifest[key] for key in ("revision", "digest")}
        envelope = dict(base, upload_id=upload_id)
        request(device, "begin", **envelope, batch_count=1, delta_count=1, record_count=record_count)
        request(device, "append", **envelope, batch_index=0, records=[changes[device]])
        return envelope

    m1, m3 = request(1, "manifest"), request(3, "manifest")
    assert m1 == m3
    stages = {device: stage(device, uploads[device], m1, 2) for device in changes}
    assert request(1, "manifest") == m1  # Neither tentative edit leaked out of staging.
    together = Barrier(2, timeout=5)

    def commit(device):
        together.wait()
        try:
            return device, request(device, "commit", **stages[device])
        except HTTPException as exc:
            return device, exc

    with ThreadPoolExecutor(max_workers=2) as pool:
        outcomes = dict(pool.map(commit, changes))
    winners = [device for device, result in outcomes.items() if isinstance(result, dict)]
    assert len(winners) == 1
    winner = winners[0]
    loser = next(device for device in changes if device != winner)
    committed = outcomes[winner]
    assert committed["committed"] is True and committed["revision"] == m1["revision"] + 1
    conflict = outcomes[loser]
    assert conflict.status_code == 409
    assert conflict.detail == {"code": "revision_conflict", "current_revision": committed["revision"]}

    assert [row["Id"] for row in module._state(loser, "shop-a")["records"]] == ["anchor", changes[winner]["Id"]]
    fresh = request(loser, "manifest")
    delta = request(loser, "delta_page", revision=fresh["revision"], digest=fresh["digest"],
                    base_revision=m1["revision"], base_digest=m1["digest"])
    assert delta["available"] is True
    assert [row["Id"] for row in delta["records"]] == [changes[winner]["Id"]]
    assert request(loser, "abort", **stages[loser])["aborted"] is True
    final = request(loser, "commit", **stage(loser, "c" * 32, fresh, 3))
    assert final["committed"] is True and final["revision"] == committed["revision"] + 1
    assert {row["Id"]: row["Answer"] for row in module._state(winner, "shop-a")["records"]} == {
        "anchor": "Visible", "device-a": "A", "device-b": "B",
    }
    assert module._state(2, "shop-b") == third
    with module._cp.db() as conn:
        assert conn.execute("SELECT COUNT(*) FROM bot_knowledge_v2_upload_page").fetchone()[0] == 0
        assert conn.execute("SELECT COUNT(*) FROM bot_knowledge_v2_upload").fetchone()[0] == 0


@needs_server_deps
def test_knowledge_v2_canonical_shop_id_helpers_keep_legacy_aliases(tmp_path):
    module, _core = load_module(tmp_path)
    with module._cp.db() as conn:
        assert module._feedback_shop_id_binding(conn, 1, "shop-a") == "shop-a"
        assert module._feedback_binding(conn, 1, "shop-a") == "shop-a"
        tenant_id = module._tenant_id_for_shop_id(conn, "shop-a")
        assert tenant_id == module._tenant_id_for_shop(conn, "shop-a")
        assert module._knowledge_tenant(conn, 1, "shop-a") == (tenant_id, "shop-a")
        with pytest.raises(module.HTTPException) as caught:
            module._feedback_shop_id_binding(conn, 1, "shop-b")
        assert caught.value.status_code == 403


@needs_server_deps
def test_optional_record_policy_roundtrip_and_explicit_reset(tmp_path):
    from fastapi import HTTPException
    module, _ = load_module(tmp_path)
    legacy = item("general", "通用问题", "通用答案")
    guarded = item("guarded", "受限问题", "受限答案")
    guarded["Policy"] = {"Version": 1, "RequireManualReview": True, "AllowSemanticMatch": False,
                         "RequireImageEvidence": True, "RequiredImageKnowledgeIds": ["image-a", "image-b"]}
    saved = module._save(1, [legacy, guarded], "windows", expected_revision=0)
    assert saved["revision"] == 1
    assert "Policy" not in module._state(1)["records"][0]
    assert module._state(1)["records"][1]["Policy"] == guarded["Policy"]
    stripped = dict(guarded)
    stripped.pop("Policy")
    with pytest.raises(HTTPException) as error:
        module._save(1, [legacy, stripped], "windows", expected_revision=1)
    assert error.value.status_code == 409
    assert module._state(1)["revision"] == 1
    reset = dict(guarded, Policy={"Version": 1, "Scope": "general", "RequireManualReview": False})
    assert module._save(1, [legacy, reset], "windows", expected_revision=1)["revision"] == 2
    assert module._state(1)["records"][1]["Policy"] == reset["Policy"]


@needs_server_deps
@pytest.mark.parametrize("policy", [
    {}, {"Version": 2}, {"Version": True},
    {"Version": 1, "RequireManualReview": "false"},
    {"Version": 1, "Scope": "unknown"},
    {"Version": 1, "MinConfidence": 1.1},
    {"Version": 1, "FutureField": True},
    {"Version": 1, "RequiredImageKnowledgeIds": "image-a"},
    {"Version": 1, "RequiredImageKnowledgeIds": [""]},
    {"Version": 1, "RequiredImageKnowledgeIds": [" image-a"]},
    {"Version": 1, "RequiredImageKnowledgeIds": [1]},
    {"Version": 1, "RequiredImageKnowledgeIds": ["x"] * 33},
])
def test_invalid_record_policy_is_rejected_not_stripped(tmp_path, policy):
    from fastapi import HTTPException
    module, _ = load_module(tmp_path)
    row = item("invalid", "问题", "答案")
    row["Policy"] = policy
    with pytest.raises(HTTPException) as error:
        module._validate_records([row])
    assert error.value.status_code == 400
