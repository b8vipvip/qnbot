from __future__ import annotations

import csv
import io
import json
import zipfile
from datetime import datetime, timedelta, timezone
from typing import Any, Dict, List, Optional, Tuple

from fastapi import APIRouter, Depends, HTTPException, Query, Request, Response
from pydantic import BaseModel, Field

import bot_client_shop_binding
import bot_web_console as core
import bot_shop_authorization


router = APIRouter()
_cp: Any = None
_BEIJING_OFFSET_HOURS = 8
_WINDOW_DELTAS = {
    "2h": timedelta(hours=2),
    "6h": timedelta(hours=6),
    "1d": timedelta(days=1),
    "3d": timedelta(days=3),
    "7d": timedelta(days=7),
    "14d": timedelta(days=14),
}


class TraceEventInput(BaseModel):
    event_id: str = Field(default="", max_length=80)
    trace_id: str = Field(default="", max_length=80)
    seller: str = Field(default="", max_length=160)
    buyer: str = Field(default="", max_length=160)
    stage: str = Field(default="", max_length=80)
    status: str = Field(default="", max_length=40)
    summary: str = Field(default="", max_length=300)
    detail: str = Field(default="", max_length=2000)
    duration_ms: int = Field(default=0, ge=0, le=3_600_000)
    occurred_at: str = Field(default="", max_length=80)


class TraceBatchInput(BaseModel):
    events: List[TraceEventInput] = Field(default_factory=list)


def install(control_plane: Any) -> None:
    global _cp
    _cp = control_plane
    control_plane.app.include_router(router)


def _require_admin(request: Request) -> str:
    # FastAPI injects Request only when the parameter carries the Request annotation.
    # An untyped anonymous request parameter is treated as a required query parameter
    # and makes the console endpoint return 422 before authentication runs.
    return _cp.require_admin(request)


def init_db() -> None:
    with _cp.db() as conn:
        conn.executescript(
            """
            CREATE TABLE IF NOT EXISTS bot_message_processing_traces (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                client_id INTEGER NOT NULL,
                shop_key TEXT NOT NULL,
                event_id TEXT NOT NULL,
                trace_id TEXT NOT NULL,
                seller TEXT NOT NULL DEFAULT '',
                buyer TEXT NOT NULL DEFAULT '',
                stage TEXT NOT NULL DEFAULT '',
                status TEXT NOT NULL DEFAULT '',
                summary TEXT NOT NULL DEFAULT '',
                detail TEXT NOT NULL DEFAULT '',
                duration_ms INTEGER NOT NULL DEFAULT 0,
                occurred_at TEXT NOT NULL,
                created_at TEXT NOT NULL,
                UNIQUE(client_id, event_id),
                FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_bot_processing_trace_client
            ON bot_message_processing_traces(client_id, id DESC);

            CREATE INDEX IF NOT EXISTS idx_bot_processing_trace_shop
            ON bot_message_processing_traces(shop_key, id DESC);

            CREATE INDEX IF NOT EXISTS idx_bot_processing_trace_conversation
            ON bot_message_processing_traces(client_id, shop_key, seller, buyer, id DESC);

            CREATE INDEX IF NOT EXISTS idx_bot_processing_trace_trace_id
            ON bot_message_processing_traces(client_id, trace_id, id ASC);
            """
        )


def _safe(value: Any, limit: int) -> str:
    text = str(value or "").replace("\x00", "").replace("\r", " ").replace("\n", " ").strip()
    while "  " in text:
        text = text.replace("  ", " ")
    return text if len(text) <= limit else text[:limit] + "..."


def _resolve_shop_filter(shop_id: str, legacy_shop_key: str, *, required: bool = False) -> str:
    """Resolve canonical ShopId and its historical shop_key query alias."""
    # Direct unit-test/service callers may omit FastAPI Query parameters,
    # leaving the Query metadata object as the Python default. Treat that as
    # an absent alias; HTTP requests are validated and injected as strings.
    canonical = shop_id.strip() if isinstance(shop_id, str) else ""
    legacy = legacy_shop_key.strip() if isinstance(legacy_shop_key, str) else ""
    if canonical and legacy and canonical != legacy:
        raise HTTPException(status_code=422, detail="shop_id 与旧 shop_key 店铺身份不一致")
    resolved = canonical or legacy
    if required and not resolved:
        raise HTTPException(status_code=422, detail="必须提供 shop_id")
    return resolved


