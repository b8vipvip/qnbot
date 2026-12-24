from __future__ import annotations

import contextlib
import hashlib
import sqlite3

import pytest
from fastapi import HTTPException

import bot_client_shop_binding as binding
import bot_web_console as core
import knowledge_v2_sync as v2sync


class FakeControlPlane:
    def __init__(self, path):
        self.path = str(path)

    @contextlib.contextmanager
    def db(self):
        conn = sqlite3.connect(self.path)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA foreign_keys=ON")
        try:
            yield conn
            conn.commit()
        finally:
            conn.close()

    @staticmethod
    def iso_now():
        return "2026-08-11T00:00:00+00:00"

    @staticmethod
    def hash_token(token):
        return hashlib.sha256(token.encode("utf-8")).hexdigest()


def setup_cp(tmp_path):
    cp = FakeControlPlane(tmp_path / "binding.db")
    binding._cp = cp
    core._cp = cp
    with cp.db() as conn:
        conn.executescript(
            """
            CREATE TABLE client_tokens(
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL DEFAULT 'client',
                token_hash TEXT NOT NULL DEFAULT '',
                token_prefix TEXT NOT NULL DEFAULT '',
                enabled INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL DEFAULT '2026-08-11',
                last_used_at TEXT
            );
            INSERT INTO client_tokens(id) VALUES(1),(2);
            CREATE TABLE bot_messages(client_id INTEGER);
            CREATE TABLE bot_commands(client_id INTEGER);
            CREATE TABLE bot_client_state(client_id INTEGER);
            CREATE TABLE bot_conversation_reads(client_id INTEGER);
            CREATE TABLE bot_web_image_knowledge(client_id INTEGER,shop_key TEXT,id TEXT);
            CREATE TABLE bot_web_image_knowledge_sync_state(client_id INTEGER,shop_key TEXT,revision INTEGER);
            CREATE TABLE bot_web_image_knowledge_tombstones(client_id INTEGER,shop_key TEXT,id TEXT);
            CREATE TABLE bot_knowledge_state(client_id INTEGER);
            CREATE TABLE bot_knowledge_backups(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                client_id INTEGER NOT NULL,
                revision INTEGER NOT NULL,
                items_json TEXT NOT NULL DEFAULT '[]',
                content_hash TEXT NOT NULL DEFAULT '',
                reason TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL
            );
            CREATE TABLE bot_web_settings_ack(
                client_id INTEGER PRIMARY KEY,
                desired_fingerprint TEXT NOT NULL DEFAULT '',
                revision INTEGER NOT NULL DEFAULT 1,
                applied_revision INTEGER NOT NULL DEFAULT 0,
                last_error TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL
            );
            CREATE TABLE bot_web_auto_reply_rules(
                client_id INTEGER PRIMARY KEY,
                desired_settings_json TEXT NOT NULL DEFAULT '{}',
                current_settings_json TEXT NOT NULL DEFAULT '{}',
                revision INTEGER NOT NULL DEFAULT 0,
                applied_revision INTEGER NOT NULL DEFAULT 0,
                last_error TEXT NOT NULL DEFAULT '',
                settings_schema_version INTEGER NOT NULL DEFAULT 1,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE bot_web_ai_model_settings(
                client_id INTEGER PRIMARY KEY,
                desired_settings_json TEXT NOT NULL DEFAULT '{}',
                current_settings_json TEXT NOT NULL DEFAULT '{}',
                revision INTEGER NOT NULL DEFAULT 0,
                applied_revision INTEGER NOT NULL DEFAULT 0,
                last_error TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL
            );
            CREATE TABLE wecom_client_settings(
                client_id INTEGER PRIMARY KEY,
                enabled INTEGER NOT NULL DEFAULT 0,
                corp_id TEXT NOT NULL DEFAULT '',
                app_secret_cipher TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL,
                FOREIGN KEY(client_id) REFERENCES client_tokens(id)
            );
            CREATE TABLE wecom_handoff_tickets(
                ticket_id TEXT PRIMARY KEY,
                client_id INTEGER NOT NULL,
                client_name TEXT NOT NULL,
                seller TEXT NOT NULL,
                buyer TEXT NOT NULL,
                question TEXT NOT NULL,
                reason TEXT NOT NULL,
                notified_users TEXT NOT NULL,
                status TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                last_error TEXT
            );
            CREATE TABLE wecom_handoff_commands(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ticket_id TEXT NOT NULL,
                wecom_msg_id TEXT NOT NULL UNIQUE,
                from_user TEXT NOT NULL,
                reply_text TEXT NOT NULL,
                status TEXT NOT NULL,
                attempts INTEGER NOT NULL DEFAULT 0,
                claim_client_id INTEGER,
                claim_token TEXT,
                claim_until TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                last_error TEXT,
                FOREIGN KEY(ticket_id) REFERENCES wecom_handoff_tickets(ticket_id)
            );
            CREATE TABLE bot_store_rule_state(client_id INTEGER);
            CREATE TABLE bot_message_processing_traces(client_id INTEGER);
            CREATE TABLE bot_client_bot_enabled(client_id INTEGER PRIMARY KEY,shop_key TEXT);
            CREATE TABLE bot_client_data_backups(client_id INTEGER);
            """
        )
    binding.init_db()
    # Rebind coverage must use the complete production V2 schema, including
    # upload staging, feedback receipts, and revision provenance tables.
    v2sync._cp = cp
    v2sync.bot_web_console = core
    v2sync.init_db()
    return cp



