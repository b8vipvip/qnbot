from __future__ import annotations

import json
from typing import Any, Dict, List

from fastapi import APIRouter, HTTPException, Request
from fastapi.responses import JSONResponse
from pydantic import BaseModel, Field

import bot_web_console as core
import bot_shop_authorization


router = APIRouter()
_cp: Any = None
CLAIM_PATH = "/api/runtime/v1/shop-binding/claim"
LIST_PATH = "/api/runtime/v1/shop-binding"
UNBIND_PREFIX = "/api/runtime/v1/shop-binding/"


class ShopBindingClaimInput(BaseModel):
    force: bool = False
    seller: str = Field(default="", max_length=160)


def install(control_plane: Any) -> None:
    global _cp
    _cp = control_plane
    control_plane.app.include_router(router)

    @control_plane.app.middleware("http")
    async def enforce_runtime_shop_binding(request: Request, call_next):
        path = request.url.path
        if path.startswith("/api/runtime/v1/") and path not in (CLAIM_PATH, LIST_PATH) and not path.startswith(UNBIND_PREFIX):
            try:
                # Resolve the canonical ShopId first, while retaining the strict legacy
                # X-Shop-Key fallback and rejecting conflicting dual-header values.
                # This keeps the legacy binding guard active for canonical-only clients.
                shop_id = bot_shop_authorization.request_shop_id(request)
            except HTTPException as exc:
                return JSONResponse(status_code=exc.status_code, content={"detail": exc.detail})
            token = core._bearer(request)
            if shop_id and token:
                client = core._client_by_token(token, capture_cipher=True, request_path=path)
                if client:
                    try:
                        # Runtime requests may validate an existing legacy binding, but
                        # must never create a new one. Explicit claim remains the only
                        # path that can add a legacy binding during migration.
                        if getattr(bot_shop_authorization, "_cp", None) is not None:
                            # The ShopId/ShopAccessKey registry is active. This branch is
                            # deliberately read-only: validate the pre-existing legacy binding
                            # without refreshing seller data, creating aliases, or mutating
                            # knowledge-tenant membership.
                            bot_shop_authorization.sync_legacy_binding(int(client["id"]), shop_id)
                        else:
                            # Before the registry exists, retain the historical binding
                            # refresh behavior for installations still on the legacy model.
                            resolve_runtime_client_id(int(client["id"]), shop_id)
                            ensure_binding(int(client["id"]), shop_id, False, "")
                    except HTTPException as exc:
                        return JSONResponse(status_code=exc.status_code, content={"detail": exc.detail})
        return await call_next(request)


