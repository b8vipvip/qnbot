from __future__ import annotations

import json
import re
from typing import Any, Dict, Optional

from fastapi import APIRouter, Depends, HTTPException, Request
from pydantic import BaseModel, Field


router = APIRouter()
_cp: Any = None
_console: Any = None

RULE_SCHEMA_VERSION = 3
BASE_RULE_KEYS = (
    "auto_reply_rules_enabled",
    "manual_handoff_keywords",
    "manual_confirm_keywords",
    "work_hours_enabled",
    "work_start_time",
    "work_end_time",
    "off_hours_reply_mode",
    "off_hours_fixed_text",
)
ORDER_RULE_KEYS = (
    "order_placed_reply_enabled",
    "order_placed_reply_mode",
    "order_placed_reply_text",
    "order_placed_api_timeout_seconds",
    "order_placed_reply_delay_seconds",
)
DELAY_RULE_KEYS = (
    "knowledge_direct_reply_delay_seconds",
    "first_inquiry_fixed_reply_delay_seconds",
    "order_placed_reply_delay_seconds",
)
NEW_DELAY_RULE_KEYS = (
    "knowledge_direct_reply_delay_seconds",
    "first_inquiry_fixed_reply_delay_seconds",
)
# order_placed_reply_delay_seconds existed in schema v2 as a forced-zero field;
# schema v3 changes its semantics to an independently configurable 0-300s delay.
RULE_KEYS = BASE_RULE_KEYS + ORDER_RULE_KEYS + tuple(
    key for key in DELAY_RULE_KEYS if key not in ORDER_RULE_KEYS
)

DEFAULT_RULE_SETTINGS: Dict[str, Any] = {
    "auto_reply_rules_enabled": True,
    "manual_handoff_keywords": "退款,退货,投诉,差评,赔偿,发票,税票,订单隐私,身份证,银行卡,法律,维权,平台介入",
    "manual_confirm_keywords": "手机号,地址,隐私,密码,账号安全,账号被盗,账号冻结,账号封禁,账号找回,验证码,转账,补偿,客服主管",
    "work_hours_enabled": True,
    "work_start_time": "09:00",
    "work_end_time": "18:00",
    "off_hours_reply_mode": "AI告知下班时间",
    "off_hours_fixed_text": "我先帮您核对当前问题；涉及订单状态或售后进度，请以平台页面显示为准，您也可以把页面提示发我继续确认。",
    # These defaults are only placeholders before the Windows client adopts its real
    # local values. Existing rows are upgraded by field adoption, never by overwriting
    # the client with these values. The timeout placeholder matches the current Windows
    # runtime clamp: raw values <= 3 seconds are effectively 3 seconds.
    "order_placed_reply_enabled": False,
    "order_placed_reply_mode": "固定预设答案",
    "order_placed_reply_text": "",
    "order_placed_api_timeout_seconds": 3,
    "knowledge_direct_reply_delay_seconds": 3,
    "first_inquiry_fixed_reply_delay_seconds": 0,
    "order_placed_reply_delay_seconds": 0,
}

_ALLOWED_OFF_HOURS_MODES = {"AI告知下班时间", "固定预设答案"}
_ALLOWED_ORDER_REPLY_MODES = {"固定预设答案", "调用HTTP接口"}
_TIME_RE = re.compile(r"^(?:[01]\d|2[0-3]):[0-5]\d$")


class AutoReplyRuleSettingsInput(BaseModel):
    expected_revision: Optional[int] = Field(default=None, ge=0)
    auto_reply_rules_enabled: Optional[bool] = None
    manual_handoff_keywords: Optional[str] = Field(default=None, max_length=2000)
    manual_confirm_keywords: Optional[str] = Field(default=None, max_length=2000)
    work_hours_enabled: Optional[bool] = None
    work_start_time: Optional[str] = Field(default=None, max_length=5)
    work_end_time: Optional[str] = Field(default=None, max_length=5)
    off_hours_reply_mode: Optional[str] = Field(default=None, max_length=40)
    off_hours_fixed_text: Optional[str] = Field(default=None, max_length=3000)
    order_placed_reply_enabled: Optional[bool] = None
    order_placed_reply_mode: Optional[str] = Field(default=None, max_length=40)
    order_placed_reply_text: Optional[str] = Field(default=None, max_length=5000)
    order_placed_api_timeout_seconds: Optional[int] = Field(default=None, ge=3, le=60)
    knowledge_direct_reply_delay_seconds: Optional[int] = Field(default=None, ge=0, le=300)
    first_inquiry_fixed_reply_delay_seconds: Optional[int] = Field(default=None, ge=0, le=300)
    order_placed_reply_delay_seconds: Optional[int] = Field(default=None, ge=0, le=300)