def test_legacy_single_shop_binding_migrates_without_changing_shop_or_runtime_identity(tmp_path):
    cp = FakeControlPlane(tmp_path / "legacy-binding.db")
    binding._cp = cp
    core._cp = cp
    with cp.db() as conn:
        conn.executescript("""
            CREATE TABLE client_tokens(
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL DEFAULT 'client',
                token_hash TEXT NOT NULL DEFAULT '',
                token_prefix TEXT NOT NULL DEFAULT '',
                enabled INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL DEFAULT '2026-08-11',
                last_used_at TEXT
            );
            INSERT INTO client_tokens(id) VALUES(7);
            CREATE TABLE bot_client_shop_binding(
                client_id INTEGER PRIMARY KEY,
                shop_key TEXT NOT NULL,
                seller TEXT NOT NULL DEFAULT '',
                bound_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
            );
            INSERT INTO bot_client_shop_binding(client_id,shop_key,seller,bound_at,updated_at)
            VALUES(7,'legacy-shop','legacy-seller','2026-08-01','2026-08-02');
        """)
    binding.init_db()
    with cp.db() as conn:
        columns = conn.execute("PRAGMA table_info(bot_client_shop_binding)").fetchall()
        primary = [row["name"] for row in sorted((x for x in columns if x["pk"]), key=lambda x: x["pk"])]
        row = conn.execute(
            "SELECT shop_key,seller,runtime_client_id FROM bot_client_shop_binding WHERE client_id=7"
        ).fetchone()
    assert primary == ["client_id", "shop_key"]
    assert row["shop_key"] == "legacy-shop"
    assert row["seller"] == "legacy-seller"
    assert row["runtime_client_id"] == 7
    assert binding.resolve_runtime_client_id(7, "legacy-shop") == 7

def test_one_client_token_binds_multiple_shopkeys_with_isolated_runtime_principals(tmp_path):
    cp = setup_cp(tmp_path)
    first = binding.ensure_binding(1, "shop_a", False, "seller-a")
    second = binding.ensure_binding(1, "shop_b", False, "seller-b")
    assert first["ok"] and second["ok"]
    assert first["shop_key"] == "shop_a"
    assert second["shop_key"] == "shop_b"
    with cp.db() as conn:
        rows = conn.execute(
            "SELECT shop_key,seller,runtime_client_id FROM bot_client_shop_binding WHERE client_id=1 ORDER BY shop_key"
        ).fetchall()
    assert len(rows) == 2
    assert rows[0]["runtime_client_id"] != rows[1]["runtime_client_id"]
    assert {row["shop_key"] for row in rows} == {"shop_a", "shop_b"}
    assert binding.resolve_runtime_client_id(1, "shop_a") == next(
        row["runtime_client_id"] for row in rows if row["shop_key"] == "shop_a"
    )
    assert binding.resolve_runtime_client_id(1, "shop_b") == next(
        row["runtime_client_id"] for row in rows if row["shop_key"] == "shop_b"
    )


def test_consolidating_legacy_shop_token_reuses_runtime_identity_and_preserves_data(tmp_path):
    cp = setup_cp(tmp_path)
    binding.ensure_binding(1, "shop_a", False, "seller-a")
    with cp.db() as conn:
        conn.execute("INSERT INTO bot_messages(client_id) VALUES(1)")
    binding.ensure_binding(2, "shop_a", False, "seller-a")
    with cp.db() as conn:
        row = conn.execute("SELECT client_id,runtime_client_id FROM bot_client_shop_binding WHERE shop_key='shop_a'").fetchone()
        old_token = conn.execute("SELECT enabled FROM client_tokens WHERE id=1").fetchone()
        message_count = conn.execute("SELECT COUNT(*) FROM bot_messages WHERE client_id=1").fetchone()[0]
    assert row["client_id"] == 2
    assert row["runtime_client_id"] == 1
    assert old_token["enabled"] == 0
    assert message_count == 1
    assert binding.resolve_runtime_client_id(2, "shop_a") == 1
    with pytest.raises(HTTPException) as denied:
        binding.ensure_binding(1, "shop_a", False, "seller-a")
    assert denied.value.status_code == 403


