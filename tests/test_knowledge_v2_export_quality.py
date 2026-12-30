import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
from audit_knowledge_v2_export_quality import audit_export


class KnowledgeExportAuditTests(unittest.TestCase):
    def test_reports_aggregate_review_signals_without_mutating_records(self):
        records = [
            {
                "Id": "private-1", "Title": "这是一个问题？", "Aliases": ["同义问法"],
                "Answer": "在的，亲！ [AI]", "SourceType": "manual_confirmed",
                "RiskLevel": "normal", "Enabled": True, "Status": "active",
                "ProductIds": [], "Conditions": [], "RequiredContext": [],
                "EvidenceImageKnowledgeIds": [], "EvidenceOrderRefs": [],
            },
            {
                "Id": "private-2", "Title": "这是一个问题", "Aliases": [],
                "Answer": "嗯", "SourceType": "manual_confirmed",
                "RiskLevel": "high", "Enabled": True, "Status": "active",
                "ProductIds": ["p1"], "Conditions": [], "RequiredContext": [],
                "EvidenceImageKnowledgeIds": [], "EvidenceOrderRefs": [],
            },
            {
                "Id": "private-3", "Title": "已停用", "Aliases": [],
                "Answer": "不应计入", "SourceType": "manual_confirmed",
                "RiskLevel": "normal", "Enabled": False, "Status": "active",
            },
        ]
        before = repr(records)
        result = audit_export({"SchemaVersion": 2, "Records": records})
        self.assertEqual(result["total_records"], 3)
        self.assertEqual(result["enabled_active_records"], 2)
        self.assertEqual(result["review_signals"]["ai_marker_answers"], 1)
        self.assertEqual(result["review_signals"]["manual_confirmed_ai_marker_answers"], 1)
        self.assertEqual(result["review_signals"]["short_answers_le_4_normalized_chars"], 1)
        self.assertEqual(result["review_signals"]["manual_confirmed_short_answers"], 1)
        self.assertEqual(result["review_signals"]["question_keys_with_conflicting_answers"], 1)
        self.assertEqual(result["explicit_scope_counts"]["product_bound"], 1)
        self.assertEqual(repr(records), before)
        self.assertNotIn("private-1", repr(result))
        self.assertNotIn("这是一个问题", repr(result))

    def test_invalid_records_shape_is_rejected(self):
        with self.assertRaises(ValueError):
            audit_export({"Records": {}})

    def test_invalid_record_entry_is_rejected(self):
        with self.assertRaises(ValueError):
            audit_export({"Records": [None]})


if __name__ == "__main__":
    unittest.main()