def _binding_shop_key(client_id: int) -> str:
    with _cp.db() as conn:
        return _safe(core._shop_identity_for_runtime_client(conn, client_id), 160)


def _cleanup(client_id: int) -> None:
    threshold = (datetime.now(timezone.utc) - timedelta(days=14)).isoformat(timespec="seconds")
    with _cp.db() as conn:
        conn.execute(
            "DELETE FROM bot_message_processing_traces WHERE client_id=? AND COALESCE(julianday(occurred_at),julianday(created_at))<julianday(?)",
            (client_id, threshold),
        )
        row = conn.execute(
            "SELECT COUNT(*) c FROM bot_message_processing_traces WHERE client_id=?",
            (client_id,),
        ).fetchone()
        count = int(row["c"] if row else 0)
        if count > 20_000:
            conn.execute(
                """
                DELETE FROM bot_message_processing_traces
                WHERE client_id=? AND id NOT IN (
                    SELECT id FROM bot_message_processing_traces
                    WHERE client_id=? ORDER BY COALESCE(julianday(occurred_at),julianday(created_at)) DESC,id DESC LIMIT 20000
                )
                """,
                (client_id, client_id),
            )


def _trace_filters(
    client_id: int = 0,
    shop_id: str = "",
    seller: str = "",
    buyer: str = "",
    status: str = "",
    trace_id: str = "",
    recent_since: Optional[str] = None,
) -> Tuple[List[str], List[Any]]:
    where: List[str] = []
    values: List[Any] = []
    if client_id > 0:
        where.append("t.client_id=?")
        values.append(client_id)
    if shop_id.strip():
        where.append("t.shop_key=?")
        values.append(shop_id.strip())
    if seller.strip():
        where.append("t.seller LIKE ?")
        values.append("%" + seller.strip() + "%")
    if buyer.strip():
        where.append("t.buyer LIKE ?")
        values.append("%" + buyer.strip() + "%")
    if status.strip():
        where.append("t.status=?")
        values.append(status.strip())
    if trace_id.strip():
        where.append("t.trace_id=?")
        values.append(trace_id.strip())
    if recent_since:
        where.append("COALESCE(julianday(t.occurred_at),julianday(t.created_at)) >= julianday(?)")
        values.append(recent_since)
    return where, values


def _window_threshold(window: str) -> str:
    key = (window or "").strip().lower()
    delta = _WINDOW_DELTAS.get(key)
    if delta is None:
        raise HTTPException(
            status_code=400,
            detail="时间范围仅支持 2h、6h、1d、3d、7d、14d",
        )
    return (datetime.now(timezone.utc) - delta).isoformat(timespec="seconds")


def _beijing_day_expr(alias: str = "t") -> str:
    return (
        "date(COALESCE(datetime(" + alias + ".occurred_at), "
        "datetime(" + alias + ".created_at)), '+8 hours')"
    )


def _beijing_time(value: str) -> str:
    text = str(value or "").strip()
    if not text:
        return ""
    try:
        parsed = datetime.fromisoformat(text.replace("Z", "+00:00"))
        if parsed.tzinfo is None:
            parsed = parsed.replace(tzinfo=timezone.utc)
        target = parsed.astimezone(timezone(timedelta(hours=_BEIJING_OFFSET_HOURS)))
        return target.strftime("%Y-%m-%d %H:%M:%S")
    except Exception:
        return text


