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


def test_cancelled_api_fallback_still_checks_newer_master_before_publishing():
    source = WORKFLOW.read_text(encoding="utf-8")
    fallback = source.split('if [[ "$status" == "completed" && "$conclusion" == "cancelled" ]]; then', 1)[1].split('if [[ "$status" == "completed" ]]; then', 1)[0]
    assert 'conclusion="success"' in fallback
    assert 'exit 0' not in fallback
    assert 'if check_newer_master_gates; then' in source.split('if [[ "$status" == "completed" ]]; then', 1)[1]
