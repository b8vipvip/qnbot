from __future__ import annotations

import hashlib
import json
import re
import threading
from typing import Any, Dict, List, Optional, Tuple

from fastapi import APIRouter, Depends, Header, HTTPException
from pydantic import BaseModel, Field

import bot_web_console as core


router = APIRouter()
_STORE_RULE_LOCK = threading.RLock()
_HASH_RE = re.compile(r"^[0-9a-fA-F]{64}$")
_MAX_PROFILE_BYTES = 512 * 1024
_PROFILE_FIELDS = ("schemaVersion", "rawInput", "standardPrompt", "corePrompt")
_RULE_FIELDS = ("Title", "Category", "Scope", "Priority", "Enabled", "Triggers", "Content")


def install(control_plane: Any) -> None:
    control_plane.app.include_router(router)


def init_db() -> None:
    cp = core._cp
    with cp.db() as conn:
        conn.executescript(
            """
            CREATE TABLE IF NOT EXISTS bot_store_rule_state (
                client_id INTEGER PRIMARY KEY,
                revision INTEGER NOT NULL DEFAULT 0,
                profile_json TEXT NOT NULL DEFAULT '{}',
                content_hash TEXT NOT NULL DEFAULT '',
                updated_by TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL,
                windows_profile_json TEXT NOT NULL DEFAULT '{}',
                conflicts_json TEXT NOT NULL DEFAULT '[]',
                FOREIGN KEY(client_id) REFERENCES client_tokens(id) ON DELETE CASCADE
            );
            """
        )
        columns = {row["name"] for row in conn.execute("PRAGMA table_info(bot_store_rule_state)").fetchall()}
        if "windows_profile_json" not in columns:
            conn.execute("ALTER TABLE bot_store_rule_state ADD COLUMN windows_profile_json TEXT NOT NULL DEFAULT '{}'")
        if "conflicts_json" not in columns:
            conn.execute("ALTER TABLE bot_store_rule_state ADD COLUMN conflicts_json TEXT NOT NULL DEFAULT '[]'")


def _now() -> str:
    return core._now()


def _json(value: Any) -> str:
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))


def _load_object(value: Any) -> Dict[str, Any]:
    try:
        parsed = json.loads(value or "{}") if isinstance(value, str) else value
    except Exception:
        parsed = {}
    return parsed if isinstance(parsed, dict) else {}


def _load_conflicts(value: Any) -> List[Dict[str, Any]]:
    try:
        parsed = json.loads(value or "[]") if isinstance(value, str) else value
    except Exception:
        parsed = []
    return [item for item in parsed if isinstance(item, dict)] if isinstance(parsed, list) else []


def _state_from_row(row) -> Dict[str, Any]:
    if not row:
        return {
            "revision": 0,
            "profile": None,
            "content_hash": "",
            "updated_by": "",
            "updated_at": None,
            "windows_profile": {},
            "conflicts": [],
        }
    profile = _load_object(row["profile_json"])
    windows_profile = _load_object(row["windows_profile_json"]) if "windows_profile_json" in row.keys() else {}
    return {
        "revision": int(row["revision"] or 0),
        "profile": profile or None,
        "content_hash": row["content_hash"] or "",
        "updated_by": row["updated_by"] or "",
        "updated_at": row["updated_at"],
        "windows_profile": windows_profile,
        "conflicts": _load_conflicts(row["conflicts_json"] if "conflicts_json" in row.keys() else "[]"),
    }


def _state(client_id: int) -> Dict[str, Any]:
    cp = core._cp
    with cp.db() as conn:
        row = conn.execute(
            "SELECT revision,profile_json,content_hash,updated_by,updated_at,windows_profile_json,conflicts_json "
            "FROM bot_store_rule_state WHERE client_id=?",
            (client_id,),
        ).fetchone()
    return _state_from_row(row)


def _require_shop_scope(conn, client_id: int, shop_key: Optional[str]) -> str:
    shop_key = str(shop_key or "").strip()[:64]
    if not shop_key:
        raise HTTPException(status_code=400, detail="缺少 X-Shop-Key")
    exists = conn.execute(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='bot_client_shop_binding'"
    ).fetchone()
    if exists is None:
        raise HTTPException(status_code=503, detail="店铺绑定表尚未初始化，店铺规则同步暂不可用")
    row = conn.execute(
        "SELECT shop_key FROM bot_client_shop_binding WHERE client_id=?",
        (client_id,),
    ).fetchone()
    if not row or str(row["shop_key"] or "").strip() != shop_key:
        raise HTTPException(status_code=403, detail="店铺规则同步令牌未绑定该店铺")
    return shop_key


