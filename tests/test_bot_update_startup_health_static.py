from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
UPDATER = (ROOT / "src" / "Bot" / "Update" / "BotAutoUpdater.ps1").read_text(encoding="utf-8-sig")
REPORTER = (ROOT / "src" / "Bot" / "Update" / "UpdateStartupHealthService.cs").read_text(encoding="utf-8-sig")
TRAY = (ROOT / "src" / "Bot" / "AssistWindow" / "NotifyIcon" / "WndNotifyIcon.xaml.cs").read_text(encoding="utf-8-sig")


def test_updater_requires_explicit_multistage_health_instead_of_process_survival():
    assert "function Test-BotHealthy" in UPDATER
    assert "Test-BotStarted" not in UPDATER
    assert "database_initialized" in UPDATER
    assert "configuration_loaded" in UPDATER
    assert "services_started" in UPDATER
    assert "8 second survival" not in UPDATER
    assert "Automatic rollback will start" in UPDATER


def test_health_is_published_only_after_bootstrap_completes():
    bootstrap = TRAY.index("await BootStrap.Init();")
    report = TRAY.index("UpdateStartupHealthService.ReportReady();")
    assert bootstrap < report
    assert 'status = "OK"' in REPORTER
    assert "DbHelper.EnsureInitialized();" in REPORTER


def test_only_one_global_updater_can_run_and_temp_health_is_cleaned():
    assert "Global\\QianniuAiBotUpdater" in UPDATER
    assert "Another Qianniu AI Bot updater is already running" in UPDATER
    finally_block = UPDATER[UPDATER.index("finally {"):]
    assert "Remove-Item Env:\\QIANNIU_BOT_UPDATE_HEALTH_FILE" in finally_block
    assert "$updaterMutex.ReleaseMutex()" in finally_block


def test_updater_uses_runtime_sha256_without_powershell_module_autoload():
    assert "Get-FileHash" not in UPDATER
    assert "[System.Security.Cryptography.SHA256]::Create()" in UPDATER
    assert "$sha256.ComputeHash($packageStream)" in UPDATER
    assert "$packageStream.Dispose()" in UPDATER
    assert "$sha256.Dispose()" in UPDATER


def test_failed_candidate_startup_is_diagnosed_and_exact_pid_stopped_before_rollback():
    assert "function Get-BotStartupFailureDiagnostic" in UPDATER
    assert "health-file=missing" in UPDATER
    assert "Get-BotStartupFailureDiagnostic ([int]$newBot.Id)" in UPDATER
    rollback = UPDATER.split("elseif ($backupUsable)", 1)[1].split("\n    }\nfinally", 1)[0]
    assert "Stop-BotWatchdogs $InstallDir" in rollback
    assert "Stop-Process -Id $candidatePid -Force" in rollback
    assert "Wait-Process -Id $candidatePid -Timeout 15" in rollback
    assert "Rollback refused to overwrite locked program files" in rollback
    assert rollback.index("Stop-Process -Id $candidatePid") < rollback.index("Clear-DirectoryContentsWithRetry $InstallDir")


def test_startup_initialization_exceptions_publish_version_bound_failure_ack():
    assert "ReportStartupFailure(string stage, Exception exception)" in REPORTER
    assert 'status = "FAILED"' in REPORTER
    assert "expected_version = expectedVersion" in REPORTER
    assert "stage = (stage ?? string.Empty).Trim()" in REPORTER
    assert "error = exception == null ? \"Unknown startup failure\" : exception.ToString()" in REPORTER
    assert "UpdateStartupHealthService.ReportStartupFailure(startupStage, ex);" in TRAY
    assert 'var startupStage = "bootstrap-init";' in TRAY
    assert 'startupStage = "refresh-bound-seller-menu";' in TRAY


def test_updater_stops_waiting_when_candidate_reports_explicit_startup_failure():
    failure = UPDATER.index("[string]$health.status -eq 'FAILED'")
    healthy = UPDATER.index("[string]$health.status -eq 'OK'", failure)
    assert failure < healthy
    assert "candidate explicitly reported its startup exception" in UPDATER
    assert "Get-BotStartupFailureDiagnostic ([int]$newBot.Id)" in UPDATER