def test_migrated_shop_cannot_be_reclaimed_by_legacy_token_that_still_owns_other_shops(tmp_path):
    cp = setup_cp(tmp_path)
    binding.ensure_binding(1, "shop_a", False, "seller-a")
    binding.ensure_binding(1, "shop_b", False, "seller-b")
    with cp.db() as conn:
        old_runtime_id = conn.execute(
            "SELECT runtime_client_id FROM bot_client_shop_binding WHERE client_id=1 AND shop_key='shop_b' AND is_runtime_alias=0"
        ).fetchone()["runtime_client_id"]
    binding.ensure_binding(2, "shop_b", False, "seller-b")
    with cp.db() as conn:
        alias = conn.execute(
            "SELECT 1 FROM bot_client_shop_binding WHERE client_id=1 AND shop_key='shop_b' AND is_runtime_alias=1"
        ).fetchone()
        old_token = conn.execute("SELECT enabled FROM client_tokens WHERE id=1").fetchone()
    assert alias is not None
    assert old_token["enabled"] == 1
    assert binding.resolve_runtime_client_id(2, "shop_b") == old_runtime_id
    with pytest.raises(HTTPException) as denied:
        binding.ensure_binding(1, "shop_b", False, "seller-b")
    assert denied.value.status_code == 403

def test_shop_limit_defaults_to_three_and_blocks_fourth_shop_without_deleting_data(tmp_path):
    cp = setup_cp(tmp_path)
    for index in range(3):
        binding.ensure_binding(1, "shop_" + str(index), False, "seller-" + str(index))
    with pytest.raises(HTTPException) as caught:
        binding.ensure_binding(1, "shop_4", False, "seller-4")
    assert caught.value.status_code == 409
    assert caught.value.detail["code"] == "client_shop_limit_reached"
    assert caught.value.detail["max_shop_count"] == 3
    with cp.db() as conn:
        assert conn.execute("SELECT COUNT(*) FROM bot_client_shop_binding WHERE client_id=1").fetchone()[0] == 3

def test_force_claim_does_not_evict_another_shop_or_clear_its_handoffs(tmp_path):
    cp = setup_cp(tmp_path)
    binding.ensure_binding(1, "shop_a", False, "seller-a")
    binding.ensure_binding(1, "shop_b", True, "seller-b")
    with cp.db() as conn:
        rows = conn.execute("SELECT shop_key FROM bot_client_shop_binding WHERE client_id=1 ORDER BY shop_key").fetchall()
    assert [row["shop_key"] for row in rows] == ["shop_a", "shop_b"]

def test_adding_shop_keeps_existing_shop_runtime_state_untouched(tmp_path):
    cp = setup_cp(tmp_path)
    binding.ensure_binding(1, "shop_a", False, "seller-a")
    with cp.db() as conn:
        conn.execute("INSERT INTO bot_messages(client_id) VALUES(1)")
    binding.ensure_binding(1, "shop_b", False, "seller-b")
    with cp.db() as conn:
        assert conn.execute("SELECT COUNT(*) FROM bot_messages WHERE client_id=1").fetchone()[0] == 1
        assert conn.execute("SELECT COUNT(*) FROM bot_client_shop_binding WHERE client_id=1").fetchone()[0] == 2

def test_lowering_shop_limit_below_current_usage_does_not_remove_bindings(tmp_path):
    cp = setup_cp(tmp_path)
    for key in ("shop_a", "shop_b", "shop_c"):
        binding.ensure_binding(1, key, False, key)
    with cp.db() as conn:
        conn.execute("UPDATE client_tokens SET max_shop_count=2 WHERE id=1")
    with pytest.raises(HTTPException) as caught:
        binding.ensure_binding(1, "shop_d", False, "seller-d")
    assert caught.value.detail["code"] == "client_shop_limit_reached"
    with cp.db() as conn:
        assert conn.execute("SELECT COUNT(*) FROM bot_client_shop_binding WHERE client_id=1").fetchone()[0] == 3