def _require_string(value: Any, field: str, limit: int) -> None:
    if value is None:
        return
    if not isinstance(value, str):
        raise HTTPException(status_code=400, detail=f"店铺规则字段 {field} 必须是字符串")
    if len(value) > limit:
        raise HTTPException(status_code=400, detail=f"店铺规则字段 {field} 超过长度限制")


def _validate_profile(profile: Dict[str, Any]) -> Dict[str, Any]:
    if not isinstance(profile, dict):
        raise HTTPException(status_code=400, detail="店铺规则 profile 必须是对象")
    encoded = _json(profile).encode("utf-8")
    if len(encoded) > _MAX_PROFILE_BYTES:
        raise HTTPException(status_code=413, detail="店铺规则配置超过512KB限制")

    _require_string(profile.get("rawInput"), "rawInput", 50000)
    _require_string(profile.get("standardPrompt"), "standardPrompt", 12000)
    _require_string(profile.get("corePrompt"), "corePrompt", 2500)

    rules = profile.get("rules", [])
    if rules is None:
        rules = []
    if not isinstance(rules, list):
        raise HTTPException(status_code=400, detail="店铺规则 rules 必须是数组")
    if len(rules) > 80:
        raise HTTPException(status_code=400, detail="店铺规则最多80条")
    seen_ids = set()
    for index, rule in enumerate(rules):
        if not isinstance(rule, dict):
            raise HTTPException(status_code=400, detail=f"店铺规则第{index + 1}条必须是对象")
        _require_string(rule.get("Id"), f"rules[{index}].Id", 80)
        rule_id = str(rule.get("Id") or "").strip()
        if not rule_id:
            raise HTTPException(status_code=400, detail=f"店铺规则第{index + 1}条缺少稳定 ID")
        if rule_id in seen_ids:
            raise HTTPException(status_code=400, detail="店铺规则 ID 不允许重复")
        seen_ids.add(rule_id)
        _require_string(rule.get("Title"), f"rules[{index}].Title", 160)
        _require_string(rule.get("Category"), f"rules[{index}].Category", 80)
        _require_string(rule.get("Scope"), f"rules[{index}].Scope", 20)
        _require_string(rule.get("Content"), f"rules[{index}].Content", 2200)
        triggers = rule.get("Triggers", [])
        if triggers is None:
            triggers = []
        if not isinstance(triggers, list) or len(triggers) > 20:
            raise HTTPException(status_code=400, detail=f"店铺规则第{index + 1}条 triggers 无效")
        for trigger in triggers:
            _require_string(trigger, f"rules[{index}].Triggers", 60)
    return profile


def _rule_clean(value: Any, limit: int) -> str:
    text = str(value or "").strip()
    return text[:limit].strip()


def _rule_clean_one_line(value: Any, limit: int) -> str:
    text = str(value or "").replace("\\r", " ").replace("\\n", " ").strip()
    while "  " in text:
        text = text.replace("  ", " ")
    return text[:limit].strip()


def _rule_clean_identifier(value: Any) -> str:
    text = str(value or "").strip().lower()
    text = re.sub(r"[^a-z0-9_-]+", "-", text).strip("-")
    return text[:80].strip("-")


def _rule_scope(value: Any) -> str:
    scope = str(value or "").strip().lower()
    if scope in ("vision", "image", "visual"):
        return "vision"
    if scope in ("text", "chat"):
        return "text"
    return "both"


def _rule_enabled(value: Any) -> bool:
    if value is None:
        return True
    if isinstance(value, str):
        normalized = value.strip().lower()
        if normalized in ("false", "0", "no", "off"):
            return False
        if normalized in ("true", "1", "yes", "on"):
            return True
    return bool(value)


def _rule_triggers(value: Any) -> List[str]:
    if not isinstance(value, list):
        return []
    result: List[str] = []
    seen = set()
    for raw in value:
        for part in re.split(r"[,，;；|\\r\\n]", str(raw or "")):
            trigger = _rule_clean_one_line(part, 60)
            key = trigger.casefold()
            if len(trigger) < 2 or key in seen:
                continue
            seen.add(key)
            result.append(trigger)
            if len(result) >= 20:
                return result
    return result


