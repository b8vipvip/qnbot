from __future__ import annotations

import json
import io
import re
import hashlib
import sqlite3
import base64
import math
import time
import uuid
from typing import Any

from fastapi import APIRouter, Depends, Header, HTTPException, Request
from pydantic import BaseModel

import bot_web_console

router = APIRouter()
_cp = None
_MAX_RECORDS = 100000
_MAX_BODY_BYTES = 64 * 1024 * 1024
# Web management reads bounded JSON1 pages; runtime sync uses smaller upload batches.
_WEB_PAGE_RECORDS = 500
_MAX_PAGED_RECORDS = 100000
_MAX_PAGED_BYTES = 64 * 1024 * 1024
_PAGE_RECORDS = 128
_PAGE_BYTES = 2 * 1024 * 1024
_STAGE_TTL = 1800

class KnowledgeV2SyncInput(BaseModel):
    revision: int = 0
    records: list[dict[str, Any]] | None = None

class KnowledgeV2PagedSyncInput(BaseModel):
    operation: str
    revision: int = 0
    digest: str = ""
    upload_id: str = ""
    base_revision: int = 0
    base_digest: str = ""
    offset: int = 0
    batch_index: int = 0
    batch_count: int = 0
    delta_count: int = 0
    record_count: int = 0
    records: list[dict[str, Any]] = []

class KnowledgeV2FeedbackInput(BaseModel):
    epoch: str = ""
    cursor: int = 0
    events: list[dict[str, Any]] = []
    device_id: str = ""
    local_event_count: int | None = None
    local_event_digest: str = ""

class KnowledgeV2RevisionHistoryInput(BaseModel):
    epoch: str = ""
    cursor: int = 0
    rows: list[dict[str, Any]] = []
    device_id: str = ""
    local_revision_count: int | None = None
    local_revision_digest: str = ""

class KnowledgeV2StrategySyncInput(BaseModel):
    epoch: str = ""
    cursor: int = 0
    rows: list[dict[str, Any]] = []
    device_id: str = ""


class KnowledgeV2WebInput(BaseModel):
    records: list[dict[str, Any]]
    expected_revision: int

class KnowledgeV2PackageInput(BaseModel):
    expected_revision: int
    mode: str
    replace_confirmed: bool = False
    package: dict[str, Any]

class KnowledgeV2RestoreInput(BaseModel):
    expected_revision: int
    restore_confirmed: bool = False

class KnowledgeV2OperationInput(BaseModel):
    action: str
    confirmed: bool = False
    candidate_id: str = ""
    knowledge_id: str = ""
    revision_id: str = ""
    fingerprint: str = ""
    fact_key: str = ""
    atom_id: str = ""
    replacement_value: str = ""
    checkpoint_id: str = ""
    reason: str = ""
    max_contacts: int = 5000
    device_id: str = ""
    question: str = ""
    history: list[dict[str, Any]] = []
    use_ai: bool = True
    first_inquiry_used: bool = False
    order_dedup_keys: list[str] = []
    event_scene: str = ""
    order_id: str = ""
    amount: str = ""
    product: str = ""
    learn_knowledge: bool = False

class KnowledgeV2SmartImportInput(BaseModel):
    text: str
    timeout_seconds: int = 90

class KnowledgeV2RuntimeSettingsInput(BaseModel):
    enabled: bool
    mode: str = "production"
    direct_threshold: float = 0.82
    min_confidence: float = 0.68

def install(control_plane, console_module=bot_web_console):
    global _cp
    _cp = control_plane
    global bot_web_console
    bot_web_console = console_module
    control_plane.app.include_router(router)

