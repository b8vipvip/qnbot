from __future__ import annotations

import asyncio
import base64
import hashlib
import hmac
import json
import mimetypes
import re
import threading
import uuid
from datetime import datetime, timezone
from typing import Any, Dict, List, Optional

from fastapi import APIRouter, Depends, HTTPException, Query, Request
from pydantic import BaseModel, Field

import bot_web_console as core


router = APIRouter()
_IMAGE_KNOWLEDGE_LOCK = threading.RLock()
_MAX_IMAGE_PIXELS = 25_000_000
_MAX_IMAGE_SYNC_RAW_BYTES = 8 * 1024 * 1024
_MAX_IMAGE_SYNC_BASE64_CHARS = 11_184_812


def install(control_plane: Any) -> None:
    control_plane.app.include_router(router)


def _current_image_revision(conn, client_id: int, shop_key: str) -> int:
    state = conn.execute(
        "SELECT revision FROM bot_web_image_knowledge_sync_state WHERE client_id=? AND shop_key=?",
        (client_id, shop_key),
    ).fetchone()
    entries = conn.execute(
        "SELECT COALESCE(MAX(revision),0) AS revision FROM bot_web_image_knowledge WHERE client_id=? AND shop_key=?",
        (client_id, shop_key),
    ).fetchone()
    tombstones = conn.execute(
        "SELECT COALESCE(MAX(revision),0) AS revision FROM bot_web_image_knowledge_tombstones WHERE client_id=? AND shop_key=?",
        (client_id, shop_key),
    ).fetchone()
    return max(
        int(state["revision"] or 0) if state else 0,
        int(entries["revision"] or 0) if entries else 0,
        int(tombstones["revision"] or 0) if tombstones else 0,
    )