class RuntimeAutoReplyRuleSyncInput(BaseModel):
    current_settings: Dict[str, Any] = Field(default_factory=dict)
    last_error: str = Field(default="", max_length=1000)


def install(control_plane: Any, console_module: Any) -> None:
    global _cp, _console
    _cp = control_plane
    _console = console_module
    control_plane.app.include_router(router)


def init_db() -> None:
    with _cp.db() as conn:
        conn.executescript(
            """
            CREATE TABLE IF NOT EXISTS bot_web_auto_reply_rules (
                client_id INTEGER PRIMARY KEY,
                desired_settings_json TEXT NOT NULL DEFAULT '{}',
                current_settings_json TEXT NOT NULL DEFAULT '{}',
                revision INTEGER NOT NULL DEFAULT 0,
                applied_revision INTEGER NOT NULL DEFAULT 0,
                last_error TEXT NOT NULL DEFAULT '',
                settings_schema_version INTEGER NOT NULL DEFAULT 1,
                conflicts_json TEXT NOT NULL DEFAULT '[]',
                updated_at TEXT NOT NULL,
                FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
            );
            """
        )
        columns = {str(row[1]) for row in conn.execute("PRAGMA table_info(bot_web_auto_reply_rules)").fetchall()}
        if "settings_schema_version" not in columns:
            conn.execute(
                "ALTER TABLE bot_web_auto_reply_rules "
                "ADD COLUMN settings_schema_version INTEGER NOT NULL DEFAULT 1"
            )
        if "conflicts_json" not in columns:
            conn.execute(
                "ALTER TABLE bot_web_auto_reply_rules "
                "ADD COLUMN conflicts_json TEXT NOT NULL DEFAULT '[]'"
            )


def _web_client(request: Request) -> Dict[str, Any]:
    return _console._web_client(request)


def _runtime_client(request: Request) -> Dict[str, Any]:
    return _console._runtime_client(request)


def _dump(value: Dict[str, Any]) -> str:
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))


def _load(value: str) -> Dict[str, Any]:
    try:
        parsed = json.loads(value or "{}")
        return parsed if isinstance(parsed, dict) else {}
    except Exception:
        return {}


def _load_conflicts(value: Any) -> list[Dict[str, Any]]:
    try:
        parsed = json.loads(value or "[]") if isinstance(value, str) else value
    except Exception:
        parsed = []
    return [item for item in parsed if isinstance(item, dict)] if isinstance(parsed, list) else []


def _append_conflicts(existing: Any, detected: list[Dict[str, Any]]) -> list[Dict[str, Any]]:
    history = _load_conflicts(existing)
    seen = {
        (item.get("field"), json.dumps(item.get("base"), ensure_ascii=False, sort_keys=True),
         json.dumps(item.get("local"), ensure_ascii=False, sort_keys=True),
         json.dumps(item.get("cloud"), ensure_ascii=False, sort_keys=True), item.get("revision"))
        for item in history
    }
    for item in detected:
        key = (
            item.get("field"), json.dumps(item.get("base"), ensure_ascii=False, sort_keys=True),
            json.dumps(item.get("local"), ensure_ascii=False, sort_keys=True),
            json.dumps(item.get("cloud"), ensure_ascii=False, sort_keys=True), item.get("revision"),
        )
        if key not in seen:
            history.append(item)
            seen.add(key)
    return history[-100:]


