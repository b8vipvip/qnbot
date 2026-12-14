from __future__ import annotations

import importlib.util
import sqlite3
import sys
import types
from contextlib import contextmanager
from pathlib import Path

import pytest


ROOT = Path(__file__).resolve().parents[1]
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


def load_module(tmp_path: Path, monkeypatch):
    core = types.ModuleType("bot_web_console")
    core._cp = FakeControlPlane(tmp_path / "knowledge-v2.db")
    core._now = lambda: "2026-12-01T00:00:00+00:00"
    core._web_client = lambda request=None: {"id": 1}
    core._runtime_client = lambda request=None: {"id": 1}
    monkeypatch.setitem(sys.modules, "bot_web_console", core)

    name = "knowledge_v2_sync_import_export_under_test"
    spec = importlib.util.spec_from_file_location(name, MODULE_PATH)
    module = importlib.util.module_from_spec(spec)
    assert spec and spec.loader
    monkeypatch.setitem(sys.modules, name, module)
    spec.loader.exec_module(module)
    module._cp = core._cp
    module.bot_web_console = core

    with core._cp.db() as conn:
        conn.executescript(
            """
            CREATE TABLE client_tokens (id INTEGER PRIMARY KEY);
            INSERT INTO client_tokens(id) VALUES(1),(2);
            """
        )
    # Match bootstrap ordering: the shop-binding module owns this schema.
    binding_path = MODULE_PATH.with_name("bot_client_shop_binding.py")
    binding_spec = importlib.util.spec_from_file_location("shop_binding_import_export_fixture", binding_path)
    assert binding_spec and binding_spec.loader
    binding = importlib.util.module_from_spec(binding_spec)
    binding_spec.loader.exec_module(binding)
    binding._cp = core._cp
    binding.init_db()
    with core._cp.db() as conn:
        now = core._cp.iso_now()
        conn.executemany(
            "INSERT INTO bot_client_shop_binding(client_id,shop_key,bound_at,updated_at) VALUES (?,?,?,?)",
            [(1, "fixture-shop-a", now, now), (2, "fixture-shop-b", now, now)],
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
def test_v2_export_merge_replace_and_backups_are_client_isolated(tmp_path, monkeypatch):
    from fastapi import HTTPException

    module, _ = load_module(tmp_path, monkeypatch)
    module._save(1, [item("a", "问题A", "答案A")], "windows", expected_revision=0)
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
def test_v2_import_rejects_duplicate_ids_and_non_v2_packages(tmp_path, monkeypatch):
    from fastapi import HTTPException

    module, _ = load_module(tmp_path, monkeypatch)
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
def test_v2_backup_restore_requires_confirmation_and_is_client_isolated(tmp_path, monkeypatch):
    from fastapi import HTTPException

    module, _ = load_module(tmp_path, monkeypatch)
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