def _normalize_merge_profile(profile: Any) -> Dict[str, Any]:
    """Mirror StorePromptProfileService.NormalizeProfile/NormalizeRules.

    The Windows client normalizes legacy aliases, IDs, text, priorities and
    triggers before hashing. The control plane must hash and persist the same
    canonical shape or every eight-second poll can re-apply the same cloud
    profile and rewrite the local backup.
    """
    source = profile if isinstance(profile, dict) else {}
    raw_input = str(source.get("rawInput") or "")
    standard_prompt = str(source.get("standardPrompt") or "")
    core_prompt = str(source.get("corePrompt") or "")
    try:
        schema_version = int(source.get("schemaVersion", 2))
    except (TypeError, ValueError):
        schema_version = 2
    if schema_version <= 0:
        schema_version = 2 if not standard_prompt.strip() else 1

    rules = source.get("rules", [])
    if not isinstance(rules, list):
        rules = []
    normalized_rules = []
    for rule in rules[:80]:
        if not isinstance(rule, dict):
            continue
        content = _rule_clean(rule.get("Content"), 2200)
        if not content:
            continue
        index = len(normalized_rules) + 1
        rule_id = _rule_clean_identifier(rule.get("Id"))
        if not rule_id:
            rule_id = "store-rule-" + str(index).zfill(2)
        title_value = rule.get("Title")
        if not str(title_value or "").strip():
            title_value = "场景规则" + str(index)
        try:
            priority = int(rule.get("Priority", 50))
        except (TypeError, ValueError):
            priority = 50
        normalized_rules.append({
            "Id": rule_id,
            "Title": _rule_clean_one_line(title_value, 160),
            "Category": _rule_clean_one_line(rule.get("Category"), 80),
            "Scope": _rule_scope(rule.get("Scope")),
            "Priority": max(0, min(100, priority)),
            "Enabled": _rule_enabled(rule.get("Enabled", True)),
            "Triggers": _rule_triggers(rule.get("Triggers", [])),
            "Content": content,
        })
    return {
        "schemaVersion": schema_version,
        "rawInput": raw_input,
        "standardPrompt": standard_prompt,
        "corePrompt": core_prompt,
        "rules": normalized_rules,
    }


def _profile_hash(profile: Dict[str, Any]) -> str:
    canonical = _normalize_merge_profile(profile)
    return hashlib.sha256(_json(canonical).encode("utf-8")).hexdigest()


def _merge_field(
    base: Any,
    local: Any,
    cloud: Any,
    *,
    scope: str,
    field: str,
    revision: int,
    cloud_pending: bool,
    conflicts: List[Dict[str, Any]],
    rule_id: str = "",
) -> Any:
    local_changed = local != base
    cloud_changed = cloud != base
    if local_changed and cloud_changed and local != cloud:
        conflicts.append({
            "scope": scope,
            "rule_id": rule_id,
            "field": field,
            "base": base,
            "local": local,
            "cloud": cloud,
            "revision": revision,
            "winner": "cloud" if cloud_pending else "windows",
            "resolved": False,
        })
        return cloud if cloud_pending else local
    if local_changed:
        return local
    return cloud