def init_db() -> None:
    with _cp.db() as conn:
        columns = {row["name"] for row in conn.execute("PRAGMA table_info(client_tokens)").fetchall()}
        if "max_shop_count" not in columns:
            conn.execute("ALTER TABLE client_tokens ADD COLUMN max_shop_count INTEGER NOT NULL DEFAULT 3")
        if "is_internal" not in columns:
            conn.execute("ALTER TABLE client_tokens ADD COLUMN is_internal INTEGER NOT NULL DEFAULT 0")
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS bot_client_shop_binding (
                client_id INTEGER NOT NULL,
                shop_key TEXT NOT NULL,
                seller TEXT NOT NULL DEFAULT '',
                runtime_client_id INTEGER,
                is_runtime_alias INTEGER NOT NULL DEFAULT 0,
                bound_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY(client_id, shop_key),
                FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
            )
            """
        )
        binding_columns = {row["name"] for row in conn.execute("PRAGMA table_info(bot_client_shop_binding)").fetchall()}
        if "runtime_client_id" not in binding_columns:
            conn.execute("ALTER TABLE bot_client_shop_binding ADD COLUMN runtime_client_id INTEGER")
        if "is_runtime_alias" not in binding_columns:
            conn.execute("ALTER TABLE bot_client_shop_binding ADD COLUMN is_runtime_alias INTEGER NOT NULL DEFAULT 0")
        primary_key_columns = [
            row["name"] for row in sorted(
                (row for row in conn.execute("PRAGMA table_info(bot_client_shop_binding)").fetchall() if row["pk"]),
                key=lambda row: row["pk"],
            )
        ]
        if binding_columns and primary_key_columns == ["client_id"]:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS bot_client_shop_binding_multi (
                    client_id INTEGER NOT NULL,
                    shop_key TEXT NOT NULL,
                    seller TEXT NOT NULL DEFAULT '',
                    runtime_client_id INTEGER,
                    is_runtime_alias INTEGER NOT NULL DEFAULT 0,
                    bound_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    PRIMARY KEY(client_id, shop_key),
                    FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
                )
                """
            )
            conn.execute(
                """INSERT OR IGNORE INTO bot_client_shop_binding_multi
                   (client_id,shop_key,seller,runtime_client_id,is_runtime_alias,bound_at,updated_at)
                   SELECT client_id,shop_key,seller,client_id,0,bound_at,updated_at
                   FROM bot_client_shop_binding"""
            )
            conn.execute("DROP TABLE bot_client_shop_binding")
            conn.execute("ALTER TABLE bot_client_shop_binding_multi RENAME TO bot_client_shop_binding")
        conn.execute(
            "CREATE INDEX IF NOT EXISTS idx_bot_client_shop_binding_client ON bot_client_shop_binding(client_id, updated_at DESC)"
        )
        conn.execute(
            """
            CREATE TABLE IF NOT EXISTS bot_client_shop_binding_history (
                client_id INTEGER NOT NULL,
                shop_key TEXT NOT NULL,
                seller TEXT NOT NULL DEFAULT '',
                runtime_client_id INTEGER NOT NULL,
                bound_at TEXT NOT NULL,
                unbound_at TEXT NOT NULL,
                PRIMARY KEY(client_id, shop_key),
                FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
            )
            """
        )



def _legacy_bound_shop_key(conn, client_id: int) -> str:
    try:
        row = conn.execute(
            "SELECT shop_key FROM bot_client_bot_enabled WHERE client_id=?",
            (client_id,),
        ).fetchone()
        return ((row["shop_key"] if row else "") or "").strip()
    except Exception:
        return ""


def _binding_row(conn, client_id: int, shop_key: str):
    row = conn.execute(
        """SELECT shop_key,seller,runtime_client_id,bound_at,updated_at
           FROM bot_client_shop_binding WHERE client_id=? AND shop_key=? AND is_runtime_alias=0""",
        (client_id, shop_key),
    ).fetchone()
    if row:
        return row

    # A runtime alias means this client row is now only the preserved data
    # principal for a different public token. Do not recreate a legacy owner binding.
    alias = conn.execute(
        """SELECT 1 FROM bot_client_shop_binding
           WHERE client_id=? AND shop_key=? AND is_runtime_alias=1 LIMIT 1""",
        (client_id, shop_key),
    ).fetchone()
    if alias:
        return None

    # An explicit unbind tombstone takes precedence over the historical single-shop
    # compatibility record; otherwise the next runtime request could silently rebind it.
    history = conn.execute(
        """SELECT 1 FROM bot_client_shop_binding_history
           WHERE client_id=? AND shop_key=? LIMIT 1""",
        (client_id, shop_key),
    ).fetchone()
    if history:
        return None

    # One-time compatibility migration from the historical single-shop binding.
    # Never overwrite or remove a binding already created for another ShopKey.
    count = conn.execute(
        "SELECT COUNT(*) FROM bot_client_shop_binding WHERE client_id=? AND is_runtime_alias=0",
        (client_id,),
    ).fetchone()[0]
    legacy = _legacy_bound_shop_key(conn, client_id)
    if count == 0 and legacy == shop_key:
        now = core._now()
        conn.execute(
            """INSERT OR IGNORE INTO bot_client_shop_binding
               (client_id,shop_key,seller,runtime_client_id,is_runtime_alias,bound_at,updated_at) VALUES(?,?, '', ?, 0, ?, ?)""",
            (client_id, legacy, client_id, now, now),
        )
        return conn.execute(
            """SELECT shop_key,seller,runtime_client_id,bound_at,updated_at
               FROM bot_client_shop_binding WHERE client_id=? AND shop_key=? AND is_runtime_alias=0""",
            (client_id, shop_key),
        ).fetchone()
    return None