def _resolve_conflicts(
    conflicts: list[Dict[str, Any]],
    chosen: Dict[str, Any],
    resolved_at: str,
    *,
    allow_either: bool,
) -> list[Dict[str, Any]]:
    for conflict in conflicts:
        if conflict.get("resolved"):
            continue
        field = conflict.get("field")
        if field not in chosen:
            continue
        value = chosen[field]
        expected = conflict.get("cloud") if conflict.get("winner") == "cloud" else conflict.get("local")
        matches = value == expected
        if allow_either:
            matches = matches or value == conflict.get("local") or value == conflict.get("cloud")
        if matches:
            conflict["resolved"] = True
            conflict["resolved_at"] = resolved_at
    return conflicts


def _clean_text(value: Any, limit: int) -> str:
    text = str(value or "").replace("\x00", "").replace("\r\n", "\n").replace("\r", "\n").strip()
    return text[:limit]


def _keys_for_version(schema_version: int) -> tuple[str, ...]:
    version = int(schema_version or 0)
    if version >= 3:
        return RULE_KEYS
    if version >= 2:
        return BASE_RULE_KEYS + ORDER_RULE_KEYS
    return BASE_RULE_KEYS


def _normalize(values: Dict[str, Any], *, fill_defaults: bool, schema_version: int = RULE_SCHEMA_VERSION) -> Dict[str, Any]:
    keys = _keys_for_version(schema_version)
    source = {key: DEFAULT_RULE_SETTINGS[key] for key in keys} if fill_defaults else {}
    if isinstance(values, dict):
        source.update({key: value for key, value in values.items() if key in keys})
    result: Dict[str, Any] = {}
    for key in keys:
        if key not in source:
            continue
        value = source[key]
        if key in {"auto_reply_rules_enabled", "work_hours_enabled", "order_placed_reply_enabled"}:
            result[key] = bool(value)
        elif key in {"manual_handoff_keywords", "manual_confirm_keywords"}:
            result[key] = _clean_text(value, 2000)
        elif key in {"work_start_time", "work_end_time"}:
            text = _clean_text(value, 5)
            if not _TIME_RE.fullmatch(text):
                raise ValueError(f"{key} 必须使用 HH:mm 格式")
            result[key] = text
        elif key == "off_hours_reply_mode":
            text = _clean_text(value, 40)
            if text not in _ALLOWED_OFF_HOURS_MODES:
                raise ValueError("off_hours_reply_mode 不受支持")
            result[key] = text
        elif key == "off_hours_fixed_text":
            result[key] = _clean_text(value, 3000)
        elif key == "order_placed_reply_mode":
            text = _clean_text(value, 40)
            if text not in _ALLOWED_ORDER_REPLY_MODES:
                raise ValueError("order_placed_reply_mode 不受支持")
            result[key] = text
        elif key == "order_placed_reply_text":
            result[key] = _clean_text(value, 5000)
        elif key == "order_placed_api_timeout_seconds":
            try:
                timeout = int(value)
            except (TypeError, ValueError):
                raise ValueError("order_placed_api_timeout_seconds 必须是整数")
            if timeout < 3 or timeout > 60:
                raise ValueError("order_placed_api_timeout_seconds 必须在 3-60 秒之间")
            result[key] = timeout
        elif key in DELAY_RULE_KEYS:
            try:
                delay = int(value)
            except (TypeError, ValueError):
                raise ValueError(f"{key} 必须是整数")
            if delay < 0 or delay > 300:
                raise ValueError(f"{key} 必须在 0-300 秒之间")
            if key == "order_placed_reply_delay_seconds" and schema_version < 3 and delay != 0:
                raise ValueError("旧版 schema v2 的下单回复延迟只能为 0 秒")
            result[key] = delay
    return result


def _validate_for_web(values: Dict[str, Any], schema_version: int) -> Dict[str, Any]:
    try:
        normalized = _normalize(values, fill_defaults=True, schema_version=schema_version)
    except ValueError as exc:
        raise HTTPException(status_code=422, detail=str(exc))
    if normalized["off_hours_reply_mode"] == "固定预设答案" and not normalized["off_hours_fixed_text"]:
        raise HTTPException(status_code=422, detail="选择固定预设答案时，下班固定回复不能为空")
    if schema_version >= 2:
        if (
            normalized["order_placed_reply_enabled"]
            and normalized["order_placed_reply_mode"] == "固定预设答案"
            and not normalized["order_placed_reply_text"]
        ):
            raise HTTPException(status_code=422, detail="启用下单固定预设回复时，回复内容不能为空")
    return normalized


