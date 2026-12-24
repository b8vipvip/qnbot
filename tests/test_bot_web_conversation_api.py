from __future__ import annotations

import base64
import hashlib
import importlib.util
import sqlite3
import sys
import types
from contextlib import contextmanager
from datetime import datetime, timedelta, timezone
from pathlib import Path

import pytest


ROOT = Path(__file__).resolve().parents[1]
API = ROOT / "services" / "api-control-plane"


class FakeControlPlane:
    def __init__(self, path: Path):
        self.path = path
        with sqlite3.connect(str(self.path)) as conn:
            conn.execute("""
                CREATE TABLE IF NOT EXISTS bot_shop_authorizations(
                    shop_identity_key TEXT PRIMARY KEY,
                    runtime_client_id INTEGER NOT NULL,
                    seller TEXT NOT NULL DEFAULT '',
                    enabled INTEGER NOT NULL DEFAULT 1
                )
            """)
            conn.execute("""
                INSERT OR IGNORE INTO bot_shop_authorizations
                (shop_identity_key,runtime_client_id,seller,enabled)
                VALUES('shop-a',1,'seller-a',1)
            """)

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
    def iso_now() -> str:
        return datetime.now(timezone.utc).isoformat(timespec="seconds")


@contextmanager
def loaded_modules():
    module_names = (
        "fastapi",
        "fastapi.responses",
        "pydantic",
        "bot_web_console",
        "bot_shop_authorization",
    )
    previous = {name: sys.modules.get(name) for name in module_names}

    class DummyRouter:
        def get(self, *args, **kwargs):
            return lambda fn: fn

        post = put = patch = delete = get

    class DummyStatus:
        def __getattr__(self, name):
            return 200

    class DummyHTTPException(Exception):
        def __init__(self, status_code, detail=None):
            super().__init__(detail)
            self.status_code = status_code
            self.detail = detail

    fastapi = types.ModuleType("fastapi")
    fastapi.__path__ = []
    fastapi.APIRouter = DummyRouter
    fastapi.Depends = lambda *args, **kwargs: None
    fastapi.HTTPException = DummyHTTPException
    fastapi.Query = lambda default=None, **kwargs: default
    fastapi.Request = type("Request", (), {})
    fastapi.status = DummyStatus()

    responses = types.ModuleType("fastapi.responses")
    responses.FileResponse = type("FileResponse", (), {})
    responses.RedirectResponse = type("RedirectResponse", (), {})
    pydantic = types.ModuleType("pydantic")
    pydantic.BaseModel = type("BaseModel", (), {})
    pydantic.Field = lambda default=None, **kwargs: default
    pydantic.root_validator = lambda *args, **kwargs: (lambda fn: fn)

    sys.modules["fastapi"] = fastapi
    sys.modules["fastapi.responses"] = responses
    sys.modules["pydantic"] = pydantic

    try:
        core_spec = importlib.util.spec_from_file_location(
            "bot_web_console", API / "bot_web_console.py"
        )
        core = importlib.util.module_from_spec(core_spec)
        assert core_spec and core_spec.loader
        sys.modules["bot_web_console"] = core
        core_spec.loader.exec_module(core)

        conversation_spec = importlib.util.spec_from_file_location(
            "bot_web_conversation_knowledge_under_test",
            API / "bot_web_conversation_knowledge.py",
        )
        conversations = importlib.util.module_from_spec(conversation_spec)
        assert conversation_spec and conversation_spec.loader
        conversation_spec.loader.exec_module(conversations)
        yield core, conversations
    finally:
        for name, module in previous.items():
            if module is None:
                sys.modules.pop(name, None)
            else:
                sys.modules[name] = module


def create_message_schema(cp: FakeControlPlane) -> None:
    with cp.db() as conn:
        conn.executescript(
            """
            CREATE TABLE bot_messages (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                client_id INTEGER NOT NULL,
                message_key TEXT NOT NULL,
                seller TEXT NOT NULL DEFAULT '',
                buyer TEXT NOT NULL DEFAULT '',
                role TEXT NOT NULL DEFAULT 'system',
                text TEXT NOT NULL DEFAULT '',
                message_type TEXT NOT NULL DEFAULT 'text',
                is_bot INTEGER NOT NULL DEFAULT 0,
                withdrawn INTEGER NOT NULL DEFAULT 0,
                attachment_mime TEXT,
                attachment_name TEXT,
                attachment_sha256 TEXT,
                attachment_bytes BLOB,
                occurred_at TEXT NOT NULL,
                created_at TEXT NOT NULL,
                UNIQUE(client_id, message_key)
            );
            CREATE INDEX idx_bot_messages_conversation
                ON bot_messages(client_id, seller, buyer, id DESC);
            CREATE TABLE bot_conversation_reads (
                client_id INTEGER NOT NULL,
                seller TEXT NOT NULL,
                buyer TEXT NOT NULL,
                last_read_message_id INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL,
                PRIMARY KEY(client_id, seller, buyer)
            );
            """
        )


def test_server_retention_keeps_the_full_visible_buyer_history_window(tmp_path):
    with loaded_modules() as (core, _):
        cp = FakeControlPlane(tmp_path / "messages.db")
        core._cp = cp
        create_message_schema(cp)

        now = datetime.now(timezone.utc).isoformat(timespec="seconds")
        with cp.db() as conn:
            conn.executemany(
                """
                INSERT INTO bot_messages(
                    client_id,message_key,seller,buyer,role,text,message_type,
                    is_bot,withdrawn,occurred_at,created_at
                ) VALUES(1,?,?,?,?,?,'text',0,0,?,?)
                """,
                [
                    (f"message-{i}", "seller", f"buyer-{i % 600}", "user",
                     f"message {i}", now, now)
                    for i in range(60001)
                ],
            )

        core._cleanup_messages(1, 7)

        with cp.db() as conn:
            row = conn.execute(
                "SELECT COUNT(*) AS count, MIN(id) AS oldest, MAX(id) AS newest "
                "FROM bot_messages WHERE client_id=1"
            ).fetchone()
        assert core.MAX_MESSAGES_PER_CLIENT == 60000
        assert row["count"] == 60000
        assert row["oldest"] == 2
        assert row["newest"] == 60001