def _conflict_detail(bound_shop_key: str) -> Dict[str, Any]:
    return {
        "code": "token_bound_to_other_shop",
        "message": "该 Bot 客户端令牌已绑定其他店铺",
        "bound_shop_key": bound_shop_key,
    }


def _known_runtime_sellers(conn, client_id: int) -> List[str]:
    try:
        row = conn.execute(
            "SELECT seller_nicks_json FROM bot_client_state WHERE client_id=?",
            (client_id,),
        ).fetchone()
        values = json.loads((row["seller_nicks_json"] if row else "") or "[]")
        if not isinstance(values, list):
            return []
        result: List[str] = []
        for value in values:
            seller = str(value or "").strip()
            if seller and seller not in result:
                result.append(seller)
        return result[:8]
    except Exception:
        return []


def _seller_identity_matches(actual: str, expected: str) -> bool:
    actual = (actual or "").strip().casefold()
    expected = (expected or "").strip().casefold()
    if not actual or not expected:
        return False
    if actual == expected:
        return True
    # Console rows may use a short customer-service display name while Qianniu reports
    # account-prefix:name. Treat only an explicit suffix separator as the same identity.
    return actual.endswith(":" + expected) or actual.endswith("：" + expected) \
        or expected.endswith(":" + actual) or expected.endswith("：" + actual)


def _validate_runtime_seller_identity(
    conn,
    client_id: int,
    seller: str,
    allow_confirmed_correction: bool = False,
) -> bool:
    """Return True only when a confirmed force claim is correcting contaminated telemetry."""
    seller = (seller or "").strip()
    if not seller:
        return False
    known = _known_runtime_sellers(conn, client_id)
    if not known:
        return False
    if any(_seller_identity_matches(seller, expected) for expected in known):
        return False
    if allow_confirmed_correction:
        # A previous client bug could save a token under the wrong active seller and then report
        # that wrong seller into bot_client_state. Treating that telemetry as immutable makes the
        # correct token impossible to recover. The Windows settings flow only sends force=True
        # after an explicit Yes/No confirmation, and current clients lock Settings to the visible
        # Desk seller before opening the page. Allow that one confirmed correction and wipe the
        # contaminated token-scoped runtime state below.
        return True
    raise HTTPException(
        status_code=409,
        detail={
            "code": "token_seller_mismatch",
            "message": "该 Bot 客户端令牌最近属于其他千牛客服，拒绝绑定到当前错误店铺",
            "bound_shop_key": "",
            "expected_sellers": known,
        },
    )


TOKEN_SCOPED_STATE_TABLES = (
    "bot_messages",
    "bot_commands",
    "bot_client_state",
    "bot_conversation_reads",
    "bot_knowledge_state",
    # Knowledge Center V2 cloud snapshots are token-scoped too. A confirmed
    # token rebind must not expose the previous shop's corpus to the new shop.
    "bot_knowledge_v2_state",
    # Every token-owned V2 side table must be cleared on a confirmed shop rebind:
    # staged pages before upload parents, deltas/backups, device receipts, feedback,
    # and the complete revision/provenance ledger.
    "bot_knowledge_v2_upload_page",
    "bot_knowledge_v2_upload",
    "bot_knowledge_v2_delta",
    "bot_knowledge_v2_devices",
    "bot_knowledge_v2_feedback_receipts",
    "bot_knowledge_v2_backups",
    "bot_knowledge_v2_feedback",
    "bot_knowledge_v2_revision_history",
    "bot_knowledge_v2_revision_receipts",
    "bot_knowledge_v2_revision_sources",
    "bot_knowledge_v2_revision_origins",
    # Retain cleanup for pre-V2 data left by older installations.
    "bot_knowledge_backups",
    "bot_web_settings_ack",
    "bot_web_auto_reply_rules",
    "bot_web_ai_model_settings",
    "wecom_client_settings",
    "bot_store_rule_state",
    "bot_message_processing_traces",
    "bot_client_bot_enabled",
    "bot_client_data_backups",
)