def _row(client_id: int) -> Optional[Dict[str, Any]]:
    with _cp.db() as conn:
        row = conn.execute(
            "SELECT * FROM bot_web_auto_reply_rules WHERE client_id=?",
            (client_id,),
        ).fetchone()
    return dict(row) if row else None


def _online(client_id: int) -> bool:
    with _cp.db() as conn:
        row = conn.execute(
            "SELECT last_seen_at FROM bot_client_state WHERE client_id=?",
            (client_id,),
        ).fetchone()
    return bool(row and _console._is_online(row["last_seen_at"]))


def _schema_version(row: Optional[Dict[str, Any]]) -> int:
    if not row:
        return 0
    try:
        return max(1, min(RULE_SCHEMA_VERSION, int(row.get("settings_schema_version") or 1)))
    except Exception:
        return 1


def _snapshot(client_id: int) -> Dict[str, Any]:
    row = _row(client_id)
    if not row:
        return {
            "initialized": False,
            "desired": dict(DEFAULT_RULE_SETTINGS),
            "current": {},
            "revision": 0,
            "applied_revision": 0,
            "last_error": "",
            "online": _online(client_id),
            "settings_schema_version": 0,
            "order_rules_ready": False,
            "delay_rules_ready": False,
            "conflicts": [],
        }
    schema_version = _schema_version(row)
    desired = _normalize(_load(row["desired_settings_json"]), fill_defaults=True, schema_version=schema_version)
    current = _normalize(_load(row["current_settings_json"]), fill_defaults=False, schema_version=schema_version)
    return {
        "initialized": True,
        "desired": desired,
        "current": current,
        "revision": int(row["revision"] or 0),
        "applied_revision": int(row["applied_revision"] or 0),
        "last_error": str(row["last_error"] or ""),
        "online": _online(client_id),
        "updated_at": row["updated_at"],
        "settings_schema_version": schema_version,
        "order_rules_ready": schema_version >= 2,
        "delay_rules_ready": schema_version >= 3,
        "conflicts": _load_conflicts(row.get("conflicts_json", "[]")),
    }


@router.get("/api/bot-web/auto-reply-rules")
def get_auto_reply_rules(client: Dict[str, Any] = Depends(_web_client)) -> Dict[str, Any]:
    return _snapshot(int(client["id"]))


@router.put("/api/bot-web/auto-reply-rules")
def put_auto_reply_rules(
    data: AutoReplyRuleSettingsInput,
    client: Dict[str, Any] = Depends(_web_client),
) -> Dict[str, Any]:
    client_id = int(client["id"])
    if data.expected_revision is None:
        raise HTTPException(status_code=409, detail={
            "code": "expected_revision_required",
            "message": "请刷新自动回复规则后再保存。",
        })
    now = _cp.iso_now()
    with _cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        row = conn.execute(
            "SELECT * FROM bot_web_auto_reply_rules WHERE client_id=?",
            (client_id,),
        ).fetchone()
        existing = dict(row) if row else None
        if not existing:
            raise HTTPException(status_code=409, detail="请先等待 Windows Bot 完成首次规则同步")
        revision = int(existing["revision"] or 0)
        if data.expected_revision != revision:
            raise HTTPException(status_code=409, detail={
                "code": "revision_conflict",
                "message": "自动回复规则已在另一端更新，本次修改未保存，请刷新后核对。",
                "current_revision": revision,
            })

        schema_version = _schema_version(existing)
        raw_payload = {key: getattr(data, key) for key in RULE_KEYS if getattr(data, key) is not None}
        if schema_version < 2 and any(key in raw_payload for key in ORDER_RULE_KEYS):
            raise HTTPException(status_code=409, detail="请先等待新版 Windows Bot 上报下单回复规则")
        if schema_version < 3 and any(key in raw_payload for key in NEW_DELAY_RULE_KEYS):
            raise HTTPException(status_code=409, detail="请先等待新版 Windows Bot 上报独立发送延迟配置")
        allowed_keys = set(_keys_for_version(schema_version))
        payload = {key: value for key, value in raw_payload.items() if key in allowed_keys}
        base = _load(existing["desired_settings_json"])
        base.update(payload)
        desired = _validate_for_web(base, schema_version)
        old_desired = _normalize(
            _load(existing["desired_settings_json"]),
            fill_defaults=True,
            schema_version=schema_version,
        )
        changed = old_desired != desired
        next_revision = revision + (1 if changed else 0)
        conflicts = _load_conflicts(existing.get("conflicts_json", "[]"))
        if changed:
            conflicts = _resolve_conflicts(conflicts, desired, now, allow_either=True)
        conn.execute(
            """
            UPDATE bot_web_auto_reply_rules
            SET desired_settings_json=?,revision=?,last_error=?,conflicts_json=?,updated_at=?
            WHERE client_id=?
            """,
            (
                _dump(desired),
                next_revision,
                "" if changed else str(existing["last_error"] or ""),
                json.dumps(conflicts, ensure_ascii=False, separators=(",", ":")),
                now,
                client_id,
            ),
        )
    return _snapshot(client_id)