def test_buyer_inbox_and_message_history_api_page_without_dropping_messages(tmp_path):
    with loaded_modules() as (core, conversations):
        cp = FakeControlPlane(tmp_path / "conversation-api.db")
        core._cp = cp
        create_message_schema(cp)

        start = datetime.now(timezone.utc) - timedelta(minutes=5)
        rows = []
        for i in range(130):
            occurred = (start + timedelta(seconds=i)).isoformat(timespec="seconds")
            role = "user" if i % 2 == 0 else "assistant"
            rows.append(
                (1, f"buyer-a-{i}", "seller", "buyer-a", role,
                 f"buyer A message {i}", "text", 0, 0, occurred, occurred)
            )
        occurred = (start + timedelta(minutes=10)).isoformat(timespec="seconds")
        rows.append(
            (1, "buyer-b-1", "seller", "buyer-b", "user",
             "buyer B latest message", "text", 0, 0, occurred, occurred)
        )
        with cp.db() as conn:
            conn.executemany(
                """
                INSERT INTO bot_messages(
                    client_id,message_key,seller,buyer,role,text,message_type,
                    is_bot,withdrawn,occurred_at,created_at
                ) VALUES(?,?,?,?,?,?,?,?,?,?,?)
                """,
                rows,
            )
            conn.execute(
                """
                INSERT INTO bot_conversation_reads(
                    client_id,seller,buyer,last_read_message_id,updated_at
                ) VALUES(1,'seller','buyer-a',120,?)
                """,
                (cp.iso_now(),),
            )

        client = {"id": 1}
        inbox = conversations.web_conversations(query="", limit=600, client=client)
        assert {item["buyer"] for item in inbox["conversations"]} == {"buyer-a", "buyer-b"}
        buyer_a = next(x for x in inbox["conversations"] if x["buyer"] == "buyer-a")
        assert buyer_a["text"] == "buyer A message 129"
        assert buyer_a["unread_count"] == 5

        latest = conversations.web_conversation_messages(
            seller="seller", buyer="buyer-a", before_id=0, limit=120, client=client
        )
        assert latest["has_more"] is True
        assert len(latest["messages"]) == 120
        assert latest["messages"][0]["text"] == "buyer A message 10"
        assert latest["messages"][-1]["text"] == "buyer A message 129"

        older = conversations.web_conversation_messages(
            seller="seller",
            buyer="buyer-a",
            before_id=latest["messages"][0]["id"],
            limit=120,
            client=client,
        )
        assert older["has_more"] is False
        assert len(older["messages"]) == 10
        merged_ids = [x["id"] for x in older["messages"] + latest["messages"]]
        assert len(merged_ids) == 130
        assert len(set(merged_ids)) == 130



def test_original_buyer_image_attachment_is_persisted_served_and_removed_on_withdrawal(tmp_path, monkeypatch):
    class FakeImage:
        format = "PNG"

        def __enter__(self):
            return self

        def __exit__(self, *_):
            return False

        def verify(self):
            return None

    class FakeImageModule:
        MIME = {"PNG": "image/png"}

        @staticmethod
        def open(_):
            return FakeImage()

    pil = types.ModuleType("PIL")
    pil.Image = FakeImageModule
    monkeypatch.setitem(sys.modules, "PIL", pil)

    with loaded_modules() as (core, _):
        cp = FakeControlPlane(tmp_path / "message-attachments.db")
        core._cp = cp
        create_message_schema(cp)

        raw = b"\\x89PNG\\r\\n\\x1a\\noriginal-buyer-image-bytes"
        digest = __import__("hashlib").sha256(raw).hexdigest()
        core._save_message(1, {
            "message_key": "buyer-image-1",
            "seller": "seller",
            "buyer": "buyer",
            "role": "user",
            "text": "[图片]",
            "message_type": "image",
            "attachment": {
                "mime_type": "image/png",
                "file_name": "buyer.png",
                "sha256": digest,
                "data_base64": base64.b64encode(raw).decode("ascii"),
            },
        })

        with cp.db() as conn:
            row = conn.execute(
                "SELECT id,message_type,attachment_sha256,attachment_bytes FROM bot_messages WHERE message_key='buyer-image-1'"
            ).fetchone()
        assert row["message_type"] == "image"
        assert row["attachment_sha256"] == digest
        assert bytes(row["attachment_bytes"]) == raw

        result = core.bot_web_conversation_message_attachment(
            message_id=row["id"], seller="seller", buyer="buyer", client={"id": 1}
        )
        assert result["mime_type"] == "image/png"
        assert base64.b64decode(result["image_base64"]) == raw

        core._save_message(1, {
            "message_key": "buyer-image-1",
            "seller": "seller",
            "buyer": "buyer",
            "role": "user",
            "text": "已撤回一条消息",
            "message_type": "image",
            "withdrawn": True,
        })
        with cp.db() as conn:
            withdrawn = conn.execute(
                "SELECT withdrawn,attachment_bytes,attachment_sha256 FROM bot_messages WHERE message_key='buyer-image-1'"
            ).fetchone()
        assert withdrawn["withdrawn"] == 1
        assert withdrawn["attachment_bytes"] is None
        assert withdrawn["attachment_sha256"] is None

        with pytest.raises(core.HTTPException) as invalid_attachment:
            core._save_message(1, {
                "message_key": "buyer-image-invalid",
                "seller": "seller",
                "buyer": "buyer",
                "role": "user",
                "text": "[图片]",
                "message_type": "image",
                "attachment": "not-an-attachment-object",
            })
        assert invalid_attachment.value.status_code == 400