def _delete_if_table_exists(conn, table: str, client_id: int) -> None:
    # This helper is intentionally limited to the fixed table allowlist above.
    # Missing tables are valid during rolling schema upgrades; failed deletes or
    # incompatible schemas are not. They must abort the enclosing rebind transaction.
    if table not in TOKEN_SCOPED_STATE_TABLES:
        raise ValueError(f"Refusing to clear an unapproved token-scoped table: {table}")

    exists = conn.execute(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name=?",
        (table,),
    ).fetchone()
    if exists is None:
        return

    columns = {
        row["name"] for row in conn.execute(f"PRAGMA table_info({table})").fetchall()
    }
    if "client_id" not in columns:
        raise RuntimeError(
            f"Refusing shop rebind: token-scoped table {table} has no client_id column"
        )

    # Do not swallow OperationalError/IntegrityError here. The control-plane db()
    # context manager rolls the whole binding transaction back when cleanup fails.
    conn.execute(f"DELETE FROM {table} WHERE client_id=?", (client_id,))


def _delete_old_shop_wecom_handoffs(conn, client_id: int) -> None:
    # Handoff commands do not carry client_id directly; they inherit it through their
    # ticket. Delete child commands first so no pending old-shop reply can be claimed
    # by the same token after it is rebound to a different ShopKey.
    tickets_exists = conn.execute(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='wecom_handoff_tickets'"
    ).fetchone() is not None
    commands_exists = conn.execute(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='wecom_handoff_commands'"
    ).fetchone() is not None
    if not tickets_exists:
        if commands_exists:
            raise RuntimeError("Refusing shop rebind: wecom_handoff_commands exists without wecom_handoff_tickets")
        return

    ticket_columns = {
        row["name"] for row in conn.execute("PRAGMA table_info(wecom_handoff_tickets)").fetchall()
    }
    if not {"client_id", "ticket_id"}.issubset(ticket_columns):
        raise RuntimeError("Refusing shop rebind: wecom_handoff_tickets has an incompatible schema")

    if commands_exists:
        command_columns = {
            row["name"] for row in conn.execute("PRAGMA table_info(wecom_handoff_commands)").fetchall()
        }
        if "ticket_id" not in command_columns:
            raise RuntimeError("Refusing shop rebind: wecom_handoff_commands has no ticket_id column")
        conn.execute(
            """
            DELETE FROM wecom_handoff_commands
            WHERE ticket_id IN (
                SELECT ticket_id FROM wecom_handoff_tickets WHERE client_id=?
            )
            """,
            (client_id,),
        )

    conn.execute("DELETE FROM wecom_handoff_tickets WHERE client_id=?", (client_id,))


def _revoke_knowledge_v2_tenant_access(conn, client_id: int, shop_key: str) -> None:
    if conn.execute(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='bot_knowledge_v2_tenants'"
    ).fetchone() is None:
        return
    tenant = conn.execute(
        "SELECT tenant_id FROM bot_knowledge_v2_tenants WHERE shop_key=?",
        (str(shop_key or "").strip(),),
    ).fetchone()
    if tenant is None:
        return
    tenant_id = int(tenant["tenant_id"])
    if conn.execute(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='bot_knowledge_v2_tenant_clients'"
    ).fetchone():
        conn.execute(
            "DELETE FROM bot_knowledge_v2_tenant_clients WHERE tenant_id=? AND client_id=?",
            (tenant_id, client_id),
        )
    if conn.execute(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='bot_knowledge_v2_tenant_devices'"
    ).fetchone():
        # Device revocation also invalidates convergence receipts. Otherwise a
        # later re-registration of the same device ID could inherit a fresh-looking
        # receipt from the previous token owner without proving current convergence.
        for table in (
            "bot_knowledge_v2_tenant_revision_receipts",
            "bot_knowledge_v2_tenant_feedback_receipts",
        ):
            if conn.execute(
                "SELECT 1 FROM sqlite_master WHERE type='table' AND name=?",
                (table,),
            ).fetchone():
                conn.execute(
                    f"""DELETE FROM {table} WHERE tenant_id=? AND device_id IN (
                        SELECT device_id FROM bot_knowledge_v2_tenant_devices
                        WHERE tenant_id=? AND registered_client_id=?
                    )""",
                    (tenant_id, tenant_id, client_id),
                )
        conn.execute(
            "DELETE FROM bot_knowledge_v2_tenant_devices WHERE tenant_id=? AND registered_client_id=?",
            (tenant_id, client_id),
        )


