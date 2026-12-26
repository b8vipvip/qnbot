from __future__ import annotations

import hashlib
import json
import secrets
import threading
import time
from collections import OrderedDict
from typing import Any, Dict, List

from fastapi import APIRouter, Depends, HTTPException, Request
from pydantic import BaseModel, Field

import bot_web_console as core


router = APIRouter()
_cp: Any = None
_REGISTRATION_LOCK = threading.Lock()
_LAST_USED_TOUCH: OrderedDict[str, float] = OrderedDict()
_LAST_USED_TOUCH_MAX = 4096
_REGISTRATION_WINDOW_SECONDS = 600
_REGISTRATION_PER_HOST_LIMIT = 20
_REGISTRATION_GLOBAL_LIMIT = 500
_REGISTRATION_PENDING_LIMIT = 5000


class ShopAuthorizationInput(BaseModel):
    # Must be the exact deterministic identity reported by the Windows client.
    # shop_id is canonical; shop_identity_key is a compatibility input alias.
    # The server must never invent a different data-scope identity for a real shop.
    shop_id: str = Field(default="", max_length=128)
    shop_identity_key: str = Field(default="", max_length=128)
    name: str = Field(min_length=1, max_length=160)
    seller: str = Field(default="", max_length=160)


def _admin_input_shop_id(data: ShopAuthorizationInput) -> str:
    canonical = (data.shop_id or "").strip()
    legacy = (data.shop_identity_key or "").strip()
    if canonical and legacy and canonical != legacy:
        raise HTTPException(status_code=422, detail="shop_id 与旧 shop_identity_key 店铺身份不一致")
    identity = canonical or legacy
    if len(identity) < 4 or len(identity) > 128:
        raise HTTPException(status_code=422, detail="必须提供有效的 ShopId")
    return identity


class ShopAuthorizationRenameInput(BaseModel):
    name: str = Field(min_length=1, max_length=160)


def _shop_access_key_hash(shop_access_key: str) -> str:
    return hashlib.sha256((shop_access_key or "").strip().encode("utf-8")).hexdigest()

def _touch_last_used(identity: str, column: str, value: str) -> None:
    # Bounded process-local write coalescing; cache only after the DB write succeeds.
    now_mono = time.monotonic()
    with _REGISTRATION_LOCK:
        last = _LAST_USED_TOUCH.get(identity)
        if last is not None and now_mono - last < 60:
            _LAST_USED_TOUCH.move_to_end(identity)
            return
    if column == "shop_key_hash":
        sql = "UPDATE bot_shop_authorizations SET last_used_at=? WHERE shop_key_hash=?"
    elif column == "shop_identity_key":
        sql = "UPDATE bot_shop_authorizations SET last_used_at=? WHERE shop_identity_key=?"
    else:
        raise ValueError("unsupported authorization last-used lookup column")
    with _cp.db() as conn:
        conn.execute(sql, (core._now(), value))
    with _REGISTRATION_LOCK:
        _LAST_USED_TOUCH[identity] = now_mono
        _LAST_USED_TOUCH.move_to_end(identity)
        while len(_LAST_USED_TOUCH) > _LAST_USED_TOUCH_MAX:
            _LAST_USED_TOUCH.popitem(last=False)


def install(control_plane: Any) -> None:
    global _cp
    _cp = control_plane
    control_plane.app.include_router(router)


def _admin(request: Request) -> str:
    if _cp is None:
        raise HTTPException(status_code=503, detail="控制面尚未初始化")
    return _cp.require_admin(request)


