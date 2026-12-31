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


def compact(value: Any) -> str:
    if not isinstance(value, str):
        return ""
    value = unicodedata.normalize("NFKC", value).strip().casefold()
    return PUNCTUATION.sub("", SPACE.sub("", value))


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
    question_answers: dict[str, set[str]] = defaultdict(set)
    question_records: dict[str, list[dict[str, Any]]] = defaultdict(list)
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

    for row in enabled_active:
        source = str(row.get("SourceType") or "(empty)")
        risk = str(row.get("RiskLevel") or "(empty)")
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

        normalized_title = compact(title)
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

        answer_key = compact(answer)
        for question in [title, *(row.get("Aliases") or [])]:
            key = compact(question)
            if key and answer_key:
                question_answers[key].add(answer_key)
                question_records[key].append(row)

    conflicting_question_keys = sum(1 for answers in question_answers.values() if len(answers) > 1)
    shared_question_groups = [rows for rows in question_records.values()
        if len({str(row.get("Id") or id(row)) for row in rows}) > 1]
    conflicting_question_groups = [rows for rows in shared_question_groups
        if len({compact(row.get("Answer")) for row in rows if compact(row.get("Answer"))}) > 1]
    ambiguous_record_ids = {
        str(row.get("Id") or id(row))
        for rows in conflicting_question_groups for row in rows
    }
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
    return {
        "audit": "knowledge_v2_export_quality",
        "schema_version": payload.get("SchemaVersion"),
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
            "conflicting_question_key_groups": len(conflicting_question_groups),
            "records_in_conflicting_question_groups": len(ambiguous_record_ids),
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
    except (OSError, UnicodeError, json.JSONDecodeError, ValueError) as exc:
        parser.error(str(exc))
    print(json.dumps(result, ensure_ascii=False, indent=2, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
