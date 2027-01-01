import sqlite3
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
from audit_knowledge_v2_tenant_state import audit_database, audit_records


class TenantStateAuditTests(unittest.TestCase):
    def test_aggregate_audit_does_not_echo_private_record_content(self):
        rows = [
            {"Id": "private-a", "Title": "账号怎么绑定？", "Aliases": ["通用别名"],
             "Answer": "私密答案甲", "Enabled": True, "Status": "active",
             "Intent": "how_to", "Predicate": "binding", "Subject": "设备",
             "RiskLevel": "normal", "SourceType": "manual_confirmed"},
            {"Id": "private-b", "Title": "会员怎么绑定？", "Aliases": ["通用别名"],
             "Answer": "私密答案乙", "Enabled": True, "Status": "active",
             "Intent": "purchase", "Predicate": "purchase_channel", "Subject": "手机",
             "RiskLevel": "high", "SourceType": "manual_confirmed"},
        ]
        result = audit_records(rows)
        rendered = repr(result)
        for secret in ("private-a", "private-b", "账号怎么绑定", "私密答案", "通用别名"):
            self.assertNotIn(secret, rendered)
        signals = result["normalized_retrieval_collision_signals"]
        self.assertEqual(signals["shared_keys_with_different_answers"], 1)
        self.assertEqual(signals["cross_intent_groups"], 1)
        self.assertEqual(signals["cross_predicate_groups"], 1)
        self.assertEqual(signals["cross_subject_groups"], 1)

    def test_known_localized_source_labels_survive_casefold_normalization(self):
        result = audit_records([
            {"Title": "问题甲", "Answer": "答案甲", "SourceType": "视觉AI", "Enabled": True, "Status": "active"},
            {"Title": "问题乙", "Answer": "答案乙", "SourceType": "AI生成", "Enabled": True, "Status": "active"},
        ])
        self.assertEqual(result["metadata_counts"]["source_type"], {"视觉ai": 1, "ai生成": 1})

    def test_database_audit_is_read_only_and_verifies_digest(self):
        with tempfile.TemporaryDirectory() as directory:
            db = Path(directory) / "audit.db"
            conn = sqlite3.connect(db)
            conn.execute("CREATE TABLE bot_knowledge_v2_tenant_state (tenant_id INTEGER, revision INTEGER, records_json TEXT, updated_at TEXT, updated_by TEXT, digest TEXT)")
            payload = '[{"Id":"secret-id","Title":"问题","Answer":"答案","Aliases":[],"Enabled":true,"Status":"active"}]'
            import hashlib
            conn.execute("INSERT INTO bot_knowledge_v2_tenant_state VALUES (1, 3, ?, '2027-01-01T00:00:00Z', 'windows', ?)",
                         (payload, hashlib.sha256(payload.encode()).hexdigest()))
            conn.commit()
            conn.close()
            before = db.stat().st_size
            result = audit_database(str(db), 1)
            self.assertTrue(result["sha256_matches_digest"])
            self.assertEqual(result["active_records"], 1)
            self.assertEqual(db.stat().st_size, before)
            self.assertNotIn("secret-id", repr(result))
            self.assertNotIn("问题", repr(result))


if __name__ == "__main__":
    unittest.main()
