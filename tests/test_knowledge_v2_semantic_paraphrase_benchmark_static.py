from pathlib import Path
import json

ROOT = Path(__file__).resolve().parents[1]
SCRIPT = (ROOT / "tests/windows/test-knowledge-v2-semantic-paraphrase-benchmark.ps1").read_text(encoding="utf-8-sig")
FIXTURE = json.loads((ROOT / "tests/fixtures/knowledge-v2-semantic-paraphrase-benchmark.json").read_text(encoding="utf-8"))


def test_synthetic_paraphrase_benchmark_is_independent_and_uses_compiled_recall_and_score():
    assert "synthetic-paraphrase-benchmark" in SCRIPT
    assert "$service.GetMethod('Score'" in SCRIPT
    assert "$service.GetMethod('Recall'" in SCRIPT
    assert "target_recalled" in SCRIPT and "mean_reciprocal_rank" in SCRIPT
    assert "No query or answer content was printed" in SCRIPT
    assert "no production messages" in FIXTURE["Description"].lower()
    assert len(FIXTURE["Cases"]) >= 10
    assert sum(len(x["Queries"]) for x in FIXTURE["Cases"]) >= 20
    for case in FIXTURE["Cases"]:
        assert case["Title"] not in case["Queries"]
        assert not set(case["Aliases"]).intersection(case["Queries"])