def _merge_rule_profiles(
    base_profile: Dict[str, Any],
    local_profile: Dict[str, Any],
    cloud_profile: Dict[str, Any],
    cloud_pending: bool,
    revision: int,
) -> Tuple[Dict[str, Any], List[Dict[str, Any]]]:
    base = _normalize_merge_profile(base_profile)
    local = _normalize_merge_profile(local_profile)
    cloud = _normalize_merge_profile(cloud_profile)
    conflicts: List[Dict[str, Any]] = []

    merged = {}
    for field in _PROFILE_FIELDS:
        if field == "schemaVersion":
            continue
        merged[field] = _merge_field(
            base.get(field),
            local.get(field),
            cloud.get(field),
            scope="profile",
            field=field,
            revision=revision,
            cloud_pending=cloud_pending,
            conflicts=conflicts,
        )

    # Schema versions are monotonic metadata, not a user-editable conflict field.
    # A stale cloud snapshot must never downgrade a newer local schema.
    merged["schemaVersion"] = max(
        int(base["schemaVersion"]),
        int(local["schemaVersion"]),
        int(cloud["schemaVersion"]),
    )

    base_rules = {item["Id"]: item for item in base["rules"]}
    local_rules = {item["Id"]: item for item in local["rules"]}
    cloud_rules = {item["Id"]: item for item in cloud["rules"]}
    merged_rules: Dict[str, Dict[str, Any]] = {}

    for rule_id in set(base_rules) | set(local_rules) | set(cloud_rules):
        base_rule = base_rules.get(rule_id)
        local_rule = local_rules.get(rule_id)
        cloud_rule = cloud_rules.get(rule_id)

        if base_rule is not None and local_rule is None and cloud_rule is None:
            continue
        if base_rule is not None and local_rule is None:
            if cloud_rule == base_rule:
                continue
            conflicts.append({
                "scope": "rule",
                "rule_id": rule_id,
                "field": "__deleted__",
                "base": base_rule,
                "local": None,
                "cloud": cloud_rule,
                "revision": revision,
                "winner": "cloud" if cloud_pending else "windows",
                "resolved": False,
            })
            if cloud_pending:
                merged_rules[rule_id] = cloud_rule
            continue
        if base_rule is not None and cloud_rule is None:
            if local_rule == base_rule:
                continue
            conflicts.append({
                "scope": "rule",
                "rule_id": rule_id,
                "field": "__deleted__",
                "base": base_rule,
                "local": local_rule,
                "cloud": None,
                "revision": revision,
                "winner": "cloud" if cloud_pending else "windows",
                "resolved": False,
            })
            if not cloud_pending:
                merged_rules[rule_id] = local_rule
            continue
        if local_rule is None and cloud_rule is None:
            continue
        if local_rule is None:
            merged_rules[rule_id] = cloud_rule
            continue
        if cloud_rule is None:
            merged_rules[rule_id] = local_rule
            continue

        base_values = base_rule or {"Id": rule_id, **{field: None for field in _RULE_FIELDS}}
        result = {"Id": rule_id}
        for field in _RULE_FIELDS:
            result[field] = _merge_field(
                base_values.get(field),
                local_rule.get(field),
                cloud_rule.get(field),
                scope="rule",
                field=field,
                rule_id=rule_id,
                revision=revision,
                cloud_pending=cloud_pending,
                conflicts=conflicts,
            )
        merged_rules[rule_id] = result

    order = []
    for source in (cloud["rules"], local["rules"], base["rules"]):
        for rule in source:
            if rule["Id"] not in order:
                order.append(rule["Id"])
    merged["rules"] = [merged_rules[rule_id] for rule_id in order if rule_id in merged_rules]
    return merged, conflicts


def _append_conflicts(existing: Any, detected: List[Dict[str, Any]]) -> List[Dict[str, Any]]:
    history = _load_conflicts(existing)
    seen = {
        (
            item.get("scope"), item.get("rule_id"), item.get("field"),
            _json(item.get("base")), _json(item.get("local")), _json(item.get("cloud")),
            item.get("revision"),
        )
        for item in history
    }
    for item in detected:
        key = (
            item.get("scope"), item.get("rule_id"), item.get("field"),
            _json(item.get("base")), _json(item.get("local")), _json(item.get("cloud")),
            item.get("revision"),
        )
        if key not in seen:
            history.append(item)
            seen.add(key)
    return history[-200:]


def _resolve_conflicts(
    conflicts: List[Dict[str, Any]],
    chosen: Dict[str, Any],
    resolved_at: str,
    *,
    allow_either: bool,
) -> List[Dict[str, Any]]:
    profile = _normalize_merge_profile(chosen)
    rules = {item["Id"]: item for item in profile["rules"]}
    for conflict in conflicts:
        if conflict.get("resolved"):
            continue
        if conflict.get("scope") == "profile":
            field = conflict.get("field")
            value = profile.get(field)
        else:
            rule = rules.get(conflict.get("rule_id"))
            field = conflict.get("field")
            if field == "__deleted__":
                value = rule
            else:
                value = rule.get(field) if rule is not None else None
        expected = conflict.get("cloud") if conflict.get("winner") == "cloud" else conflict.get("local")
        matches = value == expected
        if allow_either:
            matches = matches or value == conflict.get("local") or value == conflict.get("cloud")
        if matches:
            conflict["resolved"] = True
            conflict["resolved_at"] = resolved_at
    return conflicts