def init_db() -> None:
    """Create a server-issued ShopKey registry without changing legacy shop identity IDs.

    Existing deterministic ShopKeys remain internal data-scope IDs only. They are never
    accepted as authentication secrets. Administrators issue a separate high-entropy
    ShopKey and bind it one-to-one to an existing internal shop identity.
    """
    with _cp.db() as conn:
        conn.execute("""
            CREATE TABLE IF NOT EXISTS bot_shop_authorizations (
                shop_key_hash TEXT PRIMARY KEY,
                key_prefix TEXT NOT NULL,
                shop_identity_key TEXT NOT NULL UNIQUE,
                runtime_client_id INTEGER NOT NULL UNIQUE,
                shop_name TEXT NOT NULL,
                seller TEXT NOT NULL DEFAULT '',
                enabled INTEGER NOT NULL DEFAULT 1,
                auth_version INTEGER NOT NULL DEFAULT 1,
                source TEXT NOT NULL DEFAULT 'admin',
                legacy_client_id INTEGER,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                last_used_at TEXT,
                revoked_at TEXT,
                FOREIGN KEY(runtime_client_id) REFERENCES client_tokens(id)
            )
        """)
        conn.execute("""
            CREATE TABLE IF NOT EXISTS bot_shop_authorization_candidates (
                shop_identity_key TEXT PRIMARY KEY,
                runtime_client_id INTEGER NOT NULL,
                shop_name TEXT NOT NULL,
                seller TEXT NOT NULL DEFAULT '',
                discovered_at TEXT NOT NULL
            )
        """)
        conn.execute("""
            CREATE TABLE IF NOT EXISTS bot_shop_authorization_migration_conflicts (
                shop_identity_key TEXT PRIMARY KEY,
                candidate_runtime_ids_json TEXT NOT NULL,
                detected_at TEXT NOT NULL
            )
        """)
        conn.execute("""
            CREATE TABLE IF NOT EXISTS bot_shop_registration_rate_limits (
                scope TEXT PRIMARY KEY,
                window_started REAL NOT NULL,
                attempts INTEGER NOT NULL
            )
        """)
        exists = conn.execute(
            "SELECT 1 FROM sqlite_master WHERE type='table' AND name='bot_client_shop_binding'"
        ).fetchone()
        if exists:
            # Quarantine every identity that shares one runtime principal in a
            # single pass. Incremental candidate insertion can otherwise miss a
            # third (or later) identity after an earlier pair was removed.
            shared_principals = conn.execute("""
                SELECT COALESCE(runtime_client_id,client_id) AS runtime_id
                FROM bot_client_shop_binding
                WHERE COALESCE(is_runtime_alias,0)=0 AND TRIM(shop_key)<>''
                GROUP BY COALESCE(runtime_client_id,client_id)
                HAVING COUNT(DISTINCT shop_key)>1
            """).fetchall()
            for shared_row in shared_principals:
                shared_runtime_id = int(shared_row["runtime_id"])
                identities = conn.execute("""
                    SELECT DISTINCT shop_key FROM bot_client_shop_binding
                    WHERE COALESCE(runtime_client_id,client_id)=?
                      AND COALESCE(is_runtime_alias,0)=0 AND TRIM(shop_key)<>''
                """, (shared_runtime_id,)).fetchall()
                for identity_row in identities:
                    shared_identity = str(identity_row["shop_key"] or "").strip()
                    conn.execute("""
                        INSERT OR REPLACE INTO bot_shop_authorization_migration_conflicts
                        (shop_identity_key,candidate_runtime_ids_json,detected_at)
                        VALUES(?,?,?)
                    """, (shared_identity, json.dumps([shared_runtime_id]), core._now()))
                    conn.execute(
                        "DELETE FROM bot_shop_authorization_candidates WHERE shop_identity_key=?",
                        (shared_identity,),
                    )
            rows = conn.execute("""
                SELECT shop_key,
                       COUNT(DISTINCT COALESCE(runtime_client_id,client_id)) AS principal_count,
                       MIN(COALESCE(runtime_client_id,client_id)) AS runtime_id,
                       MIN(client_id) AS legacy_client_id,
                       MAX(seller) AS seller,
                       MAX(updated_at) AS updated_at
                FROM bot_client_shop_binding
                WHERE COALESCE(is_runtime_alias,0)=0 AND TRIM(shop_key)<>''
                GROUP BY shop_key
            """).fetchall()
            for row in rows:
                identity = str(row["shop_key"] or "").strip()
                if conn.execute("SELECT 1 FROM bot_shop_authorization_migration_conflicts WHERE shop_identity_key=?", (identity,)).fetchone():
                    continue
                if int(row["principal_count"] or 0) != 1:
                    candidates = conn.execute("""
                        SELECT DISTINCT COALESCE(runtime_client_id,client_id) AS runtime_id
                        FROM bot_client_shop_binding
                        WHERE shop_key=? AND COALESCE(is_runtime_alias,0)=0
                    """, (identity,)).fetchall()
                    candidate_ids = sorted(int(x["runtime_id"]) for x in candidates)
                    conn.execute("""
                        INSERT OR REPLACE INTO bot_shop_authorization_migration_conflicts
                        (shop_identity_key,candidate_runtime_ids_json,detected_at)
                        VALUES(?,?,?)
                    """, (identity, json.dumps(candidate_ids), core._now()))
                    for runtime_id in candidate_ids:
                        shared = conn.execute("""
                            SELECT DISTINCT shop_key FROM bot_client_shop_binding
                            WHERE COALESCE(runtime_client_id,client_id)=?
                              AND COALESCE(is_runtime_alias,0)=0 AND shop_key<>?
                        """, (runtime_id, identity)).fetchall()
                        for other in shared:
                            other_identity = str(other["shop_key"])
                            conn.execute("""
                                INSERT OR REPLACE INTO bot_shop_authorization_migration_conflicts
                                (shop_identity_key,candidate_runtime_ids_json,detected_at)
                                VALUES(?,?,?)
                            """, (other_identity, json.dumps([runtime_id]), core._now()))
                            conn.execute(
                                "DELETE FROM bot_shop_authorization_candidates WHERE shop_identity_key=?",
                                (other_identity,),
                            )
                    conn.execute(
                        "DELETE FROM bot_shop_authorization_candidates WHERE shop_identity_key=?",
                        (identity,),
                    )
                    continue
                runtime_id = int(row["runtime_id"])
                duplicate_principal = conn.execute("""
                    SELECT shop_identity_key FROM bot_shop_authorization_candidates
                    WHERE runtime_client_id=? AND shop_identity_key<>? LIMIT 1
                """, (runtime_id, identity)).fetchone()
                if duplicate_principal:
                    other_identity = str(duplicate_principal["shop_identity_key"])
                    candidate_ids = json.dumps([runtime_id])
                    for conflicted_identity in (identity, other_identity):
                        conn.execute("""
                            INSERT OR REPLACE INTO bot_shop_authorization_migration_conflicts
                            (shop_identity_key,candidate_runtime_ids_json,detected_at)
                            VALUES(?,?,?)
                        """, (conflicted_identity, candidate_ids, core._now()))
                        conn.execute(
                            "DELETE FROM bot_shop_authorization_candidates WHERE shop_identity_key=?",
                            (conflicted_identity,),
                        )
                    continue
                principal = conn.execute(
                    "SELECT id,name FROM client_tokens WHERE id=?",
                    (runtime_id,),
                ).fetchone()
                if principal is None:
                    continue
                conn.execute("""
                    INSERT OR IGNORE INTO bot_shop_authorization_candidates
                    (shop_identity_key,runtime_client_id,shop_name,seller,discovered_at)
                    VALUES(?,?,?,?,?)
                """, (
                    identity, runtime_id,
                    str(principal["name"] or row["seller"] or identity)[:160],
                    str(row["seller"] or "")[:160],
                    str(row["updated_at"] or core._now()),
                ))
        auth_columns = {row["name"] for row in conn.execute("PRAGMA table_info(bot_shop_authorizations)").fetchall()}
        if "last_used_at" not in auth_columns:
            conn.execute("ALTER TABLE bot_shop_authorizations ADD COLUMN last_used_at TEXT")
        if "auth_version" not in auth_columns:
            conn.execute("ALTER TABLE bot_shop_authorizations ADD COLUMN auth_version INTEGER NOT NULL DEFAULT 1")
        conn.execute("CREATE INDEX IF NOT EXISTS idx_bot_shop_auth_enabled ON bot_shop_authorizations(enabled,updated_at DESC)")