def test_runtime_web_sync_rejects_messages_for_a_different_shop_before_writing(tmp_path):
    with loaded_modules() as (core, _):
        cp = FakeControlPlane(tmp_path / "runtime-web-sync-binding.db")
        core._cp = cp
        with cp.db() as conn:
            conn.execute(
                "CREATE TABLE bot_client_shop_binding(client_id INTEGER PRIMARY KEY,shop_key TEXT)"
            )
            conn.execute("INSERT INTO bot_client_shop_binding(client_id,shop_key) VALUES(1,'shop-a')")

        data = types.SimpleNamespace(
            shop_id="shop-b",
            shop_key="shop-b",
            status={},
            current_settings={},
            knowledge_device_id="",
            messages=[{
                "message_key": "cross-shop-image",
                "seller": "seller-b",
                "buyer": "buyer-b",
                "role": "user",
                "text": "image",
            }],
            command_results=[],
        )
        with pytest.raises(core.HTTPException) as rejected:
            core.runtime_bot_web_sync(data, client={"id": 1})
        assert rejected.value.status_code == 403
        with cp.db() as conn:
            assert conn.execute(
                "SELECT 1 FROM sqlite_master WHERE type='table' AND name='bot_client_state'"
            ).fetchone() is None
            assert conn.execute(
                "SELECT 1 FROM sqlite_master WHERE type='table' AND name='bot_messages'"
            ).fetchone() is None


def test_runtime_image_sync_streams_revision_events_and_returns_bounded_blob_pages(tmp_path, monkeypatch):
    binding = types.ModuleType("bot_client_shop_binding")
    binding._seller_identity_matches = lambda left, right: left == right
    monkeypatch.setitem(sys.modules, "bot_client_shop_binding", binding)

    with loaded_modules() as (core, conversations):
        cp = FakeControlPlane(tmp_path / "image-sync-pages.db")
        core._cp = cp
        with cp.db() as conn:
            conn.execute("CREATE TABLE client_tokens(id INTEGER PRIMARY KEY)")
            conn.execute("INSERT INTO client_tokens(id) VALUES(1)")
            conn.execute(
                "CREATE TABLE bot_client_shop_binding(client_id INTEGER PRIMARY KEY,shop_key TEXT,seller TEXT)"
            )
            conn.execute(
                "INSERT INTO bot_client_shop_binding(client_id,shop_key,seller) VALUES(1,'shop-a','seller-a')"
            )
            conn.execute(
                "CREATE TABLE bot_client_state(client_id INTEGER PRIMARY KEY,seller_nicks_json TEXT)"
            )
            conn.execute(
                "INSERT INTO bot_client_state(client_id,seller_nicks_json) VALUES(1,'[\"seller-a\"]')"
            )
        conversations.init_db()
        now = cp.iso_now()
        with cp.db() as conn:
            for revision in range(1, 7):
                image_bytes = b"\x89PNG\r\n\x1a\n" + bytes([revision]) * (2 * 1024 * 1024 - 8)
                digest = hashlib.sha256(image_bytes).hexdigest()
                conn.execute(
                    """INSERT INTO bot_web_image_knowledge
                       (id,client_id,shop_key,seller,image_name,mime_type,image_sha256,image_bytes,
                        ocr_text,hit_info,description,enabled,revision,updated_by,created_at,updated_at)
                       VALUES(?,1,'shop-a','seller-a',?,'image/png',?,?, 'ocr','命中','说明',1,?,'test',?,?)""",
                    (f"image-{revision}", f"{revision}.png", digest, image_bytes, revision, now, now),
                )
            conn.execute(
                """INSERT INTO bot_web_image_knowledge_sync_state(client_id,shop_key,revision,updated_at)
                   VALUES(1,'shop-a',6,?)""",
                (now,),
            )

        request = types.SimpleNamespace(headers={"x-shop-key": "shop-a"})
        first = conversations.runtime_image_knowledge_sync(
            types.SimpleNamespace(shop_id="shop-a", shop_key="shop-a", seller="seller-a", since_revision=0, upserts=[], deletes=[]),
            request,
            client={"id": 1},
        )
        assert len(first["upserts"]) == 4
        assert first["revision"] == 4 and first["current_revision"] == 6 and first["has_more"]
        assert sum(len(base64.b64decode(x["image_base64"])) for x in first["upserts"]) == 8 * 1024 * 1024

        second = conversations.runtime_image_knowledge_sync(
            types.SimpleNamespace(shop_id="shop-a", shop_key="shop-a", seller="seller-a", since_revision=first["revision"], upserts=[], deletes=[]),
            request,
            client={"id": 1},
        )
        assert len(second["upserts"]) == 2
        assert second["revision"] == 6 and not second["has_more"]
        assert [x["id"] for x in first["upserts"] + second["upserts"]] == [f"image-{i}" for i in range(1, 7)]
        with cp.db() as conn:
            index = conn.execute(
                "SELECT 1 FROM sqlite_master WHERE type='index' AND name='idx_bot_web_image_knowledge_scope_revision'"
            ).fetchone()
        assert index is not None

        with cp.db() as conn:
            known_images = [
                {"id": row["id"], "image_sha256": row["image_sha256"]}
                for row in conn.execute(
                    "SELECT id,image_sha256 FROM bot_web_image_knowledge WHERE client_id=1 AND shop_key='shop-a'"
                ).fetchall()
            ]
        # SHA-256 is the identity for blob reuse; the local and cloud record IDs
        # may legitimately differ after conflict reconciliation/re-keying.
        known_images = [
            {"id": "local-copy-" + item["id"], "image_sha256": item["image_sha256"]}
            for item in known_images
        ]
        metadata_only = conversations.runtime_image_knowledge_sync(
            types.SimpleNamespace(
                shop_id="shop-a", shop_key="shop-a", seller="seller-a", since_revision=0,
                upserts=[], deletes=[], known_images=known_images,
            ),
            request,
            client={"id": 1},
        )
        assert len(metadata_only["upserts"]) == 6
        assert all("image_base64" not in item for item in metadata_only["upserts"])
        assert all(item["image_sha256"] for item in metadata_only["upserts"])