def setup_v2_revision_cp(tmp_path):
    cp = FakeControlPlane(tmp_path / "knowledge-v2-revision.db")
    with cp.db() as conn:
        conn.executescript("""
            CREATE TABLE client_tokens(
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL DEFAULT 'client',
                token_hash TEXT NOT NULL DEFAULT '',
                token_prefix TEXT NOT NULL DEFAULT '',
                enabled INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL DEFAULT '2026-08-11',
                last_used_at TEXT
            );
            INSERT INTO client_tokens(id) VALUES(1);
            CREATE TABLE bot_commands(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                client_id INTEGER NOT NULL,
                command_type TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                status TEXT NOT NULL,
                result_json TEXT NOT NULL,
                error TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
        """)
    v2sync._cp = cp
    v2sync.bot_web_console = core
    binding._cp = cp
    core._cp = cp
    binding.init_db()
    with cp.db() as conn:
        conn.execute("""INSERT INTO bot_client_shop_binding
            (client_id,shop_key,seller,runtime_client_id,bound_at,updated_at)
            VALUES(1,'shop-a','seller-a',1,?,?)""", (cp.iso_now(), cp.iso_now()))
    v2sync.init_db()
    return cp


def v2_record(answer):
    return {
        "Id": "same-id", "Type": "general", "Title": "same question",
        "Intent": "general", "Subject": "device", "Predicate": "compatibility",
        "Entities": [], "Aliases": [], "Answer": answer, "ShortAnswer": "",
        "Conditions": [], "Exclusions": [], "RequiredContext": [], "ProductIds": [],
        "RiskLevel": "normal", "SourceType": "web_manual", "SourceId": "",
        "Authority": 0.92, "Confidence": 0.92, "Enabled": True, "Status": "active",
    }

def test_knowledge_v2_web_put_rejects_stale_editor_revision(tmp_path):
    cp = setup_v2_revision_cp(tmp_path)
    first = v2sync._save(1, [v2_record("Windows answer")], "windows", expected_revision=0)
    assert first["revision"] == 1

    with pytest.raises(HTTPException) as caught:
        v2sync.web_put(
            v2sync.KnowledgeV2WebInput(
                records=[v2_record("stale web answer")],
                expected_revision=0,
            ),
            client={"id": 1},
        )
    assert caught.value.status_code == 409
    assert caught.value.detail["code"] == "revision_conflict"
    assert caught.value.detail["current_revision"] == 1
    assert v2sync._state(1)["records"][0]["Answer"] == "Windows answer"

    updated = v2sync.web_put(
        v2sync.KnowledgeV2WebInput(
            records=[v2_record("fresh web answer")],
            expected_revision=1,
        ),
        client={"id": 1},
    )
    assert updated["revision"] == 2
    assert updated["records"][0]["Answer"] == "fresh web answer"


def test_knowledge_v2_stale_windows_revision_cannot_overwrite_web_edit(tmp_path):
    setup_v2_revision_cp(tmp_path)
    v2sync._save(1, [v2_record("Windows answer")], "windows", expected_revision=0)
    v2sync._save(
        1,
        [v2_record("web answer")],
        "web",
        expected_revision=1,
        raise_on_conflict=True,
    )

    stale = v2sync._save(1, [v2_record("stale Windows answer")], "windows", expected_revision=1)
    assert stale["revision"] == 2
    assert stale["records"][0]["Answer"] == "web answer"
    assert v2sync._state(1)["records"][0]["Answer"] == "web answer"


def test_knowledge_v2_runtime_settings_default_confidence_matches_windows():
    payload = v2sync.KnowledgeV2RuntimeSettingsInput(enabled=True)
    assert payload.direct_threshold == 0.82
    assert payload.min_confidence == 0.68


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
def test_knowledge_v2_runtime_settings_reject_non_finite_thresholds(tmp_path, field, value):
    setup_v2_revision_cp(tmp_path)
    values = {
        "enabled": True,
        "mode": "production",
        "direct_threshold": 0.82,
        "min_confidence": 0.68,
    }
    values[field] = value
    payload = v2sync.KnowledgeV2RuntimeSettingsInput(**values)

    with pytest.raises(HTTPException) as caught:
        v2sync.web_v2_runtime_settings_save(payload, client={"id": 1})

    assert caught.value.status_code == 400
    assert "有限数值" in caught.value.detail
    with v2sync._cp.db() as conn:
        queued = conn.execute("SELECT COUNT(*) FROM bot_commands").fetchone()[0]
    assert queued == 0



