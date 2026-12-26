from __future__ import annotations

import base64
import hashlib
import json
import re
import threading
import time
import uuid
from typing import Any, Dict

from fastapi import APIRouter, Depends, Header, HTTPException, Request
from fastapi.responses import Response
from pydantic import BaseModel, Field, root_validator

import bot_web_console as core
import bot_web_conversation_knowledge as image_api

router = APIRouter()
_LOCK = threading.RLock()
_CHUNK_BYTES = 1024 * 1024
_MAX_IMAGE_BYTES = 8 * 1024 * 1024
_SESSION_TTL_SECONDS = 24 * 60 * 60


class CreateUploadInput(BaseModel):
    # shop_id is canonical. shop_key remains a legacy request-body alias and
    # is validated before it is normalized to the same ShopId.
    shop_id: str = Field(default="", max_length=64)
    shop_key: str = Field(default="", max_length=64)

    @root_validator(skip_on_failure=True)
    def validate_shop_identity(cls, values):
        shop_id = (values.get("shop_id") or "").strip()
        legacy_shop_id = (values.get("shop_key") or "").strip()
        if shop_id and legacy_shop_id and shop_id != legacy_shop_id:
            raise ValueError("shop_id 与旧版 shop_key 店铺身份不一致")
        identity = shop_id or legacy_shop_id
        if not identity:
            raise ValueError("缺少 ShopId（shop_id）")
        values["shop_id"] = identity
        values["shop_key"] = identity
        return values
    seller: str = Field(min_length=1, max_length=160)
    image_id: str = Field(min_length=1, max_length=80)
    image_sha256: str = Field(min_length=64, max_length=64)
    total_bytes: int = Field(gt=0, le=_MAX_IMAGE_BYTES)
    mime_type: str = Field(min_length=1, max_length=40)
    image_name: str = Field(default="", max_length=180)
    base_revision: int = Field(default=0, ge=0)
    since_revision: int = Field(default=0, ge=0)
    ocr_text: str = Field(default="", max_length=12000)
    hit_info: str = Field(default="", max_length=12016)
    description: str = Field(default="", max_length=1200)
    enabled: bool = True


def install(control_plane: Any) -> None:
    control_plane.app.include_router(router)


def init_db() -> None:
    with core._cp.db() as conn:
        conn.executescript("""
            CREATE TABLE IF NOT EXISTS bot_web_image_upload_sessions (
                client_id INTEGER NOT NULL,
                shop_key TEXT NOT NULL,
                upload_id TEXT NOT NULL,
                seller TEXT NOT NULL,
                image_id TEXT NOT NULL,
                image_sha256 TEXT NOT NULL,
                total_bytes INTEGER NOT NULL,
                mime_type TEXT NOT NULL,
                metadata_json TEXT NOT NULL,
                state TEXT NOT NULL DEFAULT 'uploading',
                result_json TEXT NOT NULL DEFAULT '',
                created_at REAL NOT NULL,
                expires_at REAL NOT NULL,
                PRIMARY KEY(client_id,shop_key,upload_id),
                FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS ix_image_upload_expiry
              ON bot_web_image_upload_sessions(state,expires_at);
            CREATE TABLE IF NOT EXISTS bot_web_image_upload_chunks (
                client_id INTEGER NOT NULL,
                shop_key TEXT NOT NULL,
                upload_id TEXT NOT NULL,
                offset_bytes INTEGER NOT NULL,
                chunk_bytes INTEGER NOT NULL,
                chunk_sha256 TEXT NOT NULL,
                payload BLOB NOT NULL,
                PRIMARY KEY(client_id,shop_key,upload_id,offset_bytes),
                FOREIGN KEY(client_id,shop_key,upload_id)
                  REFERENCES bot_web_image_upload_sessions(client_id,shop_key,upload_id)
                  ON DELETE CASCADE
            );
        """)
        conn.execute(
            "DELETE FROM bot_web_image_upload_sessions WHERE expires_at<=?",
            (time.time(),),
        )


def _shop(client_id: int, shop_key: str, seller: str, conn=None) -> str:
    return image_api._require_image_shop_id_scope(client_id, shop_key, seller, conn)


def _session(conn, client_id: int, shop_key: str, upload_id: str):
    row = conn.execute(
        """SELECT * FROM bot_web_image_upload_sessions
           WHERE client_id=? AND shop_key=? AND upload_id=?""",
        (client_id, shop_key, upload_id),
    ).fetchone()
    if not row:
        raise HTTPException(status_code=404, detail="图片上传会话不存在")
    if float(row["expires_at"] or 0) <= time.time():
        conn.execute(
            "DELETE FROM bot_web_image_upload_sessions WHERE client_id=? AND shop_key=? AND upload_id=?",
            (client_id, shop_key, upload_id),
        )
        raise HTTPException(status_code=410, detail="图片上传会话已过期，请重新创建")
    return row