def _save_state(
    client_id: int,
    profile: Dict[str, Any],
    content_hash: str,
    updated_by: str,
    *,
    expected_revision: Optional[int] = None,
    windows_profile: Optional[Dict[str, Any]] = None,
    conflicts: Optional[List[Dict[str, Any]]] = None,
) -> Dict[str, Any]:
    cp = core._cp
    clean = _validate_profile(profile)
    digest = (content_hash or "").strip().lower()
    if not _HASH_RE.fullmatch(digest):
        raise HTTPException(status_code=400, detail="店铺规则 content_hash 必须是64位 SHA-256")
    now = _now()
    with _STORE_RULE_LOCK, cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        current = conn.execute(
            "SELECT revision,windows_profile_json,conflicts_json FROM bot_store_rule_state WHERE client_id=?",
            (client_id,),
        ).fetchone()
        revision = int(current["revision"] or 0) if current else 0
        if expected_revision is not None and revision != expected_revision:
            raise HTTPException(status_code=409, detail={
                "code": "revision_conflict",
                "message": "店铺规则已在另一端更新，本次修改未保存，请刷新后核对。",
                "current_revision": revision,
            })
        next_revision = revision + 1
        if windows_profile is None:
            if updated_by.startswith("windows"):
                baseline = clean
            else:
                baseline = _load_object(current["windows_profile_json"]) if current else {}
        else:
            baseline = _validate_profile(windows_profile)
        conflict_rows = conflicts if conflicts is not None else (
            _load_conflicts(current["conflicts_json"]) if current else []
        )
        conn.execute(
            """
            INSERT INTO bot_store_rule_state(
                client_id,revision,profile_json,content_hash,updated_by,updated_at,
                windows_profile_json,conflicts_json
            ) VALUES(?,?,?,?,?,?,?,?)
            ON CONFLICT(client_id) DO UPDATE SET
                revision=excluded.revision,
                profile_json=excluded.profile_json,
                content_hash=excluded.content_hash,
                updated_by=excluded.updated_by,
                updated_at=excluded.updated_at,
                windows_profile_json=excluded.windows_profile_json,
                conflicts_json=excluded.conflicts_json
            """,
            (
                client_id, next_revision, _json(clean), digest, updated_by, now,
                _json(baseline), _json(conflict_rows),
            ),
        )
    return {
        "revision": next_revision,
        "profile": clean,
        "content_hash": digest,
        "updated_by": updated_by,
        "updated_at": now,
        "conflicts": conflict_rows,
    }


class StoreRuleWebInput(BaseModel):
    profile: Dict[str, Any]
    expected_revision: int = Field(ge=0)


@router.get("/api/bot-web/store-rules")
def web_store_rules(
    client: Dict[str, Any] = Depends(core._web_client),
) -> Dict[str, Any]:
    state = _state(int(client["id"]))
    return {
        "profile": state["profile"] or {},
        "revision": state["revision"],
        "content_hash": state["content_hash"],
        "updated_by": state["updated_by"],
        "updated_at": state["updated_at"],
        "conflicts": state["conflicts"],
    }


@router.put("/api/bot-web/store-rules")
def web_store_rules_update(
    data: StoreRuleWebInput,
    client: Dict[str, Any] = Depends(core._web_client),
) -> Dict[str, Any]:
    client_id = int(client["id"])
    clean = _normalize_merge_profile(_validate_profile(data.profile))
    digest = _profile_hash(clean)
    now = _now()
    with _STORE_RULE_LOCK, core._cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        row = conn.execute(
            "SELECT * FROM bot_store_rule_state WHERE client_id=?",
            (client_id,),
        ).fetchone()
        current = _state_from_row(row)
        if current["revision"] != data.expected_revision:
            raise HTTPException(status_code=409, detail={
                "code": "revision_conflict",
                "message": "店铺规则已在另一端更新，本次修改未保存，请刷新后核对。",
                "current_revision": current["revision"],
            })
        if current["profile"] is not None and current["content_hash"] == digest:
            return {
                "ok": True,
                "profile": current["profile"],
                "revision": current["revision"],
                "content_hash": current["content_hash"],
                "updated_by": current["updated_by"],
                "updated_at": current["updated_at"],
                "conflicts": current["conflicts"],
            }

        next_revision = current["revision"] + 1
        conflicts = _resolve_conflicts(current["conflicts"], clean, now, allow_either=True)
        conn.execute(
            """
            INSERT INTO bot_store_rule_state(
                client_id,revision,profile_json,content_hash,updated_by,updated_at,
                windows_profile_json,conflicts_json
            ) VALUES(?,?,?,?,?,?,?,?)
            ON CONFLICT(client_id) DO UPDATE SET
                revision=excluded.revision,
                profile_json=excluded.profile_json,
                content_hash=excluded.content_hash,
                updated_by=excluded.updated_by,
                updated_at=excluded.updated_at,
                windows_profile_json=excluded.windows_profile_json,
                conflicts_json=excluded.conflicts_json
            """,
            (
                client_id, next_revision, _json(clean), digest, "web", now,
                _json(current["windows_profile"]), _json(conflicts),
            ),
        )
    return {
        "ok": True,
        "revision": next_revision,
        "profile": clean,
        "content_hash": digest,
        "updated_by": "web",
        "updated_at": now,
        "conflicts": conflicts,
    }