def request_shop_id(request: Request) -> str:
    """Read canonical ShopId from the versioned header, preserving legacy clients.

    If both headers are present they must identify the same shop. Neither header
    is an authorization credential; Bearer ShopAccessKey remains mandatory.
    """
    canonical = (request.headers.get("x-shop-id") or "").strip()
    legacy = (request.headers.get("x-shop-key") or "").strip()
    if canonical and legacy and canonical != legacy:
        raise HTTPException(status_code=400, detail="X-Shop-Id 与旧版 X-Shop-Key 店铺身份不一致")
    return canonical or legacy


def resolve_shop_access_key(shop_access_key: str) -> Dict[str, Any]:
    """Resolve a high-entropy server-issued ShopAccessKey to its canonical ShopId."""
    credential = (shop_access_key or "").strip()
    if not credential or len(credential) > 256:
        raise HTTPException(status_code=401, detail="缺少或无效的 ShopAccessKey")
    with _cp.db() as conn:
        row = conn.execute("""
            SELECT a.runtime_client_id,a.shop_identity_key,a.shop_name,a.seller,a.enabled,a.auth_version,
                   c.id AS principal_exists
            FROM bot_shop_authorizations a
            LEFT JOIN client_tokens c ON c.id=a.runtime_client_id
            WHERE a.shop_key_hash=?
        """, (_shop_access_key_hash(credential),)).fetchone()
    if row is None:
        raise HTTPException(status_code=403, detail="ShopAccessKey 不存在或未授权")
    if not bool(row["enabled"]):
        raise HTTPException(status_code=403, detail="该店铺授权已停用或撤销")
    _touch_last_used("credential:" + _shop_access_key_hash(credential), "shop_key_hash", _shop_access_key_hash(credential))
    if row["principal_exists"] is None:
        raise HTTPException(status_code=503, detail="店铺数据主体缺失，已阻止访问")
    return {
        "id": int(row["runtime_client_id"]),
        "name": str(row["shop_name"] or row["seller"] or "shop"),
        # shop_id is the sole canonical business identity. shop_key remains
        # a compatibility alias carrying exactly the same value (never a secret).
        "shop_id": str(row["shop_identity_key"]),
        "shop_key": str(row["shop_identity_key"]),
        "seller": str(row["seller"] or ""),
        "auth_mode": "shop_key",  # legacy compatibility value
        "auth_scheme": "shop_access_key",
        "auth_version": int(row["auth_version"] or 1),
    }