def _request_shop_id(request):
    from bot_shop_authorization import request_shop_id
    return request_shop_id(request)


@router.post("/api/runtime/v1/bot-web/image-knowledge/uploads")
def create_upload(
    data: CreateUploadInput,
    request: Request,
    client: Dict[str, Any] = Depends(core._runtime_client),
):
    client_id = int(client["id"])
    if _request_shop_id(request) != data.shop_id:
        raise HTTPException(status_code=409, detail="X-Shop-Id 与图片上传载荷不一致")
    if not re.fullmatch(r"[0-9a-fA-F]{64}", data.image_sha256):
        raise HTTPException(status_code=400, detail="图片 SHA-256 格式无效")
    if data.mime_type.lower() not in {"image/jpeg", "image/png", "image/webp", "image/gif"}:
        raise HTTPException(status_code=415, detail="图片 MIME 类型不受支持")
    _shop(client_id, data.shop_id, data.seller)
    upload_id = uuid.uuid4().hex
    now = time.time()
    metadata = data.dict()
    metadata.pop("shop_id", None)
    metadata.pop("shop_key", None)
    metadata.pop("seller", None)
    with core._cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        conn.execute("DELETE FROM bot_web_image_upload_sessions WHERE expires_at<=?", (now,))
        canonical = _shop(client_id, data.shop_id, data.seller, conn)
        conn.execute(
            """INSERT INTO bot_web_image_upload_sessions
               (client_id,shop_key,upload_id,seller,image_id,image_sha256,total_bytes,mime_type,
                metadata_json,state,result_json,created_at,expires_at)
               VALUES(?,?,?,?,?,?,?,?,?,'uploading','',?,?)""",
            (client_id, data.shop_id, upload_id, canonical, data.image_id, data.image_sha256.lower(),
             data.total_bytes, data.mime_type.lower(), json.dumps(metadata, ensure_ascii=False),
             now, now + _SESSION_TTL_SECONDS),
        )
    return {"ok": True, "upload_id": upload_id, "chunk_bytes": _CHUNK_BYTES,
            "total_bytes": data.total_bytes, "expires_in": _SESSION_TTL_SECONDS, "next_offset": 0}


@router.get("/api/runtime/v1/bot-web/image-knowledge/uploads/{upload_id}")
def upload_status(
    upload_id: str,
    request: Request,
    client: Dict[str, Any] = Depends(core._runtime_client),
):
    client_id = int(client["id"])
    shop_key = _request_shop_id(request)
    if not shop_key:
        raise HTTPException(status_code=400, detail="缺少 X-Shop-Key")
    with core._cp.db() as conn:
        row = _session(conn, client_id, shop_key, upload_id)
        _shop(client_id, shop_key, row["seller"], conn)
        chunks = conn.execute(
            """SELECT offset_bytes,chunk_bytes,chunk_sha256 FROM bot_web_image_upload_chunks
               WHERE client_id=? AND shop_key=? AND upload_id=? ORDER BY offset_bytes""",
            (client_id, shop_key, upload_id),
        ).fetchall()
    next_offset = 0
    for chunk in chunks:
        if int(chunk["offset_bytes"]) != next_offset:
            break
        next_offset += int(chunk["chunk_bytes"])
    return {"ok": True, "upload_id": upload_id, "state": row["state"],
            "next_offset": next_offset, "received_bytes": sum(int(x["chunk_bytes"]) for x in chunks),
            "total_bytes": int(row["total_bytes"]), "chunks": len(chunks)}