def test_runtime_image_sync_uses_cloud_blob_for_metadata_only_upload_and_requests_missing_blob(tmp_path, monkeypatch):
    binding = types.ModuleType("bot_client_shop_binding")
    binding._seller_identity_matches = lambda left, right: left == right
    monkeypatch.setitem(sys.modules, "bot_client_shop_binding", binding)

    with loaded_modules() as (core, conversations):
        cp = FakeControlPlane(tmp_path / "image-sync-upload-metadata-only.db")
        core._cp = cp
        with cp.db() as conn:
            conn.execute("CREATE TABLE client_tokens(id INTEGER PRIMARY KEY)")
            conn.execute("INSERT INTO client_tokens(id) VALUES(1)")
            conn.execute(
                "CREATE TABLE bot_client_shop_binding(client_id INTEGER PRIMARY KEY,shop_key TEXT,seller TEXT)"
            )
            conn.execute(
                "INSERT INTO bot_client_shop_binding(client_id,shop_key,seller) VALUES(1,'shop-a','seller-a')"
            )
            conn.execute(
                "CREATE TABLE bot_client_state(client_id INTEGER PRIMARY KEY,seller_nicks_json TEXT)"
            )
            conn.execute(
                "INSERT INTO bot_client_state(client_id,seller_nicks_json) VALUES(1,'[\"seller-a\"]')"
            )
        conversations.init_db()
        raw = b"cloud-kept-image"
        digest = hashlib.sha256(raw).hexdigest()
        monkeypatch.setattr(conversations, "_decode_image_payload", lambda *_: (raw, digest, "image/png"))
        request = types.SimpleNamespace(headers={"x-shop-key": "shop-a"})
        initial = {
            "id": "image-upload",
            "base_revision": 0,
            "image_base64": "ignored",
            "mime_type": "image/png",
            "image_sha256": digest,
            "image_name": "upload.png",
            "ocr_text": "ocr",
            "hit_info": "hit",
            "description": "before",
            "enabled": True,
            "updated_at": cp.iso_now(),
        }
        first = conversations.runtime_image_knowledge_sync(
            types.SimpleNamespace(shop_id="shop-a", shop_key="shop-a", seller="seller-a", since_revision=0, upserts=[initial], deletes=[]),
            request, client={"id": 1},
        )
        assert first["revision"] == 1
        metadata_only = dict(initial)
        metadata_only.update({
            "base_revision": 1,
            "image_base64": "",
            "description": "after",
            "updated_at": cp.iso_now(),
        })
        second = conversations.runtime_image_knowledge_sync(
            types.SimpleNamespace(shop_id="shop-a", shop_key="shop-a", seller="seller-a", since_revision=1, upserts=[metadata_only], deletes=[]),
            request, client={"id": 1},
        )
        assert second["revision"] == 2
        assert second["needs_blob"] == []
        with cp.db() as conn:
            row = conn.execute(
                "SELECT image_bytes,image_sha256,description,revision FROM bot_web_image_knowledge WHERE id='image-upload'"
            ).fetchone()
        assert bytes(row["image_bytes"]) == raw
        assert row["image_sha256"] == digest
        assert row["description"] == "after"
        assert row["revision"] == 2

        missing = dict(metadata_only)
        missing.update({"id": "image-missing", "base_revision": 0, "image_base64": ""})
        third = conversations.runtime_image_knowledge_sync(
            types.SimpleNamespace(shop_id="shop-a", shop_key="shop-a", seller="seller-a", since_revision=2, upserts=[missing], deletes=[]),
            request, client={"id": 1},
        )
        assert third["needs_blob"] == [{"id": "image-missing", "image_sha256": digest}]
        assert third["revision"] == 2


def test_runtime_image_sync_replay_of_identical_payload_is_noop_and_acknowledged(tmp_path, monkeypatch):
    binding = types.ModuleType("bot_client_shop_binding")
    binding._seller_identity_matches = lambda left, right: left == right
    monkeypatch.setitem(sys.modules, "bot_client_shop_binding", binding)

    with loaded_modules() as (core, conversations):
        cp = FakeControlPlane(tmp_path / "image-sync-idempotent-replay.db")
        core._cp = cp
        with cp.db() as conn:
            conn.execute("CREATE TABLE client_tokens(id INTEGER PRIMARY KEY)")
            conn.execute("INSERT INTO client_tokens(id) VALUES(1)")
            conn.execute(
                "CREATE TABLE bot_client_shop_binding(client_id INTEGER PRIMARY KEY,shop_key TEXT,seller TEXT)"
            )
            conn.execute(
                "INSERT INTO bot_client_shop_binding(client_id,shop_key,seller) VALUES(1,'shop-a','seller-a')"
            )
            conn.execute(
                "CREATE TABLE bot_client_state(client_id INTEGER PRIMARY KEY,seller_nicks_json TEXT)"
            )
            conn.execute(
                "INSERT INTO bot_client_state(client_id,seller_nicks_json) VALUES(1,'[\"seller-a\"]')"
            )
        conversations.init_db()
        raw = b"same-image-payload"
        digest = hashlib.sha256(raw).hexdigest()
        monkeypatch.setattr(conversations, "_decode_image_payload", lambda *_: (raw, digest, "image/png"))
        request = types.SimpleNamespace(headers={"x-shop-key": "shop-a"})
        payload = {
            "id": "image-replay",
            "base_revision": 0,
            "image_base64": "ignored",
            "mime_type": "image/png",
            "image_sha256": digest,
            "image_name": "same.png",
            "ocr_text": "same ocr",
            "hit_info": "same hit",
            "description": "same description",
            "enabled": True,
            "updated_at": cp.iso_now(),
        }
        first = conversations.runtime_image_knowledge_sync(
            types.SimpleNamespace(shop_id="shop-a", shop_key="shop-a", seller="seller-a", since_revision=0, upserts=[payload], deletes=[]),
            request, client={"id": 1},
        )
        assert first["revision"] == 1
        second = conversations.runtime_image_knowledge_sync(
            types.SimpleNamespace(shop_id="shop-a", shop_key="shop-a", seller="seller-a", since_revision=0, upserts=[payload], deletes=[]),
            request, client={"id": 1},
        )
        assert second["revision"] == 1
        assert second["current_revision"] == 1
        normalized_updated_at = conversations._sync_timestamp(payload["updated_at"], "updated_at", "")
        assert second["acknowledged"] == [{
            "id": "image-replay",
            "revision": 1,
            "image_sha256": digest,
            "image_name": "same.png",
            "mime_type": "image/png",
            "ocr_text": "same ocr",
            "hit_info": "same hit",
            "description": "same description",
            "enabled": True,
            "updated_at": normalized_updated_at,
        }]
        with cp.db() as conn:
            count = conn.execute(
                "SELECT COUNT(*) AS n FROM bot_web_image_knowledge WHERE client_id=1 AND shop_key='shop-a'"
            ).fetchone()["n"]
            revision = conn.execute(
                "SELECT revision FROM bot_web_image_knowledge_sync_state WHERE client_id=1 AND shop_key='shop-a'"
            ).fetchone()["revision"]
        assert count == 1
        assert revision == 1


