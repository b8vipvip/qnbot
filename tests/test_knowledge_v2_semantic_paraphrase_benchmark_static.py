import json
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SCRIPT = (ROOT / "tests/windows/test-knowledge-v2-semantic-paraphrase-benchmark.ps1").read_text(encoding="utf-8-sig")
FIXTURE = json.loads((ROOT / "tests/fixtures/knowledge-v2-semantic-paraphrase-benchmark.json").read_text(encoding="utf-8"))
SEMANTICS = (ROOT / "src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs").read_text(encoding="utf-8-sig")


class SyntheticSemanticParaphraseBenchmarkTests(unittest.TestCase):
    def test_benchmark_is_independent_and_uses_compiled_recall_and_score(self):
        self.assertIn("synthetic-paraphrase-benchmark", SCRIPT)
        self.assertIn("$service.GetMethod('Score'", SCRIPT)
        self.assertIn("$service.GetMethod('Recall'", SCRIPT)
        self.assertIn("target_recalled", SCRIPT)
        self.assertIn("mean_reciprocal_rank", SCRIPT)
        self.assertIn("failed_query_ids", SCRIPT)
        self.assertIn("top1_miss_query_ids", SCRIPT)
        self.assertNotIn("Write-Host $item.Text", SCRIPT)
        self.assertIn("No query or answer content was printed", SCRIPT)
        self.assertIn("no production messages", FIXTURE["Description"].lower())
        self.assertGreaterEqual(len(FIXTURE["Cases"]), 10)
        self.assertGreaterEqual(sum(len(x["Queries"]) for x in FIXTURE["Cases"]), 20)

    def test_refund_and_orderability_synonyms_are_classified_before_broad_purchase(self):
        self.assertIn("退款|退费|退钱|退货|售后|赔偿|投诉", SEMANTICS)
        self.assertIn("还能下单吗", SEMANTICS)
        self.assertLess(SEMANTICS.index('if (StockQuestion.IsMatch(value)) return "inventory_status";'), SEMANTICS.index('if (PurchaseCapabilityQuestion.IsMatch(value)) return "purchase_channel";'))

    def test_benchmark_queries_are_independent_of_titles_and_aliases(self):
        for case in FIXTURE["Cases"]:
            self.assertNotIn(case["Title"], case["Queries"])
            self.assertFalse(set(case["Aliases"]).intersection(case["Queries"]))