@router.post("/api/runtime/v1/message-processing-traces/batch")
def runtime_trace_batch(data: TraceBatchInput, request: Request) -> Dict[str, Any]:
    client = core._runtime_client(request)
    client_id = int(client["id"])
    shop_id = _safe(bot_shop_authorization.request_shop_id(request), 160)
    if not shop_id:
        raise HTTPException(status_code=400, detail="缺少 ShopId（X-Shop-Id）")
    if shop_id != str(client.get("shop_id") or client.get("shop_key") or ""):
        raise HTTPException(status_code=403, detail="消息追踪请求的 ShopId 与授权店铺不匹配")

    saved = 0
    now = _cp.iso_now()
    with _cp.db() as conn:
        for event in data.events[:500]:
            event_id = _safe(event.event_id, 80)
            trace_id = _safe(event.trace_id, 80)
            if not event_id or not trace_id:
                continue
            occurred_at = _safe(event.occurred_at or now, 80)
            cursor = conn.execute(
                """
                INSERT OR IGNORE INTO bot_message_processing_traces(
                    client_id,shop_key,event_id,trace_id,seller,buyer,stage,status,
                    summary,detail,duration_ms,occurred_at,created_at
                ) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?)
                """,
                (
                    client_id,
                    shop_id,
                    event_id,
                    trace_id,
                    _safe(event.seller, 160),
                    _safe(event.buyer, 160),
                    _safe(event.stage, 80),
                    _safe(event.status, 40),
                    _safe(event.summary, 300),
                    # Actual outbound text is not a flattened diagnostics summary.
                    # The client chunks long replies into bounded, ordered events.
                    str(event.detail or "").replace("\x00", "")[:2000]
                    if event.stage in ("bot_reply_sent", "bot_reply_content_part")
                    else _safe(event.detail, 2000),
                    max(0, int(event.duration_ms or 0)),
                    occurred_at,
                    now,
                ),
            )
            if cursor.rowcount > 0:
                saved += 1
    _cleanup(client_id)
    return {"ok": True, "saved": saved, "shop_id": shop_id, "shop_key": shop_id}


@router.get("/api/admin/message-processing-traces")
def admin_message_processing_traces(
    client_id: int = Query(0, ge=0),
    shop_id: str = Query("", max_length=160),
    shop_key: str = Query("", max_length=160),
    seller: str = Query("", max_length=160),
    buyer: str = Query("", max_length=160),
    status: str = Query("", max_length=40),
    trace_id: str = Query("", max_length=80),
    limit: int = Query(300, ge=1, le=1000),
    _: str = Depends(_require_admin),
) -> List[Dict[str, Any]]:
    # Compatibility/raw audit endpoint. The console now uses the grouped conversation endpoint,
    # but retaining this route preserves diagnostics and integrations that need every stage event.
    where, values = _trace_filters(client_id, _resolve_shop_filter(shop_id, shop_key), seller, buyer, status, trace_id)
    sql = """
        SELECT t.*, c.name client_name
        FROM bot_message_processing_traces t
        JOIN client_tokens c ON c.id=t.client_id
    """
    if where:
        sql += " WHERE " + " AND ".join(where)
    sql += " ORDER BY COALESCE(julianday(t.occurred_at),julianday(t.created_at)) DESC,t.id DESC LIMIT ?"
    values.append(limit)
    with _cp.db() as conn:
        rows = conn.execute(sql, tuple(values)).fetchall()
    return [dict(row) for row in rows]


@router.get("/api/admin/message-processing-conversations")
def admin_message_processing_conversations(
    client_id: int = Query(0, ge=0),
    shop_id: str = Query("", max_length=160),
    shop_key: str = Query("", max_length=160),
    seller: str = Query("", max_length=160),
    buyer: str = Query("", max_length=160),
    status: str = Query("", max_length=40),
    trace_id: str = Query("", max_length=80),
    limit: int = Query(300, ge=1, le=1000),
    _: str = Depends(_require_admin),
) -> List[Dict[str, Any]]:
    where, values = _trace_filters(client_id, _resolve_shop_filter(shop_id, shop_key), seller, buyer, status, trace_id)
    day_expr = _beijing_day_expr("t")
    filtered_where = " WHERE " + " AND ".join(where) if where else ""
    sql = f"""
        WITH ranked AS (
            SELECT t.*, {day_expr} AS conversation_date,
                COALESCE(julianday(t.occurred_at),julianday(t.created_at)) AS event_time,
                ROW_NUMBER() OVER (
                    PARTITION BY t.client_id,t.shop_key,t.seller,t.buyer,{day_expr}
                    ORDER BY COALESCE(julianday(t.occurred_at),julianday(t.created_at)) DESC,
                        CASE WHEN t.stage='bot_reply_content_part' THEN 1 ELSE 0 END,t.id DESC
                ) AS latest_rank
            FROM bot_message_processing_traces t
            {filtered_where}
        ), grouped AS (
            SELECT client_id,shop_key,seller,buyer,conversation_date,
                strftime('%Y-%m-%dT%H:%M:%fZ',MIN(event_time)) AS first_at,
                strftime('%Y-%m-%dT%H:%M:%fZ',MAX(event_time)) AS last_at,
                COUNT(*) AS event_count,
                SUM(CASE WHEN status='failed' THEN 1 ELSE 0 END) AS failed_count,
                SUM(CASE WHEN status='success' THEN 1 ELSE 0 END) AS success_count,
                COUNT(DISTINCT trace_id) AS trace_count,
                MAX(CASE WHEN latest_rank=1 THEN id END) AS latest_id
            FROM ranked
            GROUP BY client_id,shop_key,seller,buyer,conversation_date
        )
        SELECT
            g.*,
            c.name AS client_name,
            latest.trace_id AS latest_trace_id,
            latest.stage AS latest_stage,
            latest.status AS latest_status,
            latest.summary AS latest_summary,
            latest.detail AS latest_detail
        FROM grouped g
        JOIN client_tokens c ON c.id=g.client_id
        JOIN bot_message_processing_traces latest ON latest.id=g.latest_id
        WHERE g.conversation_date IS NOT NULL
        ORDER BY g.last_at DESC,g.latest_id DESC
        LIMIT ?
    """
    values.append(limit)
    with _cp.db() as conn:
        rows = conn.execute(sql, tuple(values)).fetchall()
    return [dict(row) for row in rows]