def resolve_shop_key(shop_access_key: str) -> Dict[str, Any]:
    """Deprecated compatibility alias; the argument is a ShopAccessKey, not a ShopId."""
    return resolve_shop_access_key(shop_access_key)

def resolve_shop_identity(shop_identity_key: str) -> Dict[str, Any]:
    identity = (shop_identity_key or "").strip()
    if not identity or len(identity) > 128:
        raise HTTPException(status_code=401, detail="缺少当前店铺身份")
    with _cp.db() as conn:
        row = conn.execute("""
            SELECT a.runtime_client_id,a.shop_name,a.seller,a.enabled,a.auth_version,
                   c.id AS principal_exists
            FROM bot_shop_authorizations a
            LEFT JOIN client_tokens c ON c.id=a.runtime_client_id
            WHERE a.shop_identity_key=?
        """, (identity,)).fetchone()
    if row is None:
        raise HTTPException(status_code=403, detail="当前店铺尚未完成 ShopAccessKey 授权")
    if not bool(row["enabled"]):
        raise HTTPException(status_code=403, detail="当前店铺授权已停用或撤销")
    if row["principal_exists"] is None:
        raise HTTPException(status_code=503, detail="店铺数据主体缺失，已阻止访问")
    _touch_last_used("identity:" + identity, "shop_identity_key", identity)
    return {
        "id": int(row["runtime_client_id"]),
        "name": str(row["shop_name"] or row["seller"] or "shop"),
        "shop_id": identity,
        "shop_key": identity,  # compatibility alias; same canonical Shop ID
        "seller": str(row["seller"] or ""),
        "auth_mode": "shop_key_session",  # legacy compatibility value
        "auth_scheme": "shop_web_session",
        "auth_version": int(row["auth_version"] or 1),
    }


def sync_legacy_binding(client_id: int, shop_identity_key: str) -> Dict[str, Any]:
    """Temporary compatibility bridge for a pre-existing binding only.

    A shop that has any ShopKey registry record (enabled or revoked) must never
    fall back to a legacy client token. The bridge cannot create or claim bindings.
    """
    identity = (shop_identity_key or "").strip()
    with _cp.db() as conn:
        authorization = conn.execute(
            "SELECT enabled FROM bot_shop_authorizations WHERE shop_identity_key=?",
            (identity,),
        ).fetchone()
        if authorization is not None:
            raise HTTPException(
                status_code=403,
                detail="该店铺已迁移到 ShopAccessKey 授权，旧客户端令牌不能回退访问",
            )
        row = conn.execute("""
            SELECT b.runtime_client_id,b.seller,c.name
            FROM bot_client_shop_binding b
            JOIN client_tokens c ON c.id=COALESCE(b.runtime_client_id,b.client_id)
            WHERE b.client_id=? AND b.shop_key=? AND COALESCE(b.is_runtime_alias,0)=0
        """, (int(client_id), identity)).fetchone()
    if row is None:
        raise HTTPException(status_code=403, detail="该店铺没有预先存在的旧绑定，禁止通过旧令牌自动认领")
    return {
        "id": int(row["runtime_client_id"] or client_id),
        "name": str(row["name"] or row["seller"] or "legacy shop"),
        "shop_id": identity,
        "shop_key": identity,
        "seller": str(row["seller"] or ""),
        "auth_mode": "legacy_client_token",
        "auth_scheme": "legacy_client_token",
    }



def _rate_limit_registration(request: Request) -> None:
    # Persist both per-source and global windows so multiple app workers share limits.
    host = getattr(getattr(request, "client", None), "host", "") or "unknown"
    host_scope = "ip:" + hashlib.sha256(host.encode("utf-8")).hexdigest()
    now = time.time()
    with _cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        conn.execute(
            "DELETE FROM bot_shop_registration_rate_limits WHERE scope LIKE 'ip:%' AND window_started<?",
            (now - _REGISTRATION_WINDOW_SECONDS,),
        )
        scopes = (
            ("global", _REGISTRATION_GLOBAL_LIMIT),
            (host_scope, _REGISTRATION_PER_HOST_LIMIT),
        )
        for scope, limit in scopes:
            row = conn.execute(
                "SELECT window_started,attempts FROM bot_shop_registration_rate_limits WHERE scope=?",
                (scope,),
            ).fetchone()
            if row is None or now - float(row["window_started"]) >= _REGISTRATION_WINDOW_SECONDS:
                conn.execute(
                    "INSERT OR REPLACE INTO bot_shop_registration_rate_limits(scope,window_started,attempts) VALUES(?,?,1)",
                    (scope, now),
                )
            else:
                attempts = int(row["attempts"])
                if attempts >= limit:
                    raise HTTPException(status_code=429, detail="店铺身份登记请求过于频繁，请稍后重试")
                conn.execute(
                    "UPDATE bot_shop_registration_rate_limits SET attempts=? WHERE scope=?",
                    (attempts + 1, scope),
                )