def test_image_sync_and_save_revision_fields_reject_boolean_and_fractional_numbers():
    with loaded_modules() as (_, conversations):
        for invalid in (True, 1.5, -1):
            with pytest.raises(conversations.HTTPException):
                conversations._sync_revision(invalid, "base_revision")
            with pytest.raises(conversations.HTTPException):
                conversations._sync_revision(invalid, "since_revision")

        assert conversations._sync_revision(7, "base_revision") == 7
        assert conversations._sync_revision(7, "since_revision") == 7


def test_web_image_save_cannot_resurrect_a_tombstone_with_an_old_base_revision(tmp_path, monkeypatch):
    binding = types.ModuleType("bot_client_shop_binding")
    binding._seller_identity_matches = lambda left, right: left == right
    monkeypatch.setitem(sys.modules, "bot_client_shop_binding", binding)

    with loaded_modules() as (core, conversations):
        cp = FakeControlPlane(tmp_path / "image-save-tombstone-cas.db")
        core._cp = cp
        with cp.db() as conn:
            conn.execute("CREATE TABLE client_tokens(id INTEGER PRIMARY KEY)")
            conn.execute("INSERT INTO client_tokens(id) VALUES(1)")
            conn.execute(
                "CREATE TABLE bot_client_shop_binding(client_id INTEGER PRIMARY KEY,shop_key TEXT,seller TEXT)"
            )
            conn.execute(
                "INSERT INTO bot_client_shop_binding(client_id,shop_key,seller) VALUES(1,'shop-a','seller-a')"
            )
            conn.execute(
                "CREATE TABLE bot_client_state(client_id INTEGER PRIMARY KEY,seller_nicks_json TEXT)"
            )
            conn.execute(
                "INSERT INTO bot_client_state(client_id,seller_nicks_json) VALUES(1,'[\"seller-a\"]')"
            )
        conversations.init_db()
        now = cp.iso_now()
        with cp.db() as conn:
            conn.execute(
                """INSERT INTO bot_web_image_knowledge_tombstones
                   (client_id,shop_key,id,revision,deleted_at,updated_by)
                   VALUES(1,'shop-a','image-a',7,?,'windows')""",
                (now,),
            )
            conn.execute(
                """INSERT INTO bot_web_image_knowledge_sync_state(client_id,shop_key,revision,updated_at)
                   VALUES(1,'shop-a',7,?)""",
                (now,),
            )

        raw = b"test-image"
        digest = hashlib.sha256(raw).hexdigest()
        monkeypatch.setattr(conversations, "_decode_image_payload", lambda *_: (raw, digest, "image/png"))
        long_hit_info = "任一命中：" + "|".join(["可见字段"] * 900)
        assert len(long_hit_info) > 2400
        payload = types.SimpleNamespace(
            shop_id="shop-a", shop_key="shop-a", seller="seller-a", image_base64="ignored", mime_type="image/png",
            image_sha256=digest, image_name="restored.png", ocr_text="识别结果",
            hit_info=long_hit_info, description="", enabled=True, id="image-a", base_revision=0,
        )
        with pytest.raises(conversations.HTTPException) as stale:
            conversations.web_image_knowledge_save(payload, client={"id": 1})
        assert stale.value.status_code == 409
        assert stale.value.detail["current_revision"] == 7

        payload.base_revision = 7
        saved = conversations.web_image_knowledge_save(payload, client={"id": 1})
        assert saved["revision"] == 8
        with cp.db() as conn:
            active = conn.execute(
                "SELECT revision FROM bot_web_image_knowledge WHERE client_id=1 AND shop_key='shop-a' AND id='image-a'"
            ).fetchone()
            tombstone = conn.execute(
                "SELECT 1 FROM bot_web_image_knowledge_tombstones WHERE client_id=1 AND shop_key='shop-a' AND id='image-a'"
            ).fetchone()
        assert active["revision"] == 8
        assert tombstone is None
        with cp.db() as conn:
            saved_image = conn.execute(
                "SELECT hit_info,description FROM bot_web_image_knowledge WHERE id='image-a'"
            ).fetchone()
        assert len(saved_image["hit_info"]) > 2400
        assert saved_image["description"] == ""


