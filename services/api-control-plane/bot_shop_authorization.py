from __future__ import annotations

import hashlib
import secrets
from typing import Any, Dict, List, Optional

from fastapi import APIRouter, Depends, HTTPException
from pydantic import BaseModel, Field

import bot_web_console as core


router = APIRouter()
_cp: Any = None


class ShopAuthorizationInput(BaseModel):
    name: str = Field(min_length=1, max_length=160)
    seller: str = Field(default="", max_length=160)


def _shop_key_hash(shop_key: str) -> str:
    return hashlib.sha256((shop_key or "").strip().encode("utf-8")).hexdigest()


def install(control_plane: Any) -> None:
    global _cp
    _cp = control_plane
    control_plane.app.include_router(router)


def init_db() -> None:
    """Create the ShopKey-only authorization registry and migrate unambiguous legacy bindings.

    The existing client_tokens rows remain as internal data principals because historical
    business tables and knowledge-device foreign keys still reference their integer IDs.
    They are no longer required as client-facing authentication credentials.
    """
    with _cp.db() as conn:
        conn.execute("""
            CREATE TABLE IF NOT EXISTS bot_shop_authorizations (
                shop_key_hash TEXT PRIMARY KEY,
                key_prefix TEXT NOT NULL,
                runtime_client_id INTEGER NOT NULL UNIQUE,
                shop_name TEXT NOT NULL,
                seller TEXT NOT NULL DEFAULT '',
                enabled INTEGER NOT NULL DEFAULT 1,
                source TEXT NOT NULL DEFAULT 'admin',
                legacy_client_id INTEGER,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                revoked_at TEXT,
                FOREIGN KEY(runtime_client_id) REFERENCES client_tokens(id)
            )
        """)
        conn.execute("""
            CREATE TABLE IF NOT EXISTS bot_shop_authorization_migration_conflicts (
                shop_key_hash TEXT PRIMARY KEY,
                shop_key_prefix TEXT NOT NULL,
                candidate_runtime_ids_json TEXT NOT NULL,
                detected_at TEXT NOT NULL
            )
        """)
        # A ShopKey is one authorization identity. Only migrate keys with exactly one
        # active non-alias owner; ambiguous historical ownership is recorded for review.
        exists = conn.execute(
            "SELECT 1 FROM sqlite_master WHERE type='table' AND name='bot_client_shop_binding'"
        ).fetchone()
        if exists:
            rows = conn.execute("""
                SELECT shop_key, COUNT(DISTINCT COALESCE(runtime_client_id,client_id)) AS owner_count,
                       MIN(COALESCE(runtime_client_id,client_id)) AS runtime_id,
                       MIN(client_id) AS legacy_client_id,
                       MAX(seller) AS seller,
                       MAX(updated_at) AS updated_at
                FROM bot_client_shop_binding
                WHERE COALESCE(is_runtime_alias,0)=0 AND TRIM(shop_key)<>''
                GROUP BY shop_key
            """).fetchall()
            for row in rows:
                key = str(row["shop_key"] or "").strip()
                digest = _shop_key_hash(key)
                if int(row["owner_count"] or 0) != 1:
                    candidates = conn.execute("""
                        SELECT DISTINCT COALESCE(runtime_client_id,client_id) AS runtime_id
                        FROM bot_client_shop_binding
                        WHERE shop_key=? AND COALESCE(is_runtime_alias,0)=0
                    """, (key,)).fetchall()
                    conn.execute("""
                        INSERT OR REPLACE INTO bot_shop_authorization_migration_conflicts
                        (shop_key_hash,shop_key_prefix,candidate_runtime_ids_json,detected_at)
                        VALUES(?,?,?,?)
                    """, (digest, key[:12], __import__("json").dumps(
                        sorted(int(x["runtime_id"]) for x in candidates)), core._now()))
                    continue
                principal = conn.execute(
                    "SELECT id,name,enabled FROM client_tokens WHERE id=?",
                    (int(row["runtime_id"]),),
                ).fetchone()
                if principal is None:
                    continue
                conn.execute("""
                    INSERT OR IGNORE INTO bot_shop_authorizations
                    (shop_key_hash,key_prefix,runtime_client_id,shop_name,seller,enabled,
                     source,legacy_client_id,created_at,updated_at)
                    VALUES(?,?,?,?,?,?,'legacy',?,?,?)
                """, (
                    digest, key[:12], int(row["runtime_id"]),
                    str(principal["name"] or row["seller"] or key)[:160],
                    str(row["seller"] or "")[:160], int(bool(principal["enabled"])),
                    int(row["legacy_client_id"]), str(row["updated_at"] or core._now()),
                    str(row["updated_at"] or core._now()),
                ))
        conn.execute("CREATE INDEX IF NOT EXISTS idx_bot_shop_auth_enabled ON bot_shop_authorizations(enabled,updated_at DESC)")