def _grant_knowledge_v2_tenant_access(conn, client_id: int, shop_key: str) -> None:
    if conn.execute(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='bot_knowledge_v2_tenants'"
    ).fetchone() is None:
        return
    tenant = conn.execute(
        "SELECT tenant_id FROM bot_knowledge_v2_tenants WHERE shop_key=?",
        (str(shop_key or "").strip(),),
    ).fetchone()
    if tenant is None:
        return
    conn.execute(
        """INSERT OR IGNORE INTO bot_knowledge_v2_tenant_clients(tenant_id,client_id,bound_at)
           VALUES(?,?,?)""",
        (int(tenant["tenant_id"]), client_id, core._now()),
    )


def _reset_old_shop_server_state(conn, client_id: int) -> None:
    # A force rebind/correction must never expose the old shop's cloud/runtime state to the
    # corrected shop. Missing legacy tables are tolerated, but every existing table must
    # be verified and cleared before the new ShopKey binding can be committed.
    for table in TOKEN_SCOPED_STATE_TABLES:
        _delete_if_table_exists(conn, table, client_id)
    _delete_old_shop_wecom_handoffs(conn, client_id)


def _create_shop_runtime_principal(conn, client_id: int, shop_key: str, seller: str) -> int:
    parent = conn.execute("SELECT name,enabled FROM client_tokens WHERE id=?", (client_id,)).fetchone()
    if parent is None:
        raise HTTPException(status_code=401, detail="客户端令牌不存在或已停用")
    import secrets
    opaque = secrets.token_urlsafe(48)
    cursor = conn.execute(
        """INSERT INTO client_tokens(name,token_hash,token_prefix,enabled,created_at,is_internal)
           VALUES(?,?,?,?,?,1)""",
        (str(parent["name"]) + " / " + (seller or shop_key)[:80],
         core._cp.hash_token(opaque), "internal-shop", int(parent["enabled"]), core._now()),
    )
    return int(cursor.lastrowid)


def resolve_runtime_client_id(client_id: int, shop_key: str) -> int:
    shop_key = (shop_key or "").strip()
    if not shop_key:
        return client_id
    with _cp.db() as conn:
        row = conn.execute(
            """SELECT runtime_client_id FROM bot_client_shop_binding
               WHERE client_id=? AND shop_key=? AND is_runtime_alias=0""",
            (client_id, shop_key),
        ).fetchone()
    if row is None or not row["runtime_client_id"]:
        raise HTTPException(status_code=403, detail="该 ShopKey 尚未绑定到当前客户端令牌")
    return int(row["runtime_client_id"])