def init_db() -> None:
    cp = core._cp
    with cp.db() as conn:
        conn.executescript(
            """
            CREATE TABLE IF NOT EXISTS bot_web_image_knowledge (
                id TEXT PRIMARY KEY NOT NULL,
                client_id INTEGER NOT NULL,
                shop_key TEXT NOT NULL DEFAULT '',
                seller TEXT NOT NULL DEFAULT '',
                image_name TEXT NOT NULL,
                mime_type TEXT NOT NULL,
                image_sha256 TEXT NOT NULL,
                image_bytes BLOB NOT NULL,
                ocr_text TEXT NOT NULL DEFAULT '',
                hit_info TEXT NOT NULL DEFAULT '',
                description TEXT NOT NULL DEFAULT '',
                enabled INTEGER NOT NULL DEFAULT 1,
                revision INTEGER NOT NULL DEFAULT 0,
                updated_by TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                UNIQUE(client_id, shop_key, image_sha256),
                FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS bot_conversation_reads (
                client_id INTEGER NOT NULL,
                seller TEXT NOT NULL,
                buyer TEXT NOT NULL,
                last_read_message_id INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL,
                PRIMARY KEY(client_id, seller, buyer),
                FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_bot_conversation_reads
            ON bot_conversation_reads(client_id, seller, buyer);
            """
        )

        columns = {row["name"] for row in conn.execute("PRAGMA table_info(bot_web_image_knowledge)").fetchall()}
        for name, declaration in (
            ("shop_key", "TEXT NOT NULL DEFAULT ''"),
            ("seller", "TEXT NOT NULL DEFAULT ''"),
            ("revision", "INTEGER NOT NULL DEFAULT 0"),
            ("updated_by", "TEXT NOT NULL DEFAULT ''"),
            ("hit_info", "TEXT NOT NULL DEFAULT ''"),
        ):
            if name not in columns:
                conn.execute(f"ALTER TABLE bot_web_image_knowledge ADD COLUMN {name} {declaration}")
        table_info = conn.execute(
            "SELECT sql FROM sqlite_master WHERE type='table' AND name='bot_web_image_knowledge'"
        ).fetchone()
        table_sql = " ".join(str(table_info["sql"] or "").lower().split()) if table_info else ""
        if "unique(client_id, image_sha256)" in table_sql:
            # Replace the earlier client_id-only uniqueness constraint. The old
            # rows stay intact (including quarantined ShopKey-less rows), but a
            # digest in one ShopKey no longer blocks the same image in another.
            conn.execute("ALTER TABLE bot_web_image_knowledge RENAME TO bot_web_image_knowledge_legacy_unique")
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
                    hit_info TEXT NOT NULL DEFAULT '',
                    description TEXT NOT NULL DEFAULT '',
                    enabled INTEGER NOT NULL DEFAULT 1,
                    revision INTEGER NOT NULL DEFAULT 0,
                    updated_by TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    UNIQUE(client_id,shop_key,image_sha256),
                    FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
                )"""
            )
            conn.execute(
                """INSERT INTO bot_web_image_knowledge
                   (id,client_id,shop_key,seller,image_name,mime_type,image_sha256,image_bytes,ocr_text,hit_info,
                    description,enabled,revision,updated_by,created_at,updated_at)
                   SELECT id,client_id,shop_key,seller,image_name,mime_type,image_sha256,image_bytes,ocr_text,hit_info,
                          description,enabled,revision,updated_by,created_at,updated_at
                   FROM bot_web_image_knowledge_legacy_unique"""
            )
            conn.execute("DROP TABLE bot_web_image_knowledge_legacy_unique")

        conn.execute(
            """CREATE INDEX IF NOT EXISTS idx_bot_web_image_knowledge_scope_updated
               ON bot_web_image_knowledge(client_id,shop_key,seller,updated_at DESC)"""
        )
        conn.execute(
            """CREATE INDEX IF NOT EXISTS idx_bot_web_image_knowledge_scope_revision
               ON bot_web_image_knowledge(client_id,shop_key,revision)"""
        )
        conn.executescript(
            """
            CREATE TABLE IF NOT EXISTS bot_web_image_knowledge_sync_state (
                client_id INTEGER NOT NULL,
                shop_key TEXT NOT NULL,
                revision INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL,
                PRIMARY KEY(client_id,shop_key),
                FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS bot_web_image_knowledge_tombstones (
                client_id INTEGER NOT NULL,
                shop_key TEXT NOT NULL,
                id TEXT NOT NULL,
                revision INTEGER NOT NULL,
                deleted_at TEXT NOT NULL,
                updated_by TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(client_id,shop_key,id),
                FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_bot_web_image_knowledge_scope
            ON bot_web_image_knowledge(client_id,shop_key,updated_at);
            CREATE INDEX IF NOT EXISTS idx_bot_web_image_knowledge_tombstones_scope
            ON bot_web_image_knowledge_tombstones(client_id,shop_key,revision);
            """
        )

        # Recover the revision stream from durable rows if an older backup omitted
        # the cursor table or left shop-scoped rows at revision 0. Assign unique
        # revisions in timestamp order so paged clients cannot skip same-revision rows.
        legacy_events = []
        for row in conn.execute(
            """SELECT id,client_id,shop_key,updated_at AS event_at
               FROM bot_web_image_knowledge
               WHERE shop_key<>'' AND revision<=0"""
        ).fetchall():
            legacy_events.append((str(row["event_at"] or ""), "upsert", row))
        for row in conn.execute(
            """SELECT id,client_id,shop_key,deleted_at AS event_at
               FROM bot_web_image_knowledge_tombstones
               WHERE shop_key<>'' AND revision<=0"""
        ).fetchall():
            legacy_events.append((str(row["event_at"] or ""), "delete", row))
        for _, kind, row in sorted(legacy_events, key=lambda item: (item[0], item[1], str(item[2]["id"]))):
            client_id = int(row["client_id"])
            shop_key = str(row["shop_key"])
            revision = _current_image_revision(conn, client_id, shop_key) + 1
            if kind == "upsert":
                conn.execute(
                    "UPDATE bot_web_image_knowledge SET revision=? WHERE client_id=? AND shop_key=? AND id=? AND revision<=0",
                    (revision, client_id, shop_key, row["id"]),
                )
            else:
                conn.execute(
                    "UPDATE bot_web_image_knowledge_tombstones SET revision=? WHERE client_id=? AND shop_key=? AND id=? AND revision<=0",
                    (revision, client_id, shop_key, row["id"]),
                )
            conn.execute(
                """INSERT INTO bot_web_image_knowledge_sync_state(client_id,shop_key,revision,updated_at)
                   VALUES(?,?,?,?) ON CONFLICT(client_id,shop_key) DO UPDATE SET
                   revision=MAX(bot_web_image_knowledge_sync_state.revision,excluded.revision),
                   updated_at=excluded.updated_at""",
                (client_id, shop_key, revision, _now()),
            )
        # Legacy rows from the earlier client_id-only schema have no provable ShopKey.
        # Do not attach them to the token's current binding: the token may have been
        # rebound before this migration. Keep them quarantined and preserve the bytes.
        try:
            legacy_count = conn.execute(
                "SELECT COUNT(*) AS count FROM bot_web_image_knowledge WHERE shop_key=''"
            ).fetchone()["count"]
            if legacy_count:
                core.logger.warning(
                    "bot_web_image_knowledge_legacy_quarantined client_id_scoped_rows=%s",
                    int(legacy_count),
                )
        except Exception:
            pass


def _now() -> str:
    return core._now()


def _json(value: Any) -> str:
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))



def _safe_text(value: Any, limit: int) -> str:
    text = str(value or "").replace("\x00", "").strip()
    return text if len(text) <= limit else text[:limit]


def _safe_image_id(value: Any, *, allow_empty: bool = False) -> str:
    image_id = _safe_text(value, 80)
    if not image_id:
        if allow_empty:
            return ""
        raise HTTPException(status_code=400, detail="图片知识ID不能为空")
    if not all(
        ("a" <= char <= "z") or ("A" <= char <= "Z") or ("0" <= char <= "9")
        or char in "-_"
        for char in image_id
    ):
        raise HTTPException(status_code=400, detail="图片知识ID只能包含字母、数字、连字符和下划线")
    return image_id


def _sync_revision(value: Any, field: str) -> int:
    # base_revision is a JSON integer on the Windows wire contract. Python's int()
    # silently truncates floats and accepts bool (a subclass of int), which can turn
    # malformed input into a valid CAS revision and overwrite a newer cloud row.
    if value is None:
        return 0
    if isinstance(value, bool) or not isinstance(value, int):
        raise HTTPException(status_code=400, detail=f"图片知识{field}必须是整数")
    if value < 0:
        raise HTTPException(status_code=400, detail=f"图片知识{field}不能为负数")
    return value


def _sync_timestamp(value: Any, field: str, fallback: str) -> str:
    raw = _safe_text(value, 64)
    if not raw:
        return fallback
    try:
        normalized = raw[:-1] + "+00:00" if raw.endswith(("Z", "z")) else raw
        parsed = datetime.fromisoformat(normalized)
        if parsed.tzinfo is None or parsed.utcoffset() is None:
            raise ValueError("timezone is required")
        return parsed.astimezone(timezone.utc).isoformat(timespec="microseconds").replace("+00:00", "Z")
    except (TypeError, ValueError, OverflowError):
        raise HTTPException(status_code=400, detail=f"图片知识{field}必须是带时区的ISO-8601时间")


class ImageKnowledgeSaveInput(BaseModel):
    id: str = Field(default="", max_length=80)
    shop_key: str = Field(min_length=1, max_length=64)
    seller: str = Field(min_length=1, max_length=160)
    base_revision: Any = 0
    image_name: str = Field(default="", max_length=180)
    mime_type: str = Field(min_length=1, max_length=40)
    image_sha256: str = Field(min_length=64, max_length=64)
    image_base64: str = Field(min_length=16, max_length=12 * 1024 * 1024)
    ocr_text: str = Field(default="", max_length=12000)
    hit_info: str = Field(default="", max_length=12016)
    description: str = Field(default="", max_length=1200)
    enabled: bool = True


class ImageKnowledgeLegacyMigrationInput(BaseModel):
    shop_key: str = Field(min_length=1, max_length=64)
    seller: str = Field(min_length=1, max_length=160)
    confirmed: bool = False


class ImageKnowledgeSyncInput(BaseModel):
    shop_key: str = Field(min_length=1, max_length=64)
    seller: str = Field(min_length=1, max_length=160)
    since_revision: Any = 0
    upserts: List[Dict[str, Any]] = Field(default_factory=list, max_length=5)
    deletes: List[Dict[str, Any]] = Field(default_factory=list, max_length=50)
    known_images: List[Dict[str, Any]] = Field(default_factory=list, max_length=10000)


class ConversationReadInput(BaseModel):
    seller: str = Field(min_length=1, max_length=120)
    buyer: str = Field(min_length=1, max_length=120)
    message_id: int = Field(default=0, ge=0)


_MAX_IMAGE_KNOWLEDGE_JSON_BODY_BYTES = 13 * 1024 * 1024


async def _parse_bounded_json_body(request: Request, model: Any, max_bytes: int):
    import runtime_ocr
    raw = await runtime_ocr._read_bounded_body(request, max_bytes)
    if not raw:
        raise HTTPException(status_code=400, detail="图片知识请求体不能为空")
    try:
        return model.parse_raw(raw)
    except Exception:
        raise HTTPException(status_code=422, detail="图片知识请求JSON格式或字段不合法")


def _require_image_shop_scope(client_id: int, shop_key: str, seller: str, conn=None) -> str:
    import bot_client_shop_binding as shop_binding
    shop_key = _safe_text(shop_key, 64)
    seller = _safe_text(seller, 160)
    if not shop_key or not seller:
        raise HTTPException(status_code=400, detail="图片知识必须指定ShopKey和客服账号")
    if conn is None:
        with core._cp.db() as owned:
            return _require_image_shop_scope(client_id, shop_key, seller, owned)
    # The ShopKey authorization registry maps the presented stable shop identity
    # to exactly one runtime data principal. Validate inside the same transaction.
    binding = conn.execute(
        "SELECT shop_identity_key,seller,runtime_client_id,enabled FROM bot_shop_authorizations WHERE shop_identity_key=?",
        (shop_key,),
    ).fetchone()
    if not binding or not bool(binding["enabled"]):
        raise HTTPException(status_code=403, detail="当前店铺尚未完成有效 ShopKey 授权")
    if int(binding["runtime_client_id"]) != int(client_id):
        raise HTTPException(status_code=403, detail={"code":"shop_scope_mismatch","message":"图片知识请求的店铺身份与授权主体不一致"})
    canonical = str(binding["seller"] or "").strip()
    known = []
    state = conn.execute(
        "SELECT seller_nicks_json FROM bot_client_state WHERE client_id=?",
        (client_id,),
    ).fetchone()
    if state:
        try:
            values = json.loads(state["seller_nicks_json"] or "[]")
            if isinstance(values, list):
                known = [str(x or "").strip() for x in values if str(x or "").strip()]
        except Exception:
            known = []
    matches = (canonical and shop_binding._seller_identity_matches(seller, canonical)) or any(
        shop_binding._seller_identity_matches(seller, value) for value in known
    )
    if not matches:
        raise HTTPException(status_code=409, detail={"code":"seller_scope_mismatch","message":"客服账号不属于当前 ShopKey 授权的店铺"})
    return canonical or seller


def _next_image_revision(conn, client_id: int, shop_key: str) -> int:
    revision = _current_image_revision(conn, client_id, shop_key) + 1
    conn.execute(
        """INSERT INTO bot_web_image_knowledge_sync_state(client_id,shop_key,revision,updated_at)
           VALUES(?,?,?,?) ON CONFLICT(client_id,shop_key) DO UPDATE SET
           revision=excluded.revision,updated_at=excluded.updated_at""",
        (client_id, shop_key, revision, _now()),
    )
    return revision


def _normalize_image_hit_term(value: str) -> str:
    normalized = str(value or "").strip().lower()
    normalized = re.sub(
        r"(?<![a-z0-9])(?=[a-z0-9_-]{5,}(?![a-z0-9]))(?=[a-z0-9_-]*\d)[a-z0-9_-]+",
        " ",
        normalized,
    )
    normalized = re.sub(r"(?<!\d)\d{4,}(?!\d)", " ", normalized)
    return re.sub(r"[\W_]+", "", normalized, flags=re.UNICODE)


def _validate_image_hit_info(value: str) -> None:
    # Each non-empty line is an OR alternative; every pipe-separated term on
    # that line is required. Legacy positive labels are accepted but ignored.
    if not str(value or "").strip():
        return
    has_rule = False
    for raw_line in re.split(r"[\r\n]+", str(value or "")):
        line = raw_line.strip()
        if not line or line.startswith("#"):
            continue
        separators = [position for position in (line.find(":"), line.find("：")) if position > 0]
        separator = min(separators) if separators else -1
        if separator > 0:
            prefix = line[:separator].strip().lower()
            if prefix in {"排除", "不包含", "exclude"}:
                raise HTTPException(
                    status_code=400,
                    detail="命中信息不再支持排除规则，请改为正向关键词组合",
                )
            if prefix in {"必须包含", "必含", "required", "任一", "任一命中", "any"}:
                line = line[separator + 1:].strip()
        raw_terms = re.split(r"[|｜]", line)
        terms = [_normalize_image_hit_term(term) for term in raw_terms]
        if not terms or any(len(term) < 2 for term in terms):
            raise HTTPException(
                status_code=400,
                detail="命中信息规则无效：每行至少一个关键词，同一行用 | 分隔的关键词必须全部有效",
            )
        has_rule = True
    if not has_rule:
        raise HTTPException(
            status_code=400,
            detail="命中信息规则无效：至少需要一条有效规则",
        )


def _validate_image_sync_payload_size(upserts: List[Dict[str, Any]]) -> int:
    total_chars = 0
    total_raw_bytes = 0
    for item in upserts or []:
        image_base64 = item.get("image_base64")
        if not isinstance(image_base64, str):
            raise HTTPException(status_code=400, detail="图片知识同步缺少有效的Base64图片数据")
        if not image_base64:
            continue
        total_chars += len(image_base64)
        if total_chars > _MAX_IMAGE_SYNC_BASE64_CHARS:
            raise HTTPException(status_code=413, detail="单次图片知识同步的Base64数据超过8 MB原图预算")
        padding = 2 if image_base64.endswith("==") else (1 if image_base64.endswith("=") else 0)
        total_raw_bytes += max(0, (len(image_base64) * 3) // 4 - padding)
        if total_raw_bytes > _MAX_IMAGE_SYNC_RAW_BYTES:
            raise HTTPException(status_code=413, detail="单次图片知识同步的原图总量超过8 MB限制")
    return total_raw_bytes


def _decode_image_payload(image_base64: str, mime_type: str, expected_sha: str):
    try:
        raw = base64.b64decode(image_base64, validate=True)
    except Exception:
        raise HTTPException(status_code=400, detail="图片数据编码无效")
    if not raw or len(raw) > 8 * 1024 * 1024:
        raise HTTPException(status_code=413, detail="图片必须为 1 字节至 8 MB")
    digest = hashlib.sha256(raw).hexdigest()
    if digest.lower() != str(expected_sha or "").lower():
        raise HTTPException(status_code=409, detail="图片文件与 OCR 识别结果不一致，请重新上传识别")
    from PIL import Image
    import io
    try:
        with Image.open(io.BytesIO(raw)) as image:
            width, height = image.size
            if width <= 0 or height <= 0 or width * height > _MAX_IMAGE_PIXELS:
                raise HTTPException(status_code=413, detail="图片分辨率无效或超过 2500 万像素限制")
            image.verify()
            detected = Image.MIME.get(image.format)
    except HTTPException:
        raise
    except Exception:
        raise HTTPException(status_code=422, detail="图片格式无效或文件损坏")
    allowed = {"image/jpeg", "image/png", "image/webp", "image/gif"}
    mime = str(mime_type or "").lower()
    if mime not in allowed or detected not in allowed or detected != mime:
        raise HTTPException(status_code=415, detail="图片 MIME 类型与文件内容不匹配")
    return raw, digest, mime


def _image_row_payload(row, include_bytes: bool = True) -> Dict[str, Any]:
    item = {
        "id": row["id"],
        "image_name": row["image_name"],
        "mime_type": row["mime_type"],
        "image_sha256": row["image_sha256"],
        "ocr_text": row["ocr_text"] or "",
        "hit_info": row["hit_info"] or "",
        "description": row["description"] or "",
        "enabled": bool(row["enabled"]),
        "revision": int(row["revision"] or 0),
        "updated_at": row["updated_at"],
    }
    if include_bytes:
        item["image_base64"] = base64.b64encode(bytes(row["image_bytes"])).decode("ascii")
    return item


def _image_tombstone_payload(row) -> Dict[str, Any]:
    return {"id": row["id"], "revision": int(row["revision"] or 0), "deleted_at": row["deleted_at"]}


@router.post("/api/bot-web/image-knowledge/recognize")
async def web_image_knowledge_recognize(request: Request, client: Dict[str, Any] = Depends(core._web_client)):
    import runtime_ocr
    raw = await runtime_ocr._read_bounded_body(request, 8 * 1024 * 1024)
    if not raw:
        raise HTTPException(status_code=413, detail="图片必须为 1 字节至 8 MB")
    settings = runtime_ocr._current_settings()
    if not settings.get("enabled", True):
        raise HTTPException(status_code=503, detail="服务端 OCR 当前已关闭")
    try:
        await runtime_ocr._acquire_ocr_slot(int(settings.get("max_concurrency", 2)))
        try:
            result = await asyncio.to_thread(runtime_ocr._run_ocr, raw)
        finally:
            runtime_ocr._release_ocr_slot()
    except HTTPException:
        raise
    except Exception as exc:
        raise HTTPException(status_code=422, detail="服务端 OCR 识别失败：" + str(exc)[:240])
    return {
        "ok": True,
        "text": str(result.get("text") or ""),
        "confidence": float(result.get("confidence") or 0),
        "elapsed_ms": int(result.get("elapsedMs") or 0),
        "engine": str(result.get("engine") or "RapidOCR/ONNXRuntime"),
        "image_sha256": hashlib.sha256(raw).hexdigest(),
    }


@router.get("/api/bot-web/image-knowledge")
def web_image_knowledge_list(
    shop_key: str = Query(..., min_length=1, max_length=64),
    seller: str = Query(..., min_length=1, max_length=160),
    client: Dict[str, Any] = Depends(core._web_client),
):
    client_id = int(client["id"])
    with core._cp.db() as conn:
        conn.execute("BEGIN")
        canonical = _require_image_shop_scope(client_id, shop_key, seller, conn)
        rows = conn.execute(
            """SELECT id,shop_key,seller,image_name,mime_type,image_sha256,ocr_text,hit_info,description,
                      enabled,revision,created_at,updated_at
               FROM bot_web_image_knowledge WHERE client_id=? AND shop_key=? AND seller=?
               ORDER BY updated_at DESC""",
            (client_id, shop_key, canonical),
        ).fetchall()
        state = conn.execute(
            "SELECT revision FROM bot_web_image_knowledge_sync_state WHERE client_id=? AND shop_key=?",
            (client_id, shop_key),
        ).fetchone()
        legacy_unbound_count = conn.execute(
            "SELECT COUNT(*) AS count FROM bot_web_image_knowledge WHERE client_id=? AND shop_key=''",
            (client_id,),
        ).fetchone()["count"]
    return {"shop_key": shop_key, "seller": canonical, "revision": int(state["revision"] or 0) if state else 0,
            "legacy_unbound_count": int(legacy_unbound_count or 0), "items": [dict(row) for row in rows]}


@router.get("/api/bot-web/image-knowledge/{image_id}/image")
def web_image_knowledge_image(
    image_id: str,
    shop_key: str = Query(..., min_length=1, max_length=64),
    seller: str = Query(..., min_length=1, max_length=160),
    client: Dict[str, Any] = Depends(core._web_client),
):
    client_id = int(client["id"])
    image_id = _safe_image_id(image_id)
    with core._cp.db() as conn:
        conn.execute("BEGIN")
        canonical = _require_image_shop_scope(client_id, shop_key, seller, conn)
        row = conn.execute(
            "SELECT mime_type,image_bytes FROM bot_web_image_knowledge WHERE client_id=? AND shop_key=? AND seller=? AND id=?",
            (client_id, shop_key, canonical, image_id),
        ).fetchone()
    if not row:
        raise HTTPException(status_code=404, detail="图片知识不存在")
    return {"mime_type": row["mime_type"], "image_base64": base64.b64encode(bytes(row["image_bytes"])).decode("ascii")}


def web_image_knowledge_save(data: ImageKnowledgeSaveInput, client: Dict[str, Any]):
    client_id = int(client["id"])
    base_revision = _sync_revision(data.base_revision, "base_revision")
    # Fail scope mismatches before decoding a potentially large image; the same
    # binding is rechecked under BEGIN IMMEDIATE before any database mutation.
    _require_image_shop_scope(client_id, data.shop_key, data.seller)
    image_id = _safe_image_id(data.id, allow_empty=True) or uuid.uuid4().hex
    raw, digest, mime = _decode_image_payload(data.image_base64, data.mime_type, data.image_sha256)
    name = _safe_text(data.image_name, 180) or "图片-" + digest[:12] + (mimetypes.guess_extension(mime) or ".img")
    hit_info = _safe_text(data.hit_info, 12016)
    _validate_image_hit_info(hit_info)
    # Description is intentionally optional: OCR-only automatic imports remain
    # valid when every configured upstream vision endpoint is unavailable.
    description = _safe_text(data.description, 1200)
    now = _now()
    with _IMAGE_KNOWLEDGE_LOCK, core._cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        canonical = _require_image_shop_scope(client_id, data.shop_key, data.seller, conn)
        global_id = conn.execute(
            "SELECT client_id,shop_key FROM bot_web_image_knowledge WHERE id=?",
            (image_id,),
        ).fetchone()
        if global_id and (int(global_id["client_id"]) != client_id or str(global_id["shop_key"] or "") != data.shop_key):
            raise HTTPException(status_code=409, detail="图片知识ID已属于其他客户端或店铺")
        current = conn.execute(
            "SELECT revision FROM bot_web_image_knowledge WHERE client_id=? AND shop_key=? AND seller=? AND id=?",
            (client_id, data.shop_key, canonical, image_id),
        ).fetchone()
        tombstone = conn.execute(
            "SELECT revision FROM bot_web_image_knowledge_tombstones WHERE client_id=? AND shop_key=? AND id=?",
            (client_id, data.shop_key, image_id),
        ).fetchone()
        current_revision = max(
            int(current["revision"] or 0) if current else 0,
            int(tombstone["revision"] or 0) if tombstone else 0,
        )
        if current_revision != base_revision:
            raise HTTPException(status_code=409, detail={"code":"image_knowledge_revision_conflict","message":"图片知识已在另一端更新，请刷新后重新编辑","current_revision":current_revision})
        duplicate = conn.execute(
            "SELECT id FROM bot_web_image_knowledge WHERE client_id=? AND shop_key=? AND image_sha256=? AND id<>?",
            (client_id, data.shop_key, digest, image_id),
        ).fetchone()
        if duplicate:
            raise HTTPException(status_code=409, detail="当前店铺已存在相同图片，请编辑已有图片知识")
        revision = _next_image_revision(conn, client_id, data.shop_key)
        conn.execute(
            """INSERT INTO bot_web_image_knowledge
               (id,client_id,shop_key,seller,image_name,mime_type,image_sha256,image_bytes,ocr_text,hit_info,description,
                enabled,revision,updated_by,created_at,updated_at)
               VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
               ON CONFLICT(id) DO UPDATE SET
                 shop_key=excluded.shop_key,seller=excluded.seller,image_name=excluded.image_name,
                 mime_type=excluded.mime_type,image_sha256=excluded.image_sha256,image_bytes=excluded.image_bytes,
                 ocr_text=excluded.ocr_text,hit_info=excluded.hit_info,description=excluded.description,enabled=excluded.enabled,
                 revision=excluded.revision,updated_by=excluded.updated_by,updated_at=excluded.updated_at
               WHERE bot_web_image_knowledge.client_id=excluded.client_id
                 AND bot_web_image_knowledge.shop_key=excluded.shop_key""",
            (image_id, client_id, data.shop_key, canonical, name, mime, digest, raw, data.ocr_text.strip(),
             hit_info, description, 1 if data.enabled else 0, revision, "web", now, now),
        )
        conn.execute(
            "DELETE FROM bot_web_image_knowledge_tombstones WHERE client_id=? AND shop_key=? AND id=?",
            (client_id, data.shop_key, image_id),
        )
    return {"ok": True, "id": image_id, "shop_key": data.shop_key, "seller": canonical,
            "image_name": name, "image_sha256": digest, "revision": revision, "updated_at": now}


@router.post("/api/bot-web/image-knowledge")
async def web_image_knowledge_save_http(
    request: Request, client: Dict[str, Any] = Depends(core._web_client)
):
    data = await _parse_bounded_json_body(
        request, ImageKnowledgeSaveInput, _MAX_IMAGE_KNOWLEDGE_JSON_BODY_BYTES
    )
    return web_image_knowledge_save(data, client)


@router.delete("/api/bot-web/image-knowledge/{image_id}")
def web_image_knowledge_delete(
    image_id: str,
    shop_key: str = Query(..., min_length=1, max_length=64),
    seller: str = Query(..., min_length=1, max_length=160),
    expected_revision: int = Query(0, ge=0),
    client: Dict[str, Any] = Depends(core._web_client),
):
    client_id = int(client["id"])
    image_id = _safe_image_id(image_id)
    now = _now()
    with _IMAGE_KNOWLEDGE_LOCK, core._cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        canonical = _require_image_shop_scope(client_id, shop_key, seller, conn)
        row = conn.execute(
            "SELECT revision FROM bot_web_image_knowledge WHERE client_id=? AND shop_key=? AND seller=? AND id=?",
            (client_id, shop_key, canonical, image_id),
        ).fetchone()
        if not row:
            raise HTTPException(status_code=404, detail="图片知识不存在")
        tombstone = conn.execute(
            "SELECT revision FROM bot_web_image_knowledge_tombstones WHERE client_id=? AND shop_key=? AND id=?",
            (client_id, shop_key, image_id),
        ).fetchone()
        current_revision = max(
            int(row["revision"] or 0),
            int(tombstone["revision"] or 0) if tombstone else 0,
        )
        if current_revision != expected_revision:
            raise HTTPException(status_code=409, detail={"code":"image_knowledge_revision_conflict","message":"图片知识已在另一端更新，请刷新后重试","current_revision":current_revision})
        revision = _next_image_revision(conn, client_id, shop_key)
        conn.execute(
            "DELETE FROM bot_web_image_knowledge WHERE client_id=? AND shop_key=? AND seller=? AND id=?",
            (client_id, shop_key, canonical, image_id),
        )
        conn.execute(
            """INSERT INTO bot_web_image_knowledge_tombstones(client_id,shop_key,id,revision,deleted_at,updated_by)
               VALUES(?,?,?,?,?,'web')
               ON CONFLICT(client_id,shop_key,id) DO UPDATE SET
                 revision=excluded.revision,deleted_at=excluded.deleted_at,updated_by=excluded.updated_by""",
            (client_id, shop_key, image_id, revision, now),
        )
    return {"ok": True, "revision": revision}


@router.post("/api/bot-web/image-knowledge/migrate-legacy")
def web_image_knowledge_migrate_legacy(
    data: ImageKnowledgeLegacyMigrationInput,
    client: Dict[str, Any] = Depends(core._web_client),
):
    if not data.confirmed:
        raise HTTPException(status_code=400, detail="迁移旧版图片知识必须明确确认归属当前店铺")
    client_id = int(client["id"])
    migrated = []
    skipped_duplicates = []
    now = _now()
    with _IMAGE_KNOWLEDGE_LOCK, core._cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        canonical = _require_image_shop_scope(client_id, data.shop_key, data.seller, conn)
        legacy_rows = conn.execute(
            """SELECT id,image_sha256 FROM bot_web_image_knowledge
               WHERE client_id=? AND shop_key='' ORDER BY created_at ASC""",
            (client_id,),
        ).fetchall()
        for row in legacy_rows:
            duplicate = conn.execute(
                """SELECT id FROM bot_web_image_knowledge
                   WHERE client_id=? AND shop_key=? AND image_sha256=?""",
                (client_id, data.shop_key, row["image_sha256"]),
            ).fetchone()
            if duplicate:
                skipped_duplicates.append({"legacy_id": row["id"], "existing_id": duplicate["id"]})
                continue
            revision = _next_image_revision(conn, client_id, data.shop_key)
            cursor = conn.execute(
                """UPDATE bot_web_image_knowledge
                   SET shop_key=?,seller=?,revision=?,updated_by='manual-legacy-migration',updated_at=?
                   WHERE client_id=? AND id=? AND shop_key=''""",
                (data.shop_key, canonical, revision, now, client_id, row["id"]),
            )
            if cursor.rowcount:
                conn.execute(
                    "DELETE FROM bot_web_image_knowledge_tombstones WHERE client_id=? AND shop_key=? AND id=?",
                    (client_id, data.shop_key, row["id"]),
                )
                migrated.append(row["id"])
    return {
        "ok": True,
        "shop_key": data.shop_key,
        "migrated_count": len(migrated),
        "migrated_ids": migrated,
        "skipped_duplicates": skipped_duplicates,
    }


def runtime_image_knowledge_sync(
    data: ImageKnowledgeSyncInput,
    request: Request,
    client: Dict[str, Any],
):
    client_id = int(client["id"])
    header_shop_key = (request.headers.get("x-shop-key") or "").strip()
    if header_shop_key != data.shop_key:
        raise HTTPException(status_code=409, detail="X-Shop-Key 与图片知识同步载荷不一致")
    since_revision = _sync_revision(data.since_revision, "since_revision")
    _validate_image_sync_payload_size(data.upserts)
    # The client advertises hashes already present on disk. Matching cloud
    # images can then be acknowledged as metadata-only deltas, avoiding a
    # Base64 download on every revision replay.
    known_image_hashes = {
        _safe_text(item.get("image_sha256"), 64).lower()
        for item in (getattr(data, "known_images", None) or [])
        if isinstance(item, dict) and item.get("image_sha256")
    }
    def client_has_image(row) -> bool:
        return str(row["image_sha256"] or "").lower() in known_image_hashes

    conflicts: List[Dict[str, Any]] = []
    acknowledged: List[Dict[str, Any]] = []
    needs_blob: List[Dict[str, str]] = []
    with _IMAGE_KNOWLEDGE_LOCK, core._cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        canonical = _require_image_shop_scope(client_id, data.shop_key, data.seller, conn)
        initial_revision = _current_image_revision(conn, client_id, data.shop_key)
        for item in data.upserts:
            image_id = _safe_image_id(item.get("id"))
            base_revision = _sync_revision(item.get("base_revision"), "base_revision")
            expected_sha = _safe_text(item.get("image_sha256"), 64).lower()
            if not re.fullmatch(r"[0-9a-f]{64}", expected_sha):
                raise HTTPException(status_code=400, detail="图片知识SHA-256格式无效")
            image_base64 = item.get("image_base64") or ""
            if not isinstance(image_base64, str):
                raise HTTPException(status_code=400, detail="图片知识同步缺少有效的Base64图片数据")
            global_id = conn.execute(
                "SELECT client_id,shop_key FROM bot_web_image_knowledge WHERE id=?",
                (image_id,),
            ).fetchone()
            if global_id and (int(global_id["client_id"]) != client_id or str(global_id["shop_key"] or "") != data.shop_key):
                raise HTTPException(status_code=409, detail="图片知识ID已属于其他客户端或店铺")
            current = conn.execute(
                "SELECT * FROM bot_web_image_knowledge WHERE client_id=? AND shop_key=? AND seller=? AND id=?",
                (client_id, data.shop_key, canonical, image_id),
            ).fetchone()
            tombstone = conn.execute(
                "SELECT * FROM bot_web_image_knowledge_tombstones WHERE client_id=? AND shop_key=? AND id=?",
                (client_id, data.shop_key, image_id),
            ).fetchone()
            current_row_revision = int(current["revision"] or 0) if current else 0
            tombstone_revision = int(tombstone["revision"] or 0) if tombstone else 0
            current_revision = max(current_row_revision, tombstone_revision)
            if image_base64:
                raw, digest, mime = _decode_image_payload(
                    image_base64,
                    str(item.get("mime_type") or ""),
                    expected_sha,
                )
            elif current and not tombstone and current_revision == base_revision:
                # Existing cloud blob can satisfy a metadata-only upsert. The
                # client sends bytes only for first upload or when CloudRevision
                # was reset after the server explicitly requested the blob.
                raw = bytes(current["image_bytes"] or b"")
                digest = hashlib.sha256(raw).hexdigest()
                mime = str(current["mime_type"] or "")
                if not raw or len(raw) > 8 * 1024 * 1024 or digest != expected_sha:
                    needs_blob.append({"id": image_id, "image_sha256": expected_sha})
                    continue
                requested_mime = _safe_text(item.get("mime_type"), 40)
                if requested_mime and requested_mime.lower() != mime.lower():
                    needs_blob.append({"id": image_id, "image_sha256": expected_sha})
                    continue
            else:
                if current_revision != base_revision:
                    if tombstone and tombstone_revision >= current_row_revision:
                        conflicts.append({"kind":"delete","item":_image_tombstone_payload(tombstone)})
                    elif current:
                        conflicts.append({"kind":"upsert","item":_image_row_payload(current, not client_has_image(current))})
                    elif tombstone:
                        conflicts.append({"kind":"delete","item":_image_tombstone_payload(tombstone)})
                    else:
                        # The cloud row may have been removed by a restore or
                        # retention operation while the client still holds an old
                        # revision. Request the blob at the next safe retry.
                        needs_blob.append({"id": image_id, "image_sha256": expected_sha})
                else:
                    needs_blob.append({"id": image_id, "image_sha256": expected_sha})
                continue
            # A retry of an already committed image must be a true no-op. Without
            # this guard, a client whose local clock/edit state keeps SyncDirty set
            # can upload identical bytes every cycle and manufacture a new revision
            # forever, causing the same multi-megabyte image to be downloaded again.
            if current and not tombstone:
                incoming_name = _safe_text(item.get("image_name"), 180) or "图片-" + digest[:12]
                incoming_ocr = _safe_text(item.get("ocr_text"), 12000)
                incoming_hit_info = _safe_text(item.get("hit_info"), 12016)
                incoming_description = _safe_text(item.get("description"), 1200)
                incoming_enabled = item.get("enabled", True)
                if not isinstance(incoming_enabled, bool):
                    raise HTTPException(status_code=400, detail="图片知识enabled必须是布尔值")
                unchanged = (
                    str(current["image_sha256"] or "").lower() == digest.lower()
                    and str(current["image_name"] or "") == incoming_name
                    and str(current["mime_type"] or "") == mime
                    and str(current["ocr_text"] or "") == incoming_ocr
                    and str(current["hit_info"] or "") == incoming_hit_info
                    and str(current["description"] or "") == incoming_description
                    and bool(current["enabled"]) == incoming_enabled
                )
                if unchanged:
                    acknowledged.append({
                        "id": image_id,
                        "revision": current_revision,
                        "image_sha256": digest,
                        "image_name": incoming_name,
                        "mime_type": mime,
                        "ocr_text": incoming_ocr,
                        "hit_info": incoming_hit_info,
                        "description": incoming_description,
                        "enabled": incoming_enabled,
                        "updated_at": _sync_timestamp(item.get("updated_at"), "updated_at", _now()),
                    })
                    continue
            if current_revision != base_revision:
                # Active rows and tombstones should normally be mutually exclusive.
                # If a restore/old migration left both behind, the highest revision is
                # authoritative; a tombstone wins ties so stale uploads cannot resurrect
                # a deleted image.
                if tombstone and tombstone_revision >= current_row_revision:
                    conflicts.append({"kind":"delete","item":_image_tombstone_payload(tombstone)})
                elif current:
                    conflicts.append({"kind":"upsert","item":_image_row_payload(current, not client_has_image(current))})
                elif tombstone:
                    conflicts.append({"kind":"delete","item":_image_tombstone_payload(tombstone)})
                else:
                    # The client may have an older non-zero base revision even though
                    # its local ID no longer exists in this restored cloud database.
                    # Return the duplicate's canonical ID mapping so the Windows client
                    # can re-key by content hash instead of hitting its unique index.
                    duplicate = conn.execute(
                        "SELECT * FROM bot_web_image_knowledge WHERE client_id=? AND shop_key=? AND image_sha256=? AND id<>?",
                        (client_id, data.shop_key, digest, image_id),
                    ).fetchone()
                    if duplicate:
                        conflicts.append({"kind":"upsert","local_id":image_id,"item":_image_row_payload(duplicate, not client_has_image(duplicate))})
                continue
            duplicate = conn.execute(
                "SELECT * FROM bot_web_image_knowledge WHERE client_id=? AND shop_key=? AND image_sha256=? AND id<>?",
                (client_id, data.shop_key, digest, image_id),
            ).fetchone()
            if duplicate:
                conflicts.append({"kind":"upsert","local_id":image_id,"item":_image_row_payload(duplicate, not client_has_image(duplicate))})
                continue
            now = _now()
            revision = _next_image_revision(conn, client_id, data.shop_key)
            updated_at = _sync_timestamp(item.get("updated_at"), "updated_at", now)
            enabled_value = item.get("enabled", True)
            if not isinstance(enabled_value, bool):
                raise HTTPException(status_code=400, detail="图片知识enabled必须是布尔值")
            image_name = _safe_text(item.get("image_name"), 180) or "图片-" + digest[:12]
            hit_info = _safe_text(item.get("hit_info"), 12016)
            _validate_image_hit_info(hit_info)
            # OCR-only automatic imports are valid even when upstream vision AI
            # fails; the client has already persisted the complete OCR fallback.
            description = _safe_text(item.get("description"), 1200)
            conn.execute(
                """INSERT INTO bot_web_image_knowledge
                   (id,client_id,shop_key,seller,image_name,mime_type,image_sha256,image_bytes,ocr_text,hit_info,description,
                    enabled,revision,updated_by,created_at,updated_at)
                   VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
                   ON CONFLICT(id) DO UPDATE SET
                     image_name=excluded.image_name,mime_type=excluded.mime_type,image_sha256=excluded.image_sha256,
                     image_bytes=excluded.image_bytes,ocr_text=excluded.ocr_text,hit_info=excluded.hit_info,description=excluded.description,
                     enabled=excluded.enabled,revision=excluded.revision,updated_by=excluded.updated_by,
                     updated_at=excluded.updated_at
                   WHERE bot_web_image_knowledge.client_id=excluded.client_id
                     AND bot_web_image_knowledge.shop_key=excluded.shop_key""",
                (image_id, client_id, data.shop_key, canonical, image_name, mime, digest, raw,
                 _safe_text(item.get("ocr_text"), 12000), hit_info, description, 1 if enabled_value else 0,
                 revision, "windows", now, updated_at),
            )
            conn.execute(
                "DELETE FROM bot_web_image_knowledge_tombstones WHERE client_id=? AND shop_key=? AND id=?",
                (client_id, data.shop_key, image_id),
            )

        for item in data.deletes:
            image_id = _safe_image_id(item.get("id"), allow_empty=True)
            if not image_id:
                continue
            base_revision = _sync_revision(item.get("base_revision"), "base_revision")
            current = conn.execute(
                "SELECT * FROM bot_web_image_knowledge WHERE client_id=? AND shop_key=? AND seller=? AND id=?",
                (client_id, data.shop_key, canonical, image_id),
            ).fetchone()
            tombstone = conn.execute(
                "SELECT * FROM bot_web_image_knowledge_tombstones WHERE client_id=? AND shop_key=? AND id=?",
                (client_id, data.shop_key, image_id),
            ).fetchone()
            current_row_revision = int(current["revision"] or 0) if current else 0
            tombstone_revision = int(tombstone["revision"] or 0) if tombstone else 0
            current_revision = max(current_row_revision, tombstone_revision)
            if current_revision != base_revision:
                if tombstone and tombstone_revision >= current_row_revision:
                    conflicts.append({"kind":"delete","item":_image_tombstone_payload(tombstone)})
                elif current:
                    conflicts.append({"kind":"upsert","item":_image_row_payload(current, not client_has_image(current))})
                elif tombstone:
                    conflicts.append({"kind":"delete","item":_image_tombstone_payload(tombstone)})
                continue
            revision = _next_image_revision(conn, client_id, data.shop_key)
            deleted_at = _sync_timestamp(item.get("deleted_at"), "deleted_at", _now())
            conn.execute(
                "DELETE FROM bot_web_image_knowledge WHERE client_id=? AND shop_key=? AND seller=? AND id=?",
                (client_id, data.shop_key, canonical, image_id),
            )
            conn.execute(
                """INSERT INTO bot_web_image_knowledge_tombstones(client_id,shop_key,id,revision,deleted_at,updated_by)
                   VALUES(?,?,?,?,?,'windows')
                   ON CONFLICT(client_id,shop_key,id) DO UPDATE SET
                     revision=excluded.revision,deleted_at=excluded.deleted_at,updated_by=excluded.updated_by""",
                (client_id, data.shop_key, image_id, revision, deleted_at),
            )

        current_revision = _current_image_revision(conn, client_id, data.shop_key)
        if since_revision > initial_revision:
            # A restored/rebuilt cloud database can legitimately have a lower revision
            # than a Windows cursor. Tell the client to re-stage local rows and perform
            # a full reconciliation instead of pinning it forever at a future cursor.
            return {
                "ok": True,
                "shop_key": data.shop_key,
                "seller": canonical,
                "revision": 0,
                "current_revision": current_revision,
                "reset_cursor": True,
                "has_more": True,
                "upserts": [],
                "deletes": [],
                "conflicts": conflicts,
            }
        # Stream only small event descriptors first. The previous fetchall()
        # loaded every image BLOB after the client's cursor into Python even though
        # a response is capped at five images / 8 MiB; fetch bytes only for this page.
        events = conn.execute(
            """SELECT revision,'upsert' AS kind,id FROM bot_web_image_knowledge
               WHERE client_id=? AND shop_key=? AND revision>?
               UNION ALL
               SELECT revision,'delete' AS kind,id FROM bot_web_image_knowledge_tombstones
               WHERE client_id=? AND shop_key=? AND revision>?
               ORDER BY revision ASC,kind ASC,id ASC""",
            (client_id, data.shop_key, since_revision,
             client_id, data.shop_key, since_revision),
        )
        upserts: List[Dict[str, Any]] = []
        deletes: List[Dict[str, Any]] = []
        response_bytes = 0
        blob_upserts = 0
        page_revision = since_revision
        for event in events:
            revision = int(event["revision"] or 0)
            image_id = str(event["id"])
            if event["kind"] == "upsert":
                row = conn.execute(
                    """SELECT id,image_name,mime_type,image_sha256,ocr_text,hit_info,description,
                              enabled,revision,updated_at,length(image_bytes) AS image_size
                       FROM bot_web_image_knowledge
                       WHERE client_id=? AND shop_key=? AND id=? AND revision=?""",
                    (client_id, data.shop_key, image_id, revision),
                ).fetchone()
                if not row:
                    raise HTTPException(status_code=500, detail="图片知识同步事件已丢失")
                known_image = client_has_image(row)
                if not known_image:
                    raw_size = int(row["image_size"] or 0)
                    if raw_size <= 0 or raw_size > 8 * 1024 * 1024:
                        raise HTTPException(status_code=500, detail="云端图片知识数据大小无效")
                    if blob_upserts >= 5 or (response_bytes and response_bytes + raw_size > 8 * 1024 * 1024):
                        break
                    response_bytes += raw_size
                    blob_upserts += 1
                    row = conn.execute(
                        """SELECT * FROM bot_web_image_knowledge
                           WHERE client_id=? AND shop_key=? AND id=? AND revision=?""",
                        (client_id, data.shop_key, image_id, revision),
                    ).fetchone()
                    if not row:
                        raise HTTPException(status_code=500, detail="图片知识同步事件已丢失")
                upserts.append(_image_row_payload(row, not known_image))
            else:
                row = conn.execute(
                    """SELECT id,revision,deleted_at FROM bot_web_image_knowledge_tombstones
                       WHERE client_id=? AND shop_key=? AND id=? AND revision=?""",
                    (client_id, data.shop_key, image_id, revision),
                ).fetchone()
                if not row:
                    raise HTTPException(status_code=500, detail="图片知识删除同步事件已丢失")
                deletes.append(_image_tombstone_payload(row))
            page_revision = revision
            if len(upserts) >= 50 or len(deletes) >= 50:
                break
        if not events or page_revision == since_revision:
            page_revision = current_revision
        has_more = page_revision < current_revision

    return {
        "ok": True,
        "shop_key": data.shop_key,
        "seller": canonical,
        "revision": page_revision,
        "current_revision": current_revision,
        "has_more": has_more,
        "reset_cursor": False,
        "upserts": upserts,
        "deletes": deletes,
        "conflicts": conflicts,
        "acknowledged": acknowledged,
        "needs_blob": needs_blob,
    }



@router.post("/api/runtime/v1/bot-web/image-knowledge/sync")
async def runtime_image_knowledge_sync_http(
    request: Request, client: Dict[str, Any] = Depends(core._runtime_client)
):
    data = await _parse_bounded_json_body(
        request, ImageKnowledgeSyncInput, _MAX_IMAGE_KNOWLEDGE_JSON_BODY_BYTES
    )
    return runtime_image_knowledge_sync(data, request, client)

@router.get("/api/bot-web/conversations")
def web_conversations(
    query: str = Query("", max_length=120),
    limit: int = Query(300, ge=1, le=1000),
    client: Dict[str, Any] = Depends(core._web_client),
) -> Dict[str, Any]:
    client_id = int(client["id"])
    cp = core._cp
    inner_params: List[Any] = [client_id]
    where = "client_id=? AND buyer<>''"
    search = query.strip()
    if search:
        where += " AND (buyer LIKE ? OR seller LIKE ? OR text LIKE ?)"
        like = "%" + search + "%"
        inner_params.extend([like, like, like])
    sql = f"""
        SELECT m.id,m.seller,m.buyer,m.role,m.text,m.message_type,m.occurred_at,
               COALESCE(r.last_read_message_id,0) AS last_read_message_id,
               (SELECT COUNT(*) FROM bot_messages u
                WHERE u.client_id=m.client_id AND u.seller=m.seller AND u.buyer=m.buyer
                  AND u.role='user' AND u.id>COALESCE(r.last_read_message_id,0)) AS unread_count
        FROM bot_messages m
        JOIN (
            SELECT seller,buyer,MAX(id) AS max_id
            FROM bot_messages
            WHERE {where}
            GROUP BY seller,buyer
        ) latest ON latest.max_id=m.id
        LEFT JOIN bot_conversation_reads r
          ON r.client_id=? AND r.seller=m.seller AND r.buyer=m.buyer
        ORDER BY m.occurred_at DESC,m.id DESC
        LIMIT ?
    """
    params = inner_params + [client_id, limit]
    with cp.db() as conn:
        rows = conn.execute(sql, tuple(params)).fetchall()
    return {"conversations": [dict(row) for row in rows], "server_time": _now()}


@router.get("/api/bot-web/conversation/messages")
def web_conversation_messages(
    seller: str = Query(..., min_length=1, max_length=120),
    buyer: str = Query(..., min_length=1, max_length=120),
    before_id: int = Query(0, ge=0),
    limit: int = Query(100, ge=1, le=300),
    client: Dict[str, Any] = Depends(core._web_client),
) -> Dict[str, Any]:
    client_id = int(client["id"])
    cp = core._cp
    if before_id > 0:
        sql = """SELECT id,client_id,message_key,seller,buyer,role,text,message_type,is_bot,withdrawn,
                     attachment_mime,attachment_name,attachment_sha256,occurred_at,created_at
              FROM bot_messages WHERE client_id=? AND seller=? AND buyer=? AND id<? ORDER BY id DESC LIMIT ?"""
        args = (client_id, seller.strip(), buyer.strip(), before_id, limit)
    else:
        sql = """SELECT id,client_id,message_key,seller,buyer,role,text,message_type,is_bot,withdrawn,
                     attachment_mime,attachment_name,attachment_sha256,occurred_at,created_at
              FROM bot_messages WHERE client_id=? AND seller=? AND buyer=? ORDER BY id DESC LIMIT ?"""
        args = (client_id, seller.strip(), buyer.strip(), limit)
    with cp.db() as conn:
        rows = conn.execute(sql, args).fetchall()
    messages = list(reversed([dict(row) for row in rows]))
    return {"messages": messages, "has_more": len(messages) >= limit}


@router.post("/api/bot-web/conversation/read")
def web_mark_conversation_read(
    data: ConversationReadInput,
    client: Dict[str, Any] = Depends(core._web_client),
) -> Dict[str, Any]:
    client_id = int(client["id"])
    cp = core._cp
    message_id = int(data.message_id or 0)
    if message_id < 1:
        with cp.db() as conn:
            row = conn.execute(
                "SELECT MAX(id) id FROM bot_messages WHERE client_id=? AND seller=? AND buyer=?",
                (client_id, data.seller.strip(), data.buyer.strip()),
            ).fetchone()
        message_id = int(row["id"] or 0) if row else 0
    with cp.db() as conn:
        conn.execute(
            """
            INSERT INTO bot_conversation_reads(client_id,seller,buyer,last_read_message_id,updated_at)
            VALUES(?,?,?,?,?)
            ON CONFLICT(client_id,seller,buyer) DO UPDATE SET
                last_read_message_id=MAX(last_read_message_id,excluded.last_read_message_id),
                updated_at=excluded.updated_at
            """,
            (client_id, data.seller.strip(), data.buyer.strip(), message_id, _now()),
        )
    return {"ok": True, "last_read_message_id": message_id}



# Resumable binary transfer for image knowledge (Issue #698).
# Upload chunks are stored beside the control-plane SQLite database, not in
# the database itself. Session rows and chunk receipts are durable.
_IMAGE_CHUNK_SIZE = 1024 * 1024
_IMAGE_CHUNK_MAX_BYTES = 1024 * 1024
_IMAGE_UPLOAD_TTL_SECONDS = 24 * 60 * 60


class ImageUploadCreateInput(BaseModel):
    shop_key: str = Field(min_length=1, max_length=64)
    seller: str = Field(min_length=1, max_length=160)
    image_id: str = Field(min_length=1, max_length=80)
    image_sha256: str = Field(min_length=64, max_length=64)
    total_bytes: int = Field(gt=0, le=8 * 1024 * 1024)
    mime_type: str = Field(min_length=1, max_length=80)
    image_name: str = Field(default="", max_length=180)
    base_revision: int = Field(default=0, ge=0)
    ocr_text: str = Field(default="", max_length=12000)
    hit_info: str = Field(default="", max_length=12016)
    description: str = Field(default="", max_length=1200)
    enabled: bool = True


def _image_upload_root(conn) -> str:
    import os
    from pathlib import Path
    row = conn.execute("PRAGMA database_list").fetchone()
    db_path = str(row["file"] or "") if row else ""
    if not db_path:
        raise HTTPException(status_code=503, detail="图片上传需要持久化数据库")
    root = Path(db_path).resolve().parent / "image-knowledge-chunks"
    root.mkdir(mode=0o700, parents=True, exist_ok=True)
    return str(root)


def _ensure_image_upload_schema(conn) -> None:
    conn.executescript("""
        CREATE TABLE IF NOT EXISTS bot_image_upload_sessions(
            session_id TEXT PRIMARY KEY, client_id INTEGER NOT NULL, shop_key TEXT NOT NULL,
            seller TEXT NOT NULL, image_id TEXT NOT NULL, image_sha256 TEXT NOT NULL,
            total_bytes INTEGER NOT NULL, chunk_size INTEGER NOT NULL, mime_type TEXT NOT NULL,
            metadata_json TEXT NOT NULL, base_revision INTEGER NOT NULL, status TEXT NOT NULL,
            committed_revision INTEGER NOT NULL DEFAULT 0, created_at TEXT NOT NULL, updated_at TEXT NOT NULL,
            UNIQUE(client_id,shop_key,image_id,image_sha256,total_bytes,status)
        );
        CREATE INDEX IF NOT EXISTS idx_bot_image_upload_scope
        ON bot_image_upload_sessions(client_id,shop_key,status,updated_at);
        CREATE TABLE IF NOT EXISTS bot_image_upload_chunks(
            session_id TEXT NOT NULL, chunk_offset INTEGER NOT NULL, chunk_length INTEGER NOT NULL,
            chunk_sha256 TEXT NOT NULL, PRIMARY KEY(session_id,chunk_offset),
            FOREIGN KEY(session_id) REFERENCES bot_image_upload_sessions(session_id) ON DELETE CASCADE
        );
    """)


def _upload_session_or_404(conn, session_id: str, client_id: int, shop_key: str):
    row = conn.execute(
        "SELECT * FROM bot_image_upload_sessions WHERE session_id=? AND client_id=? AND shop_key=?",
        (session_id, client_id, shop_key),
    ).fetchone()
    if not row:
        raise HTTPException(status_code=404, detail="上传会话不存在")
    return row


@router.post("/api/runtime/v1/bot-web/image-knowledge/uploads")
def create_image_upload_session(
    data: ImageUploadCreateInput, request: Request,
    client: Dict[str, Any] = Depends(core._runtime_client),
):
    import os
    client_id = int(client["id"])
    if (request.headers.get("x-shop-key") or "").strip() != data.shop_key:
        raise HTTPException(status_code=409, detail="X-Shop-Key 与上传请求不一致")
    if not re.fullmatch(r"[0-9a-fA-F]{64}", data.image_sha256):
        raise HTTPException(status_code=400, detail="图片SHA-256格式无效")
    if data.mime_type.lower() not in ("image/png", "image/jpeg", "image/webp", "image/gif"):
        raise HTTPException(status_code=415, detail="不支持的图片MIME类型")
    with core._cp.db() as conn:
        canonical = _require_image_shop_scope(client_id, data.shop_key, data.seller, conn)
        _ensure_image_upload_schema(conn)
        now = _now()
        # Reap expired sessions and their private chunk files on subsequent upload
        # activity; this avoids relying on an in-memory timer that is lost on restart.
        expired = conn.execute(
            "SELECT session_id FROM bot_image_upload_sessions WHERE status IN ('created','receiving') AND datetime(updated_at)<datetime('now','-1 day')"
        ).fetchall()
        root = _image_upload_root(conn)
        for expired_row in expired:
            import shutil
            shutil.rmtree(os.path.join(root, str(expired_row["session_id"])), ignore_errors=True)
        conn.executemany(
            "UPDATE bot_image_upload_sessions SET status='expired',updated_at=? WHERE session_id=?",
            [(now, str(x["session_id"])) for x in expired],
        )
        active = conn.execute(
            """SELECT * FROM bot_image_upload_sessions WHERE client_id=? AND shop_key=?
               AND image_id=? AND image_sha256=? AND total_bytes=? AND status IN ('created','receiving')
               ORDER BY created_at DESC LIMIT 1""",
            (client_id, data.shop_key, data.image_id, data.image_sha256.lower(), data.total_bytes),
        ).fetchone()
        if active:
            chunks = conn.execute(
                "SELECT chunk_offset,chunk_length,chunk_sha256 FROM bot_image_upload_chunks WHERE session_id=? ORDER BY chunk_offset",
                (active["session_id"],),
            ).fetchall()
            return {"ok": True, "session_id": active["session_id"], "chunk_size": int(active["chunk_size"]),
                    "received": [dict(x) for x in chunks], "status": active["status"]}
        session_id = uuid.uuid4().hex
        metadata = {"image_name": data.image_name, "ocr_text": data.ocr_text,
                    "hit_info": data.hit_info, "description": data.description, "enabled": data.enabled}
        conn.execute(
            """INSERT INTO bot_image_upload_sessions
               (session_id,client_id,shop_key,seller,image_id,image_sha256,total_bytes,chunk_size,mime_type,
                metadata_json,base_revision,status,created_at,updated_at)
               VALUES(?,?,?,?,?,?,?,?,?,?,?,'created',?,?)""",
            (session_id, client_id, data.shop_key, canonical, data.image_id, data.image_sha256.lower(),
             data.total_bytes, _IMAGE_CHUNK_SIZE, data.mime_type.lower(), _json(metadata),
             data.base_revision, now, now),
        )
        root = _image_upload_root(conn)
    import os
    os.makedirs(os.path.join(root, session_id), mode=0o700, exist_ok=True)
    return {"ok": True, "session_id": session_id, "chunk_size": _IMAGE_CHUNK_SIZE, "received": [], "status": "created"}


@router.put("/api/runtime/v1/bot-web/image-knowledge/uploads/{session_id}")
async def put_image_upload_chunk(
    session_id: str, request: Request,
    client: Dict[str, Any] = Depends(core._runtime_client),
):
    import hashlib
    import os
    client_id = int(client["id"])
    shop_key = (request.headers.get("x-shop-key") or "").strip()
    content_range = request.headers.get("content-range") or ""
    match = re.fullmatch(r"bytes (\d+)-(\d+)/(\d+)", content_range)
    if not match:
        raise HTTPException(status_code=400, detail="Content-Range格式无效")
    start, end, total = map(int, match.groups())
    body = await request.body()
    if not body or len(body) > _IMAGE_CHUNK_MAX_BYTES or end - start + 1 != len(body):
        raise HTTPException(status_code=413, detail="分块长度无效")
    digest = hashlib.sha256(body).hexdigest()
    if not hmac.compare_digest(digest, (request.headers.get("x-chunk-sha256") or "").lower()):
        raise HTTPException(status_code=400, detail="分块SHA-256校验失败")
    with core._cp.db() as conn:
        _ensure_image_upload_schema(conn)
        row = _upload_session_or_404(conn, session_id, client_id, shop_key)
        _require_image_shop_scope(client_id, shop_key, row["seller"], conn)
        if row["status"] not in ("created", "receiving") or total != int(row["total_bytes"]):
            raise HTTPException(status_code=409, detail="上传会话状态或总长度不匹配")
        chunk_size = int(row["chunk_size"])
        if start % chunk_size or end >= total or (end + 1 < total and len(body) != chunk_size):
            raise HTTPException(status_code=416, detail="分块偏移、长度或范围无效")
        existing = conn.execute(
            "SELECT chunk_length,chunk_sha256 FROM bot_image_upload_chunks WHERE session_id=? AND chunk_offset=?",
            (session_id, start),
        ).fetchone()
        root = _image_upload_root(conn)
        path = os.path.join(root, session_id, str(start) + ".chunk")
        if existing:
            if int(existing["chunk_length"]) == len(body) and hmac.compare_digest(existing["chunk_sha256"], digest):
                return {"ok": True, "idempotent": True, "offset": start + len(body)}
            raise HTTPException(status_code=409, detail="相同偏移的分块内容冲突")
        overlap = conn.execute(
            """SELECT 1 FROM bot_image_upload_chunks WHERE session_id=?
               AND chunk_offset < ? AND chunk_offset + chunk_length > ? LIMIT 1""",
            (session_id, end + 1, start),
        ).fetchone()
        if overlap:
            raise HTTPException(status_code=409, detail="分块范围重叠")
        expected_start = conn.execute(
            "SELECT COALESCE(SUM(chunk_length),0) AS n FROM bot_image_upload_chunks WHERE session_id=?",
            (session_id,),
        ).fetchone()["n"]
        if int(expected_start) != start:
            raise HTTPException(status_code=409, detail="必须按连续偏移上传，服务端已返回已接收分块")
        tmp = path + ".tmp"
        with open(tmp, "wb") as stream:
            stream.write(body)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(tmp, path)
        conn.execute(
            "INSERT INTO bot_image_upload_chunks(session_id,chunk_offset,chunk_length,chunk_sha256) VALUES(?,?,?,?)",
            (session_id, start, len(body), digest),
        )
        conn.execute(
            "UPDATE bot_image_upload_sessions SET status='receiving',updated_at=? WHERE session_id=?",
            (_now(), session_id),
        )
    return {"ok": True, "idempotent": False, "offset": end + 1}


@router.get("/api/runtime/v1/bot-web/image-knowledge/uploads/{session_id}")
def get_image_upload_session(
    session_id: str, request: Request,
    client: Dict[str, Any] = Depends(core._runtime_client),
):
    client_id = int(client["id"])
    shop_key = (request.headers.get("x-shop-key") or "").strip()
    with core._cp.db() as conn:
        _ensure_image_upload_schema(conn)
        row = _upload_session_or_404(conn, session_id, client_id, shop_key)
        _require_image_shop_scope(client_id, shop_key, row["seller"], conn)
        chunks = conn.execute(
            "SELECT chunk_offset,chunk_length,chunk_sha256 FROM bot_image_upload_chunks WHERE session_id=? ORDER BY chunk_offset",
            (session_id,),
        ).fetchall()
        return {"ok": True, "session_id": session_id, "status": row["status"],
                "total_bytes": int(row["total_bytes"]), "chunk_size": int(row["chunk_size"]),
                "received": [dict(x) for x in chunks]}


@router.post("/api/runtime/v1/bot-web/image-knowledge/uploads/{session_id}/complete")
def complete_image_upload_session(
    session_id: str, request: Request,
    client: Dict[str, Any] = Depends(core._runtime_client),
):
    import hashlib
    import os
    client_id = int(client["id"])
    shop_key = (request.headers.get("x-shop-key") or "").strip()
    with _IMAGE_KNOWLEDGE_LOCK, core._cp.db() as conn:
        _ensure_image_upload_schema(conn)
        row = _upload_session_or_404(conn, session_id, client_id, shop_key)
        canonical = _require_image_shop_scope(client_id, shop_key, row["seller"], conn)
        if row["status"] == "committed":
            return {"ok": True, "idempotent": True, "revision": int(row["committed_revision"] or 0)}
        chunks = conn.execute(
            "SELECT chunk_offset,chunk_length FROM bot_image_upload_chunks WHERE session_id=? ORDER BY chunk_offset",
            (session_id,),
        ).fetchall()
        total = int(row["total_bytes"])
        offset = 0
        root = _image_upload_root(conn)
        session_dir = os.path.join(root, session_id)
        assembled = os.path.join(root, session_id + ".assembled")
        digest = hashlib.sha256()
        with open(assembled + ".tmp", "wb") as output:
            for chunk in chunks:
                if int(chunk["chunk_offset"]) != offset:
                    raise HTTPException(status_code=409, detail="上传分块存在缺口")
                path = os.path.join(session_dir, str(offset) + ".chunk")
                with open(path, "rb") as source:
                    while True:
                        part = source.read(256 * 1024)
                        if not part: break
                        output.write(part); digest.update(part)
                offset += int(chunk["chunk_length"])
            output.flush(); os.fsync(output.fileno())
        if offset != total or not hmac.compare_digest(digest.hexdigest(), row["image_sha256"]):
            raise HTTPException(status_code=422, detail="图片总长度或SHA-256校验失败")
        os.replace(assembled + ".tmp", assembled)
        with open(assembled, "rb") as stream:
            raw = stream.read()
        mime = str(row["mime_type"])
        signature_ok = (
            (mime == "image/png" and raw.startswith(b"\x89PNG\r\n\x1a\n")) or
            (mime == "image/jpeg" and raw.startswith(b"\xff\xd8\xff")) or
            (mime == "image/gif" and raw.startswith((b"GIF87a", b"GIF89a"))) or
            (mime == "image/webp" and len(raw) >= 12 and raw[:4] == b"RIFF" and raw[8:12] == b"WEBP")
        )
        if not signature_ok:
            raise HTTPException(status_code=415, detail="图片MIME与文件签名不匹配")
        current = conn.execute(
            "SELECT revision FROM bot_web_image_knowledge WHERE client_id=? AND shop_key=? AND seller=? AND id=?",
            (client_id, shop_key, canonical, row["image_id"]),
        ).fetchone()
        tomb = conn.execute(
            "SELECT revision FROM bot_web_image_knowledge_tombstones WHERE client_id=? AND shop_key=? AND id=?",
            (client_id, shop_key, row["image_id"]),
        ).fetchone()
        current_revision = max(int(current["revision"] or 0) if current else 0, int(tomb["revision"] or 0) if tomb else 0)
        if current_revision != int(row["base_revision"]):
            raise HTTPException(status_code=409, detail="图片知识版本冲突，请先同步云端版本")
        revision = _next_image_revision(conn, client_id, shop_key)
        metadata = json.loads(row["metadata_json"])
        now = _now()
        conn.execute(
            """INSERT INTO bot_web_image_knowledge
               (id,client_id,shop_key,seller,image_name,mime_type,image_sha256,image_bytes,ocr_text,hit_info,description,
                enabled,revision,updated_by,created_at,updated_at)
               VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
               ON CONFLICT(id) DO UPDATE SET image_name=excluded.image_name,mime_type=excluded.mime_type,
                image_sha256=excluded.image_sha256,image_bytes=excluded.image_bytes,ocr_text=excluded.ocr_text,
                hit_info=excluded.hit_info,description=excluded.description,enabled=excluded.enabled,
                revision=excluded.revision,updated_by=excluded.updated_by,updated_at=excluded.updated_at
               WHERE bot_web_image_knowledge.client_id=excluded.client_id AND bot_web_image_knowledge.shop_key=excluded.shop_key""",
            (row["image_id"], client_id, shop_key, canonical, metadata.get("image_name") or "图片-" + row["image_sha256"][:12],
             mime, row["image_sha256"], raw, metadata.get("ocr_text",""), metadata.get("hit_info",""),
             metadata.get("description",""), 1 if metadata.get("enabled",True) else 0, revision, "windows", now, now),
        )
        conn.execute(
            "DELETE FROM bot_web_image_knowledge_tombstones WHERE client_id=? AND shop_key=? AND id=?",
            (client_id, shop_key, row["image_id"]),
        )
        conn.execute(
            "UPDATE bot_image_upload_sessions SET status='committed',committed_revision=?,updated_at=? WHERE session_id=?",
            (revision, now, session_id),
        )
    try:
        import shutil
        shutil.rmtree(session_dir, ignore_errors=True)
        os.remove(assembled)
    except OSError:
        pass
    return {"ok": True, "idempotent": False, "revision": revision, "image_sha256": digest.hexdigest()}


@router.delete("/api/runtime/v1/bot-web/image-knowledge/uploads/{session_id}")
def cancel_image_upload_session(
    session_id: str, request: Request,
    client: Dict[str, Any] = Depends(core._runtime_client),
):
    import os
    import shutil
    client_id = int(client["id"])
    shop_key = (request.headers.get("x-shop-key") or "").strip()
    with core._cp.db() as conn:
        _ensure_image_upload_schema(conn)
        row = _upload_session_or_404(conn, session_id, client_id, shop_key)
        _require_image_shop_scope(client_id, shop_key, row["seller"], conn)
        if row["status"] == "committed":
            raise HTTPException(status_code=409, detail="已提交的上传会话不能取消")
        root = _image_upload_root(conn)
        conn.execute("UPDATE bot_image_upload_sessions SET status='cancelled',updated_at=? WHERE session_id=?", (_now(), session_id))
    shutil.rmtree(os.path.join(root, session_id), ignore_errors=True)
    return {"ok": True}


@router.get("/api/runtime/v1/bot-web/image-knowledge/{image_id}/content")
def download_image_knowledge_content(
    image_id: str, request: Request,
    client: Dict[str, Any] = Depends(core._runtime_client),
):
    from fastapi.responses import Response
    import hashlib
    client_id = int(client["id"])
    shop_key = (request.headers.get("x-shop-key") or "").strip()
    seller = (request.query_params.get("seller") or "").strip()
    if not seller:
        raise HTTPException(status_code=400, detail="seller参数不能为空")
    with core._cp.db() as conn:
        canonical = _require_image_shop_scope(client_id, shop_key, seller, conn)
        row = conn.execute(
            "SELECT image_bytes,image_sha256,mime_type FROM bot_web_image_knowledge WHERE client_id=? AND shop_key=? AND seller=? AND id=?",
            (client_id, shop_key, canonical, _safe_image_id(image_id)),
        ).fetchone()
        if not row:
            raise HTTPException(status_code=404, detail="图片知识不存在")
        raw = bytes(row["image_bytes"])
        etag = '"' + str(row["image_sha256"]) + '"'
    range_header = request.headers.get("range")
    start, end, status = 0, len(raw)-1, 200
    if range_header:
        match = re.fullmatch(r"bytes=(\d*)-(\d*)", range_header.strip())
        if not match or (not match.group(1) and not match.group(2)):
            raise HTTPException(status_code=416, detail="Range格式无效")
        if not match.group(1):
            suffix = int(match.group(2)); start = max(0, len(raw)-suffix)
        else:
            start = int(match.group(1)); end = int(match.group(2)) if match.group(2) else len(raw)-1
        if start >= len(raw) or end < start:
            return Response(status_code=416, headers={"Content-Range": "bytes */" + str(len(raw))})
        end = min(end, len(raw)-1); status = 206
    body = raw[start:end+1]
    headers = {"Accept-Ranges":"bytes","ETag":etag,"Content-Length":str(len(body))}
    if status == 206: headers["Content-Range"] = f"bytes {start}-{end}/{len(raw)}"
    return Response(content=body,status_code=status,media_type=row["mime_type"],headers=headers)