class StoreRuleSyncInput(BaseModel):
    enabled: bool = False
    revision: int = Field(default=0, ge=0)
    content_hash: str = Field(default="", max_length=128)
    profile: Optional[Dict[str, Any]] = None


@router.post("/api/runtime/v1/bot-web/store-rule-sync")
def runtime_store_rule_sync(
    data: StoreRuleSyncInput,
    x_shop_key: Optional[str] = Header(default=None),
    client: Dict[str, Any] = Depends(core._runtime_client),
) -> Dict[str, Any]:
    client_id = int(client["id"])
    now = _now()
    with _STORE_RULE_LOCK, core._cp.db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        _require_shop_scope(conn, client_id, x_shop_key)
        row = conn.execute(
            "SELECT * FROM bot_store_rule_state WHERE client_id=?",
            (client_id,),
        ).fetchone()
        if not data.enabled:
            state = _state_from_row(row)
            return {"ok": True, "enabled": False, "revision": state["revision"]}

        incoming = _normalize_merge_profile(_validate_profile(data.profile)) if isinstance(data.profile, dict) else None
        if row is None:
            if incoming is None:
                return {"ok": True, "enabled": True, "revision": 0, "content_hash": "", "conflicts": []}
            digest = _profile_hash(incoming)
            conn.execute(
                """
                INSERT INTO bot_store_rule_state(
                    client_id,revision,profile_json,content_hash,updated_by,updated_at,
                    windows_profile_json,conflicts_json
                ) VALUES(?,?,?,?,?,?,?,?)
                """,
                (client_id, 1, _json(incoming), digest, "windows", now, _json(incoming), "[]"),
            )
            return {
                "ok": True, "enabled": True, "revision": 1, "content_hash": digest,
                "updated_at": now, "updated_by": "windows", "conflicts": [],
            }

        state = _state_from_row(row)
        cloud_profile = state["profile"] or {}
        base_profile = state["windows_profile"] or {}
        local_profile = incoming if incoming is not None else base_profile
        incoming_hash = _profile_hash(local_profile)
        cloud_pending = data.revision < state["revision"]

        merged, detected = _merge_rule_profiles(
            base_profile,
            local_profile,
            cloud_profile,
            cloud_pending,
            state["revision"],
        )
        merged = _validate_profile(merged)
        merged_hash = _profile_hash(merged)
        changed = merged_hash != state["content_hash"]
        next_revision = state["revision"] + (1 if changed else 0)
        conflicts = _append_conflicts(state["conflicts"], detected)
        conflicts = _resolve_conflicts(conflicts, local_profile, now, allow_either=False)
        updated_by = "windows-merge" if changed else state["updated_by"]
        conn.execute(
            """
            UPDATE bot_store_rule_state
            SET revision=?,profile_json=?,content_hash=?,updated_by=?,updated_at=?,
                windows_profile_json=?,conflicts_json=?
            WHERE client_id=?
            """,
            (
                next_revision,
                _json(merged),
                merged_hash,
                updated_by,
                now,
                _json(local_profile),
                _json(conflicts),
                client_id,
            ),
        )

    response: Dict[str, Any] = {
        "ok": True,
        "enabled": True,
        "revision": next_revision,
        "content_hash": merged_hash,
        "updated_at": now,
        "updated_by": updated_by,
        "conflicts": conflicts,
    }
    if merged_hash != incoming_hash or data.revision < next_revision:
        response["profile"] = merged
    return response
