#!/usr/bin/env python3
"""Read-only quality audit for a Knowledge V2 JSON export.

The audit prints aggregate counts only. It never prints buyer text, answers,
record IDs, product IDs, or other record-level content. It does not mutate the
export and does not decide whether any record should be disabled.
"""
from __future__ import annotations

import argparse
import json
import re
import unicodedata
from collections import defaultdict
from pathlib import Path
from typing import Any


AI_MARKER = re.compile(r"\[\s*AI\s*\]|worked for a few seconds", re.IGNORECASE)
SPACE = re.compile(r"\s+")
PUNCTUATION = re.compile(r"[\W_]+", re.UNICODE)
NUMERIC_TOKEN = re.compile(r"[+\-−]?\d+(?:[.,]\d+)*")
# Never echo arbitrary metadata labels from a malformed/private export.
SOURCE_LABELS = frozenset({
    "manual_confirmed", "manual_reviewed_direct", "human_evidence_auto_reviewed",
    "ai_auto_learned_human_evidence", "ai_smart_import", "commerce_scenario_preserved",
    "manual", "legacy_import", "history_import", "ai_candidate", "imported",
    # Known localized values present in retained Knowledge V2 exports.
    "历史聊天扫描", "智能导入", "视觉AI", "人工修改", "深度优化停用",
    "深度去重优化", "人工接待复盘", "阶段流程修正", "AI生成",
    "深度语义纠偏", "深度优化新增", "深度语义纠偏新增",
})
RISK_LABELS = frozenset({"normal", "low", "medium", "high", "critical"})


def compact(value: Any) -> str:
    if not isinstance(value, str):
        return ""
    value = unicodedata.normalize("NFKC", value).strip().casefold()
    return PUNCTUATION.sub("", SPACE.sub("", value))


def safe_label(value: Any, allowed: frozenset[str]) -> str:
    if value is None or value == "":
        return "(empty)"
    label = value.strip().casefold() if isinstance(value, str) else ""
    return label if label in allowed else "(other)"


def collision_key(value: Any) -> tuple[str, tuple[str, ...]]:
    """Compact text, but preserve numeric boundaries, signs and decimal points."""
    if not isinstance(value, str):
        return ("", ())
    normalized = unicodedata.normalize("NFKC", value)
    return (compact(normalized), tuple(NUMERIC_TOKEN.findall(normalized)))


