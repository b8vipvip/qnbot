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
    learn_knowledge: bool = False

class KnowledgeV2SmartImportInput(BaseModel):
    text: str
    timeout_seconds: int = 90

class KnowledgeV2RuntimeSettingsInput(BaseModel):
    enabled: bool
    mode: str = "production"
    direct_threshold: float = 0.82
    min_confidence: float = 0.72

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
        conn.execute("""CREATE TABLE IF NOT EXISTS bot_knowledge_v2_tenant_migration_archive (
            shop_key TEXT NOT NULL, client_id INTEGER NOT NULL, revision INTEGER NOT NULL,
            records_json TEXT NOT NULL, digest TEXT NOT NULL, archived_at TEXT NOT NULL,
            PRIMARY KEY(shop_key,client_id,revision))""")

        _migrate_legacy_shop_tenants(conn)

_FEEDBACK_TYPES = {"sent", "send_failed", "accepted", "correction", "withdrawal", "buyer_negative"}
_TICKS_PER_SECOND = 10_000_000
_UNIX_TICKS = 621355968000000000

def _feedback_now_ticks():
    return _UNIX_TICKS + int(time.time() * _TICKS_PER_SECOND)

def _feedback_binding(conn, client_id, requested=None):
    row = conn.execute("SELECT shop_key FROM bot_client_shop_binding WHERE client_id=?", (client_id,)).fetchone()
    bound = str(row["shop_key"] or "").strip() if row else ""
    if not bound or (requested is not None and requested != bound):
        raise HTTPException(status_code=403, detail="反馈同步令牌未绑定该店铺")
    return bound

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
        rows = conn.execute("""SELECT seq,event_id,knowledge_id,event_type,utc_ticks FROM bot_knowledge_v2_tenant_feedback
            WHERE tenant_id=? AND seq>? ORDER BY seq LIMIT 201""", (tenant_id,cursor)).fetchall()
        page = rows[:200]
        # Receipts are tenant-wide, but only the token that registered a device
        # may submit that device's convergence proof.
        registered = (payload.device_id and conn.execute("""SELECT 1 FROM bot_knowledge_v2_tenant_devices
            WHERE tenant_id=? AND device_id=? AND registered_client_id=?""",
            (tenant_id,payload.device_id,client_id)).fetchone())
        if (registered and payload.local_event_count is not None and payload.local_event_count>=0
            and len(payload.local_event_digest)==64 and all(c in "0123456789abcdef" for c in payload.local_event_digest)):
            count,digest,highwater=_feedback_digest(conn,tenant_id,shop_key,cutoff)
            verified=int(not events and payload.epoch==epoch and payload.cursor>=highwater
                         and payload.local_event_count==count and payload.local_event_digest==digest)
            conn.execute("""INSERT INTO bot_knowledge_v2_tenant_feedback_receipts
                (tenant_id,device_id,event_count,event_digest,cursor,verified,received_at)
                VALUES(?,?,?,?,?,?,?) ON CONFLICT(tenant_id,device_id) DO UPDATE SET
                event_count=excluded.event_count,event_digest=excluded.event_digest,cursor=excluded.cursor,
                verified=excluded.verified,received_at=excluded.received_at""",
                (tenant_id,payload.device_id,payload.local_event_count,payload.local_event_digest,
                 payload.cursor,verified,_cp.iso_now()))
        return {"epoch":epoch,"cursor":int(page[-1]["seq"]) if page else cursor,
            "has_more":len(rows)>200,"ack_ids":[e[0] for e in events],
            "events":[{"Id":row["event_id"],"KnowledgeId":row["knowledge_id"],"EventType":row["event_type"],
                       "UtcTicks":row["utc_ticks"]} for row in page]}

_REVISION_FIELDS = {"Id", "KnowledgeId", "MessageRecordId", "Action", "PreviousJson", "CurrentJson", "CreatedAtTicks"}
_REVISION_ACTIONS = {"create", "apply", "rollback", "buyer_direct_apply", "buyer_direct_rollback", "delete", "enable", "disable"}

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
    rows=conn.execute("""SELECT revision_id,row_json,seq FROM bot_knowledge_v2_tenant_revision_history
        WHERE tenant_id=? ORDER BY revision_id""",(tenant_id,))
    digest=hashlib.sha256()
    fields=("KnowledgeId","MessageRecordId","Action","PreviousJson","CurrentJson")
    count=0
    highwater=0
    for row in rows:
        data=json.loads(row["row_json"])
        parts=[row["revision_id"]]+[base64.b64encode(data[f].encode("utf-8")).decode("ascii") for f in fields]+[str(data["CreatedAtTicks"])]
        if count: digest.update(b"\n")
        digest.update("\n".join(parts).encode("utf-8"))
        count+=1
        highwater=max(highwater,row["seq"])
    return count,digest.hexdigest(),highwater

