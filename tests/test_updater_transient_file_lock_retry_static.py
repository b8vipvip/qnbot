from pathlib import Path
import shutil
import subprocess

import pytest


ROOT = Path(__file__).resolve().parents[1]
UPDATER = ROOT / "src" / "Bot" / "Update" / "BotAutoUpdater.ps1"
SERVER_PUSH = ROOT / "src" / "Bot" / "Update" / "BotUpdateService.ServerPush.Fast.cs"
RUNTIME_SCRIPT = ROOT / "tests" / "windows" / "test-updater-fingerprint-retry.ps1"


def test_backup_fingerprint_retries_transient_file_locks_with_shared_read_access():
    text = UPDATER.read_text(encoding="utf-8-sig")
    helper = text.split("function Get-FileSha256WithRetry", 1)[1].split(
        "function Get-DirectoryFingerprint", 1
    )[0]
    fingerprint = text.split("function Get-DirectoryFingerprint", 1)[1].split(
        "function Assert-DirectoryCopyMatches", 1
    )[0]

    assert "[System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete" in helper
    assert "catch [System.IO.IOException]" in helper
    assert "$attemptLimit = [Math]::Max(1, [Math]::Min(20, $MaxAttempts))" in helper
    assert "Start-Sleep -Milliseconds $delayMs" in helper
    assert "Get-FileSha256WithRetry -Path $full" in fingerprint
    assert "Get-FileHash -LiteralPath $full" not in fingerprint


def test_program_file_copy_retries_transient_file_locks():
    text = UPDATER.read_text(encoding="utf-8-sig")
    helper = text.split("function Copy-FileWithRetry", 1)[1].split(
        "function Copy-DirectoryContents", 1
    )[0]
    directory_copy = text.split("function Copy-DirectoryContents", 1)[1].split(
        "function Get-FileSha256WithRetry", 1
    )[0]

    assert "$attemptLimit = [Math]::Max(1, [Math]::Min(20, $MaxAttempts))" in helper
    assert "catch {" in helper
    assert "[System.IO.IOException]" in helper
    assert "Start-Sleep -Milliseconds $delayMs" in helper
    assert "Copy-Item -LiteralPath $SourceFile -Destination $DestinationFile -Force -ErrorAction Stop" in helper
    assert "Copy-FileWithRetry -SourceFile $fullPath -DestinationFile $targetPath" in directory_copy
    assert "Copy-Item -LiteralPath $item.FullName -Destination $Destination -Recurse -Force" not in directory_copy


def test_server_push_status_explains_sse_and_failure_quarantine_without_implying_missing_polling():
    text = SERVER_PUSH.read_text(encoding="utf-8-sig")
    assert "已收到服务端版本推送通知" in text
    assert "客户端通过 SSE 主动接收，无需后台版本轮询" in text
    assert "客户端未执行版本轮询" not in text
    assert "后续更高版本仍可正常接收更新" in text


def test_updater_fingerprint_retry_runtime_on_windows_powershell_51():
    powershell = shutil.which("powershell.exe") or shutil.which("powershell")
    if not powershell:
        pytest.skip("Windows PowerShell 5.1 is not available on this runner")

    completed = subprocess.run(
        [
            powershell,
            "-NoProfile",
            "-ExecutionPolicy",
            "Bypass",
            "-File",
            str(RUNTIME_SCRIPT),
            "-UpdaterPath",
            str(UPDATER),
        ],
        cwd=str(ROOT),
        capture_output=True,
        text=True,
        timeout=60,
    )
    assert completed.returncode == 0, (
        "PowerShell 5.1 transient-lock updater regression failed\n"
        + completed.stdout
        + "\n"
        + completed.stderr
    )


def test_locked_empty_install_directories_do_not_abort_after_old_files_are_removed():
    text = UPDATER.read_text(encoding="utf-8-sig")
    helper = text.split("function Clear-DirectoryContentsWithRetry", 1)[1].split(
        "function Test-BotHealthy", 1
    )[0]

    assert "Get-ChildItem -LiteralPath $Path -File -Recurse -Force -ErrorAction Stop" in helper
    assert "if (@($remainingFiles).Count -eq 0)" in helper
    assert "preserving locked empty directories and continuing" in helper
    completion = helper.split("# Windows can keep an otherwise-empty directory handle open", 1)[1]
    assert "Get-ChildItem -LiteralPath $Path -Force -ErrorAction SilentlyContinue" not in completion
