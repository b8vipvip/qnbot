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

    def test_reports_collision_scope_and_risk_as_aggregate_only_counts(self):
        records = [
            {
                "Id": "secret-a", "Title": "账号怎么绑定？", "Aliases": ["通用别名"],
                "Answer": "答案甲", "Intent": "how_to", "Predicate": "binding",
                "Subject": "电视", "RiskLevel": "normal", "Enabled": True, "Status": "active",
            },
            {
                "Id": "secret-b", "Title": "会员如何绑定？", "Aliases": ["通用别名"],
                "Answer": "答案乙", "Intent": "purchase", "Predicate": "purchase_channel",
                "Subject": "手机", "RiskLevel": "high", "Enabled": True, "Status": "active",
            },
            {
                "Id": "secret-c", "Title": "另一个问题？", "Aliases": ["通用别名"],
                "Answer": "答案丙", "Intent": "purchase", "Predicate": "purchase_channel",
                "Subject": "平板", "RiskLevel": "critical", "Enabled": True, "Status": "active",
            },
        ]
        result = audit_export({"Records": records})
        signals = result["review_signals"]
        self.assertEqual(signals["shared_question_key_groups"], 1)
        self.assertEqual(signals["conflicting_question_key_groups"], 1)
        self.assertEqual(signals["records_in_conflicting_question_groups"], 3)
        self.assertEqual(signals["conflicting_groups_cross_intent"], 1)
        self.assertEqual(signals["conflicting_groups_cross_predicate"], 1)
        self.assertEqual(signals["conflicting_groups_cross_subject"], 1)
        self.assertEqual(signals["conflicting_groups_with_high_risk_records"], 1)
        self.assertEqual(signals["conflicting_groups_high_risk_only"], 0)
        serialized = repr(result)
        for private_value in ("secret-a", "secret-b", "答案甲", "通用别名"):
            self.assertNotIn(private_value, serialized)

    def test_numeric_boundaries_and_repeated_aliases(self):
        def record(title, answer, aliases=None):
            return {
                "Title": title, "Answer": answer, "Aliases": aliases or [],
                "Enabled": True, "Status": "active",
            }

        records = [
            record("版本1.2如何安装？", "说明甲", ["版本1.2如何安装", "版本1.2如何安装？"]),
            record("版本12如何安装？", "说明乙"),
            record("备用件有多重？", "重量1.2克"),
            record("备用件有多重？", "重量12克", ["备用件有多重"]),
            record("温度是多少？", "温度-2度"),
            record("温度是多少？", "温度+2度"),
            record("同一问题？", "相同答案", ["同一问题", "同一问题？"]),
        ]
        signals = audit_export({"Records": records})["review_signals"]
        self.assertEqual(signals["shared_question_key_groups"], 2)
        self.assertEqual(signals["question_keys_with_conflicting_answers"], 2)
        self.assertEqual(signals["conflicting_question_key_groups"], 2)
        self.assertEqual(signals["records_in_conflicting_question_groups"], 4)

    def test_dense_alias_posting_counts_distinct_records_not_occurrences(self):
        records = [
            {"Title": f"其他问题{i}", "Aliases": ["公共主题", "公共主题？"],
             "Answer": "示例答案", "Enabled": True, "Status": "active"}
            for i in range(100)
        ]
        signals = audit_export({"Records": records})["review_signals"]
        self.assertEqual(signals["question_keys_over_recall_budget_96"], 1)
        self.assertEqual(signals["over_budget_alias_only_keys"], 1)
        self.assertEqual(signals["max_records_per_question_key"], 100)

    def test_malformed_alias_array_is_rejected(self):
        row = {"Title": "示例", "Answer": "答案", "Aliases": "不是数组",
               "Enabled": True, "Status": "active"}
        with self.assertRaises(ValueError):
            audit_export({"Records": [row]})

    def test_unknown_metadata_is_bucketed_without_echo(self):
        row = {"Title": "示例", "Answer": "答案", "Enabled": True, "Status": "active",
               "SourceType": "private-source-name", "RiskLevel": "private-risk-label"}
        result = audit_export({"SchemaVersion": "private-schema", "Records": [row]})
        self.assertEqual(result["source_type_counts"], {"(other)": 1})
        self.assertEqual(result["risk_level_counts"], {"(other)": 1})
        self.assertIsNone(result["schema_version"])
        self.assertNotIn("private-", repr(result))

    def test_known_localized_source_labels_are_counted_without_echoing_content(self):
        records = [
            {"Title": "示例甲", "Answer": "答案甲", "SourceType": "历史聊天扫描",
             "Enabled": True, "Status": "active"},
            {"Title": "示例乙", "Answer": "答案乙", "SourceType": "智能导入",
             "Enabled": True, "Status": "active"},
            {"Title": "示例丙", "Answer": "答案丙", "SourceType": "private-unrecognized-source",
             "Enabled": True, "Status": "active"},
        ]
        result = audit_export({"Records": records})
        self.assertEqual(result["source_type_counts"], {
            "(other)": 1, "历史聊天扫描": 1, "智能导入": 1,
        })
        serialized = repr(result)
        for private_value in ("示例甲", "答案甲", "private-unrecognized-source"):
            self.assertNotIn(private_value, serialized)

    def test_invalid_records_shape_is_rejected(self):
        with self.assertRaises(ValueError):
            audit_export({"Records": {}})

    def test_invalid_record_entry_is_rejected(self):
        with self.assertRaises(ValueError):
            audit_export({"Records": [None]})


if __name__ == "__main__":
    unittest.main()