@router.post("/api/runtime/v1/shop-auth/register")
def runtime_register_shop(request: Request) -> Dict[str, Any]:
    """Unauthenticated callers cannot claim shop identities; admins provision shops out of band."""
    raise HTTPException(
        status_code=403,
        detail={
            "code": "shop_enrollment_requires_admin_provisioning",
            "message": "首次绑定必须由管理员在服务端店铺授权中登记本店 ShopId 并签发 ShopAccessKey；客户端提交的内部身份 ID 不作为归属证明。",
        },
    )


@router.get("/api/runtime/v1/shop-auth/verify")
def runtime_verify_shop_key(request: Request) -> Dict[str, Any]:
    # Legacy function name retained; request_shop_id reads ShopId while Bearer carries ShopAccessKey.
    # legacy client-token bridge. A predictable internal shop ID is never a credential.
    identity = request_shop_id(request)
    shop = core._runtime_client(request)
    if not identity or identity != shop["shop_id"]:
        raise HTTPException(status_code=403, detail="ShopId 与当前已认证店铺身份不匹配")
    # Never expose runtime_client_id as a second shop identity. Both legacy
    # and current clients receive the same canonical Shop ID.
    public_shop = {k: v for k, v in shop.items() if k not in {"id", "runtime_client_id"}}
    public_shop["shop_id"] = public_shop.get("shop_id") or public_shop.get("shop_key", "")
    return {"ok": True, "shop": public_shop}


@router.post("/api/admin/shops")
def admin_create_shop(data: ShopAuthorizationInput, _: str = Depends(_admin)) -> Dict[str, Any]:
    identity = _admin_input_shop_id(data)
    now = core._now()
    with _cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        conflict = conn.execute(
            "SELECT 1 FROM bot_shop_authorization_migration_conflicts WHERE shop_identity_key=?",
            (identity,),
        ).fetchone()
        if conflict:
            raise HTTPException(status_code=409, detail="该店铺历史身份存在归属冲突，禁止自动签发 ShopAccessKey")
        candidate = conn.execute("""
            SELECT runtime_client_id,seller,shop_name
            FROM bot_shop_authorization_candidates WHERE shop_identity_key=?
        """, (identity,)).fetchone()
        if candidate is None:
            # Trusted out-of-band provisioning: only an authenticated admin can
            # create the first runtime principal for a new shop identity.
            opaque = secrets.token_urlsafe(48)
            cursor = conn.execute("""
                INSERT INTO client_tokens(name,token_hash,token_prefix,enabled,created_at,is_internal)
                VALUES(?,?,?,?,?,1)
            """, (
                data.name.strip()[:160], _cp.hash_token(opaque), "internal-shop", 1, now
            ))
            runtime_id = int(cursor.lastrowid)
            conn.execute("""
                INSERT INTO bot_shop_authorization_candidates
                (shop_identity_key,runtime_client_id,shop_name,seller,discovered_at)
                VALUES(?,?,?,?,?)
            """, (identity, runtime_id, data.name.strip()[:160],
                  data.seller.strip()[:160], now))
            candidate = {
                "runtime_client_id": runtime_id,
                "seller": data.seller.strip()[:160],
                "shop_name": data.name.strip()[:160],
            }
        existing = conn.execute(
            "SELECT runtime_client_id,enabled FROM bot_shop_authorizations WHERE shop_identity_key=?",
            (identity,),
        ).fetchone()
        if existing and bool(existing["enabled"]):
            raise HTTPException(status_code=409, detail="该店铺已经拥有 ShopAccessKey 授权，请使用重新生成操作")
        runtime_id = int(candidate["runtime_client_id"])
        if existing and int(existing["runtime_client_id"]) != runtime_id:
            raise HTTPException(status_code=409, detail="撤销记录与当前店铺运行主体不一致，禁止自动重绑")
        existing_principal = conn.execute(
            """SELECT shop_identity_key FROM bot_shop_authorizations
               WHERE runtime_client_id=? AND shop_identity_key<>?""",
            (runtime_id, identity),
        ).fetchone()
        if existing_principal:
            raise HTTPException(status_code=409, detail="该内部运行主体已分配给其他店铺，禁止重复授权")
        shop_access_key = "qns_" + secrets.token_urlsafe(32)
        if existing:
            # Reissue in place: preserve the ShopId and RuntimePrincipalId while
            # replacing the credential and clearing the soft-delete tombstone.
            conn.execute("""
                UPDATE bot_shop_authorizations
                SET shop_key_hash=?,key_prefix=?,shop_name=?,seller=?,enabled=1,
                    source='admin',legacy_client_id=?,updated_at=?,last_used_at=NULL,
                    revoked_at=NULL,auth_version=auth_version+1
                WHERE shop_identity_key=?
            """, (
                _shop_access_key_hash(shop_access_key), shop_access_key[:12], data.name.strip(),
                (data.seller.strip() or str(candidate["seller"] or ""))[:160],
                runtime_id, now, identity,
            ))
        else:
            conn.execute("""
                INSERT INTO bot_shop_authorizations
                (shop_key_hash,key_prefix,shop_identity_key,runtime_client_id,shop_name,seller,
                 enabled,source,legacy_client_id,created_at,updated_at)
                VALUES(?,?,?,?,?,?,1,'admin',?,?,?)
            """, (
                _shop_access_key_hash(shop_access_key), shop_access_key[:12], identity,
                runtime_id, data.name.strip(),
                (data.seller.strip() or str(candidate["seller"] or ""))[:160],
                runtime_id, now, now,
            ))
    return {
        "ok": True,
        "shop": {"name": data.name.strip(), "seller": data.seller.strip(), "shop_id": identity, "shop_identity_key": identity},
        "shop_access_key": shop_access_key,
        "shop_key": shop_access_key,  # legacy response alias; same secret, one-time display only
        "warning": "服务端授权密钥只显示这一次。请将其配置到对应 Windows 店铺。"
    }


