#!/usr/bin/env python3
"""Privacy-safe, read-only aggregate audit for a live QnBot Knowledge V2 tenant DB.

Never prints record text, answers, aliases, record IDs, device IDs, shop keys,
or client identifiers. Opens SQLite with mode=ro and immutable=1.
"""
from __future__ import annotations

import argparse
import collections
import hashlib
import json
import re
import sqlite3
import unicodedata
from pathlib import Path
from typing import Any

SPACE = re.compile(r"\\s+")
PUNCTUATION = re.compile(r"[\\W_]+", re.UNICODE)
NUMERIC_TOKEN = re.compile(r"[+\\-−]?\\d+(?:[.,]\\d+)*")
SOURCE_LABELS = frozenset({
    "manual_confirmed", "manual_reviewed_direct", "human_evidence_auto_reviewed",
    "ai_auto_learned_human_evidence", "ai_smart_import", "commerce_scenario_preserved",
    "manual", "legacy_import", "history_import", "ai_candidate", "imported",
    "历史聊天扫描", "智能导入", "视觉AI", "人工修改", "深度优化停用",
    "深度去重优化", "人工接待复盘", "阶段流程修正", "AI生成",
    "深度语义纠偏", "深度优化新增", "深度语义纠偏新增",
})
RISK_LABELS = frozenset({"normal", "low", "medium", "high", "critical"})
TYPE_LABELS = frozenset({
    "business_fact", "procedure", "safety_rule", "presale", "order_rule",
    "after_sale", "learning_candidate",
})


def normalized(value: Any) -> tuple[str, tuple[str, ...]]:
    if not isinstance(value, str):
        return ("", ())
    value = unicodedata.normalize("NFKC", value)
    return (
        PUNCTUATION.sub("", SPACE.sub("", value).casefold()),
        tuple(NUMERIC_TOKEN.findall(value)),
    )


def safe_label(value: Any, allowed: frozenset[str]) -> str:
    if value is None or value == "":
        return "(empty)"
    label = value.strip().casefold() if isinstance(value, str) else ""
    return label if label in allowed else "(other)"


def audit_records(records: list[dict[str, Any]]) -> dict[str, Any]:
    active = [
        row for row in records
        if isinstance(row, dict) and row.get("Enabled") is True and row.get("Status") == "active"
    ]
    source_counts: collections.Counter[str] = collections.Counter()
    risk_counts: collections.Counter[str] = collections.Counter()
    type_counts: collections.Counter[str] = collections.Counter()
    question_answers: dict[tuple[str, tuple[str, ...]], set[tuple[str, tuple[str, ...]]]] = collections.defaultdict(set)
    question_records: dict[tuple[str, tuple[str, ...]], set[int]] = collections.defaultdict(set)
    title_keys: set[tuple[str, tuple[str, ...]]] = set()
    aliases = records_gt10 = records_gt20 = empty_titles = empty_answers = 0
    product = conditions = exclusions = context = image = order = 0

    for ordinal, row in enumerate(active):
        title = row.get("Title") if isinstance(row.get("Title"), str) else ""
        answer = row.get("Answer") if isinstance(row.get("Answer"), str) else ""
        alias_list = row.get("Aliases") or []
        if not isinstance(alias_list, list):
            raise ValueError("invalid aliases")
        alias_list = [item for item in alias_list if isinstance(item, str)]
        aliases += len(alias_list)
        records_gt10 += len(alias_list) > 10
        records_gt20 += len(alias_list) > 20
        empty_titles += not bool(title.strip())
        empty_answers += not bool(answer.strip())
        source_counts[safe_label(row.get("SourceType"), SOURCE_LABELS)] += 1
        risk_counts[safe_label(row.get("RiskLevel"), RISK_LABELS)] += 1
        type_counts[safe_label(row.get("Type"), TYPE_LABELS)] += 1
        product += bool(row.get("ProductIds"))
        conditions += bool(row.get("Conditions"))
        exclusions += bool(row.get("Exclusions"))
        context += bool(row.get("RequiredContext"))
        image += bool(row.get("EvidenceImageKnowledgeIds") or row.get("EvidenceImageMessageRefs"))
        order += bool(row.get("EvidenceOrderRefs"))

        answer_key = normalized(answer)
        title_key = normalized(title)
        if title_key[0]:
            title_keys.add(title_key)
        if answer_key[0]:
            for key in {normalized(item) for item in [title, *alias_list]}:
                if key[0]:
                    question_answers[key].add(answer_key)
                    question_records[key].add(ordinal)

    shared = [key for key, rows in question_records.items() if len(rows) > 1]
    conflicts = [key for key in shared if len(question_answers[key]) > 1]
    cross_intent = cross_predicate = cross_subject = with_high_risk = high_risk_only = 0
    conflict_ordinals: set[int] = set()
    for key in conflicts:
        ordinals = question_records[key]
        conflict_ordinals.update(ordinals)
        group = [active[index] for index in ordinals]
        cross_intent += len({str(row.get("Intent") or "").casefold() for row in group}) > 1
        cross_predicate += len({str(row.get("Predicate") or "").casefold() for row in group}) > 1
        cross_subject += len({normalized(row.get("Subject"))[0] for row in group if normalized(row.get("Subject"))[0]}) > 1
        risk_flags = [str(row.get("RiskLevel") or "").casefold() in {"high", "critical"} for row in group]
        with_high_risk += any(risk_flags)
        high_risk_only += all(risk_flags)

    return {
        "total_records": len(records),
        "active_records": len(active),
        "inactive_records": sum(isinstance(row, dict) for row in records) - len(active),
        "aliases": {
            "total": aliases,
            "per_active_record": round(aliases / len(active), 3) if active else 0,
            "records_gt10": records_gt10,
            "records_gt20": records_gt20,
        },
        "metadata_counts": {
            "source_type": dict(sorted(source_counts.items())),
            "risk_level": dict(sorted(risk_counts.items())),
            "type": dict(sorted(type_counts.items())),
        },
        "content_integrity": {"empty_titles": empty_titles, "empty_answers": empty_answers},
        "explicit_scope_counts": {
            "product_bound": product, "conditions": conditions, "exclusions": exclusions,
            "required_context": context, "image_evidence": image, "order_evidence": order,
        },
        "normalized_retrieval_collision_signals": {
            "distinct_title_alias_keys": len(question_records),
            "shared_keys": len(shared),
            "shared_keys_with_different_answers": len(conflicts),
            "records_in_conflict_groups": len(conflict_ordinals),
            "cross_intent_groups": cross_intent,
            "cross_predicate_groups": cross_predicate,
            "cross_subject_groups": cross_subject,
            "groups_with_high_risk": with_high_risk,
            "high_risk_only_groups": high_risk_only,
            "keys_over_96_candidates": sum(len(rows) > 96 for rows in question_records.values()),
            "largest_posting_group": max((len(rows) for rows in question_records.values()), default=0),
        },
    }