def ensure_binding(
    client_id: int,
    shop_key: str,
    force: bool = False,
    seller: str = "",
    allow_history_rebind: bool = False,
) -> Dict[str, Any]:
    shop_key = (shop_key or "").strip()
    seller = (seller or "").strip()[:160]
    if not shop_key:
        raise HTTPException(status_code=400, detail="缺少 X-Shop-Key")

    now = core._now()
    with _cp.db() as conn:
        # Serialize the count-and-insert sequence so parallel first-use requests
        # cannot exceed the configured per-token ShopKey quota.
        conn.execute("BEGIN IMMEDIATE")
        row = _binding_row(conn, client_id, shop_key)
        if row is None:
            client = conn.execute(
                "SELECT max_shop_count FROM client_tokens WHERE id=?",
                (client_id,),
            ).fetchone()
            if client is None:
                raise HTTPException(status_code=401, detail="客户端令牌不存在或已停用")
            limit = max(1, min(100, int(client["max_shop_count"] or 3)))
            alias = conn.execute(
                """SELECT 1 FROM bot_client_shop_binding
                   WHERE client_id=? AND shop_key=? AND is_runtime_alias=1 LIMIT 1""",
                (client_id, shop_key),
            ).fetchone()
            if alias:
                raise HTTPException(
                    status_code=403,
                    detail="该 ShopKey 的运行数据已迁移到新的客户端令牌，当前旧令牌不再拥有此店铺授权",
                )
            count = int(conn.execute(
                "SELECT COUNT(*) FROM bot_client_shop_binding WHERE client_id=? AND is_runtime_alias=0",
                (client_id,),
            ).fetchone()[0])
            if count >= limit:
                raise HTTPException(
                    status_code=409,
                    detail={
                        "code": "client_shop_limit_reached",
                        "message": "该 Bot 客户端令牌已达到授权店铺数量上限",
                        "max_shop_count": limit,
                        "bound_shop_count": count,
                    },
                )
            # If this ShopKey already belonged to a different legacy client token,
            # carry its existing runtime principal forward. This preserves all existing
            # client_id-keyed data while changing only which public token authorizes it.
            prior = conn.execute(
                """SELECT client_id,runtime_client_id FROM bot_client_shop_binding
                   WHERE shop_key=? AND client_id<>? AND is_runtime_alias=0 ORDER BY updated_at DESC LIMIT 1""",
                (shop_key, client_id),
            ).fetchone()
            history = conn.execute(
                """SELECT runtime_client_id FROM bot_client_shop_binding_history
                   WHERE client_id=? AND shop_key=?""",
                (client_id, shop_key),
            ).fetchone()
            if prior and history:
                # This token explicitly revoked its authorization, and another token
                # has since claimed the same ShopKey. Never silently transfer the new
                # owner's active authorization or replace the revoked token's data identity.
                raise HTTPException(
                    status_code=409,
                    detail={
                        "code": "shop_rebound_after_unbind",
                        "message": "该店铺已在解除绑定后授权给其他客户端令牌，请先在当前令牌管理中确认归属",
                        "bound_shop_key": shop_key,
                    },
                )
            if history and not allow_history_rebind:
                raise HTTPException(
                    status_code=403,
                    detail="该店铺已被主动解除绑定，请在托盘令牌管理中点击“立即绑定”后重试",
                )
            prior_owner_id = int(prior["client_id"]) if prior else 0
            if prior:
                runtime_client_id = int(prior["runtime_client_id"] or prior["client_id"])
            elif history:
                # Rebinding a shop after an explicit unbind must restore its original
                # runtime principal so its cloud/local data identity remains unchanged.
                runtime_client_id = int(history["runtime_client_id"])
            else:
                runtime_client_id = client_id if count == 0 else _create_shop_runtime_principal(conn, client_id, shop_key, seller)
            seller_identity_corrected = _validate_runtime_seller_identity(
                conn, runtime_client_id, seller, allow_confirmed_correction=bool(force)
            )
            conn.execute(
                """INSERT INTO bot_client_shop_binding
                   (client_id,shop_key,seller,runtime_client_id,is_runtime_alias,bound_at,updated_at)
                   VALUES(?,?,?,?,0,?,?)""",
                (client_id, shop_key, seller, runtime_client_id, now, now),
            )
            if history:
                conn.execute(
                    "DELETE FROM bot_client_shop_binding_history WHERE client_id=? AND shop_key=?",
                    (client_id, shop_key),
                )
            if prior:
                conn.execute(
                    "DELETE FROM bot_client_shop_binding WHERE client_id=? AND shop_key=? AND is_runtime_alias=0",
                    (prior_owner_id, shop_key),
                )
                remaining = int(conn.execute(
                    "SELECT COUNT(*) FROM bot_client_shop_binding WHERE client_id=? AND is_runtime_alias=0",
                    (prior_owner_id,),
                ).fetchone()[0])
                if remaining == 0:
                    # Keep the old client-token row as an identifier for audit/rollback,
                    # but revoke it once its only shop has moved to the new shared token.
                    conn.execute("UPDATE client_tokens SET enabled=0 WHERE id=?", (prior_owner_id,))
            if runtime_client_id != client_id:
                conn.execute(
                    """INSERT OR IGNORE INTO bot_client_shop_binding
                       (client_id,shop_key,seller,runtime_client_id,is_runtime_alias,bound_at,updated_at)
                       VALUES(?,?,?,?,1,?,?)""",
                    (runtime_client_id, shop_key, seller, runtime_client_id, now, now),
                )
            if prior and prior_owner_id != runtime_client_id:
                # Keep a non-data revocation alias on the previous public token too,
                # so it cannot automatically reclaim this ShopKey while other shops
                # on that legacy token are still being migrated.
                conn.execute(
                    """INSERT OR IGNORE INTO bot_client_shop_binding
                       (client_id,shop_key,seller,runtime_client_id,is_runtime_alias,bound_at,updated_at)
                       VALUES(?,?,?,?,1,?,?)""",
                    (prior_owner_id, shop_key, seller, runtime_client_id, now, now),
                )
            rebound = False
            seller_identity_corrected = False
        else:
            runtime_client_id = int(row["runtime_client_id"] or client_id)
            seller_identity_corrected = _validate_runtime_seller_identity(
                conn, runtime_client_id, seller, allow_confirmed_correction=bool(force)
            )
            current_seller = str(row["seller"] or "").strip()
            if seller and current_seller and not _seller_identity_matches(seller, current_seller):
                if not force:
                    raise HTTPException(
                        status_code=409,
                        detail={
                            "code": "token_seller_mismatch",
                            "message": "该 ShopKey 已登记其他千牛客服身份，拒绝覆盖",
                            "bound_shop_key": shop_key,
                            "expected_seller": current_seller,
                        },
                    )
                seller_identity_corrected = True
            next_seller = seller if seller else current_seller
            conn.execute(
                """UPDATE bot_client_shop_binding
                   SET seller=?,updated_at=? WHERE client_id=? AND shop_key=? AND is_runtime_alias=0""",
                (next_seller, now, client_id, shop_key),
            )
            if runtime_client_id != client_id:
                conn.execute(
                    """INSERT OR IGNORE INTO bot_client_shop_binding
                       (client_id,shop_key,seller,runtime_client_id,is_runtime_alias,bound_at,updated_at)
                       VALUES(?,?,?,?,1,?,?)""",
                    (runtime_client_id, shop_key, next_seller, runtime_client_id, now, now),
                )
            rebound = False

        _grant_knowledge_v2_tenant_access(conn, runtime_client_id, shop_key)

    return {
        "ok": True,
        "shop_key": shop_key,
        "rebound": rebound,
        "seller_identity_corrected": seller_identity_corrected,
        "server_state_reset": False,
        "max_shop_count": limit if row is None else None,
    }


