from __future__ import annotations

import secrets
from datetime import datetime, timedelta, timezone
from typing import Any, Dict, List, Optional

from fastapi import APIRouter, Depends, HTTPException, Request
from pydantic import BaseModel, Field


router = APIRouter()
_cp: Any = None


def install(control_plane: Any) -> None:
    global _cp
    _cp = control_plane
    control_plane.app.include_router(router)


def _admin(request: Request) -> str:
    return _cp.require_admin(request)


def _parse_iso(value: Optional[str]) -> Optional[datetime]:
    if not value:
        return None
    try:
        parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
        if parsed.tzinfo is None:
            parsed = parsed.replace(tzinfo=timezone.utc)
        return parsed.astimezone(timezone.utc)
    except Exception:
        return None


def _online(value: Optional[str]) -> bool:
    parsed = _parse_iso(value)
    return bool(parsed and parsed >= datetime.now(timezone.utc) - timedelta(seconds=20))


def _parse_json(value: Optional[str], default: Any) -> Any:
    return _cp.parse_json(value, default)


class ClientInput(BaseModel):
    name: str = Field(min_length=1, max_length=100)


@router.get("/api/admin/mobile-bot/clients")
def list_clients(_: str = Depends(_admin)) -> List[Dict[str, Any]]:
    with _cp.db() as conn:
        rows = conn.execute(
            """
            SELECT c.id,c.name,c.token_prefix,c.token_cipher,c.enabled,c.created_at,c.last_used_at,
                   COALESCE(c.max_shop_count,3) AS max_shop_count,
                   (SELECT COUNT(*) FROM bot_client_shop_binding b WHERE b.client_id=c.id AND b.is_runtime_alias=0) AS bound_shop_count,
                   s.last_seen_at,s.app_version,s.seller_nicks_json
            FROM client_tokens c
            LEFT JOIN bot_client_state s ON s.client_id=c.id
            WHERE COALESCE(c.is_internal,0)=0
            ORDER BY c.id DESC
            """
        ).fetchall()
    return [
        {
            "id": int(row["id"]),
            "name": row["name"],
            "token_prefix": row["token_prefix"],
            "token_available": bool(row["token_cipher"]),
            "enabled": bool(row["enabled"]),
            "created_at": row["created_at"],
            "last_used_at": row["last_used_at"],
            "last_seen_at": row["last_seen_at"],
            "online": _online(row["last_seen_at"]),
            "app_version": row["app_version"] or "",
            "seller_nicks": _parse_json(row["seller_nicks_json"], []),
            "max_shop_count": int(row["max_shop_count"] or 3),
            "bound_shop_count": int(row["bound_shop_count"] or 0),
        }
        for row in rows
    ]


@router.post("/api/admin/mobile-bot/clients")
def create_client(data: ClientInput, _: str = Depends(_admin)) -> Dict[str, Any]:
    raise HTTPException(status_code=410, detail="独立客户端令牌已取消。请使用【店铺授权】为每个店铺签发 ShopAccessKey。")


@router.get("/api/admin/mobile-bot/clients/{client_id}/token")
def reveal_token(client_id: int, _: str = Depends(_admin)) -> Dict[str, Any]:
    raise HTTPException(status_code=410, detail="不再提供客户端令牌。请在【店铺授权】中为对应店铺签发 ShopAccessKey。")


@router.post("/api/admin/mobile-bot/clients/{client_id}/rotate")
def rotate_token(client_id: int, _: str = Depends(_admin)) -> Dict[str, Any]:
    raise HTTPException(status_code=410, detail="不再轮换客户端令牌。请在【店铺授权】中为对应店铺重新签发 ShopAccessKey。")