@router.post("/api/runtime/v1/bot-web/knowledge-v2-revision-sync")
def runtime_revision_sync(payload: KnowledgeV2RevisionHistoryInput, request: Request, x_shop_key: str | None = Header(default=None)):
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
            conn.execute("""INSERT INTO bot_knowledge_v2_tenant_devices(tenant_id,device_id,registered_client_id,last_seen_at)
                VALUES(?,?,?,?) ON CONFLICT(tenant_id,device_id)
                DO UPDATE SET registered_client_id=excluded.registered_client_id,last_seen_at=excluded.last_seen_at""",
                (tenant_id,device_id,client_id,_cp.iso_now()))
        seed=conn.execute("SELECT epoch FROM bot_knowledge_v2_feedback_epoch WHERE id=1").fetchone()["epoch"]
        epoch=uuid.uuid5(uuid.UUID(hex=seed),f"revision:{tenant_id}:{shop_key}").hex
        cursor=payload.cursor if payload.epoch==epoch else 0
        prior_highwater=conn.execute("""SELECT COALESCE(MAX(seq),0) AS highwater
            FROM bot_knowledge_v2_tenant_revision_history WHERE tenant_id=?""",
            (tenant_id,)).fetchone()["highwater"]
        reset_required=payload.epoch==epoch and cursor>prior_highwater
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
        registered = (device_id and conn.execute("""SELECT 1 FROM bot_knowledge_v2_tenant_devices
            WHERE tenant_id=? AND device_id=? AND registered_client_id=?""",
            (tenant_id,device_id,client_id)).fetchone())
        if (registered and payload.local_revision_count is not None
            and payload.local_revision_count>=0 and len(payload.local_revision_digest)==64
            and all(c in "0123456789abcdef" for c in payload.local_revision_digest)):
            count,digest,highwater=_revision_digest(conn,tenant_id,shop_key)
            verified=int(not reset_required and not incoming and payload.epoch==epoch and payload.cursor==highwater
                         and payload.local_revision_count==count and payload.local_revision_digest==digest)
            conn.execute("""INSERT INTO bot_knowledge_v2_tenant_revision_receipts
                (tenant_id,device_id,row_count,digest,verified,received_at)
                VALUES(?,?,?,?,?,?) ON CONFLICT(tenant_id,device_id) DO UPDATE SET
                row_count=excluded.row_count,digest=excluded.digest,verified=excluded.verified,
                received_at=excluded.received_at""",(tenant_id,device_id,
                payload.local_revision_count,payload.local_revision_digest,verified,_cp.iso_now()))
        return {"epoch":epoch,"cursor":int(page[-1]["seq"]) if page else cursor,
                "reset_required":reset_required,"has_more":len(rows)>20,
                "ack_ids":[rid for rid,_ in incoming],
                "rows":[json.loads(row["row_json"]) for row in page],
                "source_devices":source_devices,
                "first_reported_by":first_reported_by}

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
        "verified_devices":verified,"collected_at":datetime.now(timezone.utc).isoformat(),
        "devices":items}

_OPERATION_ACTIONS = {"history_status","history_scan","history_resume","revision_generate","revision_list",
    "revision_apply","revision_reject","conflict_list","conflict_resolve","rollback_list","rollback",
    "atomic_list","atomic_history","atomic_revise","atomic_rollback","atomic_conflict_preview","atomic_conflict_batch"}
_OPERATION_MUTATIONS = {"history_scan","history_resume","revision_generate","revision_apply","revision_reject","conflict_resolve","rollback","atomic_revise","atomic_rollback","atomic_conflict_batch"}