@router.get("/api/admin/message-processing-conversations/detail")
def admin_message_processing_conversation_detail(
    client_id: int = Query(..., ge=1),
    shop_id: str = Query("", max_length=160),
    shop_key: str = Query("", max_length=160),
    seller: str = Query("", max_length=160),
    buyer: str = Query(..., min_length=1, max_length=160),
    conversation_date: str = Query(..., min_length=10, max_length=10),
    _: str = Depends(_require_admin),
) -> Dict[str, Any]:
    shop_id = _resolve_shop_filter(shop_id, shop_key, required=True)
    try:
        datetime.strptime(conversation_date, "%Y-%m-%d")
    except ValueError:
        raise HTTPException(status_code=400, detail="conversation_date 必须为 YYYY-MM-DD")

    day_expr = _beijing_day_expr("t")
    with _cp.db() as conn:
        rows = conn.execute(
            f"""
            SELECT t.*, c.name client_name
            FROM bot_message_processing_traces t
            JOIN client_tokens c ON c.id=t.client_id
            WHERE t.client_id=? AND t.shop_key=? AND t.seller=? AND t.buyer=?
              AND {day_expr}=?
            ORDER BY COALESCE(julianday(t.occurred_at),julianday(t.created_at)) ASC, t.id ASC
            """,
            (client_id, shop_id, seller.strip(), buyer.strip(), conversation_date),
        ).fetchall()
    return {
        "client_id": client_id,
        "shop_id": shop_id,
        "shop_key": shop_id,  # legacy response alias
        "seller": seller.strip(),
        "buyer": buyer.strip(),
        "conversation_date": conversation_date,
        "events": [dict(row) for row in rows],
    }