def test_adding_shop_to_token_preserves_existing_shop_tenant_membership_and_devices(tmp_path):
    cp = setup_cp(tmp_path)
    binding.ensure_binding(1, "shop_a", False, "seller-a")
    with cp.db() as conn:
        original_runtime_id = conn.execute(
            "SELECT runtime_client_id FROM bot_client_shop_binding WHERE client_id=1 AND shop_key='shop_a'"
        ).fetchone()["runtime_client_id"]
    binding.ensure_binding(1, "shop_b", False, "seller-b")
    with cp.db() as conn:
        rows = conn.execute(
            "SELECT shop_key,runtime_client_id FROM bot_client_shop_binding WHERE client_id=1 ORDER BY shop_key"
        ).fetchall()
    assert [row["shop_key"] for row in rows] == ["shop_a", "shop_b"]
    assert rows[0]["runtime_client_id"] == original_runtime_id
    assert rows[1]["runtime_client_id"] != original_runtime_id
def test_knowledge_v2_fails_closed_when_shop_binding_schema_is_missing(tmp_path):
    cp = FakeControlPlane(tmp_path / "missing-shop-binding.db")
    v2sync._cp = cp
    with cp.db() as conn:
        with pytest.raises(HTTPException) as caught:
            v2sync._feedback_binding(conn, 1, "shop-a")
    assert caught.value.status_code == 503
    assert "店铺授权表尚未初始化" in caught.value.detail



def test_v2_revision_fixture_registers_the_shop_binding_before_tenant_sync(tmp_path):
    cp = setup_v2_revision_cp(tmp_path)
    with cp.db() as conn:
        row = conn.execute(
            "SELECT client_id,shop_key,seller FROM bot_client_shop_binding WHERE client_id=1"
        ).fetchone()
    assert row is not None
    assert row["shop_key"] == "shop-a"
    assert row["seller"] == "seller-a"

def test_unbind_rebind_restores_original_runtime_principal_and_preserves_shop_data(tmp_path):
    cp = setup_cp(tmp_path)
    binding.ensure_binding(1, "shop_a", False, "seller-a")
    binding.ensure_binding(1, "shop_b", False, "seller-b")
    with cp.db() as conn:
        original = conn.execute(
            "SELECT runtime_client_id FROM bot_client_shop_binding WHERE client_id=1 AND shop_key='shop_b'"
        ).fetchone()["runtime_client_id"]
        conn.execute("INSERT INTO bot_messages(client_id) VALUES(?)", (original,))
    with cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        row = conn.execute(
            """SELECT shop_key,seller,runtime_client_id,bound_at
               FROM bot_client_shop_binding
               WHERE client_id=1 AND shop_key='shop_b' AND is_runtime_alias=0"""
        ).fetchone()
        conn.execute(
            """INSERT INTO bot_client_shop_binding_history
               (client_id,shop_key,seller,runtime_client_id,bound_at,unbound_at)
               VALUES(?,?,?,?,?,?)""",
            (1, "shop_b", row["seller"], row["runtime_client_id"], row["bound_at"], cp.iso_now()),
        )
        conn.execute(
            "DELETE FROM bot_client_shop_binding WHERE client_id=1 AND shop_key='shop_b' AND is_runtime_alias=0"
        )
    assert binding.ensure_binding(1, "shop_b", False, "seller-b", allow_history_rebind=True)["ok"]
    with cp.db() as conn:
        restored = conn.execute(
            "SELECT runtime_client_id FROM bot_client_shop_binding WHERE client_id=1 AND shop_key='shop_b'"
        ).fetchone()["runtime_client_id"]
        history_count = conn.execute(
            "SELECT COUNT(*) FROM bot_client_shop_binding_history WHERE client_id=1 AND shop_key='shop_b'"
        ).fetchone()[0]
        message_count = conn.execute("SELECT COUNT(*) FROM bot_messages WHERE client_id=?", (original,)).fetchone()[0]
    assert restored == original
    assert history_count == 0
    assert message_count == 1


def test_unbind_history_table_is_created_and_list_unbind_routes_are_registered(tmp_path):
    setup_cp(tmp_path)
    with binding._cp.db() as conn:
        assert conn.execute(
            "SELECT 1 FROM sqlite_master WHERE type='table' AND name='bot_client_shop_binding_history'"
        ).fetchone() is not None
    paths = {(route.path, tuple(sorted(route.methods or []))) for route in binding.router.routes}
    assert ("/api/runtime/v1/shop-binding", ("GET",)) in paths
    assert ("/api/runtime/v1/shop-binding/{shop_key}", ("DELETE",)) in paths