def audit_database(database: str, tenant_id: int) -> dict[str, Any]:
    path = Path(database).resolve()
    uri = path.as_uri() + "?mode=ro&immutable=1"
    conn = sqlite3.connect(uri, uri=True)
    conn.row_factory = sqlite3.Row
    try:
        tables = {row["name"] for row in conn.execute("SELECT name FROM sqlite_master WHERE type='table'")}
        if "bot_knowledge_v2_tenant_state" not in tables:
            raise ValueError("tenant state table unavailable")
        state = conn.execute(
            "SELECT revision, records_json, updated_at, updated_by, digest "
            "FROM bot_knowledge_v2_tenant_state WHERE tenant_id=?", (tenant_id,)
        ).fetchone()
        if state is None:
            raise ValueError("tenant state unavailable")
        records = json.loads(state["records_json"])
        if not isinstance(records, list) or any(not isinstance(row, dict) for row in records):
            raise ValueError("invalid tenant records")
        result = {
            "audit": "qnbot_live_knowledge_tenant_aggregate",
            "tenant_id": tenant_id,
            "revision": state["revision"],
            "updated_at": state["updated_at"],
            "updated_by": state["updated_by"],
            "json_bytes": len(state["records_json"]),
            "sha256_matches_digest": hashlib.sha256(state["records_json"].encode("utf-8")).hexdigest() == state["digest"],
            **audit_records(records),
        }
        sync = {}
        for table, label in (
            ("bot_knowledge_v2_tenant_devices", "registered_devices"),
            ("bot_knowledge_v2_tenant_revision_history", "revision_history_rows"),
            ("bot_knowledge_v2_tenant_revision_origins", "revision_origin_rows"),
            ("bot_knowledge_v2_tenant_feedback", "feedback_events"),
            ("bot_knowledge_v2_tenant_backups", "tenant_backups"),
        ):
            if table in tables:
                sync[label] = conn.execute(
                    f"SELECT COUNT(*) FROM {table} WHERE tenant_id=?", (tenant_id,)
                ).fetchone()[0]
        for table, label in (
            ("bot_knowledge_v2_tenant_revision_receipts", "revision_receipts"),
            ("bot_knowledge_v2_tenant_feedback_receipts", "feedback_receipts"),
        ):
            if table in tables:
                rows = conn.execute(
                    f"SELECT verified, received_at FROM {table} WHERE tenant_id=?", (tenant_id,)
                ).fetchall()
                sync[label] = {
                    "total": len(rows),
                    "verified": sum(row["verified"] == 1 for row in rows),
                    "latest_received_at": max((row["received_at"] or "" for row in rows), default=""),
                }
        if "bot_knowledge_v2_tenant_devices" in tables:
            seen = [row["last_seen_at"] or "" for row in conn.execute(
                "SELECT last_seen_at FROM bot_knowledge_v2_tenant_devices WHERE tenant_id=?", (tenant_id,)
            )]
            sync["device_last_seen_range"] = {
                "oldest": min(seen, default=""), "newest": max(seen, default="")
            }
        result["sync_audit"] = sync
        result["privacy"] = "aggregate_only_no_record_or_device_content"
        result["mutation"] = "none"
        return result
    finally:
        conn.close()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--database", required=True, type=Path)
    parser.add_argument("--tenant-id", required=True, type=int)
    args = parser.parse_args()
    try:
        result = audit_database(str(args.database), args.tenant_id)
    except (OSError, sqlite3.Error, UnicodeError, ValueError, TypeError, KeyError):
        parser.error("unable to audit a valid Knowledge V2 tenant database")
    print(json.dumps(result, ensure_ascii=False, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