@router.put("/api/runtime/v1/bot-web/image-knowledge/uploads/{upload_id}/chunk")
async def upload_chunk(
    upload_id: str,
    offset: int,
    request: Request,
    x_shop_key: str = Header(default=""),
    x_chunk_sha256: str = Header(default=""),
    client: Dict[str, Any] = Depends(core._runtime_client),
):
    client_id = int(client["id"])
    x_shop_key = _request_shop_id(request)
    if not x_shop_key:
        raise HTTPException(status_code=400, detail="缺少 X-Shop-Key")
    if offset < 0 or offset % _CHUNK_BYTES != 0:
        raise HTTPException(status_code=416, detail="分块 offset 必须按 1 MiB 对齐")
    import runtime_ocr
    payload = await runtime_ocr._read_bounded_body(request, _CHUNK_BYTES)
    if not payload or len(payload) > _CHUNK_BYTES:
        raise HTTPException(status_code=413, detail="分块大小必须为 1 字节至 1 MiB")
    digest = hashlib.sha256(payload).hexdigest()
    if not re.fullmatch(r"[0-9a-fA-F]{64}", x_chunk_sha256 or "") or digest != x_chunk_sha256.lower():
        raise HTTPException(status_code=409, detail="分块 SHA-256 校验失败")
    with _LOCK, core._cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        row = _session(conn, client_id, x_shop_key, upload_id)
        _shop(client_id, x_shop_key, row["seller"], conn)
        if row["state"] != "uploading":
            raise HTTPException(status_code=409, detail="上传会话当前状态不允许写入分块")
        total = int(row["total_bytes"])
        if offset >= total or offset + len(payload) > total:
            raise HTTPException(status_code=416, detail="分块超出文件范围")
        existing = conn.execute(
            """SELECT chunk_bytes,chunk_sha256 FROM bot_web_image_upload_chunks
               WHERE client_id=? AND shop_key=? AND upload_id=? AND offset_bytes=?""",
            (client_id, x_shop_key, upload_id, offset),
        ).fetchone()
        if existing:
            if int(existing["chunk_bytes"]) == len(payload) and existing["chunk_sha256"] == digest:
                return {"ok": True, "idempotent": True, "next_offset": offset + len(payload)}
            raise HTTPException(status_code=409, detail="相同 offset 已存在不同分块")
        overlaps = conn.execute(
            """SELECT offset_bytes,chunk_bytes FROM bot_web_image_upload_chunks
               WHERE client_id=? AND shop_key=? AND upload_id=?
                 AND offset_bytes < ? AND offset_bytes + chunk_bytes > ?""",
            (client_id, x_shop_key, upload_id, offset + len(payload), offset),
        ).fetchone()
        if overlaps:
            raise HTTPException(status_code=409, detail="分块与已接收数据重叠")
        received = conn.execute(
            """SELECT COALESCE(SUM(chunk_bytes),0) AS n FROM bot_web_image_upload_chunks
               WHERE client_id=? AND shop_key=? AND upload_id=?""",
            (client_id, x_shop_key, upload_id),
        ).fetchone()
        if int(received["n"] or 0) + len(payload) > total:
            raise HTTPException(status_code=416, detail="累计分块字节数超过文件大小")
        conn.execute(
            """INSERT INTO bot_web_image_upload_chunks
               (client_id,shop_key,upload_id,offset_bytes,chunk_bytes,chunk_sha256,payload)
               VALUES(?,?,?,?,?,?,?)""",
            (client_id, x_shop_key, upload_id, offset, len(payload), digest, payload),
        )
    return {"ok": True, "idempotent": False, "next_offset": offset + len(payload)}


@router.post("/api/runtime/v1/bot-web/image-knowledge/uploads/{upload_id}/complete")
def complete_upload(
    upload_id: str,
    request: Request,
    client: Dict[str, Any] = Depends(core._runtime_client),
):
    client_id = int(client["id"])
    shop_key = _request_shop_id(request)
    if not shop_key:
        raise HTTPException(status_code=400, detail="缺少 X-Shop-Key")
    with _LOCK:
        with core._cp.db() as conn:
            conn.execute("BEGIN IMMEDIATE")
            row = _session(conn, client_id, shop_key, upload_id)
            _shop(client_id, shop_key, row["seller"], conn)
            if row["state"] == "completed":
                return json.loads(row["result_json"])
            chunks = conn.execute(
                """SELECT offset_bytes,chunk_bytes,chunk_sha256,payload
                   FROM bot_web_image_upload_chunks
                   WHERE client_id=? AND shop_key=? AND upload_id=? ORDER BY offset_bytes""",
                (client_id, shop_key, upload_id),
            ).fetchall()
            assembled = bytearray()
            for chunk in chunks:
                if int(chunk["offset_bytes"]) != len(assembled):
                    raise HTTPException(status_code=409, detail="上传分块不完整或存在 offset 缺口")
                block = bytes(chunk["payload"])
                if len(block) != int(chunk["chunk_bytes"]) or hashlib.sha256(block).hexdigest() != chunk["chunk_sha256"]:
                    raise HTTPException(status_code=409, detail="已存储分块完整性校验失败")
                assembled.extend(block)
            if len(assembled) != int(row["total_bytes"]):
                raise HTTPException(status_code=409, detail="上传尚未接收全部字节")
            if hashlib.sha256(assembled).hexdigest() != row["image_sha256"]:
                raise HTTPException(status_code=409, detail="完整图片 SHA-256 校验失败")
            metadata = json.loads(row["metadata_json"])
            metadata.update({"shop_key": shop_key, "seller": row["seller"],
                             "id": row["image_id"], "image_sha256": row["image_sha256"],
                             "image_base64": base64.b64encode(assembled).decode("ascii")})
            conn.execute(
                """UPDATE bot_web_image_upload_sessions SET state='finalizing'
                   WHERE client_id=? AND shop_key=? AND upload_id=?""",
                (client_id, shop_key, upload_id),
            )
        data = image_api.ImageKnowledgeSyncInput(
            shop_key=shop_key, seller=row["seller"], since_revision=int(metadata.get("since_revision", 0)),
            upserts=[{**metadata, "base_revision": int(metadata["base_revision"])}],
            deletes=[], known_images=[{"id": row["image_id"], "image_sha256": row["image_sha256"]}],
        )
        result = image_api.runtime_image_knowledge_sync(data, request, client)
        serialized = json.dumps(result, ensure_ascii=False)
        with core._cp.db() as conn:
            conn.execute(
                """UPDATE bot_web_image_upload_sessions SET state='completed',result_json=?,expires_at=?
                   WHERE client_id=? AND shop_key=? AND upload_id=?""",
                (serialized, time.time() + _SESSION_TTL_SECONDS, client_id, shop_key, upload_id),
            )
        return result