def test_runtime_unbind_endpoint_revokes_only_selected_shop_and_preserves_runtime_data(tmp_path, monkeypatch):
    from starlette.requests import Request

    cp = setup_cp(tmp_path)
    binding.ensure_binding(1, "shop_a", False, "seller-a")
    binding.ensure_binding(1, "shop_b", False, "seller-b")
    with cp.db() as conn:
        runtime_id = conn.execute(
            "SELECT runtime_client_id FROM bot_client_shop_binding WHERE client_id=1 AND shop_key='shop_b'"
        ).fetchone()["runtime_client_id"]
        conn.execute("INSERT INTO bot_messages(client_id) VALUES(?)", (runtime_id,))
    monkeypatch.setattr(core, "_bearer", lambda request: "test-token")
    monkeypatch.setattr(core, "_client_by_token", lambda *args, **kwargs: {"id": 1, "name": "test"})
    request = Request({
        "type": "http", "method": "DELETE", "path": "/api/runtime/v1/shop-binding/shop_b",
        "headers": [(b"authorization", b"Bearer test-token")],
        "scheme": "https", "server": ("localhost", 443), "query_string": b"",
    })

    result = binding.runtime_unbind_shop("shop_b", request)
    assert result["ok"] and result["unbound"] and result["data_preserved"]
    with cp.db() as conn:
        active = conn.execute(
            "SELECT shop_key FROM bot_client_shop_binding WHERE client_id=1 AND is_runtime_alias=0 ORDER BY shop_key"
        ).fetchall()
        history = conn.execute(
            "SELECT runtime_client_id FROM bot_client_shop_binding_history WHERE client_id=1 AND shop_key='shop_b'"
        ).fetchone()
        messages = conn.execute("SELECT COUNT(*) FROM bot_messages WHERE client_id=?", (runtime_id,)).fetchone()[0]
    assert [row["shop_key"] for row in active] == ["shop_a"]
    assert history["runtime_client_id"] == runtime_id
    assert messages == 1
    with pytest.raises(HTTPException) as blocked:
        binding.ensure_binding(1, "shop_b", False, "seller-b")
    assert blocked.value.status_code == 403
    assert "主动解除绑定" in blocked.value.detail
    assert binding.ensure_binding(1, "shop_b", False, "seller-b", allow_history_rebind=True)["ok"]
    assert binding.resolve_runtime_client_id(1, "shop_b") == runtime_id

def test_revoked_token_cannot_take_over_shop_after_another_token_rebinds_it(tmp_path):
    cp = setup_cp(tmp_path)
    binding.ensure_binding(1, "shop_a", False, "seller-a")
    original_runtime_id = binding.resolve_runtime_client_id(1, "shop_a")
    with cp.db() as conn:
        conn.execute("INSERT INTO bot_messages(client_id) VALUES(?)", (original_runtime_id,))

    with cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        row = conn.execute(
            """SELECT shop_key,seller,runtime_client_id,bound_at
               FROM bot_client_shop_binding
               WHERE client_id=1 AND shop_key='shop_a' AND is_runtime_alias=0"""
        ).fetchone()
        conn.execute(
            """INSERT INTO bot_client_shop_binding_history
               (client_id,shop_key,seller,runtime_client_id,bound_at,unbound_at)
               VALUES(?,?,?,?,?,?)""",
            (1, "shop_a", row["seller"], row["runtime_client_id"], row["bound_at"], cp.iso_now()),
        )
        conn.execute(
            "DELETE FROM bot_client_shop_binding WHERE client_id=1 AND shop_key='shop_a' AND is_runtime_alias=0"
        )

    binding.ensure_binding(2, "shop_a", False, "seller-a")
    new_owner_runtime_id = binding.resolve_runtime_client_id(2, "shop_a")
    assert new_owner_runtime_id != original_runtime_id

    with pytest.raises(HTTPException) as denied:
        binding.ensure_binding(1, "shop_a", False, "seller-a", allow_history_rebind=True)
    assert denied.value.status_code == 409
    assert denied.value.detail["code"] == "shop_rebound_after_unbind"

    with cp.db() as conn:
        owner = conn.execute(
            "SELECT client_id,runtime_client_id FROM bot_client_shop_binding WHERE shop_key='shop_a' AND is_runtime_alias=0"
        ).fetchone()
        original_messages = conn.execute(
            "SELECT COUNT(*) FROM bot_messages WHERE client_id=?", (original_runtime_id,)
        ).fetchone()[0]
    assert owner["client_id"] == 2
    assert owner["runtime_client_id"] == new_owner_runtime_id
    assert original_messages == 1