@router.post("/api/runtime/v1/bot-web/auto-reply-rules/sync")
def runtime_sync_auto_reply_rules(
    data: RuntimeAutoReplyRuleSyncInput,
    client: Dict[str, Any] = Depends(_runtime_client),
) -> Dict[str, Any]:
    client_id = int(client["id"])
    raw_current = data.current_settings if isinstance(data.current_settings, dict) else {}
    supports_order_rules = all(key in raw_current for key in ORDER_RULE_KEYS)
    supports_delay_rules = all(key in raw_current for key in DELAY_RULE_KEYS)
    incoming_schema_version = 3 if supports_order_rules and supports_delay_rules else (2 if supports_order_rules else 1)
    try:
        current = _normalize(
            raw_current,
            fill_defaults=True,
            schema_version=incoming_schema_version,
        )
    except ValueError as exc:
        raise HTTPException(status_code=422, detail=str(exc))
    now = _cp.iso_now()

    # Serialize Web writes and Windows reconciliation. Reading the previous Windows
    # snapshot and writing the merged desired state must be one SQLite transaction.
    with _cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        row = conn.execute(
            "SELECT * FROM bot_web_auto_reply_rules WHERE client_id=?",
            (client_id,),
        ).fetchone()
        existing = dict(row) if row else None

        # First contact adopts the Windows Bot's actual local rules. This is deliberate:
        # server defaults must never replace an existing locally curated configuration.
        if not existing:
            conn.execute(
                """
                INSERT INTO bot_web_auto_reply_rules(
                    client_id,desired_settings_json,current_settings_json,revision,
                    applied_revision,last_error,settings_schema_version,conflicts_json,updated_at
                ) VALUES(?,?,?,?,?,?,?,?,?)
                """,
                (client_id, _dump(current), _dump(current), 1, 1, "", incoming_schema_version, "[]", now),
            )
            return {
                "ok": True,
                "desired_settings": current,
                "revision": 1,
                "applied_revision": 1,
                "settings_schema_version": incoming_schema_version,
                "conflicts": [],
            }

        stored_schema_version = _schema_version(existing)
        revision = int(existing["revision"] or 0)
        applied_revision = int(existing["applied_revision"] or 0)
        cloud_pending = applied_revision < revision
        last_error = _clean_text(data.last_error, 1000)
        conflicts = _load_conflicts(existing.get("conflicts_json", "[]"))
        detected: list[Dict[str, Any]] = []

        if stored_schema_version < incoming_schema_version:
            desired = _normalize(
                _load(existing["desired_settings_json"]),
                fill_defaults=True,
                schema_version=stored_schema_version,
            )
            previous_current = _normalize(
                _load(existing["current_settings_json"]),
                fill_defaults=True,
                schema_version=stored_schema_version,
            )
            previous_keys = set(_keys_for_version(stored_schema_version))
            adopted_local_edit = False
            for key in _keys_for_version(incoming_schema_version):
                # New fields and v2->v3 delay semantics are adopted from Windows.
                if key not in previous_keys or (
                    stored_schema_version < 3 <= incoming_schema_version and key in DELAY_RULE_KEYS
                ):
                    desired[key] = current[key]
                    continue
                if key not in current or key not in previous_current or key not in desired:
                    continue
                local_changed = current[key] != previous_current[key]
                remote_changed = desired[key] != previous_current[key]
                if local_changed and remote_changed and current[key] != desired[key]:
                    detected.append({
                        "field": key,
                        "base": previous_current[key],
                        "local": current[key],
                        "cloud": desired[key],
                        "revision": revision,
                        "winner": "cloud" if cloud_pending else "windows",
                        "resolved": False,
                    })
                    if cloud_pending:
                        continue
                    desired[key] = current[key]
                    adopted_local_edit = True
                elif local_changed:
                    if desired[key] != current[key]:
                        adopted_local_edit = True
                    desired[key] = current[key]

            if adopted_local_edit:
                revision += 1
            if current == desired:
                applied_revision = revision
                last_error = ""
            conflicts = _append_conflicts(conflicts, detected)
            conflicts = _resolve_conflicts(conflicts, current, now, allow_either=False)
            conn.execute(
                """
                UPDATE bot_web_auto_reply_rules
                SET desired_settings_json=?,current_settings_json=?,revision=?,applied_revision=?,
                    last_error=?,settings_schema_version=?,conflicts_json=?,updated_at=?
                WHERE client_id=?
                """,
                (
                    _dump(desired), _dump(current), revision, applied_revision,
                    last_error, incoming_schema_version,
                    json.dumps(conflicts, ensure_ascii=False, separators=(",", ":")),
                    now, client_id,
                ),
            )
            result_schema_version = incoming_schema_version
        else:
            desired = _normalize(
                _load(existing["desired_settings_json"]),
                fill_defaults=True,
                schema_version=stored_schema_version,
            )
            previous_current = _normalize(
                _load(existing["current_settings_json"]),
                fill_defaults=True,
                schema_version=stored_schema_version,
            )
            merged_desired = dict(desired)
            if incoming_schema_version == stored_schema_version:
                for key in _keys_for_version(stored_schema_version):
                    if key not in current or key not in previous_current or key not in desired:
                        continue
                    local_changed = current[key] != previous_current[key]
                    if not local_changed:
                        continue
                    remote_changed = desired[key] != previous_current[key]
                    if remote_changed and current[key] != desired[key]:
                        detected.append({
                            "field": key,
                            "base": previous_current[key],
                            "local": current[key],
                            "cloud": desired[key],
                            "revision": revision,
                            "winner": "cloud" if cloud_pending else "windows",
                            "resolved": False,
                        })
                        if cloud_pending:
                            continue
                    merged_desired[key] = current[key]

            if merged_desired != desired:
                desired = merged_desired
                revision += 1

            if incoming_schema_version >= stored_schema_version and current == desired:
                applied_revision = revision
                last_error = ""
            conflicts = _append_conflicts(conflicts, detected)
            conflicts = _resolve_conflicts(conflicts, current, now, allow_either=False)
            conn.execute(
                """
                UPDATE bot_web_auto_reply_rules
                SET desired_settings_json=?,current_settings_json=?,revision=?,
                    applied_revision=?,last_error=?,conflicts_json=?,updated_at=?
                WHERE client_id=?
                """,
                (
                    _dump(desired), _dump(current), revision, applied_revision,
                    last_error, json.dumps(conflicts, ensure_ascii=False, separators=(",", ":")),
                    now, client_id,
                ),
            )
            result_schema_version = stored_schema_version

    return {
        "ok": True,
        "desired_settings": desired,
        "revision": revision,
        "applied_revision": applied_revision,
        "settings_schema_version": result_schema_version,
        "conflicts": conflicts,
    }