@router.get("/api/admin/message-processing-conversations/export")
def admin_message_processing_conversation_export(
    window: str = Query("1d", max_length=8),
    client_id: int = Query(0, ge=0),
    shop_id: str = Query("", max_length=160),
    shop_key: str = Query("", max_length=160),
    seller: str = Query("", max_length=160),
    buyer: str = Query("", max_length=160),
    status: str = Query("", max_length=40),
    conversation_date: str = Query("", max_length=10),
    _: str = Depends(_require_admin),
) -> Response:
    if conversation_date:
        try:
            datetime.strptime(conversation_date, "%Y-%m-%d")
        except ValueError:
            raise HTTPException(status_code=400, detail="conversation_date 必须为 YYYY-MM-DD")
        where, values = _trace_filters(
            client_id, _resolve_shop_filter(shop_id, shop_key), seller, buyer, status, "", recent_since=None
        )
        where.append(_beijing_day_expr("t") + "=?")
        values.append(conversation_date)
    else:
        since = _window_threshold(window)
        where, values = _trace_filters(
            client_id, _resolve_shop_filter(shop_id, shop_key), seller, buyer, status, "", recent_since=since
        )
    sql = """
        SELECT t.*, c.name client_name
        FROM bot_message_processing_traces t
        JOIN client_tokens c ON c.id=t.client_id
    """
    if where:
        sql += " WHERE " + " AND ".join(where)
    sql += " ORDER BY t.buyer ASC, COALESCE(julianday(t.occurred_at),julianday(t.created_at)) ASC, t.id ASC"
    with _cp.db() as conn:
        rows = [dict(row) for row in conn.execute(sql, tuple(values)).fetchall()]

    output = io.StringIO()
    writer = csv.writer(output, lineterminator="\n")
    writer.writerow(
        [
            "北京时间",
            "客户端ID",
            "客户端名称",
            "ShopKey",
            "客服",
            "买家",
            "链路ID",
            "阶段",
            "状态",
            "摘要",
            "详情",
            "耗时ms",
        ]
    )
    for row in rows:
        writer.writerow(
            [
                _beijing_time(row.get("occurred_at") or row.get("created_at") or ""),
                row.get("client_id", ""),
                row.get("client_name", ""),
                row.get("shop_key", ""),
                row.get("seller", ""),
                row.get("buyer", ""),
                row.get("trace_id", ""),
                row.get("stage", ""),
                row.get("status", ""),
                row.get("summary", ""),
                row.get("detail", ""),
                row.get("duration_ms", 0),
            ]
        )

    filename = (
        "message-processing-conversation-" + conversation_date + ".csv"
        if conversation_date
        else "message-processing-conversations-" + window.lower() + ".csv"
    )
    return Response(
        content="\ufeff" + output.getvalue(),
        media_type="text/csv; charset=utf-8",
        headers={"Content-Disposition": 'attachment; filename="' + filename + '"'},
    )


_MAX_BATCH_EXPORT_PACKAGES = 500
_MAX_BATCH_EXPORT_EVENTS = 20_000


def _trace_package_filename_component(value: Any) -> str:
    text = str(value or "unknown").strip()
    normalized = "".join(
        character if character.isalnum() or character in "._-" else "_"
        for character in text
    )
    return normalized.strip("._-")[:48] or "unknown"