def test_runtime_list_endpoint_returns_only_active_shops_and_configured_limit(tmp_path, monkeypatch):
    from starlette.requests import Request

    cp = setup_cp(tmp_path)
    binding.ensure_binding(1, "shop_a", False, "seller-a")
    binding.ensure_binding(1, "shop_b", False, "seller-b")
    with cp.db() as conn:
        conn.execute("UPDATE client_tokens SET max_shop_count=5 WHERE id=1")
    monkeypatch.setattr(core, "_bearer", lambda request: "test-token")
    monkeypatch.setattr(core, "_client_by_token", lambda *args, **kwargs: {"id": 1, "name": "test"})
    request = Request({
        "type": "http", "method": "GET", "path": "/api/runtime/v1/shop-binding",
        "headers": [(b"authorization", b"Bearer test-token")],
        "scheme": "https", "server": ("localhost", 443), "query_string": b"",
    })

    result = binding.runtime_list_shop_bindings(request)
    assert result["ok"] is True
    assert result["bound_shop_count"] == 2
    assert result["max_shop_count"] == 5
    assert {shop["shop_key"] for shop in result["shops"]} == {"shop_a", "shop_b"}



def test_knowledge_v2_feedback_binding_uses_new_shop_authorization_principal(tmp_path):
    cp = FakeControlPlane(tmp_path / "shop-auth-feedback.db")
    v2sync._cp = cp
    with cp.db() as conn:
        conn.execute("""
            CREATE TABLE bot_shop_authorizations(
                runtime_client_id INTEGER PRIMARY KEY,
                shop_identity_key TEXT NOT NULL UNIQUE,
                enabled INTEGER NOT NULL DEFAULT 1
            )
        """)
        conn.execute(
            "INSERT INTO bot_shop_authorizations(runtime_client_id,shop_identity_key,enabled) VALUES(1,'shop-a',1)"
        )
        assert v2sync._feedback_binding(conn, 1, "shop-a") == "shop-a"
        with pytest.raises(HTTPException) as mismatch:
            v2sync._feedback_binding(conn, 1, "shop-b")
        assert mismatch.value.status_code == 403
        conn.execute("UPDATE bot_shop_authorizations SET enabled=0 WHERE runtime_client_id=1")
        with pytest.raises(HTTPException) as disabled:
            v2sync._feedback_binding(conn, 1, "shop-a")
        assert disabled.value.status_code == 403


def test_legacy_claim_and_unbind_cannot_mutate_shopkey_migrated_identity(tmp_path, monkeypatch):
    from starlette.requests import Request

    cp = setup_cp(tmp_path)
    with cp.db() as conn:
        conn.execute("""
            CREATE TABLE bot_shop_authorizations(
                shop_key_hash TEXT PRIMARY KEY,
                shop_identity_key TEXT NOT NULL UNIQUE,
                runtime_client_id INTEGER NOT NULL UNIQUE,
                enabled INTEGER NOT NULL DEFAULT 1
            )
        """)
        conn.execute(
            "INSERT INTO bot_shop_authorizations(shop_key_hash,shop_identity_key,runtime_client_id,enabled) VALUES('hash','shop_a',1,1)"
        )
        conn.execute(
            "INSERT INTO bot_client_shop_binding(client_id,shop_key,seller,runtime_client_id,is_runtime_alias,bound_at,updated_at) VALUES(1,'shop_a','seller-a',1,0,?,?)",
            (cp.iso_now(), cp.iso_now()),
        )
    monkeypatch.setattr(core, "_bearer", lambda request: "test-token")
    monkeypatch.setattr(core, "_client_by_token", lambda *args, **kwargs: {"id": 1, "name": "test"})
    claim_request = Request({
        "type": "http", "method": "POST", "path": binding.CLAIM_PATH,
        "headers": [(b"authorization", b"Bearer test-token"), (b"x-shop-key", b"shop_a")],
        "scheme": "https", "server": ("localhost", 443), "query_string": b"",
    })
    with pytest.raises(HTTPException) as claim_error:
        binding.runtime_claim_shop_binding(binding.ShopBindingClaimInput(), claim_request)
    assert claim_error.value.status_code == 403

    unbind_request = Request({
        "type": "http", "method": "DELETE", "path": "/api/runtime/v1/shop-binding/shop_a",
        "headers": [(b"authorization", b"Bearer test-token")],
        "scheme": "https", "server": ("localhost", 443), "query_string": b"",
    })
    with pytest.raises(HTTPException) as unbind_error:
        binding.runtime_unbind_shop("shop_a", unbind_request)
    assert unbind_error.value.status_code == 403
    with cp.db() as conn:
        row = conn.execute(
            "SELECT COUNT(*) FROM bot_client_shop_binding WHERE client_id=1 AND shop_key='shop_a' AND is_runtime_alias=0"
        ).fetchone()[0]
    assert row == 1