def test_runtime_image_sync_accepts_full_ocr_hit_info_and_empty_ai_description(tmp_path, monkeypatch):
    binding = types.ModuleType("bot_client_shop_binding")
    binding._seller_identity_matches = lambda left, right: left == right
    monkeypatch.setitem(sys.modules, "bot_client_shop_binding", binding)

    with loaded_modules() as (core, conversations):
        cp = FakeControlPlane(tmp_path / "image-auto-ocr-sync.db")
        core._cp = cp
        with cp.db() as conn:
            conn.execute("CREATE TABLE client_tokens(id INTEGER PRIMARY KEY)")
            conn.execute("INSERT INTO client_tokens(id) VALUES(1)")
            conn.execute(
                "CREATE TABLE bot_client_shop_binding(client_id INTEGER PRIMARY KEY,shop_key TEXT,seller TEXT)"
            )
            conn.execute(
                "INSERT INTO bot_client_shop_binding(client_id,shop_key,seller) VALUES(1,'shop-a','seller-a')"
            )
            conn.execute(
                "CREATE TABLE bot_client_state(client_id INTEGER PRIMARY KEY,seller_nicks_json TEXT)"
            )
            conn.execute(
                """INSERT INTO bot_client_state(client_id,seller_nicks_json) VALUES(1,'["seller-a"]')"""
            )
        conversations.init_db()
        raw = b"automatic-image"
        digest = hashlib.sha256(raw).hexdigest()
        monkeypatch.setattr(
            conversations, "_decode_image_payload",
            lambda *_: (raw, digest, "image/png"),
        )
        long_hit_info = "任一命中：" + "|".join(["OCR识别字段"] * 900)
        data = types.SimpleNamespace(
            shop_id="shop-a", shop_key="shop-a",
            seller="seller-a",
            since_revision=0,
            upserts=[{
                "id": "image-auto-ocr",
                "base_revision": 0,
                "image_base64": "ignored",
                "mime_type": "image/png",
                "image_sha256": digest,
                "image_name": "buyer-image.png",
                "ocr_text": "完整服务端OCR识别结果",
                "hit_info": long_hit_info,
                "description": "",
                "enabled": True,
            }],
            deletes=[],
        )
        request = types.SimpleNamespace(headers={"x-shop-key": "shop-a"})
        result = conversations.runtime_image_knowledge_sync(
            data, request, client={"id": 1}
        )
        assert result["revision"] == 1
        with cp.db() as conn:
            saved = conn.execute(
                "SELECT hit_info,description,enabled FROM bot_web_image_knowledge WHERE id='image-auto-ocr'"
            ).fetchone()
        assert len(saved["hit_info"]) > 2400
        assert saved["description"] == ""
        assert saved["enabled"] == 1


def test_runtime_image_sync_uses_newer_tombstone_when_stale_active_row_coexists(tmp_path, monkeypatch):
    binding = types.ModuleType("bot_client_shop_binding")
    binding._seller_identity_matches = lambda left, right: left == right
    monkeypatch.setitem(sys.modules, "bot_client_shop_binding", binding)

    with loaded_modules() as (core, conversations):
        cp = FakeControlPlane(tmp_path / "image-sync-coexisting-tombstones.db")
        core._cp = cp
        with cp.db() as conn:
            conn.execute("CREATE TABLE client_tokens(id INTEGER PRIMARY KEY)")
            conn.execute("INSERT INTO client_tokens(id) VALUES(1)")
            conn.execute(
                "CREATE TABLE bot_client_shop_binding(client_id INTEGER PRIMARY KEY,shop_key TEXT,seller TEXT)"
            )
            conn.execute(
                "INSERT INTO bot_client_shop_binding(client_id,shop_key,seller) VALUES(1,'shop-a','seller-a')"
            )
            conn.execute(
                "CREATE TABLE bot_client_state(client_id INTEGER PRIMARY KEY,seller_nicks_json TEXT)"
            )
            conn.execute(
                "INSERT INTO bot_client_state(client_id,seller_nicks_json) VALUES(1,'[\"seller-a\"]')"
            )
        conversations.init_db()
        now = cp.iso_now()
        raw = b"new-image-content"
        digest = hashlib.sha256(raw).hexdigest()
        old_delete_bytes = b"old-delete-image"
        old_delete_digest = hashlib.sha256(old_delete_bytes).hexdigest()
        with cp.db() as conn:
            conn.execute(
                """INSERT INTO bot_web_image_knowledge
                   (id,client_id,shop_key,seller,image_name,mime_type,image_sha256,image_bytes,
                    ocr_text,hit_info,description,enabled,revision,updated_by,created_at,updated_at)
                   VALUES('image-upsert',1,'shop-a','seller-a','upsert.png','image/png',?,?,
                          'ocr','命中','说明',1,5,'windows',?,?)""",
                (digest, raw, now, now),
            )
            conn.execute(
                """INSERT INTO bot_web_image_knowledge_tombstones
                   (client_id,shop_key,id,revision,deleted_at,updated_by)
                   VALUES(1,'shop-a','image-upsert',7,?,'windows')""",
                (now,),
            )
            conn.execute(
                """INSERT INTO bot_web_image_knowledge
                   (id,client_id,shop_key,seller,image_name,mime_type,image_sha256,image_bytes,
                    ocr_text,hit_info,description,enabled,revision,updated_by,created_at,updated_at)
                   VALUES('image-delete',1,'shop-a','seller-a','delete.png','image/png',?,?,
                          'ocr','命中','说明',1,4,'windows',?,?)""",
                (old_delete_digest, old_delete_bytes, now, now),
            )
            conn.execute(
                """INSERT INTO bot_web_image_knowledge_tombstones
                   (client_id,shop_key,id,revision,deleted_at,updated_by)
                   VALUES(1,'shop-a','image-delete',6,?,'windows')""",
                (now,),
            )
            conn.execute(
                """INSERT INTO bot_web_image_knowledge_sync_state(client_id,shop_key,revision,updated_at)
                   VALUES(1,'shop-a',7,?)""",
                (now,),
            )

        monkeypatch.setattr(
            conversations, "_decode_image_payload",
            lambda *_: (raw, digest, "image/png"),
        )
        data = types.SimpleNamespace(
            shop_id="shop-a", shop_key="shop-a",
            seller="seller-a",
            since_revision=7,
            upserts=[{
                "id": "image-upsert",
                "base_revision": 5,
                "image_base64": "ignored",
                "mime_type": "image/png",
                "image_sha256": digest,
                "image_name": "stale.png",
                "ocr_text": "stale OCR",
                "hit_info": "包含：账号",
                "description": "stale description",
                "enabled": True,
            }],
            deletes=[{"id": "image-delete", "base_revision": 4}],
        )
        request = types.SimpleNamespace(headers={"x-shop-key": "shop-a"})
        result = conversations.runtime_image_knowledge_sync(data, request, client={"id": 1})

        conflicts = {item["item"]["id"]: item for item in result["conflicts"]}
        assert conflicts["image-upsert"]["kind"] == "delete"
        assert conflicts["image-upsert"]["item"]["revision"] == 7
        assert conflicts["image-delete"]["kind"] == "delete"
        assert conflicts["image-delete"]["item"]["revision"] == 6
        assert result["current_revision"] == 7

        with cp.db() as conn:
            active_upsert = conn.execute(
                "SELECT revision,image_name FROM bot_web_image_knowledge WHERE id='image-upsert'"
            ).fetchone()
            active_delete = conn.execute(
                "SELECT revision FROM bot_web_image_knowledge WHERE id='image-delete'"
            ).fetchone()
            tombstones = {
                row["id"]: row["revision"]
                for row in conn.execute(
                    "SELECT id,revision FROM bot_web_image_knowledge_tombstones WHERE client_id=1 AND shop_key='shop-a'"
                ).fetchall()
            }
        assert active_upsert["revision"] == 5 and active_upsert["image_name"] == "upsert.png"
        assert active_delete["revision"] == 4
        assert tombstones == {"image-upsert": 7, "image-delete": 6}