@router.get("/api/admin/shops")
def admin_list_shops(_: str = Depends(_admin)) -> List[Dict[str, Any]]:
    with _cp.db() as conn:
        rows = conn.execute("""
            SELECT c.shop_identity_key,c.runtime_client_id,c.shop_name,c.seller,c.discovered_at,
                   a.key_prefix,a.enabled,a.source,a.created_at,a.updated_at,a.last_used_at,a.revoked_at
            FROM bot_shop_authorization_candidates c
            LEFT JOIN bot_shop_authorizations a ON a.shop_identity_key=c.shop_identity_key
            WHERE NOT EXISTS (SELECT 1 FROM bot_shop_authorization_migration_conflicts x WHERE x.shop_identity_key=c.shop_identity_key)
            ORDER BY c.discovered_at DESC
        """).fetchall()
        conflicts = conn.execute("""
            SELECT shop_identity_key,candidate_runtime_ids_json,detected_at
            FROM bot_shop_authorization_migration_conflicts ORDER BY detected_at DESC
        """).fetchall()
    result = [dict(row) | {
        "shop_id": str(row["shop_identity_key"]),
        "authorized": bool(row["key_prefix"]),
        "enabled": bool(row["enabled"]) if row["enabled"] is not None else False,
    } for row in rows]
    result.extend({
        "shop_id": str(row["shop_identity_key"]),
        "shop_identity_key": row["shop_identity_key"],
        "authorized": False,
        "migration_conflict": True,
        "candidate_runtime_ids": json.loads(row["candidate_runtime_ids_json"] or "[]"),
        "discovered_at": row["detected_at"],
    } for row in conflicts)
    return result


@router.post("/api/admin/shops/{runtime_client_id}/rotate")
def admin_rotate_shop_key(runtime_client_id: int, _: str = Depends(_admin)) -> Dict[str, Any]:
    shop_access_key = "qns_" + secrets.token_urlsafe(32)
    now = core._now()
    with _cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        row = conn.execute(
            "SELECT shop_identity_key,enabled FROM bot_shop_authorizations WHERE runtime_client_id=?",
            (runtime_client_id,),
        ).fetchone()
        if row is None:
            raise HTTPException(status_code=404, detail="店铺授权不存在")
        conn.execute("""
            UPDATE bot_shop_authorizations
            SET shop_key_hash=?,key_prefix=?,updated_at=?,revoked_at=NULL,auth_version=auth_version+1
            WHERE runtime_client_id=?
        """, (_shop_access_key_hash(shop_access_key), shop_access_key[:12], now, runtime_client_id))
    return {
        "ok": True,
        "shop_id": str(row["shop_identity_key"]),
        "shop_identity_key": str(row["shop_identity_key"]),  # legacy response alias
        "enabled": bool(row["enabled"]),
        "shop_access_key": shop_access_key,
        "shop_key": shop_access_key,  # legacy response alias; same secret, one-time display only
        "warning": "旧服务端授权密钥已立即失效。新密钥只显示这一次，请更新该店铺所有设备。"
    }