def test_legacy_shop_binding_list_hides_shopkey_migrated_shops(tmp_path, monkeypatch):
    from starlette.requests import Request

    cp = setup_cp(tmp_path)
    binding.ensure_binding(1, "shop_a", False, "seller-a")
    binding.ensure_binding(1, "shop_b", False, "seller-b")
    with cp.db() as conn:
        conn.execute("""
            CREATE TABLE bot_shop_authorizations(
                shop_key_hash TEXT PRIMARY KEY,
                shop_identity_key TEXT NOT NULL UNIQUE,
                runtime_client_id INTEGER NOT NULL UNIQUE,
                enabled INTEGER NOT NULL DEFAULT 1
            )
        """)
        conn.execute(
            "INSERT INTO bot_shop_authorizations(shop_key_hash,shop_identity_key,runtime_client_id,enabled) VALUES('hash','shop_b',2,1)"
        )
    monkeypatch.setattr(core, "_bearer", lambda request: "test-token")
    monkeypatch.setattr(core, "_client_by_token", lambda *args, **kwargs: {"id": 1, "name": "test"})
    request = Request({
        "type": "http", "method": "GET", "path": "/api/runtime/v1/shop-binding",
        "headers": [(b"authorization", b"Bearer test-token")],
        "scheme": "https", "server": ("localhost", 443), "query_string": b"",
    })
    result = binding.runtime_list_shop_bindings(request)
    assert {shop["shop_key"] for shop in result["shops"]} == {"shop_a"}


def test_legacy_claim_and_unbind_are_read_only_once_shopkey_registry_exists(tmp_path, monkeypatch):
    from starlette.requests import Request

    cp = setup_cp(tmp_path)
    binding.ensure_binding(1, "legacy-prebound-shop", False, "seller-a")
    with cp.db() as conn:
        conn.execute("""
            CREATE TABLE bot_shop_authorizations(
                shop_key_hash TEXT PRIMARY KEY,
                shop_identity_key TEXT NOT NULL UNIQUE,
                runtime_client_id INTEGER NOT NULL UNIQUE,
                enabled INTEGER NOT NULL DEFAULT 1
            )
        """)
    monkeypatch.setattr(core, "_bearer", lambda request: "test-token")
    monkeypatch.setattr(core, "_client_by_token", lambda *args, **kwargs: {"id": 1, "name": "legacy"})
    claim_request = Request({
        "type": "http", "method": "POST", "path": binding.CLAIM_PATH,
        "headers": [(b"authorization", b"Bearer test-token"), (b"x-shop-key", b"new-unclaimed-shop")],
        "scheme": "https", "server": ("localhost", 443), "query_string": b"",
    })
    with pytest.raises(HTTPException) as claim_error:
        binding.runtime_claim_shop_binding(binding.ShopBindingClaimInput(), claim_request)
    assert claim_error.value.status_code == 403

    unbind_request = Request({
        "type": "http", "method": "DELETE", "path": "/api/runtime/v1/shop-binding/legacy-prebound-shop",
        "headers": [(b"authorization", b"Bearer test-token")],
        "scheme": "https", "server": ("localhost", 443), "query_string": b"",
    })
    with pytest.raises(HTTPException) as unbind_error:
        binding.runtime_unbind_shop("legacy-prebound-shop", unbind_request)
    assert unbind_error.value.status_code == 403

    with cp.db() as conn:
        rows = conn.execute(
            "SELECT shop_key FROM bot_client_shop_binding WHERE client_id=1 AND is_runtime_alias=0"
        ).fetchall()
    assert [row["shop_key"] for row in rows] == ["legacy-prebound-shop"]



def test_runtime_principal_resolution_names_shop_id_as_scope():
    import inspect
    import bot_client_shop_binding as binding

    parameters = list(inspect.signature(binding.resolve_runtime_client_id).parameters)
    assert parameters == ["client_id", "shop_id"]
    assert binding.resolve_runtime_client_id(7, "legacy-shop") == 7



def test_runtime_principal_scope_uses_shop_id_but_keeps_historical_shop_key_column():
    import inspect
    import bot_client_shop_binding as binding

    source = inspect.getsource(binding.resolve_runtime_client_id)
    assert "def resolve_runtime_client_id(client_id: int, shop_id: str)" in source
    assert "WHERE client_id=? AND shop_key=? AND is_runtime_alias=0" in source
    assert "(client_id, shop_id)" in source
    assert "该 ShopId 尚未绑定" in source


def test_runtime_principal_creation_uses_shop_id_for_display_fallback():
    import inspect
    import bot_client_shop_binding as binding

    source = inspect.getsource(binding._create_shop_runtime_principal)
    assert "shop_id: str" in source
    assert "seller or shop_id" in source
    assert "shop_key" not in source