def init_db():
    if _cp is None:
        raise RuntimeError("knowledge_v2_sync is not installed")
    with _cp.db() as conn:
        conn.execute("""
            CREATE TABLE IF NOT EXISTS bot_knowledge_v2_state (
                client_id INTEGER PRIMARY KEY,
                revision INTEGER NOT NULL DEFAULT 0,
                records_json TEXT NOT NULL DEFAULT '[]',
                updated_at TEXT NOT NULL DEFAULT '',
                updated_by TEXT NOT NULL DEFAULT '',
                digest TEXT NOT NULL DEFAULT '',
                FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
            )
        """)
        state_columns = {row["name"] for row in conn.execute("PRAGMA table_info(bot_knowledge_v2_state)")}
        if "digest" not in state_columns:
            conn.execute("ALTER TABLE bot_knowledge_v2_state ADD COLUMN digest TEXT NOT NULL DEFAULT ''")

        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_delta (
            client_id INTEGER PRIMARY KEY, base_revision INTEGER NOT NULL,
            base_digest TEXT NOT NULL, target_revision INTEGER NOT NULL,
            target_digest TEXT NOT NULL, records_json TEXT NOT NULL,
            FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_upload (
            client_id INTEGER NOT NULL, shop_key TEXT NOT NULL, upload_id TEXT NOT NULL,
            revision INTEGER NOT NULL, digest TEXT NOT NULL, batch_count INTEGER NOT NULL,
            delta_count INTEGER NOT NULL, record_count INTEGER NOT NULL, expires REAL NOT NULL,
            PRIMARY KEY(client_id,shop_key,upload_id),
            FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_upload_page (
            client_id INTEGER NOT NULL, shop_key TEXT NOT NULL, upload_id TEXT NOT NULL,
            batch_index INTEGER NOT NULL, records_json TEXT NOT NULL,
            PRIMARY KEY(client_id,shop_key,upload_id,batch_index),
            FOREIGN KEY(client_id,shop_key,upload_id)
              REFERENCES bot_knowledge_v2_upload(client_id,shop_key,upload_id) ON DELETE CASCADE)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_devices (
            client_id INTEGER NOT NULL, shop_key TEXT NOT NULL, device_id TEXT NOT NULL,
            last_seen_at TEXT NOT NULL, PRIMARY KEY(client_id,shop_key,device_id),
            FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_feedback_receipts (
            client_id INTEGER NOT NULL, shop_key TEXT NOT NULL, device_id TEXT NOT NULL,
            event_count INTEGER NOT NULL, event_digest TEXT NOT NULL, cursor INTEGER NOT NULL,
            verified INTEGER NOT NULL, received_at TEXT NOT NULL,
            PRIMARY KEY(client_id,shop_key,device_id),
            FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_backups (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            client_id INTEGER NOT NULL, revision INTEGER NOT NULL, records_json TEXT NOT NULL,
            created_at TEXT NOT NULL, reason TEXT NOT NULL,
            UNIQUE(client_id,revision), FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
        )""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_feedback_epoch (
            id INTEGER PRIMARY KEY CHECK(id=1), epoch TEXT NOT NULL)""")
        conn.execute("INSERT OR IGNORE INTO bot_knowledge_v2_feedback_epoch(id,epoch) VALUES(1,?)", (uuid.uuid4().hex,))
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_feedback (
            seq INTEGER PRIMARY KEY AUTOINCREMENT,
            client_id INTEGER NOT NULL, shop_key TEXT NOT NULL, event_id TEXT NOT NULL,
            knowledge_id TEXT NOT NULL, event_type TEXT NOT NULL, utc_ticks INTEGER NOT NULL,
            UNIQUE(client_id,shop_key,event_id),
            FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
        )""")
        conn.execute("CREATE INDEX IF NOT EXISTS ix_v2_feedback_cursor ON bot_knowledge_v2_feedback(client_id,shop_key,seq)")
        conn.execute("CREATE INDEX IF NOT EXISTS ix_v2_feedback_time ON bot_knowledge_v2_feedback(client_id,shop_key,utc_ticks)")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_revision_history (
            seq INTEGER PRIMARY KEY AUTOINCREMENT, client_id INTEGER NOT NULL,
            shop_key TEXT NOT NULL, revision_id TEXT NOT NULL, row_json TEXT NOT NULL,
            UNIQUE(client_id,shop_key,revision_id),
            FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE)""")
        conn.execute("CREATE INDEX IF NOT EXISTS ix_v2_revision_cursor ON bot_knowledge_v2_revision_history(client_id,shop_key,seq)")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_revision_receipts (
            client_id INTEGER NOT NULL, shop_key TEXT NOT NULL, device_id TEXT NOT NULL,
            row_count INTEGER NOT NULL, digest TEXT NOT NULL, verified INTEGER NOT NULL,
            received_at TEXT NOT NULL, PRIMARY KEY(client_id,shop_key,device_id),
            FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_revision_sources (
            client_id INTEGER NOT NULL, shop_key TEXT NOT NULL, revision_id TEXT NOT NULL,
            device_id TEXT NOT NULL, seen_at TEXT NOT NULL,
            PRIMARY KEY(client_id,shop_key,revision_id,device_id),
            FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE)""")
        conn.execute("CREATE INDEX IF NOT EXISTS ix_v2_revision_sources_device ON bot_knowledge_v2_revision_sources(client_id,shop_key,device_id)")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_revision_origins (
            client_id INTEGER NOT NULL, shop_key TEXT NOT NULL, revision_id TEXT NOT NULL,
            first_reported_by_device_id TEXT NOT NULL, first_reported_at TEXT NOT NULL,
            row_digest TEXT NOT NULL DEFAULT '',
            PRIMARY KEY(client_id,shop_key,revision_id),
            FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE)""")
        origin_columns={row["name"] for row in conn.execute("PRAGMA table_info(bot_knowledge_v2_revision_origins)")}
        if "row_digest" not in origin_columns:
            conn.execute("ALTER TABLE bot_knowledge_v2_revision_origins ADD COLUMN row_digest TEXT NOT NULL DEFAULT ''")
        conn.execute("CREATE INDEX IF NOT EXISTS ix_v2_revision_origins_device ON bot_knowledge_v2_revision_origins(client_id,shop_key,first_reported_by_device_id)")

        # ShopKey is the Knowledge V2 tenant boundary. Client tokens are access
        # credentials only; they must not partition the authoritative snapshot.
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenants (
            tenant_id INTEGER PRIMARY KEY AUTOINCREMENT,
            shop_key TEXT NOT NULL UNIQUE,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_clients (
            tenant_id INTEGER NOT NULL, client_id INTEGER NOT NULL, bound_at TEXT NOT NULL,
            PRIMARY KEY(tenant_id,client_id),
            FOREIGN KEY(tenant_id) REFERENCES bot_knowledge_v2_tenants(tenant_id) ON DELETE CASCADE,
            FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_state (
            tenant_id INTEGER PRIMARY KEY, revision INTEGER NOT NULL DEFAULT 0,
            records_json TEXT NOT NULL DEFAULT '[]', updated_at TEXT NOT NULL DEFAULT '',
            updated_by TEXT NOT NULL DEFAULT '', digest TEXT NOT NULL DEFAULT '',
            FOREIGN KEY(tenant_id) REFERENCES bot_knowledge_v2_tenants(tenant_id) ON DELETE CASCADE)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_delta (
            tenant_id INTEGER PRIMARY KEY, base_revision INTEGER NOT NULL,
            base_digest TEXT NOT NULL, target_revision INTEGER NOT NULL,
            target_digest TEXT NOT NULL, records_json TEXT NOT NULL,
            FOREIGN KEY(tenant_id) REFERENCES bot_knowledge_v2_tenants(tenant_id) ON DELETE CASCADE)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_backups (
            id INTEGER PRIMARY KEY AUTOINCREMENT, tenant_id INTEGER NOT NULL,
            revision INTEGER NOT NULL, records_json TEXT NOT NULL,
            created_at TEXT NOT NULL, reason TEXT NOT NULL,
            UNIQUE(tenant_id,revision),
            FOREIGN KEY(tenant_id) REFERENCES bot_knowledge_v2_tenants(tenant_id) ON DELETE CASCADE)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_devices (
            tenant_id INTEGER NOT NULL, device_id TEXT NOT NULL,
            registered_client_id INTEGER NOT NULL, last_seen_at TEXT NOT NULL,
            PRIMARY KEY(tenant_id,device_id),
            FOREIGN KEY(tenant_id) REFERENCES bot_knowledge_v2_tenants(tenant_id) ON DELETE CASCADE,
            FOREIGN KEY(registered_client_id) REFERENCES client_tokens(id) ON DELETE CASCADE)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_feedback_receipts (
            tenant_id INTEGER NOT NULL, device_id TEXT NOT NULL, event_count INTEGER NOT NULL,
            event_digest TEXT NOT NULL, cursor INTEGER NOT NULL, verified INTEGER NOT NULL,
            received_at TEXT NOT NULL, PRIMARY KEY(tenant_id,device_id),
            FOREIGN KEY(tenant_id) REFERENCES bot_knowledge_v2_tenants(tenant_id) ON DELETE CASCADE)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_feedback (
            seq INTEGER PRIMARY KEY AUTOINCREMENT, tenant_id INTEGER NOT NULL,
            event_id TEXT NOT NULL, knowledge_id TEXT NOT NULL, event_type TEXT NOT NULL,
            utc_ticks INTEGER NOT NULL, UNIQUE(tenant_id,event_id),
            FOREIGN KEY(tenant_id) REFERENCES bot_knowledge_v2_tenants(tenant_id) ON DELETE CASCADE)""")
        conn.execute("CREATE INDEX IF NOT EXISTS ix_v2_tenant_feedback_cursor ON bot_knowledge_v2_tenant_feedback(tenant_id,seq)")
        conn.execute("CREATE INDEX IF NOT EXISTS ix_v2_tenant_feedback_time ON bot_knowledge_v2_tenant_feedback(tenant_id,utc_ticks)")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_revision_history (
            seq INTEGER PRIMARY KEY AUTOINCREMENT, tenant_id INTEGER NOT NULL,
            revision_id TEXT NOT NULL, row_json TEXT NOT NULL,
            UNIQUE(tenant_id,revision_id),
            FOREIGN KEY(tenant_id) REFERENCES bot_knowledge_v2_tenants(tenant_id) ON DELETE CASCADE)""")
        conn.execute("CREATE INDEX IF NOT EXISTS ix_v2_tenant_revision_cursor ON bot_knowledge_v2_tenant_revision_history(tenant_id,seq)")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_revision_receipts (
            tenant_id INTEGER NOT NULL, device_id TEXT NOT NULL, row_count INTEGER NOT NULL,
            digest TEXT NOT NULL, verified INTEGER NOT NULL, received_at TEXT NOT NULL,
            PRIMARY KEY(tenant_id,device_id),
            FOREIGN KEY(tenant_id) REFERENCES bot_knowledge_v2_tenants(tenant_id) ON DELETE CASCADE)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_revision_sources (
            tenant_id INTEGER NOT NULL, revision_id TEXT NOT NULL, device_id TEXT NOT NULL,
            seen_at TEXT NOT NULL, PRIMARY KEY(tenant_id,revision_id,device_id),
            FOREIGN KEY(tenant_id) REFERENCES bot_knowledge_v2_tenants(tenant_id) ON DELETE CASCADE)""")
        conn.execute("CREATE INDEX IF NOT EXISTS ix_v2_tenant_revision_sources_device ON bot_knowledge_v2_tenant_revision_sources(tenant_id,device_id)")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_revision_origins (
            tenant_id INTEGER NOT NULL, revision_id TEXT NOT NULL,
            first_reported_by_device_id TEXT NOT NULL, first_reported_at TEXT NOT NULL,
            row_digest TEXT NOT NULL DEFAULT '',
            PRIMARY KEY(tenant_id,revision_id),
            FOREIGN KEY(tenant_id) REFERENCES bot_knowledge_v2_tenants(tenant_id) ON DELETE CASCADE)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_strategy_history (
            seq INTEGER PRIMARY KEY AUTOINCREMENT, tenant_id INTEGER NOT NULL,
            event_id TEXT NOT NULL, row_json TEXT NOT NULL,
            UNIQUE(tenant_id,event_id),
            FOREIGN KEY(tenant_id) REFERENCES bot_knowledge_v2_tenants(tenant_id) ON DELETE CASCADE)""")
        conn.execute("CREATE INDEX IF NOT EXISTS ix_v2_tenant_strategy_cursor ON bot_knowledge_v2_tenant_strategy_history(tenant_id,seq)")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_strategy_receipts (
            tenant_id INTEGER NOT NULL, device_id TEXT NOT NULL, row_count INTEGER NOT NULL,
            digest TEXT NOT NULL, verified INTEGER NOT NULL, received_at TEXT NOT NULL,
            PRIMARY KEY(tenant_id,device_id),
            FOREIGN KEY(tenant_id) REFERENCES bot_knowledge_v2_tenants(tenant_id) ON DELETE CASCADE)""")
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_migration_archive (
            shop_key TEXT NOT NULL, client_id INTEGER NOT NULL, revision INTEGER NOT NULL,
            records_json TEXT NOT NULL, digest TEXT NOT NULL, archived_at TEXT NOT NULL,
            PRIMARY KEY(shop_key,client_id,revision))""")

        _migrate_legacy_shop_tenants(conn)

_FEEDBACK_TYPES = {"sent", "send_failed", "accepted", "correction", "withdrawal", "buyer_negative"}
_TICKS_PER_SECOND = 10_000_000
_UNIX_TICKS = 621355968000000000

def _runtime_shop_header(request, legacy_header):
    # HTTP requests must use the same identity parser as authentication.
    # The explicit argument is retained for existing direct Python callers.
    if request is None:
        return (legacy_header or "").strip()
    import bot_shop_authorization as shop_authorization
    return shop_authorization.request_shop_id(request)


def _feedback_now_ticks():
    return _UNIX_TICKS + int(time.time() * _TICKS_PER_SECOND)

def _feedback_shop_id_binding(conn, runtime_principal_id, requested_shop_id=None):
    # RuntimePrincipalId resolves to exactly one canonical ShopId. The SQL
    # shop_key column is a historical storage name and remains unchanged.
    auth = None
    if _table_exists(conn, "bot_shop_authorizations"):
        auth = conn.execute(
            "SELECT shop_identity_key,enabled FROM bot_shop_authorizations WHERE runtime_client_id=?",
            (int(runtime_principal_id),),
        ).fetchone()
    if auth is not None:
        bound_shop_id = str(auth["shop_identity_key"] or "").strip()
        if not bool(auth["enabled"]):
            raise HTTPException(status_code=403, detail="当前店铺 ShopId 已停用")
    else:
        if not _table_exists(conn, "bot_client_shop_binding"):
            raise HTTPException(status_code=503, detail="店铺授权表尚未初始化，Knowledge V2 暂不可用")
        binding_columns = {
            row["name"] for row in conn.execute("PRAGMA table_info(bot_client_shop_binding)").fetchall()
        }
        if {"runtime_client_id", "is_runtime_alias"}.issubset(binding_columns):
            row = conn.execute(
                """SELECT shop_key FROM bot_client_shop_binding
                   WHERE is_runtime_alias=0 AND (runtime_client_id=? OR client_id=?)
                   ORDER BY CASE WHEN runtime_client_id=? THEN 0 ELSE 1 END LIMIT 1""",
                (int(runtime_principal_id), int(runtime_principal_id), int(runtime_principal_id)),
            ).fetchone()
        else:
            row = conn.execute(
                "SELECT shop_key FROM bot_client_shop_binding WHERE client_id=? LIMIT 1",
                (int(runtime_principal_id),),
            ).fetchone()
        bound_shop_id = str(row["shop_key"] or "").strip() if row else ""
    if not bound_shop_id or (requested_shop_id is not None and requested_shop_id != bound_shop_id):
        raise HTTPException(status_code=403, detail="当前授权主体未绑定该 ShopId")
    return bound_shop_id


def _feedback_binding(conn, client_id, requested=None):
    """Legacy internal alias; requested and returned values are canonical ShopIds."""
    return _feedback_shop_id_binding(conn, client_id, requested)

def _feedback_digest(conn,tenant_id,shop_key,cutoff):
    rows=conn.execute("""SELECT event_id,seq,knowledge_id,event_type,utc_ticks
        FROM bot_knowledge_v2_tenant_feedback
        WHERE tenant_id=? AND utc_ticks>=? ORDER BY event_id""",(tenant_id,cutoff)).fetchall()
    canonical=["\n".join((row["event_id"],base64.b64encode(row["knowledge_id"].encode("utf-8")).decode("ascii"),
        row["event_type"],str(row["utc_ticks"]))) for row in rows]
    digest=hashlib.sha256("\n".join(canonical).encode("utf-8")).hexdigest()
    return len(rows),digest,max((int(row["seq"]) for row in rows),default=0)

def _validate_feedback(events, now):
    if len(events) > 200:
        raise HTTPException(status_code=413, detail="反馈同步每批最多200条")
    seen = set()
    clean = []
    for row in events:
        if set(row) != {"Id", "KnowledgeId", "EventType", "UtcTicks"}:
            raise HTTPException(status_code=400, detail="反馈事件字段无效")
        eid, kid, typ, ticks = (row[k] for k in ("Id", "KnowledgeId", "EventType", "UtcTicks"))
        try:
            valid_id = isinstance(eid, str) and len(eid) == 32 and uuid.UUID(hex=eid).hex == eid and int(eid,16) != 0
        except (ValueError, AttributeError, TypeError):
            valid_id = False
        if (not valid_id or eid in seen or not isinstance(kid, str) or not kid.strip()
            or len(kid) > 200 or not isinstance(typ, str) or typ not in _FEEDBACK_TYPES
            or type(ticks) is not int or ticks <= 0 or ticks > now + 300 * _TICKS_PER_SECOND):
            raise HTTPException(status_code=400, detail="反馈事件内容无效或ID重复")
        seen.add(eid)
        clean.append((eid, kid, typ, ticks))
    return clean

@router.post("/api/runtime/v1/bot-web/knowledge-v2-feedback-sync")
def runtime_feedback_sync(payload: KnowledgeV2FeedbackInput, request: Request, x_shop_key: str | None = Header(default=None)):
    x_shop_key = _runtime_shop_header(request, x_shop_key)
    client_id = int(bot_web_console._runtime_client(request)["id"])
    if not x_shop_key or payload.cursor < 0 or payload.cursor > 9223372036854775807:
        raise HTTPException(status_code=400, detail="反馈同步店铺或游标无效")
    now = _feedback_now_ticks()
    cutoff = now - 180 * 86400 * _TICKS_PER_SECOND
    events = _validate_feedback(payload.events, now)
    with _cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        tenant_id, shop_key = _knowledge_tenant(conn, client_id, x_shop_key.strip())
        server_epoch = conn.execute("SELECT epoch FROM bot_knowledge_v2_feedback_epoch WHERE id=1").fetchone()["epoch"]
        epoch = uuid.uuid5(uuid.UUID(hex=server_epoch), f"{tenant_id}:{shop_key}").hex
        cursor = payload.cursor if payload.epoch == epoch else 0
        conn.execute("DELETE FROM bot_knowledge_v2_tenant_feedback WHERE tenant_id=? AND utc_ticks<?", (tenant_id,cutoff))
        for eid,kid,typ,ticks in events:
            if ticks < cutoff:
                continue
            conn.execute("""INSERT OR IGNORE INTO bot_knowledge_v2_tenant_feedback(tenant_id,event_id,knowledge_id,event_type,utc_ticks)
                VALUES(?,?,?,?,?)""", (tenant_id,eid,kid,typ,ticks))
            prior = conn.execute("""SELECT knowledge_id,event_type,utc_ticks FROM bot_knowledge_v2_tenant_feedback
                WHERE tenant_id=? AND event_id=?""", (tenant_id,eid)).fetchone()
            if (prior["knowledge_id"],prior["event_type"],prior["utc_ticks"]) != (kid,typ,ticks):
                raise HTTPException(status_code=409,detail="反馈事件ID内容冲突")
        server_highwater = int(conn.execute(
            "SELECT COALESCE(MAX(seq),0) AS highwater FROM bot_knowledge_v2_tenant_feedback WHERE tenant_id=?",
            (tenant_id,)).fetchone()["highwater"])
        reset_required = False
        reset_reason = ""
        resubmit_local_events = False
        if payload.epoch == epoch and cursor > server_highwater:
            reset_required = True
            reset_reason = "cursor_ahead_of_server"
            cursor = 0

        # Receipts are tenant-wide, but only the token that registered a device
        # may submit that device's convergence proof.
        registered = (payload.device_id and conn.execute("""SELECT 1 FROM bot_knowledge_v2_tenant_devices
            WHERE tenant_id=? AND device_id=? AND registered_client_id=?""",
            (tenant_id,payload.device_id,client_id)).fetchone())
        if (registered and payload.local_event_count is not None and payload.local_event_count>=0
            and len(payload.local_event_digest)==64 and all(c in "0123456789abcdef" for c in payload.local_event_digest)):
            count,digest,highwater=_feedback_digest(conn,tenant_id,shop_key,cutoff)
            if not events and payload.epoch==epoch:
                if payload.local_event_count>count:
                    # The server may have rolled back while keeping the same epoch.
                    # Clear client acknowledgements so locally retained events missing
                    # from this server can be uploaded again after the replay page.
                    reset_required = True
                    reset_reason = "local_history_ahead_of_server"
                    resubmit_local_events = True
                    cursor = 0
                elif not reset_required and payload.local_event_count<count and payload.cursor>=highwater:
                    # The client may have lost local feedback rows but retained its
                    # high-water cursor. Rewind so the server can replay the missing events.
                    reset_required = True
                    reset_reason = "local_history_missing_at_highwater"
                    cursor = 0
                elif not reset_required and payload.local_event_count==count and payload.local_event_digest!=digest:
                    reset_required = True
                    reset_reason = "history_digest_mismatch"
                    cursor = 0
            verified=int(not reset_required and not events and payload.epoch==epoch
                         and payload.cursor>=highwater and payload.local_event_count==count
                         and payload.local_event_digest==digest)
            conn.execute("""INSERT INTO bot_knowledge_v2_tenant_feedback_receipts
                (tenant_id,device_id,event_count,event_digest,cursor,verified,received_at)
                VALUES(?,?,?,?,?,?,?) ON CONFLICT(tenant_id,device_id) DO UPDATE SET
                event_count=excluded.event_count,event_digest=excluded.event_digest,cursor=excluded.cursor,
                verified=excluded.verified,received_at=excluded.received_at""",
                (tenant_id,payload.device_id,payload.local_event_count,payload.local_event_digest,
                 payload.cursor,verified,_cp.iso_now()))

        rows = conn.execute("""SELECT seq,event_id,knowledge_id,event_type,utc_ticks FROM bot_knowledge_v2_tenant_feedback
            WHERE tenant_id=? AND seq>? ORDER BY seq LIMIT 201""", (tenant_id,cursor)).fetchall()
        page = rows[:200]
        return {"epoch":epoch,"cursor":int(page[-1]["seq"]) if page else cursor,
            "has_more":len(rows)>200,"ack_ids":[e[0] for e in events],
            "reset_required":reset_required,"reset_reason":reset_reason,
            "resubmit_local_events":resubmit_local_events,
            "events":[{"Id":row["event_id"],"KnowledgeId":row["knowledge_id"],"EventType":row["event_type"],
                       "UtcTicks":row["utc_ticks"]} for row in page]}

_REVISION_FIELDS = {"Id", "KnowledgeId", "MessageRecordId", "Action", "PreviousJson", "CurrentJson", "CreatedAtTicks"}
_REVISION_ACTIONS = {"create", "apply", "rollback", "buyer_direct_apply", "buyer_direct_rollback", "delete", "enable", "disable", "bulk_edit", "image_knowledge_deleted", "image_knowledge_disabled", "image_evidence_withdrawn"}

def _revision_rows(rows):
    if len(rows) > 20:
        raise HTTPException(status_code=413, detail="修订历史每批最多20条")
    result = []
    seen = set()
    for row in rows:
        if set(row) != _REVISION_FIELDS:
            raise HTTPException(status_code=400, detail="修订历史字段无效")
        rid, kid, action, ticks = (row[k] for k in ("Id", "KnowledgeId", "Action", "CreatedAtTicks"))
        if (not isinstance(rid,str) or len(rid)!=32 or any(c not in "0123456789abcdef" for c in rid)
            or rid in seen or not isinstance(kid,str) or not kid.strip() or len(kid)>160
            or not isinstance(action,str) or action not in _REVISION_ACTIONS
            or type(ticks) is not int or not 0<ticks<=3155378975999999999
            or not isinstance(row["MessageRecordId"],str) or len(row["MessageRecordId"])>16384):
            raise HTTPException(status_code=400, detail="修订历史内容无效")
        for field in ("PreviousJson","CurrentJson"):
            value=row[field]
            if not isinstance(value,str):
                raise HTTPException(status_code=400, detail="修订快照必须是文本")
            if value:
                try:
                    snapshot=json.loads(value)
                except (ValueError,TypeError):
                    raise HTTPException(status_code=400, detail="修订快照JSON无效")
                if snapshot is not None and (not isinstance(snapshot,dict) or snapshot.get("Id")!=kid):
                    raise HTTPException(status_code=400, detail="修订快照知识身份不匹配")
        if action=="create" and (row["PreviousJson"] or not row["CurrentJson"]):
            raise HTTPException(status_code=400, detail="新增修订必须只包含当前快照")
        encoded=json.dumps(row,ensure_ascii=False,sort_keys=True,separators=(",",":"))
        if len(encoded.encode("utf-8"))>256*1024:
            raise HTTPException(status_code=413, detail="单条修订历史超过256KB")
        seen.add(rid)
        result.append((rid,encoded))
    return result

def _revision_digest(conn,tenant_id,shop_key):
    digest=hashlib.sha256()
    count=0
    highwater=0
    # Iterate the SQLite cursor directly. Revision history can grow for years;
    # never fetchall() or build a second list of canonical rows just to verify it.
    rows=conn.execute("""SELECT revision_id,row_json,seq FROM bot_knowledge_v2_tenant_revision_history
        WHERE tenant_id=? ORDER BY revision_id""",(tenant_id,))
    for row in rows:
        data=json.loads(row["row_json"])
        parts=[row["revision_id"]]+[base64.b64encode(data[f].encode("utf-8")).decode("ascii")
            for f in ("KnowledgeId","MessageRecordId","Action","PreviousJson","CurrentJson")]+[str(data["CreatedAtTicks"])]
        if count:
            digest.update(b"\n")
        digest.update("\n".join(parts).encode("utf-8"))
        count+=1
        highwater=max(highwater,int(row["seq"]))
    return count,digest.hexdigest(),highwater


@router.post("/api/runtime/v1/bot-web/knowledge-v2-revision-sync")
def runtime_revision_sync(payload: KnowledgeV2RevisionHistoryInput, request: Request, x_shop_key: str | None = Header(default=None)):
    x_shop_key = _runtime_shop_header(request, x_shop_key)
    client_id=int(bot_web_console._runtime_client(request)["id"])
    if not x_shop_key or not 0<=payload.cursor<=9223372036854775807:
        raise HTTPException(status_code=400, detail="修订同步店铺或游标无效")
    device_id=(payload.device_id or "").strip()
    if device_id and not re.fullmatch(r"[0-9a-f]{32}",device_id):
        raise HTTPException(status_code=400,detail="修订来源设备ID无效")
    incoming=_revision_rows(payload.rows)
    with _cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        tenant_id,shop_key=_knowledge_tenant(conn,client_id,x_shop_key.strip())
        if device_id:
            prior_device=conn.execute("""SELECT registered_client_id FROM bot_knowledge_v2_tenant_devices
                WHERE tenant_id=? AND device_id=?""",(tenant_id,device_id)).fetchone()
            if prior_device and int(prior_device["registered_client_id"] or 0)!=client_id:
                raise HTTPException(status_code=409,detail="设备ID已绑定本店的其他客户端，拒绝接管设备授权")
            if not prior_device:
                # An orphaned receipt is not a fresh authorization. A device
                # returning after revocation must submit a new convergence proof.
                conn.execute("""DELETE FROM bot_knowledge_v2_tenant_revision_receipts
                    WHERE tenant_id=? AND device_id=?""",(tenant_id,device_id))
                conn.execute("""DELETE FROM bot_knowledge_v2_tenant_feedback_receipts
                    WHERE tenant_id=? AND device_id=?""",(tenant_id,device_id))
            now=_cp.iso_now()
            # Keep the token-local device row for the existing command poller,
            # and bind the tenant device identity to its first registering token.
            conn.execute("""INSERT INTO bot_knowledge_v2_devices(client_id,shop_key,device_id,last_seen_at)
                VALUES(?,?,?,?) ON CONFLICT(client_id,shop_key,device_id)
                DO UPDATE SET last_seen_at=excluded.last_seen_at""",
                (client_id,shop_key,device_id,now))
            conn.execute("""INSERT INTO bot_knowledge_v2_tenant_devices(tenant_id,device_id,registered_client_id,last_seen_at)
                VALUES(?,?,?,?) ON CONFLICT(tenant_id,device_id)
                DO UPDATE SET last_seen_at=excluded.last_seen_at
                WHERE registered_client_id=excluded.registered_client_id""",
                (tenant_id,device_id,client_id,now))
        seed=conn.execute("SELECT epoch FROM bot_knowledge_v2_feedback_epoch WHERE id=1").fetchone()["epoch"]
        epoch=uuid.uuid5(uuid.UUID(hex=seed),f"revision:{tenant_id}:{shop_key}").hex
        cursor=payload.cursor if payload.epoch==epoch else 0
        prior_highwater=conn.execute("""SELECT COALESCE(MAX(seq),0) AS highwater
            FROM bot_knowledge_v2_tenant_revision_history WHERE tenant_id=?""",
            (tenant_id,)).fetchone()["highwater"]
        reset_required=payload.epoch==epoch and cursor>prior_highwater
        reset_reason="cursor_ahead_of_server" if reset_required else ""
        if reset_required:
            cursor=0
        for rid,encoded in incoming:
            prior_history=conn.execute("""SELECT row_json FROM bot_knowledge_v2_tenant_revision_history
                WHERE tenant_id=? AND revision_id=?""",(tenant_id,rid)).fetchone()
            is_new_revision=prior_history is None
            conn.execute("""INSERT OR IGNORE INTO bot_knowledge_v2_tenant_revision_history(tenant_id,revision_id,row_json)
                VALUES(?,?,?)""",(tenant_id,rid,encoded))
            prior=conn.execute("""SELECT row_json FROM bot_knowledge_v2_tenant_revision_history
                WHERE tenant_id=? AND revision_id=?""",(tenant_id,rid)).fetchone()
            if prior["row_json"]!=encoded:
                raise HTTPException(status_code=409,detail="修订历史ID内容冲突")
            if device_id:
                reported_at=_cp.iso_now()
                conn.execute("""INSERT OR IGNORE INTO bot_knowledge_v2_tenant_revision_sources
                    (tenant_id,revision_id,device_id,seen_at) VALUES(?,?,?,?)""",
                    (tenant_id,rid,device_id,reported_at))
                row_digest=hashlib.sha256(encoded.encode("utf-8")).hexdigest()
                origin_device=device_id if is_new_revision else ""
                origin_time=reported_at if is_new_revision else ""
                conn.execute("""INSERT OR IGNORE INTO bot_knowledge_v2_tenant_revision_origins
                    (tenant_id,revision_id,first_reported_by_device_id,first_reported_at,row_digest)
                    VALUES(?,?,?,?,?)""",(tenant_id,rid,origin_device,origin_time,row_digest))
                origin=conn.execute("""SELECT first_reported_by_device_id,row_digest FROM bot_knowledge_v2_tenant_revision_origins
                    WHERE tenant_id=? AND revision_id=?""",(tenant_id,rid)).fetchone()
                if origin is None or (origin["row_digest"] and origin["row_digest"]!=row_digest):
                    raise HTTPException(status_code=409,detail="修订首报凭证与修订内容不一致")
                if not origin["row_digest"]:
                    conn.execute("""UPDATE bot_knowledge_v2_tenant_revision_origins SET row_digest=?
                        WHERE tenant_id=? AND revision_id=? AND row_digest=''""",
                        (row_digest,tenant_id,rid))
        registered = (device_id and conn.execute("""SELECT 1 FROM bot_knowledge_v2_tenant_devices
            WHERE tenant_id=? AND device_id=? AND registered_client_id=?""",
            (tenant_id,device_id,client_id)).fetchone())
        if (registered and payload.local_revision_count is not None
            and payload.local_revision_count>=0 and len(payload.local_revision_digest)==64
            and all(c in "0123456789abcdef" for c in payload.local_revision_digest)):
            count,digest,highwater=_revision_digest(conn,tenant_id,shop_key)
            # A cursor alone cannot detect a partially lost server ledger: deleting
            # an old row leaves MAX(seq) unchanged. When a device proves that it has
            # more rows, or the same row count with a different digest, rewind its
            # acknowledgement checkpoint so missing immutable rows can be re-uploaded.
            if not reset_required and not incoming and payload.epoch==epoch:
                local_count=int(payload.local_revision_count)
                if local_count>count:
                    reset_required=True
                    reset_reason="local_history_ahead_of_server"
                    cursor=0
                elif local_count<count and cursor==highwater:
                    # A client may lose old local rows while retaining its persisted
                    # high-water cursor. Without this check it would receive no rows
                    # and appear caught up forever despite an incomplete local ledger.
                    reset_required=True
                    reset_reason="local_history_missing_at_highwater"
                    cursor=0
                elif local_count==count and payload.local_revision_digest!=digest:
                    reset_required=True
                    reset_reason="history_digest_mismatch"
                    cursor=0
            verified=int(not reset_required and not incoming and payload.epoch==epoch and payload.cursor==highwater
                         and payload.local_revision_count==count and payload.local_revision_digest==digest)
            conn.execute("""INSERT INTO bot_knowledge_v2_tenant_revision_receipts
                (tenant_id,device_id,row_count,digest,verified,received_at)
                VALUES(?,?,?,?,?,?) ON CONFLICT(tenant_id,device_id) DO UPDATE SET
                row_count=excluded.row_count,digest=excluded.digest,verified=excluded.verified,
                received_at=excluded.received_at""",(tenant_id,device_id,
                payload.local_revision_count,payload.local_revision_digest,verified,_cp.iso_now()))
        rows=conn.execute("""SELECT seq,row_json,revision_id FROM bot_knowledge_v2_tenant_revision_history
            WHERE tenant_id=? AND seq>? ORDER BY seq LIMIT 21""",
            (tenant_id,cursor)).fetchall()
        page=rows[:20]
        if device_id:
            for row in page:
                conn.execute("""INSERT OR IGNORE INTO bot_knowledge_v2_tenant_revision_sources
                    (tenant_id,revision_id,device_id,seen_at) VALUES(?,?,?,?)""",
                    (tenant_id,row["revision_id"],device_id,_cp.iso_now()))
        source_ids=list(dict.fromkeys([rid for rid,_ in incoming]+[row["revision_id"] for row in page]))
        source_devices={}
        first_reported_by={}
        if source_ids:
            placeholders=",".join("?" for _ in source_ids)
            query="""SELECT revision_id,device_id FROM bot_knowledge_v2_tenant_revision_sources
                WHERE tenant_id=? AND revision_id IN ("""+placeholders+""")
                ORDER BY revision_id,device_id"""
            for source in conn.execute(query,(tenant_id,*source_ids)):
                source_devices.setdefault(source["revision_id"],[]).append(source["device_id"])
            for origin in conn.execute("""SELECT revision_id,first_reported_by_device_id
                FROM bot_knowledge_v2_tenant_revision_origins WHERE tenant_id=?
                AND first_reported_by_device_id<>'' AND revision_id IN ("""+placeholders+""") ORDER BY revision_id""",
                (tenant_id,*source_ids)):
                first_reported_by[origin["revision_id"]]=origin["first_reported_by_device_id"]
        return {"epoch":epoch,"cursor":int(page[-1]["seq"]) if page else cursor,
                "reset_required":reset_required,"reset_reason":reset_reason,"has_more":len(rows)>20,
                "ack_ids":[rid for rid,_ in incoming],
                "rows":[json.loads(row["row_json"]) for row in page],
                "source_devices":source_devices,
                "first_reported_by":first_reported_by}

_STRATEGY_HISTORY_FIELDS = {"Id", "RuleId", "Scope", "TargetId", "Revision", "PolicyJson", "PolicyHash", "Enabled", "UpdatedBy", "UpdatedAtTicks"}


def _strategy_history_rows(rows):
    if len(rows) > 20:
        raise HTTPException(status_code=413, detail="策略历史每批最多20条")
    result=[]
    seen=set()
    for row in rows:
        if set(row) != _STRATEGY_HISTORY_FIELDS:
            raise HTTPException(status_code=400, detail="策略历史字段无效")
        event_id=row["Id"]
        rule_id=row["RuleId"]
        scope=row["Scope"]
        target=row["TargetId"]
        revision=row["Revision"]
        policy_json=row["PolicyJson"]
        policy_hash=row["PolicyHash"]
        enabled=row["Enabled"]
        updated_by=row["UpdatedBy"]
        ticks=row["UpdatedAtTicks"]
        if (not isinstance(event_id,str) or not event_id.strip() or len(event_id)>256
            or event_id in seen or not isinstance(rule_id,str) or not rule_id.strip() or len(rule_id)>160
            or scope not in {"shop_default","category","product"}
            or not isinstance(target,str) or len(target)>160
            or (scope=="shop_default" and target.strip())
            or (scope!="shop_default" and not target.strip())
            or type(revision) is not int or not 1<=revision<=9223372036854775807
            or not isinstance(policy_json,str) or len(policy_json.encode("utf-8"))>65536
            or not isinstance(policy_hash,str) or not re.fullmatch(r"[0-9a-f]{64}",policy_hash)
            or hashlib.sha256(policy_json.encode("utf-8")).hexdigest()!=policy_hash
            or type(enabled) is not bool
            or not isinstance(updated_by,str) or not updated_by.strip() or len(updated_by)>256
            or type(ticks) is not int or not 0<ticks<=3155378975999999999):
            raise HTTPException(status_code=400,detail="策略历史内容无效")
        try:
            policy=json.loads(policy_json)
        except (ValueError,TypeError):
            raise HTTPException(status_code=400,detail="策略快照JSON无效")
        if not isinstance(policy,dict):
            raise HTTPException(status_code=400,detail="策略快照必须是JSON对象")
        policy_scope=policy.get("StrategyScope") or "shop_default"
        policy_target=policy.get("StrategyTargetId") or ""
        if (policy.get("Version") != 1 or policy.get("Scope") not in (None, "", "general")
            or policy_scope != scope or policy_target != target):
            raise HTTPException(status_code=400,detail="策略快照与策略范围不一致")
        if event_id != f"{rule_id}:{revision}":
            raise HTTPException(status_code=400,detail="策略历史ID与版本号不一致")
        canonical={k:row[k] for k in sorted(_STRATEGY_HISTORY_FIELDS)}
        encoded=json.dumps(canonical,ensure_ascii=False,sort_keys=True,separators=(",",":"))
        if len(encoded.encode("utf-8"))>96*1024:
            raise HTTPException(status_code=413,detail="单条策略历史超过96KB")
        seen.add(event_id)
        result.append((event_id,encoded))
    return result


@router.post("/api/runtime/v1/bot-web/knowledge-v2-strategy-sync")
def runtime_strategy_sync(payload: KnowledgeV2StrategySyncInput, request: Request, x_shop_key: str | None = Header(default=None)):
    x_shop_key=_runtime_shop_header(request,x_shop_key)
    client_id=int(bot_web_console._runtime_client(request)["id"])
    if not x_shop_key or not 0<=payload.cursor<=9223372036854775807:
        raise HTTPException(status_code=400,detail="策略同步店铺或游标无效")
    device_id=(payload.device_id or "").strip()
    if not re.fullmatch(r"[0-9a-f]{32}",device_id):
        raise HTTPException(status_code=400,detail="策略同步必须提供有效设备ID")
    incoming=_strategy_history_rows(payload.rows)
    with _cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        tenant_id,shop_key=_knowledge_tenant(conn,client_id,x_shop_key.strip())
        prior_device=conn.execute("""SELECT registered_client_id FROM bot_knowledge_v2_tenant_devices
            WHERE tenant_id=? AND device_id=?""",(tenant_id,device_id)).fetchone()
        if prior_device and int(prior_device["registered_client_id"] or 0)!=client_id:
            raise HTTPException(status_code=409,detail="设备ID已绑定本店的其他客户端，拒绝接管设备授权")
        if not prior_device:
            conn.execute("""DELETE FROM bot_knowledge_v2_tenant_strategy_receipts
                WHERE tenant_id=? AND device_id=?""",(tenant_id,device_id))
            conn.execute("""INSERT INTO bot_knowledge_v2_devices(client_id,shop_key,device_id,last_seen_at)
                VALUES(?,?,?,?) ON CONFLICT(client_id,shop_key,device_id)
                DO UPDATE SET last_seen_at=excluded.last_seen_at""",
                (client_id,shop_key,device_id,_cp.iso_now()))
            conn.execute("""INSERT INTO bot_knowledge_v2_tenant_devices
                (tenant_id,device_id,registered_client_id,last_seen_at) VALUES(?,?,?,?)
                ON CONFLICT(tenant_id,device_id) DO UPDATE SET last_seen_at=excluded.last_seen_at
                WHERE registered_client_id=excluded.registered_client_id""",
                (tenant_id,device_id,client_id,_cp.iso_now()))
        conn.execute("""UPDATE bot_knowledge_v2_tenant_devices SET last_seen_at=?
            WHERE tenant_id=? AND device_id=? AND registered_client_id=?""",
            (_cp.iso_now(),tenant_id,device_id,client_id))
        seed=conn.execute("SELECT epoch FROM bot_knowledge_v2_feedback_epoch WHERE id=1").fetchone()["epoch"]
        epoch=uuid.uuid5(uuid.UUID(hex=seed),f"strategy:{tenant_id}:{shop_key}").hex
        cursor=payload.cursor if payload.epoch==epoch else 0
        highwater=int(conn.execute("""SELECT COALESCE(MAX(seq),0) AS n
            FROM bot_knowledge_v2_tenant_strategy_history WHERE tenant_id=?""",(tenant_id,)).fetchone()["n"])
        reset_required=payload.epoch==epoch and cursor>highwater
        if reset_required:
            cursor=0
        for event_id,encoded in incoming:
            prior=conn.execute("""SELECT row_json FROM bot_knowledge_v2_tenant_strategy_history
                WHERE tenant_id=? AND event_id=?""",(tenant_id,event_id)).fetchone()
            conn.execute("""INSERT OR IGNORE INTO bot_knowledge_v2_tenant_strategy_history
                (tenant_id,event_id,row_json) VALUES(?,?,?)""",(tenant_id,event_id,encoded))
            stored=conn.execute("""SELECT row_json FROM bot_knowledge_v2_tenant_strategy_history
                WHERE tenant_id=? AND event_id=?""",(tenant_id,event_id)).fetchone()
            if stored is None or stored["row_json"]!=encoded:
                raise HTTPException(status_code=409,detail="同一策略历史ID内容冲突")
        rows=conn.execute("""SELECT seq,event_id,row_json FROM bot_knowledge_v2_tenant_strategy_history
            WHERE tenant_id=? AND seq>? ORDER BY seq LIMIT 21""",(tenant_id,cursor)).fetchall()
        page=rows[:20]
        return {"epoch":epoch,"cursor":int(page[-1]["seq"]) if page else cursor,
            "reset_required":reset_required,"has_more":len(rows)>20,
            "ack_ids":[event_id for event_id,_ in incoming],
            "rows":[json.loads(row["row_json"]) for row in page]}


@router.get("/api/bot-web/knowledge-v2/revision-sync-status")
def web_revision_sync_status(client=Depends(bot_web_console._web_client)):
    from datetime import datetime,timezone,timedelta
    client_id=int(client["id"])
    with _cp.db() as conn:
        conn.execute("BEGIN")
        tenant_id,shop_key=_knowledge_tenant(conn,client_id)
        count,digest,highwater=_revision_digest(conn,tenant_id,shop_key)
        action_counts={}
        for row in conn.execute("""SELECT row_json FROM bot_knowledge_v2_tenant_revision_history
            WHERE tenant_id=?""",(tenant_id,)):
            action=json.loads(row["row_json"]).get("Action","")
            action_counts[action]=action_counts.get(action,0)+1
        rows=conn.execute("""SELECT d.device_id,d.last_seen_at,r.row_count,r.digest,r.verified,r.received_at
            FROM bot_knowledge_v2_tenant_devices d LEFT JOIN bot_knowledge_v2_tenant_revision_receipts r
            ON d.tenant_id=r.tenant_id AND d.device_id=r.device_id
            WHERE d.tenant_id=?""",(tenant_id,)).fetchall()
        source_count=conn.execute("""SELECT COUNT(*) AS n FROM bot_knowledge_v2_tenant_revision_sources
            WHERE tenant_id=?""",(tenant_id,)).fetchone()["n"]
        source_devices=conn.execute("""SELECT COUNT(DISTINCT device_id) AS n FROM bot_knowledge_v2_tenant_revision_sources
            WHERE tenant_id=?""",(tenant_id,)).fetchone()["n"]
        first_reported_count=conn.execute("""SELECT COUNT(*) AS n FROM bot_knowledge_v2_tenant_revision_origins
            WHERE tenant_id=? AND first_reported_by_device_id<>''""",(tenant_id,)).fetchone()["n"]
        first_reported_devices=conn.execute("""SELECT COUNT(DISTINCT first_reported_by_device_id) AS n
            FROM bot_knowledge_v2_tenant_revision_origins WHERE tenant_id=?
              AND first_reported_by_device_id<>''""",(tenant_id,)).fetchone()["n"]
    cutoff=datetime.now(timezone.utc)-timedelta(minutes=5)
    def fresh(value):
        try:
            stamp=datetime.fromisoformat(value)
            return (stamp if stamp.tzinfo else stamp.replace(tzinfo=timezone.utc))>=cutoff
        except (ValueError,TypeError):
            return False
    items=[{"id":r["device_id"],"revision_count":r["row_count"],
        "verified":bool(r["verified"] and r["row_count"]==count and r["digest"]==digest
            and fresh(r["received_at"]) and fresh(r["last_seen_at"])),
        "receipt_at":r["received_at"]} for r in rows]
    verified=sum(1 for item in items if item["verified"])
    return {"server_revision_count":count,"revision_history_digest":digest,
        "revision_highwater":highwater,"revision_action_counts":action_counts,
        "revision_source_receipts":source_count,"revision_source_devices":source_devices,
        "first_reported_revision_count":first_reported_count,"first_reported_device_count":first_reported_devices,
        "verified_devices":verified,"two_device_nonempty_convergence":count>0 and verified>=2,
        "collected_at":datetime.now(timezone.utc).isoformat(),
        "devices":items}


@router.get("/api/bot-web/knowledge-v2/feedback")
def web_feedback(client=Depends(bot_web_console._web_client)):
    client_id = int(client["id"])
    cutoff = _feedback_now_ticks() - 180 * 86400 * _TICKS_PER_SECOND
    with _cp.db() as conn:
        tenant_id,shop_key = _knowledge_tenant(conn,client_id)
        rows = conn.execute("""SELECT knowledge_id,event_type,COUNT(*) AS count,MAX(utc_ticks) AS last_ticks
            FROM bot_knowledge_v2_tenant_feedback WHERE tenant_id=? AND utc_ticks>=?
            GROUP BY knowledge_id,event_type""",(tenant_id,cutoff)).fetchall()
    counts = {}
    for row in rows:
        item=counts.setdefault(row["knowledge_id"],{})
        item[row["event_type"]]=row["count"]
        if row["event_type"]=="sent":
            item["last_used_utc_ticks"]=row["last_ticks"]
    return {"items":counts,"window_days":180}

def _validate_record_policy(value):
    # Missing policy is the legacy/general default. Configured policies must
    # survive sync exactly; reject unknown versions and fields rather than strip.
    if value is None:
        return None
    bool_fields = {"RequireManualReview", "AllowAutoDirectReply", "AllowSemanticMatch",
                   "AllowContextInheritance", "RequireProductMatch", "RequireOrderMatch",
                   "RequireConditions", "RequireImageEvidence"}
    scores = {"MinSemanticScore", "MinConfidence"}
    strings = {"Scope": {"general", ""}, "StrategyScope": {"shop_default", ""},
               "StrategyTargetId": {""}, "ConflictAction": {""}, "RiskLevel": {""}}
    if (not isinstance(value, dict) or type(value.get("Version")) is not int
            or value["Version"] != 1
            or set(value) - (bool_fields | scores | set(strings) | {"Version", "RequiredImageKnowledgeIds"})):
        raise HTTPException(status_code=400, detail="Knowledge V2 知识策略版本或格式无效")
    image_ids = value.get("RequiredImageKnowledgeIds")
    if image_ids is not None and (not isinstance(image_ids, list) or len(image_ids) > 32
            or any(not isinstance(x, str) or not x or x != x.strip() or len(x) > 160 for x in image_ids)):
        raise HTTPException(status_code=400, detail="Knowledge V2 Policy.RequiredImageKnowledgeIds 必须是有效图片知识ID数组")
    for key in bool_fields:
        if value.get(key) is not None and type(value[key]) is not bool:
            raise HTTPException(status_code=400, detail=f"Knowledge V2 Policy.{key} 必须是布尔值")
    for key in scores:
        number = value.get(key)
        if number is not None and (type(number) not in (int, float)
                or not 0 <= number <= 1):
            raise HTTPException(status_code=400, detail=f"Knowledge V2 Policy.{key} 必须在 0 到 1 之间")
    for key, allowed_values in strings.items():
        if value.get(key) is not None and (not isinstance(value[key], str) or value[key] not in allowed_values):
            raise HTTPException(status_code=400, detail=f"Knowledge V2 Policy.{key} 不受支持")
    return value


def _require_policy_preserved(prior, incoming):
    if prior and prior.get("Policy") is not None and (not incoming or incoming.get("Policy") is None):
        raise HTTPException(status_code=409, detail="知识策略不能被无策略的旧客户端覆盖；请升级或显式配置通用策略")


def _validate_records(records):
    if not isinstance(records, list):
        raise HTTPException(status_code=400, detail="records 必须是数组")
    if len(records) > _MAX_RECORDS:
        raise HTTPException(status_code=400, detail="Knowledge V2 记录最多 100000 条")
    encoded=json.dumps(records,ensure_ascii=False,separators=(",",":"))
    if len(encoded.encode("utf-8")) > _MAX_BODY_BYTES:
        raise HTTPException(status_code=413, detail="Knowledge V2 数据超过 64MB")
    allowed={"Id","Type","Title","Intent","Subject","Predicate","Entities","Aliases","Answer","ShortAnswer","Conditions","Exclusions","RequiredContext","ProductIds","EvidenceImageKnowledgeIds","EvidenceImageMessageRefs","EvidenceOrderRefs","Policy","RiskLevel","SourceType","SourceId","Authority","Confidence","UseCount","AcceptedCount","CorrectionCount","WithdrawCount","Enabled","Status","CreatedAt","UpdatedAt","LastVerifiedAt"}
    clean=[]
    seen_ids=set()
    for item in records:
        if not isinstance(item,dict):
            raise HTTPException(status_code=400,detail="Knowledge V2 记录格式无效")
        row={k:v for k,v in item.items() if k in allowed}
        if "Policy" in row:
            policy = _validate_record_policy(row["Policy"])
            if policy is None:
                row.pop("Policy")
        text_fields=("Type","Title","Intent","Subject","Predicate","Answer","ShortAnswer",
            "RiskLevel","SourceType","SourceId","Status","CreatedAt","UpdatedAt","LastVerifiedAt")
        for field in text_fields:
            value=row.get(field)
            if value is not None and not isinstance(value,str):
                raise HTTPException(status_code=400,detail=f"Knowledge V2 {field} 必须是文本")
        list_fields=("Entities","Aliases","Conditions","Exclusions","RequiredContext","ProductIds","EvidenceImageKnowledgeIds","EvidenceImageMessageRefs","EvidenceOrderRefs")
        for field in list_fields:
            value=row.get(field)
            if value is not None and (not isinstance(value,list) or any(not isinstance(x,str) for x in value)):
                raise HTTPException(status_code=400,detail=f"Knowledge V2 {field} 必须是文本数组")
        if "Enabled" in row and row["Enabled"] is not None and not isinstance(row["Enabled"],bool):
            raise HTTPException(status_code=400,detail="Knowledge V2 Enabled 必须是布尔值")
        title=row.get("Title")
        answer=row.get("Answer")
        if not isinstance(title,str) or not title.strip() or not isinstance(answer,str) or not answer.strip():
            raise HTTPException(status_code=400,detail="Knowledge V2 标题和答案必须是非空文本")
        if "Id" in row and row["Id"] is not None:
            record_id=row["Id"]
            if not isinstance(record_id,str) or not record_id.strip() or len(record_id)>160:
                raise HTTPException(status_code=400,detail="Knowledge V2 记录 ID 无效")
            record_id=record_id.strip()
            if record_id in seen_ids:
                raise HTTPException(status_code=400,detail="Knowledge V2 记录 ID 不允许重复")
            seen_ids.add(record_id)
            row["Id"]=record_id
        for field in ("Authority","Confidence"):
            value=row.get(field)
            if value is None:
                continue
            if isinstance(value,bool) or not isinstance(value,(int,float)):
                raise HTTPException(status_code=400,detail=f"Knowledge V2 {field} 必须是 0 到 1 之间的有限数值")
            # Range-check integers before float conversion: a legal JSON integer
            # with hundreds of digits otherwise raises OverflowError (HTTP 500).
            if value<0 or value>1:
                raise HTTPException(status_code=400,detail=f"Knowledge V2 {field} 必须是 0 到 1 之间的有限数值")
            number=float(value)
            if not math.isfinite(number) or number<0 or number>1:
                raise HTTPException(status_code=400,detail=f"Knowledge V2 {field} 必须是 0 到 1 之间的有限数值")
            row[field]=number
        for field in ("UseCount","AcceptedCount","CorrectionCount","WithdrawCount"):
            value=row.get(field)
            if value is None:
                continue
            if isinstance(value,bool) or not isinstance(value,int) or value<0 or value>2147483647:
                raise HTTPException(status_code=400,detail=f"Knowledge V2 {field} 必须是非负整数")
        clean.append(row)
    return clean

def _state(client_id, requested_shop_key=None):
    with _cp.db() as conn:
        tenant_id, _shop_id = _knowledge_tenant(conn, int(client_id), requested_shop_key)
        row=conn.execute(
            "SELECT revision,records_json,updated_at,updated_by FROM bot_knowledge_v2_tenant_state WHERE tenant_id=?",
            (tenant_id,),
        ).fetchone()
    if not row:
        return {"revision":0,"records":[],"updated_at":"","updated_by":""}
    return {"revision":int(row["revision"] or 0),"records":json.loads(row["records_json"] or "[]"),"updated_at":row["updated_at"] or "","updated_by":row["updated_by"] or ""}


def _save(client_id, records, updated_by, expected_revision=None, raise_on_conflict=False, requested_shop_key=None):
    records=_validate_records(records)
    if any(not row.get("Id") for row in records):
        raise HTTPException(status_code=400,detail="Knowledge V2 每条记录必须具有稳定ID")
    encoded=json.dumps(records,ensure_ascii=False,separators=(",",":"),sort_keys=True)
    now=_cp.iso_now()
    with _cp.db() as conn:
        # Serialize tenant-scoped read/compare/write. Different client tokens for
        # one ShopKey must compete on the same revision CAS.
        conn.execute("BEGIN IMMEDIATE")
        tenant_id, _shop_id = _knowledge_tenant(conn, int(client_id), requested_shop_key)
        row=conn.execute(
            "SELECT revision,records_json,updated_at,updated_by FROM bot_knowledge_v2_tenant_state WHERE tenant_id=?",
            (tenant_id,),
        ).fetchone()
        if not row:
            current={"revision":0,"records":[],"updated_at":"","updated_by":""}
        else:
            current={
                "revision":int(row["revision"] or 0),
                "records":json.loads(row["records_json"] or "[]"),
                "updated_at":row["updated_at"] or "",
                "updated_by":row["updated_by"] or ""
            }
        if expected_revision is not None and current["revision"] != expected_revision:
            if raise_on_conflict:
                raise HTTPException(
                    status_code=409,
                    detail={
                        "code": "revision_conflict",
                        "message": "Knowledge V2 云端版本已被同店铺另一设备修改，请刷新后重试",
                        "current_revision": current["revision"],
                    },
                )
            return current
        if updated_by == "web":
            # Older Web clients omitted deleted rows. Materialize the same durable
            # tombstone as Windows instead of permitting physical removal.
            by_id={x["Id"]:x for x in records}
            for old in current["records"]:
                incoming=by_id.get(old["Id"])
                if _deleted(old):
                    if incoming is not None and not _deleted(incoming):
                        raise HTTPException(status_code=409,detail="已删除的知识ID不能复活")
                    by_id[old["Id"]]=old
                elif incoming is None:
                    by_id[old["Id"]]=dict(old,Enabled=False,Status="deleted",UpdatedAt=now)
            records=_validate_records(list(by_id.values()))
            encoded=json.dumps(records,ensure_ascii=False,separators=(",",":"),sort_keys=True)
        incoming_by_id = {item["Id"]: item for item in records}
        for prior in current["records"]:
            _require_policy_preserved(prior, incoming_by_id.get(prior["Id"]))
        current_encoded=json.dumps(current["records"],ensure_ascii=False,separators=(",",":"),sort_keys=True)
        if encoded==current_encoded:
            return current
        revision=current["revision"]+1
        current_digest = hashlib.sha256(
            (row["records_json"] if row else "[]").encode("utf-8")
        ).hexdigest()
        target_digest = hashlib.sha256(encoded.encode("utf-8")).hexdigest()
        if updated_by=="web":
            conn.execute("""INSERT OR IGNORE INTO bot_knowledge_v2_tenant_backups(tenant_id,revision,records_json,created_at,reason)
                VALUES(?,?,?,?,?)""",(tenant_id,current["revision"],current_encoded,now,"before_web_write"))
            conn.execute("""DELETE FROM bot_knowledge_v2_tenant_backups WHERE tenant_id=? AND id NOT IN
                (SELECT id FROM bot_knowledge_v2_tenant_backups WHERE tenant_id=? ORDER BY id DESC LIMIT 30)""",(tenant_id,tenant_id))
        conn.execute("""INSERT INTO bot_knowledge_v2_tenant_state(tenant_id,revision,records_json,updated_at,updated_by,digest)
          VALUES(?,?,?,?,?,?) ON CONFLICT(tenant_id) DO UPDATE SET revision=excluded.revision,records_json=excluded.records_json,updated_at=excluded.updated_at,updated_by=excluded.updated_by,digest=excluded.digest""",
          (tenant_id,revision,encoded,now,updated_by,target_digest))
        _store_paged_delta(conn,tenant_id,current["revision"],current_digest,
            current["records"],records,target_digest)
        return {"revision":revision,"records":records,"updated_at":now,"updated_by":updated_by}

@router.get("/api/bot-web/knowledge-v2")
def web_get(client=Depends(bot_web_console._web_client)):
    return _state(int(client["id"]))

@router.get("/api/bot-web/knowledge-v2/manifest")
def web_v2_manifest(client=Depends(bot_web_console._web_client)):
    with _cp.db() as conn:
        tenant_id, _shop_key = _knowledge_tenant(conn, int(client["id"]))
        row = conn.execute(
            """SELECT revision,json_type(records_json) AS kind,
                      json_array_length(records_json) AS record_count,updated_at,updated_by
               FROM bot_knowledge_v2_tenant_state WHERE tenant_id=?""",
            (tenant_id,)
        ).fetchone()
    if not row:
        return {"revision": 0, "record_count": 0, "updated_at": "", "updated_by": ""}
    if row["kind"] != "array" or row["record_count"] is None:
        raise HTTPException(status_code=500, detail="Knowledge V2 云端快照格式无效")
    return {
        "revision": int(row["revision"] or 0),
        "record_count": int(row["record_count"]),
        "updated_at": row["updated_at"] or "",
        "updated_by": row["updated_by"] or "",
    }


@router.get("/api/bot-web/knowledge-v2/page")
def web_get_page(offset: int = 0, limit: int = _WEB_PAGE_RECORDS,
                 expected_revision: int | None = None, q: str = "",
                 client=Depends(bot_web_console._web_client)):
    if offset < 0 or limit < 1:
        raise HTTPException(status_code=400, detail="Knowledge V2 分页参数无效")
    limit = min(_WEB_PAGE_RECORDS, limit)
    q = str(q or "").strip()
    if len(q) > 200:
        raise HTTPException(status_code=400, detail="Knowledge V2 搜索词最多 200 个字符")
    client_id = int(client["id"])
    with _cp.db() as conn:
        conn.execute("BEGIN")
        tenant_id, _shop_key = _knowledge_tenant(conn, client_id)
        row = conn.execute(
            """SELECT revision,json_type(records_json) AS kind,
                      json_array_length(records_json) AS record_count,updated_at,updated_by
               FROM bot_knowledge_v2_tenant_state WHERE tenant_id=?""",
            (tenant_id,)
        ).fetchone()
        if not row:
            return {"revision": 0, "records": [], "offset": offset, "next_offset": offset,
                    "total_count": 0, "has_more": False, "query": q, "updated_at": "", "updated_by": ""}
        revision = int(row["revision"] or 0)
        if row["kind"] != "array" or row["record_count"] is None:
            raise HTTPException(status_code=500, detail="Knowledge V2 云端快照格式无效")
        if expected_revision is not None and revision != expected_revision:
            raise HTTPException(status_code=409, detail={
                "code": "revision_conflict",
                "message": "Knowledge V2 云端版本在分页读取期间发生变化，请重新加载",
                "current_revision": revision,
            })
        total_count = _paged_state_count(conn, tenant_id, q) if q else int(row["record_count"])
        if offset > total_count:
            raise HTTPException(status_code=400, detail="Knowledge V2 分页位置超出记录范围")
        records = _paged_state_page(conn, tenant_id, offset, limit, q)
        next_offset = offset + len(records)
        if offset < total_count and next_offset <= offset:
            raise HTTPException(status_code=500, detail="Knowledge V2 分页快照提前结束")
        return {
            "revision": revision,
            "records": records,
            "offset": offset,
            "next_offset": next_offset,
            "total_count": total_count,
            "has_more": next_offset < total_count,
            "query": q,
            "updated_at": row["updated_at"] or "",
            "updated_by": row["updated_by"] or "",
        }

@router.put("/api/bot-web/knowledge-v2")
def web_put(payload: KnowledgeV2WebInput, client=Depends(bot_web_console._web_client),
            response_mode: str = "full"):
    if response_mode not in {"full", "summary"}:
        raise HTTPException(status_code=400, detail="Knowledge V2 响应模式无效")
    result = _save(
        int(client["id"]),
        payload.records,
        "web",
        expected_revision=payload.expected_revision,
        raise_on_conflict=True,
    )
    if response_mode == "summary":
        return {
            "revision": result["revision"],
            "updated_at": result["updated_at"],
            "updated_by": result["updated_by"],
            "record_count": len(result["records"]),
        }
    return result

def _package_records(package):
    if type(package.get("SchemaVersion")) is not int or package["SchemaVersion"]!=2 or not isinstance(package.get("Records"),list):
        raise HTTPException(status_code=400,detail="请选择 SchemaVersion=2 的结构化知识包")
    if package.get("Settings") is not None or package.get("FeedbackEvents"):
        raise HTTPException(status_code=400,detail="含检索设置或私人反馈的完整包请在原店铺Windows恢复")
    rows=_validate_records(package["Records"])
    if any(not row.get("Id") for row in rows):
        raise HTTPException(status_code=400,detail="知识包记录缺少稳定ID")
    return rows

def _deleted(row):
    return row.get("Enabled") is False and str(row.get("Status") or "").strip().lower()=="deleted"

def _merge_web_package(current, incoming, mode):
    old={r["Id"]:r for r in current}
    if mode=="replace":
        # The ordinary web CAS writer adds missing tombstones; an older backup
        # cannot resurrect an explicitly deleted ID.
        return [old[r["Id"]] if r["Id"] in old and _deleted(old[r["Id"]]) else r for r in incoming]
    result=dict(old)
    metadata={"CreatedAt","UpdatedAt","LastVerifiedAt","UseCount","AcceptedCount","CorrectionCount","WithdrawCount"}
    def content(r):
        return {k:v for k,v in r.items() if k not in metadata}
    for r in incoming:
        rid=r["Id"]
        if rid not in result:
            result[rid]=r
        elif mode=="merge" and not _deleted(result[rid]) and content(result[rid])!=content(r):
            # Preserve an incoming explicit deletion instead of making it an active conflict.
            if _deleted(r):
                result[rid]=r
                continue
            digest=hashlib.sha256(json.dumps(content(r),sort_keys=True,ensure_ascii=False,separators=(",",":")).encode("utf-8")).hexdigest()[:24]
            cid="web-conflict-"+digest
            result.setdefault(cid,dict(r,Id=cid,SourceType="cloud_sync_conflict_candidate",SourceId=rid,Enabled=False,Status="candidate"))
    return list(result.values())


def _table_exists(conn, table_name):
    return conn.execute(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name=? LIMIT 1",
        (str(table_name),),
    ).fetchone() is not None


def _tenant_id_for_shop_id(conn, shop_id):
    shop_id = str(shop_id or "").strip()
    if not shop_id:
        raise HTTPException(status_code=409, detail="客户端尚未绑定有效 ShopId")
    row = conn.execute(
        "SELECT tenant_id FROM bot_knowledge_v2_tenants WHERE shop_key=?", (shop_id,)
    ).fetchone()
    if row:
        tenant_id = int(row["tenant_id"])
        if _has_legacy_shop_data(conn, shop_id):
            _migrate_legacy_shop_data(conn, tenant_id, shop_id)
        if _table_exists(conn, "bot_client_shop_binding"):
            for binding in conn.execute(
                "SELECT client_id FROM bot_client_shop_binding WHERE shop_key=?", (shop_id,)
            ).fetchall():
                conn.execute(
                    """INSERT OR IGNORE INTO bot_knowledge_v2_tenant_clients
                       (tenant_id,client_id,bound_at) VALUES(?,?,?)""",
                    (tenant_id, int(binding["client_id"]), _cp.iso_now()),
                )
        return tenant_id
    now = _cp.iso_now()
    conn.execute(
        "INSERT INTO bot_knowledge_v2_tenants(shop_key,created_at,updated_at) VALUES(?,?,?)",
        (shop_id, now, now),
    )
    tenant_id = int(conn.execute("SELECT last_insert_rowid()").fetchone()[0])
    _migrate_legacy_shop_data(conn, tenant_id, shop_id)
    if _table_exists(conn, "bot_client_shop_binding"):
        for binding in conn.execute(
            "SELECT client_id FROM bot_client_shop_binding WHERE shop_key=?", (shop_id,)
        ).fetchall():
            conn.execute(
                """INSERT OR IGNORE INTO bot_knowledge_v2_tenant_clients
                   (tenant_id,client_id,bound_at) VALUES(?,?,?)""",
                (tenant_id, int(binding["client_id"]), _cp.iso_now()),
            )
    return tenant_id


def _tenant_id_for_shop(conn, shop_key):
    """Legacy storage-oriented helper alias; its argument is a canonical ShopId."""
    return _tenant_id_for_shop_id(conn, shop_key)


def _knowledge_tenant(conn, client_id, requested_shop_key=None):
    shop_id = _feedback_shop_id_binding(conn, client_id, requested_shop_key)
    tenant_id = _tenant_id_for_shop_id(conn, shop_id)
    conn.execute(
        """INSERT OR IGNORE INTO bot_knowledge_v2_tenant_clients(tenant_id,client_id,bound_at)
           VALUES(?,?,?)""",
        (tenant_id, int(client_id), _cp.iso_now()),
    )
    return tenant_id, shop_id


def _tenant_client_ids(conn, tenant_id):
    return sorted({
        int(row["client_id"])
        for row in conn.execute(
            "SELECT client_id FROM bot_knowledge_v2_tenant_clients WHERE tenant_id=?",
            (int(tenant_id),),
        ).fetchall()
    })


def _merge_legacy_knowledge_records(state_rows):
    merged = []
    versions = {}
    for state in state_rows:
        try:
            rows = _validate_records(json.loads(state["records_json"] or "[]"))
        except Exception as exc:
            raise RuntimeError(
                "Knowledge V2 ShopKey migration found an invalid legacy snapshot for client "
                + str(state["client_id"])
            ) from exc
        if any(not row.get("Id") for row in rows):
            raise RuntimeError("Knowledge V2 ShopKey migration found a legacy record without a stable ID")
        for row in rows:
            versions.setdefault(row["Id"], []).append(row)
        merged = rows if not merged else _merge_web_package(merged, rows, "merge")

    # Merge monotonic counters and timestamps when the semantic content is identical.
    by_id = {row["Id"]: row for row in merged}
    metadata = {"CreatedAt", "UpdatedAt", "LastVerifiedAt", "UseCount",
                "AcceptedCount", "CorrectionCount", "WithdrawCount"}
    for record_id, rows in versions.items():
        if record_id not in by_id:
            continue
        signatures = [
            json.dumps({k: v for k, v in row.items() if k not in metadata},
                       ensure_ascii=False, sort_keys=True, separators=(",", ":"))
            for row in rows
        ]
        if len(set(signatures)) != 1:
            continue
        target = dict(by_id[record_id])
        for field in ("UseCount", "AcceptedCount", "CorrectionCount", "WithdrawCount"):
            values = [row.get(field, 0) or 0 for row in rows]
            target[field] = max(values)
        for field in ("CreatedAt", "UpdatedAt", "LastVerifiedAt"):
            values = [row.get(field) for row in rows if row.get(field)]
            if values:
                target[field] = max(values)
        by_id[record_id] = target
    return _validate_records(list(by_id.values()))


def _migrate_legacy_shop_data(conn, tenant_id, shop_key):
    bindings = conn.execute(
        "SELECT client_id FROM bot_client_shop_binding WHERE shop_key=? ORDER BY client_id",
        (shop_key,),
    ).fetchall()
    client_ids = sorted({int(row["client_id"]) for row in bindings})
    if not client_ids:
        return
    placeholders = ",".join("?" for _ in client_ids)
    now = _cp.iso_now()

    # Preserve each source snapshot before merging. The archive is intentionally
    # keyed by ShopKey and survives token rebinds/deletions.
    legacy_state_rows = conn.execute(
        f"""SELECT client_id,revision,records_json,updated_at,updated_by,digest
            FROM bot_knowledge_v2_state WHERE client_id IN ({placeholders})
            ORDER BY client_id""",
        tuple(client_ids),
    ).fetchall()
    tenant_state_row = conn.execute(
        """SELECT revision,records_json,updated_at,updated_by,digest
           FROM bot_knowledge_v2_tenant_state WHERE tenant_id=?""",
        (tenant_id,),
    ).fetchone()
    state_sources = ([{
        "client_id": 0,
        "revision": tenant_state_row["revision"],
        "records_json": tenant_state_row["records_json"],
        "updated_at": tenant_state_row["updated_at"],
        "updated_by": tenant_state_row["updated_by"],
        "digest": tenant_state_row["digest"],
    }] if tenant_state_row else []) + list(legacy_state_rows)
    if legacy_state_rows:
        for row in legacy_state_rows:
            raw = row["records_json"] or "[]"
            digest = row["digest"] or hashlib.sha256(raw.encode("utf-8")).hexdigest()
            conn.execute(
                """INSERT OR IGNORE INTO bot_knowledge_v2_tenant_migration_archive
                   (shop_key,client_id,revision,records_json,digest,archived_at)
                   VALUES(?,?,?,?,?,?)""",
                (shop_key, int(row["client_id"]), int(row["revision"] or 0), raw, digest, now),
            )
    if state_sources:
        merged_records = _merge_legacy_knowledge_records(state_sources)
        encoded = json.dumps(
            merged_records, ensure_ascii=False, separators=(",", ":"), sort_keys=True
        )
        max_revision = max(int(row["revision"] or 0) for row in state_sources)
        source_digests = {
            hashlib.sha256((row["records_json"] or "[]").encode("utf-8")).hexdigest()
            for row in state_sources
        }
        tenant_changed = bool(legacy_state_rows and (
            not tenant_state_row
            or encoded != json.dumps(json.loads(tenant_state_row["records_json"] or "[]"),
                                     ensure_ascii=False, separators=(",", ":"), sort_keys=True)
        ))
        revision = max_revision + (1 if tenant_changed or (
            len(legacy_state_rows) > 1 and len(source_digests) > 1
        ) else 0)
        updated_at = now if legacy_state_rows else (tenant_state_row["updated_at"] or now)
        updated_by = "shopkey-migration" if legacy_state_rows else (tenant_state_row["updated_by"] or "migration")
        digest = hashlib.sha256(encoded.encode("utf-8")).hexdigest()
        conn.execute(
            """INSERT OR REPLACE INTO bot_knowledge_v2_tenant_state
               (tenant_id,revision,records_json,updated_at,updated_by,digest)
               VALUES(?,?,?,?,?,?)""",
            (tenant_id, revision, encoded, updated_at, updated_by, digest),
        )

    # Backups are retained under the tenant, with collision-free revisions.
    backup_rows = conn.execute(
        f"""SELECT client_id,revision,records_json,created_at,reason
            FROM bot_knowledge_v2_backups WHERE client_id IN ({placeholders})
            ORDER BY created_at,id""",
        tuple(client_ids),
    ).fetchall()
    for row in backup_rows:
        source_revision = int(row["revision"] or 0)
        revision = source_revision
        existing = conn.execute(
            "SELECT records_json FROM bot_knowledge_v2_tenant_backups WHERE tenant_id=? AND revision=?",
            (tenant_id, revision),
        ).fetchone()
        if existing and (existing["records_json"] or "") != (row["records_json"] or ""):
            revision = int(conn.execute(
                "SELECT COALESCE(MAX(revision),0)+1 FROM bot_knowledge_v2_tenant_backups WHERE tenant_id=?",
                (tenant_id,),
            ).fetchone()[0])
        conn.execute(
            """INSERT OR IGNORE INTO bot_knowledge_v2_tenant_backups
               (tenant_id,revision,records_json,created_at,reason) VALUES(?,?,?,?,?)""",
            (tenant_id, revision, row["records_json"], row["created_at"] or now,
             "tenant migration from client " + str(row["client_id"])
             + " revision " + str(source_revision) + ": " + str(row["reason"] or "")),
        )

    # Device identity is shared at tenant scope, while command delivery remains
    # tied to the token that registered the physical device.
    if _table_exists(conn, "bot_knowledge_v2_devices"):
        for row in conn.execute(
            f"""SELECT client_id,device_id,last_seen_at FROM bot_knowledge_v2_devices
                WHERE shop_key=? AND client_id IN ({placeholders})""",
            (shop_key, *client_ids),
        ).fetchall():
            conn.execute(
                """INSERT INTO bot_knowledge_v2_tenant_devices
                   (tenant_id,device_id,registered_client_id,last_seen_at) VALUES(?,?,?,?)
                   ON CONFLICT(tenant_id,device_id) DO UPDATE SET
                     registered_client_id=CASE
                       WHEN excluded.last_seen_at >= bot_knowledge_v2_tenant_devices.last_seen_at
                       THEN excluded.registered_client_id
                       ELSE bot_knowledge_v2_tenant_devices.registered_client_id END,
                     last_seen_at=MAX(bot_knowledge_v2_tenant_devices.last_seen_at,excluded.last_seen_at)""",
                (tenant_id, row["device_id"], int(row["client_id"]), row["last_seen_at"] or now),
            )

    if _table_exists(conn, "bot_knowledge_v2_feedback_receipts"):
        for row in conn.execute(
            f"""SELECT device_id,event_count,event_digest,cursor,verified,received_at
                FROM bot_knowledge_v2_feedback_receipts
                WHERE shop_key=? AND client_id IN ({placeholders})""",
            (shop_key, *client_ids),
        ).fetchall():
            conn.execute(
                """INSERT INTO bot_knowledge_v2_tenant_feedback_receipts
                   (tenant_id,device_id,event_count,event_digest,cursor,verified,received_at)
                   VALUES(?,?,?,?,?,?,?)
                   ON CONFLICT(tenant_id,device_id) DO UPDATE SET
                     event_count=CASE WHEN excluded.received_at >= bot_knowledge_v2_tenant_feedback_receipts.received_at THEN excluded.event_count ELSE bot_knowledge_v2_tenant_feedback_receipts.event_count END,
                     event_digest=CASE WHEN excluded.received_at >= bot_knowledge_v2_tenant_feedback_receipts.received_at THEN excluded.event_digest ELSE bot_knowledge_v2_tenant_feedback_receipts.event_digest END,
                     cursor=CASE WHEN excluded.received_at >= bot_knowledge_v2_tenant_feedback_receipts.received_at THEN excluded.cursor ELSE bot_knowledge_v2_tenant_feedback_receipts.cursor END,
                     verified=CASE WHEN excluded.received_at >= bot_knowledge_v2_tenant_feedback_receipts.received_at THEN excluded.verified ELSE bot_knowledge_v2_tenant_feedback_receipts.verified END,
                     received_at=MAX(bot_knowledge_v2_tenant_feedback_receipts.received_at,excluded.received_at)""",
                (tenant_id, row["device_id"], row["event_count"], row["event_digest"],
                 row["cursor"], row["verified"], row["received_at"] or now),
            )

    if _table_exists(conn, "bot_knowledge_v2_feedback"):
        for row in conn.execute(
            f"""SELECT event_id,knowledge_id,event_type,utc_ticks FROM bot_knowledge_v2_feedback
                WHERE shop_key=? AND client_id IN ({placeholders}) ORDER BY seq""",
            (shop_key, *client_ids),
        ).fetchall():
            existing = conn.execute(
                """SELECT knowledge_id,event_type,utc_ticks FROM bot_knowledge_v2_tenant_feedback
                   WHERE tenant_id=? AND event_id=?""",
                (tenant_id, row["event_id"]),
            ).fetchone()
            value = (row["knowledge_id"], row["event_type"], int(row["utc_ticks"] or 0))
            if existing and (existing["knowledge_id"], existing["event_type"], int(existing["utc_ticks"] or 0)) != value:
                raise RuntimeError("conflicting Knowledge V2 feedback event during ShopKey migration")
            conn.execute(
                """INSERT OR IGNORE INTO bot_knowledge_v2_tenant_feedback
                   (tenant_id,event_id,knowledge_id,event_type,utc_ticks) VALUES(?,?,?,?,?)""",
                (tenant_id, row["event_id"], *value),
            )

    if _table_exists(conn, "bot_knowledge_v2_revision_history"):
        for row in conn.execute(
            f"""SELECT revision_id,row_json FROM bot_knowledge_v2_revision_history
                WHERE shop_key=? AND client_id IN ({placeholders}) ORDER BY seq""",
            (shop_key, *client_ids),
        ).fetchall():
            existing = conn.execute(
                """SELECT row_json FROM bot_knowledge_v2_tenant_revision_history
                   WHERE tenant_id=? AND revision_id=?""",
                (tenant_id, row["revision_id"]),
            ).fetchone()
            if existing and (existing["row_json"] or "") != (row["row_json"] or ""):
                raise RuntimeError("conflicting Knowledge V2 revision ID during ShopKey migration")
            conn.execute(
                """INSERT OR IGNORE INTO bot_knowledge_v2_tenant_revision_history
                   (tenant_id,revision_id,row_json) VALUES(?,?,?)""",
                (tenant_id, row["revision_id"], row["row_json"]),
            )

    if _table_exists(conn, "bot_knowledge_v2_revision_receipts"):
        for row in conn.execute(
            f"""SELECT device_id,row_count,digest,verified,received_at
                FROM bot_knowledge_v2_revision_receipts
                WHERE shop_key=? AND client_id IN ({placeholders})""",
            (shop_key, *client_ids),
        ).fetchall():
            conn.execute(
                """INSERT INTO bot_knowledge_v2_tenant_revision_receipts
                   (tenant_id,device_id,row_count,digest,verified,received_at) VALUES(?,?,?,?,?,?)
                   ON CONFLICT(tenant_id,device_id) DO UPDATE SET
                     row_count=CASE WHEN excluded.received_at >= bot_knowledge_v2_tenant_revision_receipts.received_at THEN excluded.row_count ELSE bot_knowledge_v2_tenant_revision_receipts.row_count END,
                     digest=CASE WHEN excluded.received_at >= bot_knowledge_v2_tenant_revision_receipts.received_at THEN excluded.digest ELSE bot_knowledge_v2_tenant_revision_receipts.digest END,
                     verified=CASE WHEN excluded.received_at >= bot_knowledge_v2_tenant_revision_receipts.received_at THEN excluded.verified ELSE bot_knowledge_v2_tenant_revision_receipts.verified END,
                     received_at=MAX(bot_knowledge_v2_tenant_revision_receipts.received_at,excluded.received_at)""",
                (tenant_id, row["device_id"], row["row_count"], row["digest"],
                 row["verified"], row["received_at"] or now),
            )

    if _table_exists(conn, "bot_knowledge_v2_revision_sources"):
        for row in conn.execute(
            f"""SELECT revision_id,device_id,seen_at FROM bot_knowledge_v2_revision_sources
                WHERE shop_key=? AND client_id IN ({placeholders})""",
            (shop_key, *client_ids),
        ).fetchall():
            conn.execute(
                """INSERT OR IGNORE INTO bot_knowledge_v2_tenant_revision_sources
                   (tenant_id,revision_id,device_id,seen_at) VALUES(?,?,?,?)""",
                (tenant_id, row["revision_id"], row["device_id"], row["seen_at"] or now),
            )

    if _table_exists(conn, "bot_knowledge_v2_revision_origins"):
        for row in conn.execute(
            f"""SELECT revision_id,first_reported_by_device_id,first_reported_at,row_digest
                FROM bot_knowledge_v2_revision_origins
                WHERE shop_key=? AND client_id IN ({placeholders})""",
            (shop_key, *client_ids),
        ).fetchall():
            existing = conn.execute(
                """SELECT first_reported_by_device_id,first_reported_at,row_digest
                   FROM bot_knowledge_v2_tenant_revision_origins
                   WHERE tenant_id=? AND revision_id=?""",
                (tenant_id, row["revision_id"]),
            ).fetchone()
            incoming_digest = row["row_digest"] or ""
            incoming_device = row["first_reported_by_device_id"] or ""
            incoming_time = row["first_reported_at"] or now
            if existing and existing["row_digest"] and incoming_digest and existing["row_digest"] != incoming_digest:
                raise RuntimeError("conflicting Knowledge V2 revision origin during ShopKey migration")
            if existing:
                existing_device = existing["first_reported_by_device_id"] or ""
                existing_time = existing["first_reported_at"] or now
                if incoming_device and (not existing_device or incoming_time < existing_time):
                    conn.execute("""UPDATE bot_knowledge_v2_tenant_revision_origins
                        SET first_reported_by_device_id=?,first_reported_at=?,
                            row_digest=CASE WHEN row_digest='' THEN ? ELSE row_digest END
                        WHERE tenant_id=? AND revision_id=?""",
                        (incoming_device,incoming_time,incoming_digest,tenant_id,row["revision_id"]))
                elif not existing["row_digest"] and incoming_digest:
                    conn.execute("""UPDATE bot_knowledge_v2_tenant_revision_origins SET row_digest=?
                        WHERE tenant_id=? AND revision_id=?""",
                        (incoming_digest,tenant_id,row["revision_id"]))
            else:
                conn.execute(
                    """INSERT INTO bot_knowledge_v2_tenant_revision_origins
                       (tenant_id,revision_id,first_reported_by_device_id,first_reported_at,row_digest)
                       VALUES(?,?,?,?,?)""",
                    (tenant_id, row["revision_id"], incoming_device, incoming_time, incoming_digest),
                )

    # A tenant migration invalidates client-specific deltas. Every device will
    # negotiate the single authoritative tenant revision and fetch a full page
    # snapshot when its prior token-local baseline cannot be proven.
    conn.execute(
        f"DELETE FROM bot_knowledge_v2_delta WHERE client_id IN ({placeholders})",
        tuple(client_ids),
    )
    conn.execute("DELETE FROM bot_knowledge_v2_tenant_delta WHERE tenant_id=?", (tenant_id,))
    conn.execute(
        f"DELETE FROM bot_knowledge_v2_state WHERE client_id IN ({placeholders})",
        tuple(client_ids),
    )
    conn.execute(
        f"DELETE FROM bot_knowledge_v2_backups WHERE client_id IN ({placeholders})",
        tuple(client_ids),
    )
    for table in (
        "bot_knowledge_v2_devices", "bot_knowledge_v2_feedback_receipts",
        "bot_knowledge_v2_feedback", "bot_knowledge_v2_revision_history",
        "bot_knowledge_v2_revision_receipts", "bot_knowledge_v2_revision_sources",
        "bot_knowledge_v2_revision_origins",
    ):
        if _table_exists(conn, table):
            conn.execute(
                f"DELETE FROM {table} WHERE shop_key=? AND client_id IN ({placeholders})",
                (shop_key, *client_ids),
            )


def _has_legacy_shop_data(conn, shop_key):
    if not _table_exists(conn, "bot_client_shop_binding"):
        return False
    bindings = conn.execute(
        "SELECT client_id FROM bot_client_shop_binding WHERE shop_key=?", (shop_key,)
    ).fetchall()
    client_ids = sorted({int(row["client_id"]) for row in bindings})
    if not client_ids:
        return False
    placeholders = ",".join("?" for _ in client_ids)
    checks = [
        ("bot_knowledge_v2_state", f"SELECT 1 FROM bot_knowledge_v2_state WHERE client_id IN ({placeholders}) LIMIT 1", tuple(client_ids)),
        ("bot_knowledge_v2_delta", f"SELECT 1 FROM bot_knowledge_v2_delta WHERE client_id IN ({placeholders}) LIMIT 1", tuple(client_ids)),
        ("bot_knowledge_v2_backups", f"SELECT 1 FROM bot_knowledge_v2_backups WHERE client_id IN ({placeholders}) LIMIT 1", tuple(client_ids)),
    ]
    for table in (
        "bot_knowledge_v2_devices", "bot_knowledge_v2_feedback_receipts",
        "bot_knowledge_v2_feedback", "bot_knowledge_v2_revision_history",
        "bot_knowledge_v2_revision_receipts", "bot_knowledge_v2_revision_sources",
        "bot_knowledge_v2_revision_origins",
    ):
        if _table_exists(conn, table):
            checks.append((table,
                f"SELECT 1 FROM {table} WHERE shop_key=? AND client_id IN ({placeholders}) LIMIT 1",
                (shop_key, *client_ids)))
    for table, query, args in checks:
        if _table_exists(conn, table) and conn.execute(query, args).fetchone():
            return True
    return False


def _migrate_legacy_shop_tenants(conn):
    if not _table_exists(conn, "bot_client_shop_binding"):
        return
    rows = conn.execute(
        "SELECT DISTINCT shop_key FROM bot_client_shop_binding WHERE shop_key IS NOT NULL AND shop_key<>''"
    ).fetchall()
    for row in rows:
        shop_key = str(row["shop_key"] or "").strip()
        if not shop_key:
            continue
        tenant = conn.execute(
            "SELECT tenant_id FROM bot_knowledge_v2_tenants WHERE shop_key=?", (shop_key,)
        ).fetchone()
        if tenant:
            tenant_id = int(tenant["tenant_id"])
            if _has_legacy_shop_data(conn, shop_key):
                _migrate_legacy_shop_data(conn, tenant_id, shop_key)
            bindings = conn.execute(
                "SELECT client_id FROM bot_client_shop_binding WHERE shop_key=?", (shop_key,)
            ).fetchall()
            for binding in bindings:
                conn.execute(
                    """INSERT OR IGNORE INTO bot_knowledge_v2_tenant_clients
                       (tenant_id,client_id,bound_at) VALUES(?,?,?)""",
                    (tenant_id, int(binding["client_id"]), _cp.iso_now()),
                )
            continue
        now = _cp.iso_now()
        conn.execute(
            "INSERT INTO bot_knowledge_v2_tenants(shop_key,created_at,updated_at) VALUES(?,?,?)",
            (shop_key, now, now),
        )
        tenant_id = int(conn.execute("SELECT last_insert_rowid()").fetchone()[0])
        _migrate_legacy_shop_data(conn, tenant_id, shop_key)
        bindings = conn.execute(
            "SELECT client_id FROM bot_client_shop_binding WHERE shop_key=?", (shop_key,)
        ).fetchall()
        for binding in bindings:
            conn.execute(
                """INSERT OR IGNORE INTO bot_knowledge_v2_tenant_clients
                   (tenant_id,client_id,bound_at) VALUES(?,?,?)""",
                (tenant_id, int(binding["client_id"]), now),
            )


@router.get("/api/bot-web/knowledge-v2/export")
def web_v2_export(client=Depends(bot_web_console._web_client)):
    state=_state(int(client["id"]))
    return {"SchemaVersion":2,"ExportedAt":_cp.iso_now(),"Records":state["records"],"Settings":None,"FeedbackEvents":None}

@router.post("/api/bot-web/knowledge-v2/import")
def web_v2_import(payload: KnowledgeV2PackageInput,client=Depends(bot_web_console._web_client)):
    if payload.mode not in ("replace","merge","append") or (payload.mode=="replace" and not payload.replace_confirmed):
        raise HTTPException(status_code=400,detail="导入模式无效或未确认替换")
    rows=_package_records(payload.package)
    client_id=int(client["id"])
    current=_state(client_id)
    merged=_merge_web_package(current["records"],rows,payload.mode)
    return _save(client_id,merged,"web",expected_revision=payload.expected_revision,raise_on_conflict=True)

@router.get("/api/bot-web/knowledge-v2/backups")
def web_v2_backups(limit:int=30,client=Depends(bot_web_console._web_client)):
    with _cp.db() as conn:
        tenant_id, _shop_key = _knowledge_tenant(conn, int(client["id"]))
        rows=conn.execute("""SELECT id,revision,created_at,reason,length(CAST(records_json AS BLOB)) AS bytes
            FROM bot_knowledge_v2_tenant_backups WHERE tenant_id=? ORDER BY id DESC LIMIT ?""",
            (tenant_id,max(1,min(30,limit)))).fetchall()
    return {"backups":[dict(row) for row in rows]}

@router.post("/api/bot-web/knowledge-v2/backups/{backup_id}/restore")
def web_v2_restore(backup_id:int,payload:KnowledgeV2RestoreInput,client=Depends(bot_web_console._web_client)):
    if not payload.restore_confirmed:
        raise HTTPException(status_code=400,detail="必须明确确认恢复")
    client_id=int(client["id"])
    with _cp.db() as conn:
        tenant_id, _shop_key = _knowledge_tenant(conn, client_id)
        row=conn.execute("SELECT revision,records_json FROM bot_knowledge_v2_tenant_backups WHERE id=? AND tenant_id=?",(backup_id,tenant_id)).fetchone()
    if not row:
        raise HTTPException(status_code=404,detail="本店知识备份不存在")
    current=_state(client_id)
    merged=_merge_web_package(current["records"],json.loads(row["records_json"]),"replace")
    result=_save(client_id,merged,"web",expected_revision=payload.expected_revision,raise_on_conflict=True)
    return dict(result,restored_from_revision=row["revision"])

def _store_paged_delta_rows(conn,client_id,base_revision,base_digest,changes,target_digest):
    # The paged commit already owns the authoritative ID map. Persist only the
    # bounded changed-row list; do not clone a second 50k-100k key dictionary.
    conn.execute("DELETE FROM bot_knowledge_v2_tenant_delta WHERE tenant_id=?",(client_id,))
    if changes is None or len(changes)>4096:
        return
    encoded=json.dumps(changes,ensure_ascii=False,separators=(",",":"),sort_keys=True)
    if len(encoded.encode("utf-8"))>4*1024*1024:
        return
    conn.execute("INSERT INTO bot_knowledge_v2_tenant_delta VALUES(?,?,?,?,?,?)",
                 (client_id,base_revision,base_digest,base_revision+1,target_digest,encoded))


def _store_paged_delta(conn,client_id,base_revision,base_digest,before,after,target_digest):
    # Only the immediately preceding revision is retained. Never expose a
    # partial or ambiguous delta; older clients fetch pinned snapshot pages.
    # The paged commit path passes ID maps so this helper does not allocate
    # another pair of full-corpus dictionaries at 50k-100k records.
    old=before if isinstance(before,dict) else {row["Id"]:row for row in before}
    new=after if isinstance(after,dict) else {row["Id"]:row for row in after}
    conn.execute("DELETE FROM bot_knowledge_v2_tenant_delta WHERE tenant_id=?",(client_id,))
    if not old.keys()<=new.keys():
        return
    changes=[]
    for rid,row in new.items():
        if rid not in old or row!=old[rid]:
            changes.append(row)
            if len(changes)>4096:
                return
    encoded=json.dumps(changes,ensure_ascii=False,separators=(",",":"),sort_keys=True)
    if len(encoded.encode("utf-8"))>4*1024*1024:
        return
    conn.execute("INSERT INTO bot_knowledge_v2_tenant_delta VALUES(?,?,?,?,?,?)",
                 (client_id,base_revision,base_digest,base_revision+1,target_digest,encoded))

_SNAPSHOT_HASH_CHUNK_CHARS = 262144


def _paged_snapshot(conn, client_id):
    # Read only scalar metadata from SQLite. Existing snapshots without a
    # persisted digest are hashed in bounded character chunks and backfilled once.
    row = conn.execute(
        """SELECT revision,digest,length(records_json) AS char_count,
                  json_type(records_json) AS kind,json_array_length(records_json) AS record_count
           FROM bot_knowledge_v2_tenant_state WHERE tenant_id=?""",
        (client_id,)
    ).fetchone()
    if not row:
        return 0, hashlib.sha256(b"[]").hexdigest(), 0
    if row["kind"] != "array" or row["record_count"] is None:
        raise HTTPException(status_code=500, detail="Knowledge V2 云端快照格式无效")
    digest = row["digest"] or ""
    if not re.fullmatch(r"[0-9a-f]{64}", digest):
        hasher = hashlib.sha256()
        offset = 1
        while offset <= int(row["char_count"] or 0):
            chunk_row = conn.execute(
                "SELECT substr(records_json,?,?) AS chunk FROM bot_knowledge_v2_tenant_state WHERE tenant_id=?",
                (offset, _SNAPSHOT_HASH_CHUNK_CHARS, client_id)
            ).fetchone()
            chunk = chunk_row["chunk"] if chunk_row else ""
            if not chunk:
                raise HTTPException(status_code=500, detail="Knowledge V2 快照摘要读取提前结束")
            hasher.update(chunk.encode("utf-8"))
            offset += len(chunk)
        digest = hasher.hexdigest()
        try:
            conn.execute(
                "UPDATE bot_knowledge_v2_tenant_state SET digest=? WHERE tenant_id=? AND (digest='' OR digest IS NULL)",
                (digest, client_id)
            )
        except sqlite3.OperationalError:
            # A concurrent writer may have advanced the SQLite snapshot. The
            # current read remains valid; the next request can backfill safely.
            pass
    return int(row["revision"] or 0), digest, int(row["record_count"])

def _paged_json_array_query(query, value_expr="value"):
    query = str(query or "").strip().lower()
    if len(query) > 200:
        raise HTTPException(status_code=400, detail="Knowledge V2 搜索词最多 200 个字符")
    if not query:
        return "", ()
    # Use bound parameters and instr() so %, _ and quotes are literal search
    # characters. Deleted tombstones are hidden from search results but remain
    # in unfiltered snapshots and in the write/merge path.
    if value_expr not in {"value", "item.value"}:
        raise ValueError("Unsupported Knowledge V2 JSON value expression")
    clause = f"""COALESCE(json_extract({value_expr},'$.Status'),'') <> 'deleted' AND (
        instr(lower(COALESCE(json_extract({value_expr},'$.Title'),'')),?) > 0 OR
        instr(lower(COALESCE(json_extract({value_expr},'$.Answer'),'')),?) > 0 OR
        instr(lower(COALESCE(json_extract({value_expr},'$.Intent'),'')),?) > 0 OR
        instr(lower(COALESCE(json_extract({value_expr},'$.Subject'),'')),?) > 0 OR
        instr(lower(COALESCE(json_extract({value_expr},'$.Predicate'),'')),?) > 0 OR
        EXISTS (SELECT 1 FROM json_each({value_expr},'$.Entities') AS entity
                WHERE instr(lower(CAST(entity.value AS TEXT)),?) > 0)
    )"""
    return clause, (query, query, query, query, query, query)


def _paged_delta_count(conn, client_id, base_revision, base_digest, target_revision, target_digest):
    row = conn.execute(
        """SELECT json_type(records_json) AS kind,json_array_length(records_json) AS count
           FROM bot_knowledge_v2_tenant_delta
           WHERE tenant_id=? AND base_revision=? AND base_digest=?
             AND target_revision=? AND target_digest=?""",
        (client_id, base_revision, base_digest, target_revision, target_digest)
    ).fetchone()
    if not row:
        return None
    if row["kind"] != "array" or row["count"] is None:
        raise HTTPException(status_code=500, detail="Knowledge V2 增量数据格式无效")
    return int(row["count"])


def _paged_delta_page(conn, client_id, base_revision, base_digest, target_revision, target_digest, offset):
    rows = conn.execute(
        """SELECT item.type AS type,item.value AS value
           FROM bot_knowledge_v2_tenant_delta AS delta, json_each(delta.records_json) AS item
           WHERE delta.tenant_id=? AND delta.base_revision=? AND delta.base_digest=?
             AND delta.target_revision=? AND delta.target_digest=?
           ORDER BY CAST(item.key AS INTEGER) LIMIT ? OFFSET ?""",
        (client_id, base_revision, base_digest, target_revision, target_digest, _PAGE_RECORDS, offset)
    )
    page = []
    size = 0
    for row in rows:
        if row["type"] != "object":
            raise HTTPException(status_code=500, detail="Knowledge V2 增量记录格式无效")
        try:
            item = json.loads(row["value"])
        except (ValueError, TypeError):
            raise HTTPException(status_code=500, detail="Knowledge V2 增量记录JSON无效")
        if not isinstance(item, dict):
            raise HTTPException(status_code=500, detail="Knowledge V2 增量记录格式无效")
        weight = len(row["value"].encode("utf-8"))
        if page and size + weight > _PAGE_BYTES:
            break
        page.append(item)
        size += weight
    return page


def _paged_state_count(conn, client_id, query=""):
    clause, params = _paged_json_array_query(query, "item.value")
    if not clause:
        row = conn.execute(
            "SELECT json_array_length(records_json) AS count FROM bot_knowledge_v2_tenant_state WHERE tenant_id=?",
            (client_id,)
        ).fetchone()
    else:
        row = conn.execute(
            "SELECT COUNT(*) AS count FROM bot_knowledge_v2_tenant_state AS state, "
            "json_each(state.records_json) AS item WHERE state.tenant_id=? AND " + clause,
            (client_id, *params)
        ).fetchone()
    return int(row["count"] or 0) if row else 0


def _paged_state_page(conn, client_id, offset, limit=_WEB_PAGE_RECORDS, query=""):
    # Keep the serialized corpus inside SQLite. Only the bounded page crosses
    # into Python; the complete records_json string is never fetched per request.
    limit = max(1, min(_WEB_PAGE_RECORDS, int(limit)))
    clause, params = _paged_json_array_query(query, "item.value")
    where = (" AND " + clause) if clause else ""
    rows = conn.execute(
        "SELECT item.type AS type,item.value AS value FROM bot_knowledge_v2_tenant_state AS state, "
        "json_each(state.records_json) AS item WHERE state.tenant_id=?" + where +
        " ORDER BY CAST(item.key AS INTEGER) LIMIT ? OFFSET ?",
        (client_id, *params, limit, offset)
    )
    page = []
    size = 0
    for row in rows:
        if row["type"] != "object":
            raise HTTPException(status_code=500, detail="Knowledge V2 云端记录格式无效")
        try:
            item = json.loads(row["value"])
        except (ValueError, TypeError):
            raise HTTPException(status_code=500, detail="Knowledge V2 云端记录JSON无效")
        if not isinstance(item, dict):
            raise HTTPException(status_code=500, detail="Knowledge V2 云端记录格式无效")
        weight = len(row["value"].encode("utf-8"))
        if page and size + weight > _PAGE_BYTES:
            break
        page.append(item)
        size += weight
    return page


def _paged_state_all(conn, client_id, expected_count):
    # Full materialization is reserved for the single atomic upload commit.
    # Keep one ID map instead of a list plus a second full-corpus merge map.
    records = {}
    cursor = conn.execute(
        """SELECT item.type AS type,item.value AS value
           FROM bot_knowledge_v2_tenant_state AS state, json_each(state.records_json) AS item
           WHERE state.tenant_id=? ORDER BY CAST(item.key AS INTEGER)""",
        (client_id,)
    )
    for row in cursor:
        if row["type"] != "object":
            raise HTTPException(status_code=500, detail="Knowledge V2 云端记录格式无效")
        try:
            item = json.loads(row["value"])
        except (ValueError, TypeError):
            raise HTTPException(status_code=500, detail="Knowledge V2 云端记录JSON无效")
        if not isinstance(item, dict):
            raise HTTPException(status_code=500, detail="Knowledge V2 云端记录格式无效")
        record_id = item.get("Id")
        if not isinstance(record_id, str) or not record_id or record_id in records:
            raise HTTPException(status_code=500, detail="Knowledge V2 云端快照包含缺失或重复记录ID")
        records[record_id] = item
    if len(records) != expected_count:
        raise HTTPException(status_code=500, detail="Knowledge V2 云端记录数量与清单不一致")
    return records

def _paged_manifest(revision,digest,record_count):
    return {"revision":revision,"digest":digest,"record_count":record_count,"page_size":_PAGE_RECORDS,
            "delta_download":True}

@router.post("/api/runtime/v1/bot-web/knowledge-v2-paged-sync")
def runtime_paged_sync(payload: KnowledgeV2PagedSyncInput, request: Request,
                       x_shop_key: str | None = Header(default=None)):
    x_shop_key = _runtime_shop_header(request, x_shop_key)
    client_id=int(bot_web_console._runtime_client(request)["id"])
    if not x_shop_key or payload.revision<0:
        raise HTTPException(status_code=400,detail="同步店铺或版本无效")
    operation=payload.operation
    if operation not in {"manifest","page","delta_manifest","delta_page","begin","append","commit","abort"}:
        raise HTTPException(status_code=400,detail="同步操作无效")
    if operation in {"begin","append","commit","abort"} and not re.fullmatch(r"[0-9a-f]{32}",payload.upload_id):
        raise HTTPException(status_code=400,detail="上传会话ID无效")
    with _cp.db() as conn:
        conn.execute("BEGIN" if operation in {"manifest","page","delta_manifest","delta_page"} else "BEGIN IMMEDIATE")
        tenant_id, shop = _knowledge_tenant(conn,client_id,x_shop_key.strip())
        revision,digest,record_count=_paged_snapshot(conn,tenant_id)
        manifest=_paged_manifest(revision,digest,record_count)
        if operation=="manifest":
            return manifest
        if operation=="abort":
            key=(client_id,shop,payload.upload_id)
            conn.execute("DELETE FROM bot_knowledge_v2_upload_page WHERE client_id=? AND shop_key=? AND upload_id=?",key)
            conn.execute("DELETE FROM bot_knowledge_v2_upload WHERE client_id=? AND shop_key=? AND upload_id=?",key)
            return dict(manifest,aborted=True,upload_id=payload.upload_id)
        if revision!=payload.revision or digest!=payload.digest:
            raise HTTPException(status_code=409,detail={"code":"revision_conflict","current_revision":revision})
        delta_count = None
        if operation in {"delta_manifest","delta_page"}:
            delta_count = _paged_delta_count(
                conn, tenant_id, payload.base_revision, payload.base_digest, revision, digest
            )
            if delta_count is None:
                return dict(manifest,available=False)
            manifest=dict(manifest,available=True,delta_count=delta_count,
                          base_revision=payload.base_revision,base_digest=payload.base_digest)
            if operation=="delta_manifest":
                return manifest
        if operation in {"page","delta_page"}:
            page_count = record_count if operation == "page" else delta_count
            if not 0<=payload.offset<=page_count:
                raise HTTPException(status_code=400,detail="分页位置无效")
            page = (_paged_state_page(conn, tenant_id, payload.offset, _PAGE_RECORDS)
                    if operation == "page" else
                    _paged_delta_page(conn, tenant_id, payload.base_revision, payload.base_digest,
                                      revision, digest, payload.offset))
            if payload.offset<page_count and not page:
                raise HTTPException(status_code=500,detail="Knowledge V2 分页快照提前结束")
            return dict(manifest,offset=payload.offset,next_offset=payload.offset+len(page),records=page)
        now=time.time()
        key=(client_id,shop,payload.upload_id)
        # Explicit child cleanup also works with SQLite foreign_keys disabled.
        conn.execute("""DELETE FROM bot_knowledge_v2_upload_page WHERE client_id=? AND shop_key=? AND upload_id IN
            (SELECT upload_id FROM bot_knowledge_v2_upload WHERE client_id=? AND shop_key=? AND expires<=?)""",
            (client_id,shop,client_id,shop,now))
        conn.execute("DELETE FROM bot_knowledge_v2_upload WHERE client_id=? AND shop_key=? AND expires<=?",
                     (client_id,shop,now))
        stage=conn.execute("SELECT * FROM bot_knowledge_v2_upload WHERE client_id=? AND shop_key=? AND upload_id=?",key).fetchone()
        if operation=="begin":
            if not (1<=payload.batch_count<=_MAX_PAGED_RECORDS and
                    1<=payload.delta_count<=payload.record_count<=_MAX_PAGED_RECORDS and
                    payload.batch_count<=payload.delta_count and
                    payload.delta_count<=payload.batch_count*_PAGE_RECORDS):
                raise HTTPException(status_code=400,detail="分批上传清单无效")
            if stage:
                if any(stage[k]!=getattr(payload,k) for k in ("revision","digest","batch_count","delta_count","record_count")):
                    raise HTTPException(status_code=409,detail="上传清单冲突")
                conn.execute("UPDATE bot_knowledge_v2_upload SET expires=? WHERE client_id=? AND shop_key=? AND upload_id=?",
                             (now+_STAGE_TTL,*key))
                return dict(manifest,upload_id=payload.upload_id)
            active=conn.execute("SELECT COUNT(*) AS n FROM bot_knowledge_v2_upload WHERE client_id=? AND shop_key=?",
                                (client_id,shop)).fetchone()["n"]
            if active>=4:
                raise HTTPException(status_code=429,detail="该店铺上传会话已满")
            conn.execute("INSERT INTO bot_knowledge_v2_upload VALUES(?,?,?,?,?,?,?,?,?)",
                         (*key,revision,digest,payload.batch_count,payload.delta_count,payload.record_count,now+_STAGE_TTL))
            return dict(manifest,upload_id=payload.upload_id)
        if not stage or stage["revision"]!=revision or stage["digest"]!=digest:
            raise HTTPException(status_code=409,detail="上传会话不存在或已失效")
        if operation=="append":
            if not 0<=payload.batch_index<stage["batch_count"] or not 1<=len(payload.records)<=_PAGE_RECORDS:
                raise HTTPException(status_code=400,detail="上传分批位置或条数无效")
            rows=_validate_records(payload.records)
            if any(not x.get("Id") for x in rows):
                raise HTTPException(status_code=400,detail="分批记录缺少稳定ID")
            encoded=json.dumps(rows,ensure_ascii=False,separators=(",",":"),sort_keys=True)
            size=len(encoded.encode("utf-8"))
            if size>_PAGE_BYTES and len(rows)>1:
                raise HTTPException(status_code=413,detail="分批内容过大")
            prior=conn.execute("""SELECT records_json FROM bot_knowledge_v2_upload_page
                WHERE client_id=? AND shop_key=? AND upload_id=? AND batch_index=?""",
                (*key,payload.batch_index)).fetchone()
            if prior:
                if prior["records_json"]!=encoded:
                    raise HTTPException(status_code=409,detail="重复分批内容冲突")
            else:
                used=conn.execute("""SELECT COALESCE(SUM(length(CAST(records_json AS BLOB))),0) AS n
                    FROM bot_knowledge_v2_upload_page WHERE client_id=? AND shop_key=? AND upload_id=?""",key).fetchone()["n"]
                if used+size>_MAX_PAGED_BYTES:
                    raise HTTPException(status_code=413,detail="分批上传总量超过64MB")
                conn.execute("INSERT INTO bot_knowledge_v2_upload_page VALUES(?,?,?,?,?)",(*key,payload.batch_index,encoded))
            # Keep an actively progressing large upload alive. A fixed expiry
            # from begin made 100k-record syncs vulnerable to slow networks.
            conn.execute("UPDATE bot_knowledge_v2_upload SET expires=? WHERE client_id=? AND shop_key=? AND upload_id=?",
                         (now+_STAGE_TTL,*key))
            return dict(manifest,upload_id=payload.upload_id,batch_index=payload.batch_index)
        # Commit all pages under the same revision/digest CAS. No staged row
        # becomes visible before the complete manifest and tombstones validate.
        page_count=conn.execute("""SELECT COUNT(*) AS n FROM bot_knowledge_v2_upload_page
            WHERE client_id=? AND shop_key=? AND upload_id=?""",key).fetchone()["n"]
        if page_count!=stage["batch_count"]:
            raise HTTPException(status_code=409,detail="分批上传尚未完整")
        current=_paged_state_all(conn,tenant_id,record_count)
        # Reuse the authoritative ID map in place. Keep only the bounded delta
        # candidates needed for the previous-revision download endpoint.
        merged=current
        changed_rows=[]
        delta_overflow=False
        seen=set()
        pages=conn.execute("""SELECT batch_index,records_json FROM bot_knowledge_v2_upload_page
            WHERE client_id=? AND shop_key=? AND upload_id=? ORDER BY batch_index""",key)
        expected_batch=0
        for page in pages:
            if page["batch_index"]!=expected_batch:
                raise HTTPException(status_code=409,detail="分批上传尚未完整")
            expected_batch+=1
            for row in json.loads(page["records_json"]):
                rid=row["Id"]
                if rid in seen:
                    raise HTTPException(status_code=400,detail="不同分批包含重复ID")
                seen.add(rid)
                if rid in merged and _deleted(merged[rid]) and not _deleted(row):
                    conn.execute("DELETE FROM bot_knowledge_v2_upload_page WHERE client_id=? AND shop_key=? AND upload_id=?",key)
                    conn.execute("DELETE FROM bot_knowledge_v2_upload WHERE client_id=? AND shop_key=? AND upload_id=?",key)
                    return dict(manifest,committed=False,upload_id=payload.upload_id,
                                sync_warning={"code":"cloud_delete_wins","conflict_count":1})
                prior=merged.get(rid)
                _require_policy_preserved(prior, row)
                if prior is None or prior!=row:
                    if not delta_overflow:
                        changed_rows.append(row)
                        if len(changed_rows)>4096:
                            changed_rows=[]
                            delta_overflow=True
                merged[rid]=row
        if expected_batch!=stage["batch_count"]:
            raise HTTPException(status_code=409,detail="分批上传尚未完整")
        if len(seen)!=stage["delta_count"] or len(merged)!=stage["record_count"]:
            raise HTTPException(status_code=409,detail="上传清单与合并结果不一致")
        # Stream each record into the one required snapshot string. Avoid a second
        # 50k-100k element list and hash the UTF-8 bytes as they are emitted.
        encoder=json.JSONEncoder(ensure_ascii=False,separators=(",",":"),sort_keys=True)
        stream=io.StringIO()
        hasher=hashlib.sha256()
        encoded_bytes=0
        def write_json_part(part):
            nonlocal encoded_bytes
            chunk=part.encode("utf-8")
            encoded_bytes+=len(chunk)
            if encoded_bytes>_MAX_PAGED_BYTES:
                raise HTTPException(status_code=413,detail="知识库总量超过64MB")
            hasher.update(chunk)
            stream.write(part)
        write_json_part("[")
        for index,row in enumerate(merged.values()):
            if index:
                write_json_part(",")
            for part in encoder.iterencode(row):
                write_json_part(part)
        write_json_part("]")
        target_digest=hasher.hexdigest()
        encoded=stream.getvalue()
        stream.close()
        _store_paged_delta_rows(conn,tenant_id,revision,digest,changed_rows if not delta_overflow else None,target_digest)
        revision+=1
        conn.execute("""INSERT INTO bot_knowledge_v2_tenant_state(tenant_id,revision,records_json,updated_at,updated_by,digest)
            VALUES(?,?,?,?,?,?) ON CONFLICT(tenant_id) DO UPDATE SET revision=excluded.revision,
            records_json=excluded.records_json,updated_at=excluded.updated_at,updated_by=excluded.updated_by,
            digest=excluded.digest""",
            (tenant_id,revision,encoded,_cp.iso_now(),"windows",target_digest))
        conn.execute("DELETE FROM bot_knowledge_v2_upload_page WHERE client_id=? AND shop_key=? AND upload_id=?",key)
        conn.execute("DELETE FROM bot_knowledge_v2_upload WHERE client_id=? AND shop_key=? AND upload_id=?",key)
        return dict(_paged_manifest(revision,target_digest,len(merged)),
                    committed=True,upload_id=payload.upload_id)

@router.post("/api/runtime/v1/bot-web/knowledge-v2-sync")
def runtime_sync(payload: KnowledgeV2SyncInput, request: Request, x_shop_key: str | None = Header(default=None)):
    x_shop_key = _runtime_shop_header(request, x_shop_key)
    client=bot_web_console._runtime_client(request)
    client_id=int(client["id"])
    shop_key=(x_shop_key or "").strip()
    if not shop_key:
        raise HTTPException(status_code=400,detail="缺少 X-Shop-Key")
    if payload.revision < 0:
        raise HTTPException(status_code=400,detail="revision 无效")
    with _cp.db() as conn:
        _knowledge_tenant(conn, client_id, shop_key)
    current=_state(client_id, shop_key)
    # First Windows report seeds cloud state. Later, a newer cloud revision wins and is
    # returned to Windows; an equal revision with changed local data is treated as a
    # Windows-originated update. This keeps the existing local repository authoritative
    # during first adoption without allowing stale clients to overwrite Web changes.
    if current["revision"] == 0 and payload.records is not None:
        return _save(client_id,payload.records,"windows",expected_revision=0,requested_shop_key=shop_key)
    if current["revision"] > payload.revision:
        return current
    if payload.records is not None:
        # Runtime snapshots are full-corpus replacements. A physical disappearance
        # of an existing ID is not a valid delete: Windows deletion writes a tombstone
        # with the same ID (Enabled=false, Status=deleted). Reject an incomplete local
        # snapshot rather than letting a damaged/partially restored SQLite file erase
        # the cloud corpus. New records and explicit tombstones remain valid.
        if current["revision"] == payload.revision:
            current_ids = {
                str(item.get("Id") or "").strip()
                for item in current["records"]
                if isinstance(item, dict) and str(item.get("Id") or "").strip()
            }
            incoming_ids = {
                str(item.get("Id") or "").strip()
                for item in payload.records
                if isinstance(item, dict) and str(item.get("Id") or "").strip()
            }
            missing_ids = current_ids - incoming_ids
            if missing_ids:
                return {
                    **current,
                    "sync_warning": {
                        "code": "missing_tombstones",
                        "missing_count": len(missing_ids),
                    },
                }

            # A cloud delete tombstone is monotonic. A restored/older Windows
            # snapshot may still contain the same ID as an enabled record even
            # though its revision checkpoint was restored independently. Never
            # let that stale copy resurrect the deleted answer; the client will
            # merge the cloud tombstone and preserve the stale copy as a disabled
            # conflict candidate for operator review.
            cloud_deleted_ids = {
                str(item.get("Id") or "").strip()
                for item in current["records"]
                if isinstance(item, dict)
                and str(item.get("Id") or "").strip()
                and item.get("Enabled") is False
                and str(item.get("Status") or "").strip().lower() == "deleted"
            }
            incoming_by_id = {
                str(item.get("Id") or "").strip(): item
                for item in payload.records
                if isinstance(item, dict) and str(item.get("Id") or "").strip()
            }
            resurrected_ids = {
                record_id
                for record_id in cloud_deleted_ids
                if record_id in incoming_by_id
                and not (
                    incoming_by_id[record_id].get("Enabled") is False
                    and str(incoming_by_id[record_id].get("Status") or "").strip().lower() == "deleted"
                )
            }
            if resurrected_ids:
                return {
                    **current,
                    "sync_warning": {
                        "code": "cloud_delete_wins",
                        "conflict_count": len(resurrected_ids),
                    },
                }
        return _save(client_id,payload.records,"windows",expected_revision=payload.revision,requested_shop_key=shop_key)
    return current


_OPERATION_ACTIONS = {"history_status","history_scan","history_resume","revision_generate","revision_list",
    "revision_apply","revision_reject","conflict_list","conflict_resolve","rollback_list","rollback",
    "atomic_list","atomic_history","atomic_revise","atomic_rollback","atomic_conflict_preview","atomic_conflict_batch","reception_test"}
_OPERATION_MUTATIONS = {"history_scan","history_resume","revision_generate","revision_apply","revision_reject","conflict_resolve","rollback","atomic_revise","atomic_rollback","atomic_conflict_batch"}

@router.get("/api/bot-web/knowledge-v2/devices")
def web_v2_devices(client=Depends(bot_web_console._web_client)):
    from datetime import datetime,timezone,timedelta
    with _cp.db() as conn:
        tenant_id,shop_key=_knowledge_tenant(conn,int(client["id"]))
        rows=conn.execute("""SELECT d.device_id,d.last_seen_at,r.event_count,r.event_digest,r.verified,r.received_at
            FROM bot_knowledge_v2_tenant_devices d LEFT JOIN bot_knowledge_v2_tenant_feedback_receipts r
            ON d.tenant_id=r.tenant_id AND d.device_id=r.device_id
            WHERE d.tenant_id=? ORDER BY d.last_seen_at DESC LIMIT 30""",(tenant_id,)).fetchall()
        count,digest,_=_feedback_digest(conn,tenant_id,shop_key,_feedback_now_ticks()-180*86400*_TICKS_PER_SECOND)
    cutoff=datetime.now(timezone.utc)-timedelta(seconds=90)
    result=[]
    for row in rows:
        try:
            seen=datetime.fromisoformat(row["last_seen_at"])
            if seen.tzinfo is None: seen=seen.replace(tzinfo=timezone.utc)
            online=seen>=cutoff
        except (ValueError,TypeError):
            online=False
        try:
            receipt=datetime.fromisoformat(row["received_at"])
            if receipt.tzinfo is None: receipt=receipt.replace(tzinfo=timezone.utc)
            fresh=receipt>=cutoff
        except (ValueError,TypeError):
            fresh=False
        verified=bool(online and fresh and row["verified"] and row["event_count"]==count and row["event_digest"]==digest)
        result.append({"id":row["device_id"],"last_seen_at":row["last_seen_at"],"online":online,
            "feedback_verified":verified,"feedback_event_count":row["event_count"],"feedback_receipt_at":row["received_at"]})
    return {"items":result,"server_feedback_event_count":count,
        "verified_devices":sum(1 for item in result if item["feedback_verified"]),
        "two_device_nonempty_convergence":count>0 and sum(1 for item in result if item["feedback_verified"])>=2}


@router.post("/api/bot-web/knowledge-v2/operations")
def web_v2_operation(payload: KnowledgeV2OperationInput,client=Depends(bot_web_console._web_client)):
    action=payload.action
    if action not in _OPERATION_ACTIONS or (action in _OPERATION_MUTATIONS and not payload.confirmed):
        raise HTTPException(status_code=400,detail="操作无效或未明确确认")
    for value in (payload.candidate_id,payload.knowledge_id,payload.revision_id,payload.checkpoint_id,payload.reason,payload.fact_key,payload.fingerprint,payload.atom_id,payload.replacement_value):
        if len(value)>1000:
            raise HTTPException(status_code=400,detail="操作参数过长")
    if action=="reception_test":
        if len(payload.question.strip())>3000 or (not payload.event_scene and not payload.question.strip()):
            raise HTTPException(status_code=400,detail="普通模拟问题不能为空且不能超过3000字")
        if payload.event_scene not in ("","模拟下单","模拟付款","模拟发货"):
            raise HTTPException(status_code=400,detail="模拟事件类型无效")
        if any(len(value)>300 for value in (payload.order_id,payload.amount,payload.product)):
            raise HTTPException(status_code=400,detail="模拟订单或商品素材过长")
        if len(payload.history)>12:
            raise HTTPException(status_code=400,detail="模拟对话历史最多保留12条")
        for turn in payload.history:
            if turn.get("role") not in ("user","assistant") or not isinstance(turn.get("content",""),str) or len(turn.get("content",""))>3000:
                raise HTTPException(status_code=400,detail="模拟对话历史格式无效")
        if len(payload.order_dedup_keys)>50 or any(not key or len(key)>400 for key in payload.order_dedup_keys):
            raise HTTPException(status_code=400,detail="模拟订单事件历史格式无效")
    if not 1<=payload.max_contacts<=5000:
        raise HTTPException(status_code=400,detail="扫描联系人范围无效")
    if action in {"revision_apply","revision_reject"} and not payload.candidate_id.strip():
        raise HTTPException(status_code=400,detail="缺少修订候选ID")
    if action=="history_resume" and not payload.checkpoint_id.strip():
        raise HTTPException(status_code=400,detail="缺少历史扫描断点ID")
    if action in {"conflict_resolve","rollback"} and (not payload.knowledge_id.strip() or not payload.fingerprint.strip()):
        raise HTTPException(status_code=400,detail="缺少选中知识或版本指纹")
    if action=="conflict_resolve" and not payload.fact_key.strip():
        raise HTTPException(status_code=400,detail="缺少冲突事实键")
    if action in {"atomic_list","atomic_history","atomic_revise","atomic_rollback"} and not payload.knowledge_id.strip():
        raise HTTPException(status_code=400,detail="缺少目标知识ID")
    if action in {"atomic_revise","atomic_rollback"}:
        if not re.fullmatch(r"[0-9a-f]{64}",payload.atom_id) or not re.fullmatch(r"[0-9a-f]{64}",payload.fingerprint):
            raise HTTPException(status_code=400,detail="原子事实ID或父版本无效")
        if action=="atomic_revise" and payload.revision_id:
            raise HTTPException(status_code=400,detail="单项修订不能引用历史版本")
        if action=="atomic_revise" and not 1<=len(payload.replacement_value.strip())<=80:
            raise HTTPException(status_code=400,detail="新事实值无效")
    if action in {"atomic_conflict_preview","atomic_conflict_batch"} and not payload.fact_key.strip():
        raise HTTPException(status_code=400,detail="缺少原子冲突键")
    if action=="atomic_conflict_batch" and (not re.fullmatch(r"[0-9a-f]{64}",payload.atom_id)
            or not re.fullmatch(r"[0-9a-f]{64}",payload.fingerprint)):
        raise HTTPException(status_code=400,detail="原子冲突批量版本或事实ID无效")
    if action=="rollback" and not payload.revision_id.strip():
        raise HTTPException(status_code=400,detail="缺少目标修订ID")
    client_id=int(client["id"])
    with _cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        tenant_id,shop_key=_knowledge_tenant(conn,client_id)
        device=conn.execute("""SELECT registered_client_id,last_seen_at FROM bot_knowledge_v2_tenant_devices
            WHERE tenant_id=? AND device_id=?""",(tenant_id,payload.device_id)).fetchone()
        if not payload.device_id or not device:
            raise HTTPException(status_code=400,detail="请选择本店已注册的Windows设备")
        if action=="reception_test":
            from datetime import datetime,timezone,timedelta
            try:
                last_seen=datetime.fromisoformat(device["last_seen_at"])
                if last_seen.tzinfo is None: last_seen=last_seen.replace(tzinfo=timezone.utc)
                if last_seen < datetime.now(timezone.utc)-timedelta(seconds=90):
                    raise HTTPException(status_code=409,detail="所选Windows设备已离线，请刷新设备列表后重试")
            except (TypeError,ValueError):
                raise HTTPException(status_code=409,detail="无法确认Windows设备在线状态，请刷新设备列表后重试")
        target_client_id=int(device["registered_client_id"] or 0)
        try:
            _feedback_binding(conn, target_client_id, shop_key)
        except HTTPException as exc:
            raise HTTPException(status_code=409, detail="目标设备授权已撤销或已切换店铺") from exc
        client_ids=_tenant_client_ids(conn,tenant_id)
        if not client_ids:
            raise HTTPException(status_code=409,detail="本店没有有效授权客户端")
        placeholders=",".join("?" for _ in client_ids)
        active=conn.execute(f"""SELECT id FROM bot_commands WHERE client_id IN ({placeholders})
            AND command_type='knowledge_v2_operation'
            AND status IN ('pending','running','cancel_requested')
            AND CASE WHEN json_valid(payload_json) THEN json_extract(payload_json,'$.shop_key') END=?
            ORDER BY id DESC LIMIT 1""",(*client_ids,shop_key)).fetchone()
        if active:
            raise HTTPException(status_code=409,detail={"message":"本店已有知识操作正在处理","command_id":active["id"]})
        data=payload.model_dump() if hasattr(payload,"model_dump") else payload.dict()
        data["shop_key"]=shop_key
        row=conn.execute("""INSERT INTO bot_commands(client_id,command_type,payload_json,status,result_json,error,created_at)
            VALUES(?, 'knowledge_v2_operation', ?, 'pending', '{}', '', ?)""",
            (target_client_id,json.dumps(data,ensure_ascii=False),_cp.iso_now()))
        return {"command_id":int(row.lastrowid),"status":"pending"}


@router.get("/api/bot-web/knowledge-v2/operations")
def web_v2_operations(client=Depends(bot_web_console._web_client)):
    with _cp.db() as conn:
        client_id=int(client["id"])
        tenant_id,shop_key=_knowledge_tenant(conn,client_id)
        client_ids=_tenant_client_ids(conn,tenant_id)
        if not client_ids:
            return {"items":[]}
        placeholders=",".join("?" for _ in client_ids)
        rows=conn.execute(f"""SELECT id,status,payload_json,created_at,completed_at FROM bot_commands WHERE client_id IN ({placeholders})
            AND command_type='knowledge_v2_operation'
            AND CASE WHEN json_valid(payload_json) THEN json_extract(payload_json,'$.shop_key') END=?
            ORDER BY id DESC LIMIT 30""",(*client_ids,shop_key)).fetchall()
    return {"items":[{"command_id":r["id"],"status":r["status"],"action":json.loads(r["payload_json"] or "{}").get("action"),
        "device_id":json.loads(r["payload_json"] or "{}").get("device_id"),
        "created_at":r["created_at"],"updated_at":r["completed_at"]} for r in rows]}


@router.get("/api/bot-web/knowledge-v2/operations/{command_id}")
def web_v2_operation_status(command_id:int,client=Depends(bot_web_console._web_client)):
    with _cp.db() as conn:
        client_id=int(client["id"])
        tenant_id,shop_key=_knowledge_tenant(conn,client_id)
        client_ids=_tenant_client_ids(conn,tenant_id)
        placeholders=",".join("?" for _ in client_ids) or "NULL"
        row=conn.execute(f"""SELECT status,result_json,error,payload_json,created_at,completed_at FROM bot_commands
            WHERE id=? AND client_id IN ({placeholders}) AND command_type='knowledge_v2_operation'
            AND CASE WHEN json_valid(payload_json) THEN json_extract(payload_json,'$.shop_key') END=?""",
            (command_id,*client_ids,shop_key)).fetchone()
    if not row:
        raise HTTPException(status_code=404,detail="知识操作不存在")
    return {"command_id":command_id,"status":row["status"],"result":json.loads(row["result_json"] or "{}"),
        "error":row["error"] or "","action":json.loads(row["payload_json"] or "{}").get("action"),
        "device_id":json.loads(row["payload_json"] or "{}").get("device_id"),
        "created_at":row["created_at"],"updated_at":row["completed_at"]}


@router.post("/api/bot-web/knowledge-v2/operations/{command_id}/cancel")
def web_v2_operation_cancel(command_id:int,client=Depends(bot_web_console._web_client)):
    with _cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        client_id=int(client["id"])
        tenant_id,shop_key=_knowledge_tenant(conn,client_id)
        client_ids=_tenant_client_ids(conn,tenant_id)
        placeholders=",".join("?" for _ in client_ids) or "NULL"
        row=conn.execute(f"""SELECT status,payload_json,client_id FROM bot_commands WHERE id=? AND client_id IN ({placeholders})
            AND command_type='knowledge_v2_operation'
            AND CASE WHEN json_valid(payload_json) THEN json_extract(payload_json,'$.shop_key') END=?""",
            (command_id,*client_ids,shop_key)).fetchone()
        if not row:
            raise HTTPException(status_code=404,detail="知识操作不存在")
        if row["status"]=="pending":
            status="cancelled"
        elif row["status"] in ("running","cancel_requested") and json.loads(row["payload_json"]).get("action") in ("history_scan","history_resume","revision_generate"):
            status="cancel_requested"
        else:
            raise HTTPException(status_code=409,detail="操作已结束或不可中断")
        conn.execute("UPDATE bot_commands SET status=?,completed_at=? WHERE id=? AND client_id=?",
            (status,_cp.iso_now(),command_id,int(row["client_id"])))
    return {"command_id":command_id,"status":status}


@router.post("/api/bot-web/knowledge-v2/operations/{command_id}/abandon")
def web_v2_operation_abandon(command_id:int,client=Depends(bot_web_console._web_client)):
    # A lost dispatch/desktop restart is never automatically replayed: a mutation
    # might have committed. After a long heartbeat gap the operator may abandon
    # the unknown result and inspect current state before starting a new operation.
    from datetime import datetime,timezone,timedelta
    with _cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        client_id=int(client["id"])
        tenant_id,shop_key=_knowledge_tenant(conn,client_id)
        client_ids=_tenant_client_ids(conn,tenant_id)
        placeholders=",".join("?" for _ in client_ids) or "NULL"
        row=conn.execute(f"""SELECT status,completed_at,client_id FROM bot_commands WHERE id=? AND client_id IN ({placeholders})
            AND command_type='knowledge_v2_operation'
            AND CASE WHEN json_valid(payload_json) THEN json_extract(payload_json,'$.shop_key') END=?""",
            (command_id,*client_ids,shop_key)).fetchone()
        if not row:
            raise HTTPException(status_code=404,detail="知识操作不存在")
        if row["status"] not in ("running","cancel_requested"):
            raise HTTPException(status_code=409,detail="没有可放弃的执行中任务")
        try:
            last=datetime.fromisoformat(row["completed_at"])
            if last.tzinfo is None:
                last=last.replace(tzinfo=timezone.utc)
        except (TypeError,ValueError):
            raise HTTPException(status_code=409,detail="无法确定任务最后心跳")
        if datetime.now(timezone.utc)-last<timedelta(minutes=30):
            raise HTTPException(status_code=409,detail="最近30分钟内仍有领取或执行心跳，禁止放弃")
        conn.execute("UPDATE bot_commands SET status='abandoned',error=?,completed_at=? WHERE id=? AND client_id=?",
            ("执行结果未知，请检查当前知识或原设备断点",_cp.iso_now(),command_id,int(row["client_id"])))
    return {"command_id":command_id,"status":"abandoned"}


@router.post("/api/bot-web/knowledge-v2/smart-import")
def web_smart_import(payload: KnowledgeV2SmartImportInput, client=Depends(bot_web_console._web_client)):
    text=(payload.text or "").strip()
    if not text:
        raise HTTPException(status_code=400,detail="智能导入资料不能为空")
    if len(text)>20000:
        raise HTTPException(status_code=413,detail="智能导入文字最多 20000 字")
    timeout=max(15,min(180,int(payload.timeout_seconds or 90)))
    client_id=int(client["id"])
    with _cp.db() as conn:
        cursor=conn.execute("""INSERT INTO bot_commands(client_id,command_type,payload_json,status,result_json,error,created_at)
          VALUES(?,?,?,'pending','{}','',?)""",
          (client_id,"knowledge_v2_smart_import",json.dumps({"text":text,"timeout_seconds":timeout},ensure_ascii=False,separators=(",",":")),_cp.iso_now()))
        command_id=int(cursor.lastrowid)
    return {"ok":True,"command_id":command_id,"status":"pending"}

@router.get("/api/bot-web/knowledge-v2/smart-import/{command_id}")
def web_smart_import_status(command_id: int, client=Depends(bot_web_console._web_client)):
    with _cp.db() as conn:
        row=conn.execute("""SELECT status,result_json,error,created_at,completed_at FROM bot_commands
          WHERE id=? AND client_id=? AND command_type='knowledge_v2_smart_import'""",(command_id,int(client["id"]))).fetchone()
    if not row:
        raise HTTPException(status_code=404,detail="智能导入任务不存在")
    return {"command_id":command_id,"status":row["status"],"result":json.loads(row["result_json"] or "{}"),"error":row["error"] or "","created_at":row["created_at"],"completed_at":row["completed_at"]}


def _enqueue_v2_settings_command(client_id: int, command_type: str, payload: dict[str, Any] | None = None):
    with _cp.db() as conn:
        cursor=conn.execute("""INSERT INTO bot_commands(client_id,command_type,payload_json,status,result_json,error,created_at)
          VALUES(?,?,?,'pending','{}','',?)""",
          (client_id,command_type,json.dumps(payload or {},ensure_ascii=False,separators=(",",":")),_cp.iso_now()))
        return int(cursor.lastrowid)

@router.post("/api/bot-web/knowledge-v2/runtime-settings/read")
def web_v2_runtime_settings_read(client=Depends(bot_web_console._web_client)):
    command_id=_enqueue_v2_settings_command(int(client["id"]),"knowledge_v2_settings_get")
    return {"ok":True,"command_id":command_id,"status":"pending"}

@router.post("/api/bot-web/knowledge-v2/runtime-settings")
def web_v2_runtime_settings_save(payload: KnowledgeV2RuntimeSettingsInput, client=Depends(bot_web_console._web_client)):
    mode=(payload.mode or "").strip().lower()
    if mode != "production" or not payload.enabled:
        raise HTTPException(status_code=400,detail="Knowledge V2 是唯一知识库，始终启用且仅支持 production 模式")
    threshold=float(payload.direct_threshold)
    confidence=float(payload.min_confidence)
    if not math.isfinite(threshold) or not math.isfinite(confidence):
        raise HTTPException(status_code=400,detail="运行阈值必须是有限数值")
    if threshold<0.70 or threshold>0.96:
        raise HTTPException(status_code=400,detail="本地直答匹配阈值必须在 0.70~0.96")
    if confidence<0.50 or confidence>0.95:
        raise HTTPException(status_code=400,detail="最低知识可信度必须在 0.50~0.95")
    command_id=_enqueue_v2_settings_command(int(client["id"]),"knowledge_v2_settings_set",{
        "enabled":bool(payload.enabled),"mode":mode,
        "direct_threshold":round(threshold,3),"min_confidence":round(confidence,3)
    })
    return {"ok":True,"command_id":command_id,"status":"pending"}

@router.get("/api/bot-web/knowledge-v2/runtime-settings/{command_id}")
def web_v2_runtime_settings_status(command_id: int, client=Depends(bot_web_console._web_client)):
    with _cp.db() as conn:
        row=conn.execute("""SELECT command_type,status,result_json,error,created_at,completed_at FROM bot_commands
          WHERE id=? AND client_id=? AND command_type IN ('knowledge_v2_settings_get','knowledge_v2_settings_set')""",
          (command_id,int(client["id"]))).fetchone()
    if not row:
        raise HTTPException(status_code=404,detail="V2 运行设置任务不存在")
    return {"command_id":command_id,"command_type":row["command_type"],"status":row["status"],
      "result":json.loads(row["result_json"] or "{}"),"error":row["error"] or "",
      "created_at":row["created_at"],"completed_at":row["completed_at"]}


@router.get("/api/bot-web/knowledge-v2/runtime-settings/audit")
def web_v2_runtime_settings_audit(client=Depends(bot_web_console._web_client)):
    with _cp.db() as conn:
        rows=conn.execute("""SELECT id,command_type,status,payload_json,result_json,error,created_at,completed_at
          FROM bot_commands WHERE client_id=? AND command_type IN ('knowledge_v2_settings_get','knowledge_v2_settings_set')
          ORDER BY id DESC LIMIT 30""",(int(client["id"]),)).fetchall()
    items=[]
    for row in rows:
        payload=json.loads(row["payload_json"] or "{}")
        result=json.loads(row["result_json"] or "{}")
        safe={}
        source=result if row["status"]=="completed" else payload
        for key in ("enabled","mode","direct_threshold","min_confidence","shop_key"):
            if key in source: safe[key]=source[key]
        items.append({"id":int(row["id"]),"action":"保存设置" if row["command_type"]=="knowledge_v2_settings_set" else "读取设置",
          "status":row["status"],"settings":safe,"error":row["error"] or "",
          "created_at":row["created_at"],"completed_at":row["completed_at"]})
    return {"items":items}