def audit_export(payload: dict[str, Any]) -> dict[str, Any]:
    records = payload.get("Records")
    if not isinstance(records, list):
        raise ValueError("export must contain a Records array")

    enabled_active = []
    for row in records:
        if not isinstance(row, dict):
            raise ValueError("every Records entry must be an object")
        if row.get("Enabled") is True and row.get("Status") == "active":
            enabled_active.append(row)

    source_counts: dict[str, int] = defaultdict(int)
    risk_counts: dict[str, int] = defaultdict(int)
    question_answers: dict[tuple[str, tuple[str, ...]], set[tuple[str, tuple[str, ...]]]] = defaultdict(set)
    question_records: dict[tuple[str, tuple[str, ...]], list[int]] = defaultdict(list)
    title_keys: set[tuple[str, tuple[str, ...]]] = set()
    ai_marked = 0
    manual_confirmed_ai_marked = 0
    short_answers = 0
    manual_confirmed_short = 0
    empty_answers = 0
    order_like_titles = 0
    records_with_product_scope = 0
    records_with_conditions = 0
    records_with_required_context = 0
    records_with_image_evidence = 0
    records_with_order_evidence = 0

    for ordinal, row in enumerate(enabled_active):
        source = safe_label(row.get("SourceType"), SOURCE_LABELS)
        risk = safe_label(row.get("RiskLevel"), RISK_LABELS)
        source_counts[source] += 1
        risk_counts[risk] += 1

        answer = row.get("Answer") if isinstance(row.get("Answer"), str) else ""
        title = row.get("Title") if isinstance(row.get("Title"), str) else ""
        if AI_MARKER.search(answer):
            ai_marked += 1
            if source.casefold() in {"manual_confirmed", "manual_reviewed_direct"}:
                manual_confirmed_ai_marked += 1
        normalized_answer = compact(answer)
        if not normalized_answer:
            empty_answers += 1
        elif len(normalized_answer) <= 4:
            short_answers += 1
            if source.casefold() in {"manual_confirmed", "manual_reviewed_direct"}:
                manual_confirmed_short += 1

        if re.search(r"订单号|交易时间|共\d+件商品|合计[￥¥]?\d", title):
            order_like_titles += 1

        if row.get("ProductIds"):
            records_with_product_scope += 1
        if row.get("Conditions"):
            records_with_conditions += 1
        if row.get("RequiredContext"):
            records_with_required_context += 1
        if row.get("EvidenceImageKnowledgeIds"):
            records_with_image_evidence += 1
        if row.get("EvidenceOrderRefs"):
            records_with_order_evidence += 1

        answer_key = collision_key(answer)
        aliases = row.get("Aliases")
        if aliases is None:
            aliases = []
        if not isinstance(aliases, list) or any(not isinstance(alias, str) for alias in aliases):
            raise ValueError("Aliases must be an array of strings")
        # Count a record once for a key even if its title and several aliases
        # normalize to the same question. Use row ordinals, not untrusted IDs.
        keys = {collision_key(question) for question in [title, *aliases]}
        if answer_key[0]:
            title_key = collision_key(title)
            if title_key[0]:
                title_keys.add(title_key)
            for key in keys:
                if key[0]:
                    question_answers[key].add(answer_key)
                    question_records[key].append(ordinal)

    shared_question_groups = [ordinals for ordinals in question_records.values() if len(ordinals) > 1]
    # This is an offline posting-list density signal, not a production
    # applicability count: live scope/policy may prune candidates before recall.
    over_budget = {key for key, ordinals in question_records.items() if len(ordinals) > 96}
    conflicting_ordinals = [question_records[key] for key, answers in question_answers.items() if len(answers) > 1]
    conflicting_question_keys = len(conflicting_ordinals)
    conflicting_question_groups = [[enabled_active[i] for i in ordinals] for ordinals in conflicting_ordinals]
    ambiguous_record_ordinals = {i for ordinals in conflicting_ordinals for i in ordinals}
    cross_intent_groups = sum(1 for rows in conflicting_question_groups
        if len({str(row.get("Intent") or "").casefold() for row in rows}) > 1)
    cross_predicate_groups = sum(1 for rows in conflicting_question_groups
        if len({str(row.get("Predicate") or "").casefold() for row in rows}) > 1)
    cross_subject_groups = sum(1 for rows in conflicting_question_groups
        if len({compact(row.get("Subject")) for row in rows if compact(row.get("Subject"))}) > 1)
    high_risk_groups = sum(1 for rows in conflicting_question_groups
        if any(str(row.get("RiskLevel") or "").casefold() in {"high", "critical"} for row in rows))
    high_risk_only_groups = sum(1 for rows in conflicting_question_groups
        if all(str(row.get("RiskLevel") or "").casefold() in {"high", "critical"} for row in rows))
    schema = payload.get("SchemaVersion")
    return {
        "audit": "knowledge_v2_export_quality",
        "schema_version": schema if type(schema) is int and 0 <= schema <= 1000 else None,
        "total_records": len(records),
        "enabled_active_records": len(enabled_active),
        "source_type_counts": dict(sorted(source_counts.items())),
        "risk_level_counts": dict(sorted(risk_counts.items())),
        "review_signals": {
            "ai_marker_answers": ai_marked,
            "manual_confirmed_ai_marker_answers": manual_confirmed_ai_marked,
            "short_answers_le_4_normalized_chars": short_answers,
            "manual_confirmed_short_answers": manual_confirmed_short,
            "empty_answers": empty_answers,
            "order_like_titles": order_like_titles,
            "question_keys_with_conflicting_answers": conflicting_question_keys,
            "shared_question_key_groups": len(shared_question_groups),
            "question_keys_over_recall_budget_96": len(over_budget),
            "over_budget_alias_only_keys": len(over_budget - title_keys),
            "max_records_per_question_key": max(map(len, question_records.values()), default=0),
            "conflicting_question_key_groups": len(conflicting_question_groups),
            "records_in_conflicting_question_groups": len(ambiguous_record_ordinals),
            "conflicting_groups_cross_intent": cross_intent_groups,
            "conflicting_groups_cross_predicate": cross_predicate_groups,
            "conflicting_groups_cross_subject": cross_subject_groups,
            "conflicting_groups_with_high_risk_records": high_risk_groups,
            "conflicting_groups_high_risk_only": high_risk_only_groups,
        },
        "explicit_scope_counts": {
            "product_bound": records_with_product_scope,
            "conditions": records_with_conditions,
            "required_context": records_with_required_context,
            "image_evidence": records_with_image_evidence,
            "order_evidence": records_with_order_evidence,
        },
        "privacy": "aggregate_only_no_record_content_or_ids",
        "mutation": "none",
        "warning": "Review signals are candidates for human review, not automatic disable/delete decisions.",
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("export", type=Path, help="Knowledge V2 JSON export")
    args = parser.parse_args()
    try:
        payload = json.loads(args.export.read_text(encoding="utf-8-sig"))
        if not isinstance(payload, dict):
            raise ValueError("export root must be an object")
        result = audit_export(payload)
    except (OSError, UnicodeError, ValueError):
        # Exception text can include a private path or malformed input details.
        parser.error("unable to read a valid Knowledge V2 export")
    print(json.dumps(result, ensure_ascii=False, indent=2, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
