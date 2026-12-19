from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
WORKFLOW = ROOT / ".github" / "workflows" / "publish-bot-auto-update-release.yml"


def test_release_accepts_cancelled_dedicated_api_run_only_with_exact_sha_full_ci_api_gates():
    source = WORKFLOW.read_text(encoding="utf-8")
    assert '[[ "$status" == "completed" && "$conclusion" == "cancelled" ]]' in source
    assert 'select(.name == "CI" and .head_branch == "master" and .head_sha == $source_sha and .status == "completed" and .conclusion == "success")' in source
    assert '"API control plane / Fast Gate"' in source
    assert '"API control plane / Windows Static Gate"' in source
    assert '"API control plane / Full Gate / Build Package"' in source
    assert 'select(.name == $name and .conclusion == "success")' in source
    assert "exact-SHA umbrella CI" in source