def test_web_image_delete_cas_includes_newer_tombstone_when_active_row_coexists(tmp_path, monkeypatch):
    binding = types.ModuleType("bot_client_shop_binding")
    binding._seller_identity_matches = lambda left, right: left == right
    monkeypatch.setitem(sys.modules, "bot_client_shop_binding", binding)

    with loaded_modules() as (core, conversations):
        cp = FakeControlPlane(tmp_path / "image-delete-tombstone-cas.db")
        core._cp = cp
        with cp.db() as conn:
            conn.execute("CREATE TABLE client_tokens(id INTEGER PRIMARY KEY)")
            conn.execute("INSERT INTO client_tokens(id) VALUES(1)")
            conn.execute(
                "CREATE TABLE bot_client_shop_binding(client_id INTEGER PRIMARY KEY,shop_key TEXT,seller TEXT)"
            )
            conn.execute(
                "INSERT INTO bot_client_shop_binding(client_id,shop_key,seller) VALUES(1,'shop-a','seller-a')"
            )
            conn.execute(
                "CREATE TABLE bot_client_state(client_id INTEGER PRIMARY KEY,seller_nicks_json TEXT)"
            )
            conn.execute(
                "INSERT INTO bot_client_state(client_id,seller_nicks_json) VALUES(1,'[\"seller-a\"]')"
            )
        conversations.init_db()
        now = cp.iso_now()
        with cp.db() as conn:
            conn.execute(
                """INSERT INTO bot_web_image_knowledge
                   (id,client_id,shop_key,seller,image_name,mime_type,image_sha256,image_bytes,
                    ocr_text,hit_info,description,enabled,revision,updated_by,created_at,updated_at)
                   VALUES('image-a',1,'shop-a','seller-a','a.png','image/png',?,?,
                          'ocr','命中','说明',1,5,'windows',?,?)""",
                ("a" * 64, b"old-image", now, now),
            )
            conn.execute(
                """INSERT INTO bot_web_image_knowledge_tombstones
                   (client_id,shop_key,id,revision,deleted_at,updated_by)
                   VALUES(1,'shop-a','image-a',7,?,'windows')""",
                (now,),
            )
            conn.execute(
                """INSERT INTO bot_web_image_knowledge_sync_state(client_id,shop_key,revision,updated_at)
                   VALUES(1,'shop-a',7,?)""",
                (now,),
            )

        with pytest.raises(conversations.HTTPException) as stale:
            conversations.web_image_knowledge_delete(
                "image-a", shop_id="shop-a", shop_key="shop-a", seller="seller-a",
                expected_revision=5, client={"id": 1},
            )
        assert stale.value.status_code == 409
        assert stale.value.detail["current_revision"] == 7

        with cp.db() as conn:
            active = conn.execute(
                "SELECT revision FROM bot_web_image_knowledge WHERE id='image-a'"
            ).fetchone()
            tombstone = conn.execute(
                "SELECT revision FROM bot_web_image_knowledge_tombstones WHERE client_id=1 AND shop_key='shop-a' AND id='image-a'"
            ).fetchone()
        assert active["revision"] == 5
        assert tombstone["revision"] == 7


def test_image_knowledge_revision_cursor_is_rebuilt_from_scoped_rows(tmp_path):
    with loaded_modules() as (core, conversations):
        cp = FakeControlPlane(tmp_path / "image-revision-recovery.db")
        core._cp = cp
        with cp.db() as conn:
            conn.execute("CREATE TABLE client_tokens(id INTEGER PRIMARY KEY)")
            conn.execute("INSERT INTO client_tokens(id) VALUES(1)")
        conversations.init_db()

        now = datetime.now(timezone.utc).isoformat(timespec="seconds")
        with cp.db() as conn:
            conn.execute(
                """INSERT INTO bot_web_image_knowledge
                   (id,client_id,shop_key,seller,image_name,mime_type,image_sha256,image_bytes,
                    ocr_text,description,enabled,revision,updated_by,created_at,updated_at)
                   VALUES('image-a',1,'shop-a','seller-a','a.png','image/png',? ,?,'ocr','说明',1,0,'legacy',?,?)""",
                ("a" * 64, b"\\x89PNG\\r\\n\\x1a\\nimage-a", now, now),
            )
            conn.execute(
                """INSERT INTO bot_web_image_knowledge_tombstones
                   (client_id,shop_key,id,revision,deleted_at,updated_by)
                   VALUES(1,'shop-a','image-b',0,?,'legacy')""",
                (now,),
            )

        # Re-running init_db simulates startup after an older/partial backup that
        # retained shop-scoped rows but lost their revision cursor.
        conversations.init_db()
        with cp.db() as conn:
            entry = conn.execute(
                "SELECT revision FROM bot_web_image_knowledge WHERE id='image-a'"
            ).fetchone()
            tombstone = conn.execute(
                "SELECT revision FROM bot_web_image_knowledge_tombstones WHERE id='image-b'"
            ).fetchone()
            state = conn.execute(
                "SELECT revision FROM bot_web_image_knowledge_sync_state WHERE client_id=1 AND shop_key='shop-a'"
            ).fetchone()
            next_revision = conversations._next_image_revision(conn, 1, "shop-a")
        assert entry["revision"] > 0
        assert tombstone["revision"] > 0
        assert entry["revision"] != tombstone["revision"]
        assert state["revision"] == max(entry["revision"], tombstone["revision"])
        assert next_revision == state["revision"] + 1


