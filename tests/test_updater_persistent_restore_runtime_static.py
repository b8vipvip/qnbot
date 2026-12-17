from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def test_windows_release_runs_transactional_persistent_restore_interruption_test():
    workflow = (ROOT / ".github" / "workflows" / "windows-build.yml").read_text(encoding="utf-8-sig")
    script = (ROOT / "tests" / "windows" / "test-updater-persistent-restore.ps1").read_text(encoding="utf-8-sig")
    assert "Run updater persistent restore interruption tests" in workflow
    assert "test-updater-persistent-restore.ps1 -UpdaterPath" in workflow
    assert "test-updater-persistent-restore.ps1" in workflow
    assert "Injected staging-copy interruption." in script
    assert "Interrupted staging copy changed live persistent data." in script
    assert "Pre-restore live data was not preserved" in script
    assert "Data absent from snapshot was deleted instead of preserved." in script
