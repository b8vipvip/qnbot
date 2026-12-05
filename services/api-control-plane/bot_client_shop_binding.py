from __future__ import annotations

import json
from typing import Any, Dict, List

from fastapi import APIRouter, HTTPException, Request
from fastapi.responses import JSONResponse
from pydantic import BaseModel, Field

import bot_web_console as core


router = APIRouter()
_cp: Any = None
CLAIM_PATH = "/api/runtime/v1/shop-binding/claim"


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
        if path.startswith("/api/runtime/v1/") and path != CLAIM_PATH:
            shop_key = (request.headers.get("x-shop-key") or "").strip()
            token = core._bearer(request)
            if shop_key and token:
                client = core._client_by_token(token, capture_cipher=True, request_path=path)
                if client:
                    try:
                        ensure_binding(int(client["id"]), shop_key, False, "")
                    except HTTPException as exc:
                        return JSONResponse(status_code=exc.status_code, content={"detail": exc.detail})
        return await call_next(request)


def init_db() -> None:
    with _cp.db() as conn:
        conn.executescript(
            """
            CREATE TABLE IF NOT EXISTS bot_client_shop_binding (
                client_id INTEGER PRIMARY KEY,
                shop_key TEXT NOT NULL,
                seller TEXT NOT NULL DEFAULT '',
                bound_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
            );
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


def _binding_row(conn, client_id: int):
    row = conn.execute(
        "SELECT shop_key,seller,bound_at,updated_at FROM bot_client_shop_binding WHERE client_id=?",
        (client_id,),
    ).fetchone()
    if row:
        return row

    legacy = _legacy_bound_shop_key(conn, client_id)
    if not legacy:
        return None

    now = core._now()
    conn.execute(
        """
        INSERT OR IGNORE INTO bot_client_shop_binding(client_id,shop_key,seller,bound_at,updated_at)
        VALUES(?,?, '', ?, ?)
        """,
        (client_id, legacy, now, now),
    )
    return conn.execute(
        "SELECT shop_key,seller,bound_at,updated_at FROM bot_client_shop_binding WHERE client_id=?",
        (client_id,),
    ).fetchone()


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


def ensure_binding(
    client_id: int,
    shop_key: str,
    force: bool = False,
    seller: str = "",
) -> Dict[str, Any]:
    shop_key = (shop_key or "").strip()
    seller = (seller or "").strip()[:160]
    if not shop_key:
        raise HTTPException(status_code=400, detail="缺少 X-Shop-Key")

    now = core._now()
    with _cp.db() as conn:
        row = _binding_row(conn, client_id)
        bound = ((row["shop_key"] if row else "") or "").strip()
        # Runtime middleware verifies ShopKey on every request but intentionally has
        # no seller header. An empty seller must preserve the existing seller binding
        # for the same ShopKey rather than erasing it on every poll.
        seller_was_supplied = bool(seller)
        if row is not None and bound == shop_key and not seller_was_supplied:
            seller = str(row["seller"] or "").strip()
            # A ShopKey-only runtime heartbeat is not a new seller claim. Preserve
            # the already-validated binding without reinterpreting stale telemetry.
            seller_identity_corrected = False
        else:
            # Normal explicit claims remain fail-closed on seller mismatch. A force claim is
            # emitted only after the Windows settings UI has shown an explicit confirmation dialog.
            seller_identity_corrected = _validate_runtime_seller_identity(
                conn, client_id, seller, allow_confirmed_correction=bool(force)
            )
        if bound and bound != shop_key and not force:
            raise HTTPException(status_code=409, detail=_conflict_detail(bound))

        rebound = bool(bound and bound != shop_key)
        if rebound:
            # Revoke only this token's membership/device registration. The ShopKey
            # tenant snapshot and shared history remain available to other authorized tokens.
            _revoke_knowledge_v2_tenant_access(conn, client_id, bound)
        if rebound or seller_identity_corrected:
            _reset_old_shop_server_state(conn, client_id)

        if row is None:
            conn.execute(
                """
                INSERT INTO bot_client_shop_binding(client_id,shop_key,seller,bound_at,updated_at)
                VALUES(?,?,?,?,?)
                """,
                (client_id, shop_key, seller, now, now),
            )
        else:
            if rebound:
                conn.execute(
                    """
                    UPDATE bot_client_shop_binding
                    SET shop_key=?,seller=?,bound_at=?,updated_at=?
                    WHERE client_id=?
                    """,
                    (shop_key, seller, now, now, client_id),
                )
            else:
                conn.execute(
                    """
                    UPDATE bot_client_shop_binding
                    SET shop_key=?,seller=?,updated_at=?
                    WHERE client_id=?
                    """,
                    (shop_key, seller, now, client_id),
                )

        _grant_knowledge_v2_tenant_access(conn, client_id, shop_key)

    return {
        "ok": True,
        "shop_key": shop_key,
        "rebound": rebound,
        "seller_identity_corrected": seller_identity_corrected,
        "server_state_reset": rebound or seller_identity_corrected,
    }


@router.post(CLAIM_PATH)
def runtime_claim_shop_binding(data: ShopBindingClaimInput, request: Request) -> Dict[str, Any]:
    client = core._runtime_client(request)
    shop_key = (request.headers.get("x-shop-key") or "").strip()
    return ensure_binding(
        int(client["id"]),
        shop_key,
        bool(data.force),
        data.seller,
    )