@router.delete("/api/runtime/v1/bot-web/image-knowledge/uploads/{upload_id}")
def cancel_upload(
    upload_id: str,
    request: Request,
    client: Dict[str, Any] = Depends(core._runtime_client),
):
    client_id = int(client["id"])
    shop_key = _request_shop_id(request)
    with core._cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        row = _session(conn, client_id, shop_key, upload_id)
        _shop(client_id, shop_key, row["seller"], conn)
        if row["state"] == "completed":
            raise HTTPException(status_code=409, detail="已完成的图片上传不能取消")
        conn.execute(
            "DELETE FROM bot_web_image_upload_sessions WHERE client_id=? AND shop_key=? AND upload_id=?",
            (client_id, shop_key, upload_id),
        )
    return {"ok": True, "cancelled": True}


@router.get("/api/runtime/v1/bot-web/image-knowledge/{image_id}/blob")
def download_image_range(
    image_id: str,
    request: Request,
    seller: str,
    x_shop_key: str = Header(default=""),
    range_header: str | None = Header(default=None, alias="Range"),
    client: Dict[str, Any] = Depends(core._runtime_client),
):
    client_id = int(client["id"])
    x_shop_key = _request_shop_id(request)
    if not x_shop_key:
        raise HTTPException(status_code=400, detail="缺少 X-Shop-Key")
    with core._cp.db() as conn:
        conn.execute("BEGIN")
        canonical = _shop(client_id, x_shop_key, seller, conn)
        row = conn.execute(
            """SELECT mime_type,image_sha256,image_bytes FROM bot_web_image_knowledge
               WHERE client_id=? AND shop_key=? AND seller=? AND id=?""",
            (client_id, x_shop_key, canonical, image_api._safe_image_id(image_id)),
        ).fetchone()
    if not row:
        raise HTTPException(status_code=404, detail="图片知识不存在")
    payload = bytes(row["image_bytes"] or b"")
    size = len(payload)
    headers = {"Accept-Ranges": "bytes", "ETag": '"' + str(row["image_sha256"]) + '"',
               "X-Image-SHA256": str(row["image_sha256"]), "Content-Length": str(size)}
    if not isinstance(range_header, str) or not range_header.strip():
        return Response(content=payload, media_type=row["mime_type"], headers=headers)
    match = re.fullmatch(r"bytes=(\d*)-(\d*)", range_header.strip())
    if not match or (not match.group(1) and not match.group(2)):
        raise HTTPException(status_code=416, detail="Range 请求格式无效", headers={"Content-Range": f"bytes */{size}"})
    if match.group(1):
        start = int(match.group(1))
        end = int(match.group(2)) if match.group(2) else size - 1
    else:
        suffix = int(match.group(2))
        if suffix <= 0:
            raise HTTPException(status_code=416, detail="Range 后缀长度无效", headers={"Content-Range": f"bytes */{size}"})
        start, end = max(0, size - suffix), size - 1
    if start >= size or end < start:
        raise HTTPException(status_code=416, detail="Range 超出文件范围", headers={"Content-Range": f"bytes */{size}"})
    end = min(end, size - 1)
    body = payload[start:end + 1]
    headers.update({"Content-Range": f"bytes {start}-{end}/{size}", "Content-Length": str(len(body))})
    return Response(content=body, status_code=206, media_type=row["mime_type"], headers=headers)