@router.get("/api/admin/message-processing-conversations/export-package")
def admin_message_processing_conversation_package_export(
    mode: str = Query("time", min_length=4, max_length=5),
    window: str = Query("1d", max_length=8),
    limit: int = Query(100, ge=1, le=_MAX_BATCH_EXPORT_PACKAGES),
    client_id: int = Query(0, ge=0),
    shop_id: str = Query("", max_length=160),
    shop_key: str = Query("", max_length=160),
    seller: str = Query("", max_length=160),
    buyer: str = Query("", max_length=160),
    status: str = Query("", max_length=40),
    trace_id: str = Query("", max_length=80),
    _: str = Depends(_require_admin),
) -> Response:
    """Export multiple buyer/day conversations as a bounded ZIP package.

    Time mode selects conversations with at least one event in the requested
    recent window, then includes the complete Beijing calendar day for each
    selected buyer. Count mode selects the newest N buyer/day conversations,
    ordered the same way as the admin list (latest occurrence time descending).
    """
    if mode not in {"time", "count"}:
        raise HTTPException(status_code=400, detail="导出方式仅支持 time 或 count")

    recent_since = _window_threshold(window) if mode == "time" else None
    where, values = _trace_filters(
        client_id,
        _resolve_shop_filter(shop_id, shop_key),
        seller,
        buyer,
        status,
        trace_id,
        recent_since=recent_since,
    )
    day_expr = _beijing_day_expr("t")
    where.append(day_expr + " IS NOT NULL")
    filtered_where = " WHERE " + " AND ".join(where)
    selected_limit = _MAX_BATCH_EXPORT_PACKAGES + 1 if mode == "time" else limit

    selected_sql = f"""
        WITH ranked AS (
            SELECT t.*, {day_expr} AS conversation_date,
                COALESCE(julianday(t.occurred_at),julianday(t.created_at)) AS event_time,
                ROW_NUMBER() OVER (
                    PARTITION BY t.client_id,t.shop_key,t.seller,t.buyer,{day_expr}
                    ORDER BY COALESCE(julianday(t.occurred_at),julianday(t.created_at)) DESC,
                        CASE WHEN t.stage='bot_reply_content_part' THEN 1 ELSE 0 END,t.id DESC
                ) AS latest_rank
            FROM bot_message_processing_traces t
            {filtered_where}
        )
        SELECT client_id,shop_key,seller,buyer,conversation_date,id AS latest_id
        FROM ranked
        WHERE latest_rank=1
        ORDER BY event_time DESC,latest_id DESC
        LIMIT ?
    """
    with _cp.db() as conn:
        # Keep selection, event count, and export rows on one WAL snapshot.
        conn.execute("BEGIN")
        selected_groups = [
            dict(row)
            for row in conn.execute(
                selected_sql, tuple(values + [selected_limit])
            ).fetchall()
        ]
        if len(selected_groups) > _MAX_BATCH_EXPORT_PACKAGES:
            raise HTTPException(
                status_code=413,
                detail="匹配的会话记录超过 500 条，请缩小时间范围或改用按条数导出",
            )

        conn.execute(
            """
            CREATE TEMP TABLE trace_export_groups (
                group_order INTEGER PRIMARY KEY,
                client_id INTEGER NOT NULL,
                shop_key TEXT NOT NULL,
                seller TEXT NOT NULL,
                buyer TEXT NOT NULL,
                conversation_date TEXT NOT NULL,
                latest_id INTEGER NOT NULL
            )
            """
        )
        conn.executemany(
            """
            INSERT INTO trace_export_groups(
                group_order,client_id,shop_key,seller,buyer,conversation_date,latest_id
            ) VALUES(?,?,?,?,?,?,?)
            """,
            [
                (
                    index,
                    int(group["client_id"]),
                    str(group["shop_key"] or ""),
                    str(group["seller"] or ""),
                    str(group["buyer"] or ""),
                    str(group["conversation_date"]),
                    int(group["latest_id"]),
                )
                for index, group in enumerate(selected_groups, start=1)
            ],
        )

        matching_events = f"""
            FROM trace_export_groups g
            JOIN bot_message_processing_traces t
              ON t.client_id=g.client_id
             AND t.shop_key=g.shop_key
             AND t.seller=g.seller
             AND t.buyer=g.buyer
             AND {day_expr}=g.conversation_date
        """
        event_count_row = conn.execute(
            "SELECT COUNT(*) AS event_count " + matching_events
        ).fetchone()
        total_event_count = int(event_count_row["event_count"] if event_count_row else 0)
        if total_event_count > _MAX_BATCH_EXPORT_EVENTS:
            raise HTTPException(
                status_code=413,
                detail="批量导出的处理事件超过 20000 条，请缩小时间范围或减少导出条数",
            )

        event_rows = conn.execute(
            """
            SELECT
                t.*,
                c.name AS client_name,
                g.conversation_date AS export_conversation_date,
                g.group_order AS export_group_order
            """
            + matching_events
            + """
            JOIN client_tokens c ON c.id=t.client_id
            ORDER BY g.group_order ASC, COALESCE(julianday(t.occurred_at),julianday(t.created_at)) ASC, t.id ASC
            """
        ).fetchall()

    packages_by_order: Dict[int, Dict[str, Any]] = {}
    for index, group in enumerate(selected_groups, start=1):
        packages_by_order[index] = {
            "group": group,
            "events": [],
        }

    for row in event_rows:
        event = dict(row)
        group_order = int(event.pop("export_group_order"))
        event.pop("export_conversation_date", None)
        event["occurred_at_beijing"] = _beijing_time(
            event.get("occurred_at") or event.get("created_at") or ""
        )
        package = packages_by_order.get(group_order)
        if package is not None:
            package["events"].append(event)

    archive_buffer = io.BytesIO()
    index_output = io.StringIO()
    index_writer = csv.writer(index_output, lineterminator="\n")
    index_writer.writerow(
        [
            "序号",
            "北京时间日期",
            "客户端ID",
            "客户端名称",
            "ShopKey",
            "客服",
            "买家",
            "链路数",
            "事件数",
            "成功数",
            "失败数",
            "记录文件",
        ]
    )

    manifest_packages: List[Dict[str, Any]] = []
    package_count = 0
    exported_event_count = 0
    with zipfile.ZipFile(
        archive_buffer, mode="w", compression=zipfile.ZIP_DEFLATED, compresslevel=6
    ) as archive:
        for index, package_data in packages_by_order.items():
            group = package_data["group"]
            events = package_data["events"]
            if not events:
                continue

            # Rows are chronological, including delayed uploads. A content-only
            # continuation is not a new send result or a new status.
            latest_event = events[-1]
            if latest_event.get("stage") == "bot_reply_content_part":
                latest_event = next(
                    (event for event in reversed(events)
                     if event.get("stage") != "bot_reply_content_part"
                     and event.get("occurred_at") == latest_event.get("occurred_at")),
                    latest_event,
                )
            trace_count = len({str(event.get("trace_id") or "") for event in events})
            success_count = sum(1 for event in events if event.get("status") == "success")
            failed_count = sum(1 for event in events if event.get("status") == "failed")
            client_name = str(events[0].get("client_name") or "")
            conversation_date = str(group["conversation_date"])
            client_component = _trace_package_filename_component(
                "client-" + str(group["client_id"])
            )
            buyer_component = _trace_package_filename_component(group.get("buyer"))
            package_file = (
                f"conversations/{index:04d}_{conversation_date}_"
                f"{client_component}_{buyer_component}.json"
            )
            conversation = {
                "client_id": int(group["client_id"]),
                "client_name": client_name,
                "shop_key": str(group["shop_key"] or ""),
                "seller": str(group["seller"] or ""),
                "buyer": str(group["buyer"] or ""),
                "conversation_date": conversation_date,
            }
            summary = {
                "event_count": len(events),
                "trace_count": trace_count,
                "success_count": success_count,
                "failed_count": failed_count,
                "first_at": events[0].get("occurred_at") or events[0].get("created_at") or "",
                "last_at": events[-1].get("occurred_at") or events[-1].get("created_at") or "",
                "latest_status": latest_event.get("status") or "",
                "latest_stage": latest_event.get("stage") or "",
                "latest_summary": latest_event.get("summary") or "",
            }
            package_document = {
                "schema_version": 1,
                "conversation": conversation,
                "summary": summary,
                "events": events,
            }
            archive.writestr(
                package_file,
                json.dumps(package_document, ensure_ascii=False, indent=2),
            )
            index_writer.writerow(
                [
                    index,
                    conversation_date,
                    conversation["client_id"],
                    client_name,
                    conversation["shop_key"],
                    conversation["seller"],
                    conversation["buyer"],
                    trace_count,
                    len(events),
                    success_count,
                    failed_count,
                    package_file,
                ]
            )
            manifest_packages.append(
                {
                    "file": package_file,
                    "conversation": conversation,
                    "summary": summary,
                }
            )
            package_count += 1
            exported_event_count += len(events)

        generated_at = datetime.now(timezone.utc).isoformat(timespec="seconds")
        manifest = {
            "schema_version": 1,
            "generated_at_utc": generated_at,
            "generated_at_beijing": _beijing_time(generated_at),
            "selection": {
                "mode": mode,
                "window": window if mode == "time" else None,
                "conversation_limit": limit if mode == "count" else None,
                "conversation_definition": "同一客户端、ShopKey、客服、买家和北京时间日期",
                "time_mode_behavior": "命中时间范围的会话会导出该买家当天的完整处理事件",
            },
            "filters": {
                "client_id": client_id,
                "shop_key": shop_key,
                "seller": seller,
                "buyer": buyer,
                "status": status,
                "trace_id": trace_id,
            },
            "package_count": package_count,
            "event_count": exported_event_count,
            "packages": manifest_packages,
        }
        archive.writestr(
            "manifest.json",
            json.dumps(manifest, ensure_ascii=False, indent=2),
        )
        archive.writestr("index.csv", "\ufeff" + index_output.getvalue())
        archive.writestr(
            "README.txt",
            "千牛 AI 消息处理记录包\n"
            "manifest.json：导出条件、统计信息和文件索引。\n"
            "index.csv：每个买家/日期会话包的摘要。\n"
            "conversations/*.json：每个会话当天的完整处理事件，含 UTC 原始时间和北京时间。\n"
            "会话按客户端、ShopKey、客服、买家和北京时间日期隔离。\n",
        )

    filename_suffix = f"time-{window}" if mode == "time" else f"count-{limit}"
    filename = f"message-processing-packages-{filename_suffix}.zip"
    return Response(
        content=archive_buffer.getvalue(),
        media_type="application/zip",
        headers={
            "Content-Disposition": f'attachment; filename="{filename}"',
            "X-Export-Package-Count": str(package_count),
            "X-Export-Event-Count": str(exported_event_count),
        },
    )