@router.post("/api/admin/shops/{runtime_client_id}/toggle")
def admin_toggle_shop(runtime_client_id: int, _: str = Depends(_admin)) -> Dict[str, Any]:
    with _cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        row = conn.execute(
            "SELECT enabled,key_prefix FROM bot_shop_authorizations WHERE runtime_client_id=?",
            (runtime_client_id,),
        ).fetchone()
        if row is None:
            raise HTTPException(status_code=404, detail="店铺授权不存在")
        if not str(row["key_prefix"] or "").strip():
            raise HTTPException(
                status_code=409,
                detail="该授权已撤销且不存在可用凭证，请先重新签发或轮换 ShopAccessKey",
            )
        enabled = 0 if bool(row["enabled"]) else 1
        conn.execute("""
            UPDATE bot_shop_authorizations SET enabled=?,updated_at=?,revoked_at=?,auth_version=auth_version+1
            WHERE runtime_client_id=?
        """, (enabled, core._now(), None if enabled else core._now(), runtime_client_id))
    return {"ok": True, "enabled": bool(enabled), "data_preserved": True}

@router.patch("/api/admin/shops/{runtime_client_id}")
def admin_rename_shop(
    runtime_client_id: int,
    data: ShopAuthorizationRenameInput,
    _: str = Depends(_admin),
) -> Dict[str, Any]:
    name = data.name.strip()
    if not name:
        raise HTTPException(status_code=422, detail="店铺名称不能为空")
    now = core._now()
    with _cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        row = conn.execute(
            "SELECT shop_identity_key FROM bot_shop_authorizations WHERE runtime_client_id=?",
            (runtime_client_id,),
        ).fetchone()
        if row is None:
            raise HTTPException(status_code=404, detail="授权码不存在")
        identity = str(row["shop_identity_key"])
        conn.execute(
            "UPDATE bot_shop_authorizations SET shop_name=?,updated_at=? WHERE runtime_client_id=?",
            (name[:160], now, runtime_client_id),
        )
        conn.execute(
            "UPDATE bot_shop_authorization_candidates SET shop_name=? WHERE shop_identity_key=?",
            (name[:160], identity),
        )
    return {"ok": True, "name": name[:160]}


@router.delete("/api/admin/shops/{runtime_client_id}")
def admin_delete_shop_authorization(runtime_client_id: int, _: str = Depends(_admin)) -> Dict[str, Any]:
    # Revoke the credential but retain a disabled registry tombstone. Physically
    # deleting this row would let a pre-existing legacy client token fall back
    # through sync_legacy_binding and regain access to the same ShopId.
    now = core._now()
    replacement_secret = "qns_" + secrets.token_urlsafe(32)
    with _cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        row = conn.execute(
            "SELECT shop_identity_key FROM bot_shop_authorizations WHERE runtime_client_id=?",
            (runtime_client_id,),
        ).fetchone()
        if row is None:
            raise HTTPException(status_code=404, detail="授权码不存在")
        conn.execute("""
            UPDATE bot_shop_authorizations
            SET shop_key_hash=?,key_prefix='',enabled=0,updated_at=?,last_used_at=NULL,
                revoked_at=?,auth_version=auth_version+1
            WHERE runtime_client_id=?
        """, (_shop_access_key_hash(replacement_secret), now, now, runtime_client_id))
    return {
        "ok": True,
        "deleted": True,
        "shop_id": str(row["shop_identity_key"]),
        "shop_identity_key": str(row["shop_identity_key"]),  # legacy response alias
        "data_preserved": True,
        "message": "授权凭证已删除并撤销；服务端保留身份撤销记录以阻止旧令牌回退访问，可重新签发。",
    }