@router.get("/api/bot-web/knowledge-v2/devices")
def web_v2_devices(client=Depends(bot_web_console._web_client)):
    from datetime import datetime,timezone,timedelta
    with _cp.db() as conn:
        shop_key=_feedback_binding(conn,int(client["id"]))
        client_id=int(client["id"])
        rows=conn.execute("""SELECT d.device_id,d.last_seen_at,r.event_count,r.event_digest,r.verified,r.received_at
            FROM bot_knowledge_v2_devices d LEFT JOIN bot_knowledge_v2_feedback_receipts r
            ON d.client_id=r.client_id AND d.shop_key=r.shop_key AND d.device_id=r.device_id
            WHERE d.client_id=? AND d.shop_key=? ORDER BY d.last_seen_at DESC LIMIT 30""",(client_id,shop_key)).fetchall()
        count,digest,_=_feedback_digest(conn,client_id,shop_key,_feedback_now_ticks()-180*86400*_TICKS_PER_SECOND)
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
        shop_key=_feedback_binding(conn,client_id)
        if not payload.device_id or not conn.execute("""SELECT 1 FROM bot_knowledge_v2_devices WHERE client_id=?
            AND shop_key=? AND device_id=?""",(client_id,shop_key,payload.device_id)).fetchone():
            raise HTTPException(status_code=400,detail="请选择本店已注册的Windows设备")
        active=conn.execute("""SELECT id FROM bot_commands WHERE client_id=? AND command_type='knowledge_v2_operation'
            AND status IN ('pending','running','cancel_requested')
            AND CASE WHEN json_valid(payload_json) THEN json_extract(payload_json,'$.shop_key') END=?
            ORDER BY id DESC LIMIT 1""",(client_id,shop_key)).fetchone()
        if active:
            raise HTTPException(status_code=409,detail={"message":"本店已有知识操作正在处理","command_id":active["id"]})
        data=payload.model_dump() if hasattr(payload,"model_dump") else payload.dict()
        data["shop_key"]=shop_key
        row=conn.execute("""INSERT INTO bot_commands(client_id,command_type,payload_json,status,result_json,error,created_at)
            VALUES(?, 'knowledge_v2_operation', ?, 'pending', '{}', '', ?)""",
            (client_id,json.dumps(data,ensure_ascii=False),_cp.iso_now()))
        return {"command_id":int(row.lastrowid),"status":"pending"}

@router.get("/api/bot-web/knowledge-v2/operations")
def web_v2_operations(client=Depends(bot_web_console._web_client)):
    with _cp.db() as conn:
        client_id=int(client["id"])
        shop_key=_feedback_binding(conn,client_id)
        rows=conn.execute("""SELECT id,status,payload_json,created_at,completed_at FROM bot_commands WHERE client_id=?
            AND command_type='knowledge_v2_operation'
            AND CASE WHEN json_valid(payload_json) THEN json_extract(payload_json,'$.shop_key') END=?
            ORDER BY id DESC LIMIT 30""",(client_id,shop_key)).fetchall()
    return {"items":[{"command_id":r["id"],"status":r["status"],"action":json.loads(r["payload_json"] or "{}").get("action"),
        "device_id":json.loads(r["payload_json"] or "{}").get("device_id"),
        "created_at":r["created_at"],"updated_at":r["completed_at"]} for r in rows]}

@router.get("/api/bot-web/knowledge-v2/operations/{command_id}")
def web_v2_operation_status(command_id:int,client=Depends(bot_web_console._web_client)):
    with _cp.db() as conn:
        client_id=int(client["id"])
        shop_key=_feedback_binding(conn,client_id)
        row=conn.execute("""SELECT status,result_json,error,payload_json,created_at,completed_at FROM bot_commands
            WHERE id=? AND client_id=? AND command_type='knowledge_v2_operation'
            AND CASE WHEN json_valid(payload_json) THEN json_extract(payload_json,'$.shop_key') END=?""",
            (command_id,client_id,shop_key)).fetchone()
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
        shop_key=_feedback_binding(conn,client_id)
        row=conn.execute("""SELECT status,payload_json FROM bot_commands WHERE id=? AND client_id=?
            AND command_type='knowledge_v2_operation'
            AND CASE WHEN json_valid(payload_json) THEN json_extract(payload_json,'$.shop_key') END=?""",
            (command_id,client_id,shop_key)).fetchone()
        if not row:
            raise HTTPException(status_code=404,detail="知识操作不存在")
        if row["status"]=="pending":
            status="cancelled"
        elif row["status"] in ("running","cancel_requested") and json.loads(row["payload_json"]).get("action") in ("history_scan","history_resume","revision_generate"):
            status="cancel_requested"
        else:
            raise HTTPException(status_code=409,detail="操作已结束或不可中断")
        conn.execute("UPDATE bot_commands SET status=?,completed_at=? WHERE id=? AND client_id=?",
            (status,_cp.iso_now(),command_id,int(client["id"])))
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
        shop_key=_feedback_binding(conn,client_id)
        row=conn.execute("""SELECT status,completed_at FROM bot_commands WHERE id=? AND client_id=?
            AND command_type='knowledge_v2_operation'
            AND CASE WHEN json_valid(payload_json) THEN json_extract(payload_json,'$.shop_key') END=?""",
            (command_id,client_id,shop_key)).fetchone()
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
            ("执行结果未知，请检查当前知识或原设备断点",_cp.iso_now(),command_id,int(client["id"])))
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