def test_runtime_image_sync_requests_full_reconciliation_when_cloud_cursor_was_rolled_back(tmp_path, monkeypatch):
    binding = types.ModuleType("bot_client_shop_binding")
    binding._seller_identity_matches = lambda left, right: left == right
    monkeypatch.setitem(sys.modules, "bot_client_shop_binding", binding)

    with loaded_modules() as (core, conversations):
        cp = FakeControlPlane(tmp_path / "image-revision-reset.db")
        core._cp = cp
        with cp.db() as conn:
            conn.execute("CREATE TABLE client_tokens(id INTEGER PRIMARY KEY)")
            conn.execute("INSERT INTO client_tokens(id) VALUES(1)")
            conn.execute(
                "CREATE TABLE bot_client_shop_binding(client_id INTEGER PRIMARY KEY,shop_key TEXT,seller TEXT)"
            )
            conn.execute(
                "INSERT INTO bot_client_shop_binding(client_id,shop_key,seller) VALUES(1,'shop-a','seller-a')"
            )
            conn.execute(
                "CREATE TABLE bot_client_state(client_id INTEGER PRIMARY KEY,seller_nicks_json TEXT)"
            )
            conn.execute(
                "INSERT INTO bot_client_state(client_id,seller_nicks_json) VALUES(1,'[\"seller-a\"]')"
            )
        conversations.init_db()
        now = datetime.now(timezone.utc).isoformat(timespec="seconds")
        with cp.db() as conn:
            conn.execute(
                """INSERT INTO bot_web_image_knowledge
                   (id,client_id,shop_key,seller,image_name,mime_type,image_sha256,image_bytes,
                    ocr_text,description,enabled,revision,updated_by,created_at,updated_at)
                   VALUES('image-a',1,'shop-a','seller-a','a.png','image/png',? ,?,'ocr','说明',1,5,'web',?,?)""",
                ("a" * 64, b"\\x89PNG\\r\\n\\x1a\\nimage-a", now, now),
            )
            conn.execute(
                """INSERT INTO bot_web_image_knowledge_sync_state(client_id,shop_key,revision,updated_at)
                   VALUES(1,'shop-a',5,?)""",
                (now,),
            )

        data = types.SimpleNamespace(shop_id="shop-a", shop_key="shop-a", seller="seller-a", since_revision=12, upserts=[], deletes=[])
        request = types.SimpleNamespace(headers={"x-shop-key": "shop-a"})
        result = conversations.runtime_image_knowledge_sync(data, request, client={"id": 1})
        assert result["reset_cursor"] is True
        assert result["revision"] == 0
        assert result["current_revision"] == 5


def test_image_knowledge_hit_info_column_migrates_and_roundtrips_payload(tmp_path):
    with loaded_modules() as (core, conversations):
        cp = FakeControlPlane(tmp_path / "image-hit-info-migration.db")
        core._cp = cp
        with cp.db() as conn:
            conn.execute("CREATE TABLE client_tokens(id INTEGER PRIMARY KEY)")
            conn.execute("INSERT INTO client_tokens(id) VALUES(1)")
            # Simulate an installed version whose image table predates hit_info.
            conn.execute(
                """CREATE TABLE bot_web_image_knowledge (
                    id TEXT PRIMARY KEY NOT NULL,
                    client_id INTEGER NOT NULL,
                    shop_key TEXT NOT NULL DEFAULT '',
                    seller TEXT NOT NULL DEFAULT '',
                    image_name TEXT NOT NULL,
                    mime_type TEXT NOT NULL,
                    image_sha256 TEXT NOT NULL,
                    image_bytes BLOB NOT NULL,
                    ocr_text TEXT NOT NULL DEFAULT '',
                    description TEXT NOT NULL DEFAULT '',
                    enabled INTEGER NOT NULL DEFAULT 1,
                    revision INTEGER NOT NULL DEFAULT 0,
                    updated_by TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    UNIQUE(client_id,shop_key,image_sha256)
                )"""
            )

        conversations.init_db()
        now = cp.iso_now()
        with cp.db() as conn:
            columns = {row["name"] for row in conn.execute(
                "PRAGMA table_info(bot_web_image_knowledge)"
            ).fetchall()}
            assert "hit_info" in columns
            conn.execute(
                """INSERT INTO bot_web_image_knowledge
                   (id,client_id,shop_key,seller,image_name,mime_type,image_sha256,image_bytes,
                    ocr_text,description,enabled,revision,updated_by,created_at,updated_at)
                   VALUES('image-hit',1,'shop-a','seller-a','tv.png','image/png',?,?, 'ocr','说明',1,1,'test',?,?)""",
                ("b" * 64, b"image-bytes", now, now),
            )
            conn.execute(
                "UPDATE bot_web_image_knowledge SET hit_info=? WHERE id='image-hit'",
                ("必须包含：账号管理\\n必须包含：NewTV ID",),
            )
            row = conn.execute(
                "SELECT * FROM bot_web_image_knowledge WHERE id='image-hit'"
            ).fetchone()

        payload = conversations._image_row_payload(row, include_bytes=False)
        assert payload["hit_info"] == "必须包含：账号管理\\n必须包含：NewTV ID"

