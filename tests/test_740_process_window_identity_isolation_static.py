from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def test_process_level_seller_evidence_requires_one_reception_hwnd_in_that_process():
    finder = (ROOT / "src" / "Bot" / "Automation" / "ChatDeskNs" / "Automators" / "QnAccountFinder.cs").read_text(encoding="utf-8-sig")

    seller = finder.split("public static string ResolveSellerNameForWindow", 1)[1].split(
        "public static string ResolveShopKeyForWindow", 1
    )[0]
    shop = finder.split("public static string ResolveShopKeyForWindow", 1)[1].split(
        "private static string ResolveShopKeyForQn", 1
    )[0]

    assert "GetReceptionCandidateCount(pid) == 1" in seller
    assert "GetReceptionCandidateCount(pid) == 1" in shop
    assert "var processIds = processId > 0" in finder
    assert "var processIds = processId > 0\n                ? new[] { processId }\n                : GetAliWorkbenchPids().ToArray();" in finder
    assert "return GetReceptionCandidateCount(0);" in finder
    assert "GetReceptionCandidateCount(0)" in finder

    # A sibling window's process-level title evidence cannot be projected onto
    # each generic reception HWND when multiple desks share one AliWorkbench PID.
    assert "Process-level title evidence can identify a seller only when this process" in seller
    assert "evidence from a sibling window must never be projected onto this HWND" in seller
    assert "Do not reuse seller evidence found on a sibling HWND in the same process" in shop