@router.get("/api/admin/shops/identity-audit")
def admin_shop_identity_audit(
    shop_identity_key: str = "",
    _: str = Depends(_admin),
    client_token_fingerprint: str = "",
    shop_id: str = "",
) -> Dict[str, Any]:
    """Read-only inventory of identity, runtime-principal and shop-scoped rows.

    This endpoint deliberately does not merge identities or mutate tenant data.
    Counts are diagnostic evidence for a separately reviewed migration.
    """
    canonical = (shop_id or "").strip()
    legacy = (shop_identity_key or "").strip()
    if canonical and legacy and canonical != legacy:
        raise HTTPException(status_code=422, detail="shop_id 与旧 shop_identity_key 店铺身份不一致")
    requested = canonical or legacy
    if not requested or len(requested) > 128:
        raise HTTPException(status_code=422, detail="必须指定有效的 Shop ID，避免全库批量扫描")
    fingerprint = (client_token_fingerprint or "").strip().lower()
    if fingerprint and (
        len(fingerprint) != 12
        or any(character not in "0123456789abcdef" for character in fingerprint)
    ):
        raise HTTPException(status_code=422, detail="客户端授权指纹格式无效，必须为12位SHA-256十六进制前缀")

    with _cp.db() as conn:
        candidates = conn.execute("""
            SELECT c.shop_identity_key,c.runtime_client_id,c.shop_name,c.seller,
                   c.discovered_at,a.enabled,a.key_prefix,a.shop_key_hash,a.auth_version,
                   a.last_used_at,a.revoked_at
            FROM bot_shop_authorization_candidates c
            LEFT JOIN bot_shop_authorizations a ON a.shop_identity_key=c.shop_identity_key
            WHERE c.shop_identity_key=?
            ORDER BY c.discovered_at DESC LIMIT 1
        """, (requested,)).fetchall()
        if not candidates:
            candidates = conn.execute("""
                SELECT a.shop_identity_key,a.runtime_client_id,a.shop_name,a.seller,
                       a.created_at AS discovered_at,a.enabled,a.key_prefix,a.shop_key_hash,a.auth_version,
                       a.last_used_at,a.revoked_at
                FROM bot_shop_authorizations a
                WHERE a.shop_identity_key=?
                LIMIT 1
            """, (requested,)).fetchall()
        conflicts = conn.execute("""
            SELECT shop_identity_key,candidate_runtime_ids_json,detected_at
            FROM bot_shop_authorization_migration_conflicts
            WHERE shop_identity_key=?
            ORDER BY detected_at DESC LIMIT 1
        """, (requested,)).fetchall()

        if requested and not candidates and not conflicts:
            raise HTTPException(status_code=404, detail="未找到该 Shop ID 的身份记录")

        tables = []
        for table_row in conn.execute("""
            SELECT name FROM sqlite_master
            WHERE type='table' AND name LIKE 'bot_%'
            ORDER BY name LIMIT 300
        """).fetchall():
            table = str(table_row["name"])
            columns = {
                str(row["name"])
                for row in conn.execute('PRAGMA table_info("' + table.replace('"', '""') + '")').fetchall()
            }
            dimensions = [name for name in ("shop_id", "shop_key", "shop_identity_key", "client_id", "runtime_client_id")
                          if name in columns]
            if dimensions:
                indexed_dimensions = set()
                for index_row in conn.execute('PRAGMA index_list("' + table.replace('"', '""') + '")').fetchall():
                    index_name = str(index_row["name"])
                    index_columns = conn.execute(
                        'PRAGMA index_info("' + index_name.replace('"', '""') + '")'
                    ).fetchall()
                    # Only the left-most index column supports an equality lookup
                    # without scanning the rest of a composite index.
                    if index_columns:
                        indexed_dimensions.add(str(index_columns[0]["name"]))
                tables.append((table, dimensions, indexed_dimensions))
        table_inventory = []
        for row in candidates:
            identity = str(row["shop_identity_key"] or "")
            runtime_id = int(row["runtime_client_id"] or 0)
            counts = []
            for table, dimensions, indexed_dimensions in tables:
                item = {"table": table}
                has_rows = False
                skipped = []
                for dimension in dimensions:
                    value = identity if dimension in ("shop_id", "shop_key", "shop_identity_key") else runtime_id
                    if not value:
                        continue
                    if dimension not in indexed_dimensions:
                        skipped.append(dimension)
                        continue
                    quoted_table = '"' + table.replace('"', '""') + '"'
                    quoted_column = '"' + dimension.replace('"', '""') + '"'
                    count = int(conn.execute(
                        "SELECT COUNT(*) FROM " + quoted_table + " WHERE " + quoted_column + "=?",
                        (value,),
                    ).fetchone()[0])
                    if count:
                        item[dimension + "_rows"] = count
                        has_rows = True
                if skipped:
                    item["count_skipped_unindexed_dimensions"] = skipped
                if has_rows or skipped:
                    counts.append(item)
            table_inventory.append({
                "shop_id": identity,
                "runtime_principal_id": runtime_id,
                "shop_name": str(row["shop_name"] or ""),
                "seller": str(row["seller"] or ""),
                "authorized": bool(row["key_prefix"]),
                "enabled": bool(row["enabled"]) if row["enabled"] is not None else False,
                "credential_fingerprint_matches": (
                    bool(row["shop_key_hash"])
                    and str(row["shop_key_hash"]).lower().startswith(fingerprint)
                    if fingerprint else None
                ),
                "auth_version": int(row["auth_version"] or 0),
                "last_used_at": row["last_used_at"],
                "revoked_at": row["revoked_at"],
                "discovered_at": row["discovered_at"],
                "data_counts": counts,
            })

        return {
            "ok": True,
            "read_only": True,
            "mutated": False,
            "scope": requested,
            "shops": table_inventory,
            "conflicts": [{
                "shop_id": str(row["shop_identity_key"]),
                "candidate_runtime_principal_ids": json.loads(row["candidate_runtime_ids_json"] or "[]"),
                "detected_at": row["detected_at"],
            } for row in conflicts],
            "tables_scanned": len(tables),
            "warning": "Counts are diagnostic only. They do not prove two identities belong to the same store and must not be used to auto-merge data.",
        }