def _reject_shopkey_migrated_identity(shop_key: str) -> None:
    identity = (shop_key or "").strip()
    if not identity:
        raise HTTPException(status_code=400, detail="缺少 X-Shop-Key")
    with _cp.db() as conn:
        table = conn.execute(
            "SELECT 1 FROM sqlite_master WHERE type='table' AND name='bot_shop_authorizations'"
        ).fetchone()
        if table is None:
            return
        migrated = conn.execute(
            "SELECT 1 FROM bot_shop_authorizations WHERE shop_identity_key=?",
            (identity,),
        ).fetchone()
    if migrated is not None:
        raise HTTPException(
            status_code=403,
            detail="该店铺已进入 ShopKey 授权体系，旧客户端令牌不能再认领、列举或解除该店铺绑定",
        )


def _shopkey_authorization_registry_exists() -> bool:
    with _cp.db() as conn:
        return conn.execute(
            "SELECT 1 FROM sqlite_master WHERE type='table' AND name='bot_shop_authorizations'"
        ).fetchone() is not None


def _reject_legacy_binding_mutation_in_shopkey_mode() -> None:
    if _shopkey_authorization_registry_exists():
        raise HTTPException(
            status_code=403,
            detail="旧客户端令牌仅允许读取迁移前已存在的绑定；ShopKey 授权启用后禁止通过旧接口认领或解除店铺绑定",
        )


@router.post(CLAIM_PATH)
def runtime_claim_shop_binding(data: ShopBindingClaimInput, request: Request) -> Dict[str, Any]:
    shop_key = (request.headers.get("x-shop-key") or "").strip()
    _reject_legacy_binding_mutation_in_shopkey_mode()
    _reject_shopkey_migrated_identity(shop_key)
    client = core._client_by_token(
        core._bearer(request), capture_cipher=True, request_path=CLAIM_PATH
    )
    if not client:
        raise HTTPException(status_code=401, detail="客户端令牌无效")
    shop_key = (request.headers.get("x-shop-key") or "").strip()
    return ensure_binding(
        int(client["id"]),
        shop_key,
        bool(data.force),
        data.seller,
        allow_history_rebind=True,
    )