def sync_legacy_binding(client_id: int, shop_key: str) -> Dict[str, Any]:
    """Bridge a valid legacy claim into the new ShopKey-only authorization registry."""
    key = (shop_key or "").strip()
    digest = _shop_key_hash(key)
    with _cp.db() as conn:
        row = conn.execute("""
            SELECT b.runtime_client_id,b.seller,b.updated_at,c.name,c.enabled
            FROM bot_client_shop_binding b
            JOIN client_tokens c ON c.id=COALESCE(b.runtime_client_id,b.client_id)
            WHERE b.client_id=? AND b.shop_key=? AND COALESCE(b.is_runtime_alias,0)=0
        """, (int(client_id), key)).fetchone()
        if row is None:
            raise HTTPException(status_code=403, detail="该 ShopKey 尚未绑定到有效店铺")
        runtime_id = int(row["runtime_client_id"] or client_id)
        existing = conn.execute(
            "SELECT runtime_client_id,enabled FROM bot_shop_authorizations WHERE shop_key_hash=?",
            (digest,),
        ).fetchone()
        if existing is not None and int(existing["runtime_client_id"]) != runtime_id:
            raise HTTPException(status_code=409, detail="ShopKey 已归属其他店铺授权，拒绝覆盖")
        conn.execute("""
            INSERT OR IGNORE INTO bot_shop_authorizations
            (shop_key_hash,key_prefix,runtime_client_id,shop_name,seller,enabled,source,
             legacy_client_id,created_at,updated_at)
            VALUES(?,?,?,?,?,?,'legacy',?,?,?)
        """, (
            digest, key[:12], runtime_id, str(row["name"] or row["seller"] or key)[:160],
            str(row["seller"] or "")[:160], int(bool(row["enabled"])),
            int(client_id), str(row["updated_at"] or core._now()),
            str(row["updated_at"] or core._now()),
        ))
    return resolve_shop_key(key)

def resolve_shop_key(shop_key: str) -> Dict[str, Any]:
    """Resolve a ShopKey directly to its isolated data principal; no client token required."""
    key = (shop_key or "").strip()
    if not key or len(key) > 256:
        raise HTTPException(status_code=401, detail="缺少或无效的 ShopKey")
    with _cp.db() as conn:
        row = conn.execute("""
            SELECT a.runtime_client_id,a.shop_name,a.seller,a.enabled,
                   c.enabled AS principal_enabled,c.is_internal
            FROM bot_shop_authorizations a
            JOIN client_tokens c ON c.id=a.runtime_client_id
            WHERE a.shop_key_hash=?
        """, (_shop_key_hash(key),)).fetchone()
    if row is None:
        raise HTTPException(status_code=403, detail="该 ShopKey 尚未在服务端授权")
    if not bool(row["enabled"]) or not bool(row["principal_enabled"]):
        raise HTTPException(status_code=403, detail="该店铺授权已停用或撤销")
    return {
        "id": int(row["runtime_client_id"]),
        "name": str(row["shop_name"] or row["seller"] or "shop"),
        "shop_key": key,
        "seller": str(row["seller"] or ""),
        "auth_mode": "shop_key",
    }



@router.get("/api/runtime/v1/shop-auth/verify")
def runtime_verify_shop_key(request: __import__("starlette.requests").requests.Request) -> Dict[str, Any]:
    key = (request.headers.get("x-shop-key") or "").strip()
    return {"ok": True, "shop": resolve_shop_key(key)}

@router.post("/api/admin/shops")
def admin_create_shop(data: ShopAuthorizationInput, _: str = Depends(core.require_admin)) -> Dict[str, Any]:
    shop_key = "qns_" + secrets.token_urlsafe(32)
    now = core._now()
    with _cp.db() as conn:
        # Internal principal IDs preserve compatibility with legacy client_id-scoped
        # tables. The random hash is never returned and is not used for authentication.
        opaque = secrets.token_urlsafe(48)
        cursor = conn.execute("""
            INSERT INTO client_tokens(name,token_hash,token_prefix,enabled,created_at,is_internal)
            VALUES(?,?,?,?,?,1)
        """, (data.name.strip(), _cp.hash_token(opaque), "internal-shop", 1, now))
        runtime_id = int(cursor.lastrowid)
        conn.execute("""
            INSERT INTO bot_shop_authorizations
            (shop_key_hash,key_prefix,runtime_client_id,shop_name,seller,enabled,source,
             created_at,updated_at)
            VALUES(?,?,?,?,?,1,'admin',?,?)
        """, (_shop_key_hash(shop_key), shop_key[:12], runtime_id, data.name.strip(),
              data.seller.strip(), now, now))
    return {
        "ok": True,
        "shop": {"name": data.name.strip(), "seller": data.seller.strip(), "enabled": True},
        "shop_key": shop_key,
        "warning": "ShopKey 只显示这一次，请立即绑定到对应店铺并妥善保存。"
    }


@router.get("/api/admin/shops")
def admin_list_shops(_: str = Depends(core.require_admin)) -> List[Dict[str, Any]]:
    with _cp.db() as conn:
        rows = conn.execute("""
            SELECT key_prefix,runtime_client_id,shop_name,seller,enabled,source,
                   created_at,updated_at,revoked_at
            FROM bot_shop_authorizations ORDER BY created_at DESC
        """).fetchall()
    return [dict(row) | {"enabled": bool(row["enabled"])} for row in rows]


@router.post("/api/admin/shops/{runtime_client_id}/toggle")
def admin_toggle_shop(runtime_client_id: int, _: str = Depends(core.require_admin)) -> Dict[str, Any]:
    with _cp.db() as conn:
        row = conn.execute(
            "SELECT enabled FROM bot_shop_authorizations WHERE runtime_client_id=?",
            (runtime_client_id,),
        ).fetchone()
        if row is None:
            raise HTTPException(status_code=404, detail="店铺授权不存在")
        enabled = 0 if bool(row["enabled"]) else 1
        conn.execute("""
            UPDATE bot_shop_authorizations SET enabled=?,updated_at=?,revoked_at=?
            WHERE runtime_client_id=?
        """, (enabled, core._now(), None if enabled else core._now(), runtime_client_id))
        # Keep the internal principal enabled in lockstep, but never delete its data.
        conn.execute("UPDATE client_tokens SET enabled=? WHERE id=?", (enabled, runtime_client_id))
    return {"ok": True, "enabled": bool(enabled), "data_preserved": True}
