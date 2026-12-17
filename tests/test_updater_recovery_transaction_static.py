from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
WATCHDOG = ROOT / "src" / "Bot" / "Update" / "BotUpdateProcessWatchdog.Fast.cs"
UPDATER = ROOT / "src" / "Bot" / "Update" / "BotAutoUpdater.ps1"


def read(path):
    return path.read_text(encoding="utf-8-sig")


def test_watchdog_never_kills_an_active_updater_on_a_fixed_timeout():
    text = read(WATCHDOG)
    handoff = text.split("auto-update expected exit", 1)[1].split("Write-WatchdogLog ('expected exit", 1)[0]
    assert "while ($true)" in handoff
    assert "Get-RelatedUpdaterProcesses" in handoff
    assert "preserving updater and persistent data" in handoff
    assert "Stop-Process -Id $u.ProcessId -Force" not in handoff
    assert "AddMinutes(5)" in handoff


def test_persistent_restore_is_staged_verified_and_keeps_previous_directory():
    text = read(UPDATER)
    restore = text.split("function Restore-PersistentData", 1)[1].split("function Test-PathUnderInstallRoot", 1)[0]
    assert "$staged = Join-Path $parent" in restore
    assert "Copy-DirectoryContents $source $staged" in restore
    assert "Assert-DirectoryCopyMatches $source $staged" in restore
    assert "Move-Item -LiteralPath $destination -Destination $previous" in restore
    assert "Move-Item -LiteralPath $staged -Destination $destination" in restore
    assert "Move-Item -LiteralPath $previous -Destination $destination" in restore
    assert "pre-restore-" in restore
    assert "Remove-Item -LiteralPath $destination -Recurse -Force" not in restore


def test_updater_retains_three_verified_snapshots():
    text = read(UPDATER)
    cleanup = text.split("function Clear-PreviousUpdaterBackups", 1)[1].split("function Restore-PersistentData", 1)[0]
    assert "Test-BackupComplete $_.FullName" in cleanup
    assert "Select-Object -First 3" in cleanup
    assert "incomplete snapshots" in cleanup