@router.get("/api/runtime/v1/shop-binding")
def runtime_list_shop_bindings(request: Request) -> Dict[str, Any]:
    """List active shop authorizations for the authenticated public client token."""
    client = core._client_by_token(
        core._bearer(request), capture_cipher=True,
        request_path="/api/runtime/v1/shop-binding",
    )
    if not client:
        raise HTTPException(status_code=401, detail="客户端令牌无效")
    client_id = int(client["id"])
    with _cp.db() as conn:
        token = conn.execute(
            "SELECT max_shop_count FROM client_tokens WHERE id=?", (client_id,)
        ).fetchone()
        rows = conn.execute(
            """SELECT shop_key,seller,bound_at,updated_at
               FROM bot_client_shop_binding
               WHERE client_id=? AND is_runtime_alias=0
               ORDER BY bound_at,shop_key""",
            (client_id,),
        ).fetchall()
        auth_table = conn.execute(
            "SELECT 1 FROM sqlite_master WHERE type='table' AND name='bot_shop_authorizations'"
        ).fetchone()
        if auth_table is not None:
            rows = [
                row for row in rows
                if conn.execute(
                    "SELECT 1 FROM bot_shop_authorizations WHERE shop_identity_key=?",
                    (str(row["shop_key"]),),
                ).fetchone() is None
            ]
    limit = max(1, min(100, int(token["max_shop_count"] or 3))) if token else 3
    shops = [dict(row) for row in rows]
    return {
        "ok": True,
        "shops": shops,
        "bound_shop_count": len(shops),
        "max_shop_count": limit,
    }


@router.delete("/api/runtime/v1/shop-binding/{shop_key}")
def runtime_unbind_shop(shop_key: str, request: Request) -> Dict[str, Any]:
    """Legacy mutation is disabled after the ShopKey authorization registry is installed."""
    _reject_legacy_binding_mutation_in_shopkey_mode()
    client = core._client_by_token(
        core._bearer(request), capture_cipher=True,
        request_path="/api/runtime/v1/shop-binding/unbind",
    )
    if not client:
        raise HTTPException(status_code=401, detail="客户端令牌无效")
    client_id = int(client["id"])
    shop_key = (shop_key or "").strip()
    if not shop_key or len(shop_key) > 128:
        raise HTTPException(status_code=400, detail="ShopKey 无效")
    _reject_shopkey_migrated_identity(shop_key)
    now = core._now()
    with _cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        row = conn.execute(
            """SELECT shop_key,seller,runtime_client_id,bound_at
               FROM bot_client_shop_binding
               WHERE client_id=? AND shop_key=? AND is_runtime_alias=0""",
            (client_id, shop_key),
        ).fetchone()
        if row is None:
            raise HTTPException(status_code=404, detail="该店铺当前未绑定")
        runtime_id = int(row["runtime_client_id"] or client_id)
        conn.execute(
            """INSERT INTO bot_client_shop_binding_history
               (client_id,shop_key,seller,runtime_client_id,bound_at,unbound_at)
               VALUES(?,?,?,?,?,?)
               ON CONFLICT(client_id,shop_key) DO UPDATE SET
                 seller=excluded.seller,
                 runtime_client_id=excluded.runtime_client_id,
                 bound_at=excluded.bound_at,
                 unbound_at=excluded.unbound_at""",
            (client_id, shop_key, str(row["seller"] or ""), runtime_id,
             str(row["bound_at"] or now), now),
        )
        conn.execute(
            """DELETE FROM bot_client_shop_binding
               WHERE client_id=? AND shop_key=? AND is_runtime_alias=0""",
            (client_id, shop_key),
        )
    return {
        "ok": True,
        "shop_key": shop_key,
        "unbound": True,
        "data_preserved": True,
        "runtime_client_id": runtime_id,
    }

