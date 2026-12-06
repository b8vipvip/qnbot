import os
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
HELPER = ROOT / ".github" / "gptauto" / "gh_api_retry.sh"


def _fake_gh(tmp_path: Path) -> dict[str, str]:
    bin_dir = tmp_path / "bin"
    bin_dir.mkdir()
    executable = bin_dir / "gh"
    executable.write_text(
        """#!/usr/bin/env bash
set -euo pipefail
count=0
if [[ -f "$GH_FAKE_COUNT_FILE" ]]; then count="$(cat "$GH_FAKE_COUNT_FILE")"; fi
count=$((count + 1))
printf '%s' "$count" > "$GH_FAKE_COUNT_FILE"
case "$GH_FAKE_MODE" in
  transient_then_success)
    if (( count < 3 )); then echo 'gh: Server Error (HTTP 502)' >&2; exit 1; fi
    printf '{"ok":true}'
    ;;
  artifact_retry)
    if (( count < 2 )); then echo 'gh: Bad Gateway (HTTP 502)' >&2; exit 1; fi
    printf 'artifact-payload'
    ;;
  transient_forever)
    echo 'gh: Service Unavailable (HTTP 503)' >&2
    exit 1
    ;;
  unauthorized)
    echo 'gh: HTTP 401: Bad credentials' >&2
    exit 1
    ;;
  not_found)
    echo 'gh: Not Found (HTTP 404)' >&2
    exit 1
    ;;
  *)
    echo 'unexpected fake gh mode' >&2
    exit 2
    ;;
esac
""",
        encoding="utf-8",
    )
    executable.chmod(0o755)
    env = os.environ.copy()
    env.update(
        {
            "PATH": str(bin_dir) + os.pathsep + env.get("PATH", ""),
            "GH_FAKE_COUNT_FILE": str(tmp_path / "gh-count.txt"),
            "GH_API_RETRY_MAX_ATTEMPTS": "3",
            "GH_API_RETRY_BASE_DELAY": "0",
            "GH_API_RETRY_HELPER": str(HELPER),
        }
    )
    return env


def _run(tmp_path: Path, mode: str, command: str) -> subprocess.CompletedProcess[str]:
    env = _fake_gh(tmp_path)
    env["GH_FAKE_MODE"] = mode
    return subprocess.run(
        ["bash", "-c", 'source "$GH_API_RETRY_HELPER"; ' + command],
        cwd=ROOT,
        env=env,
        text=True,
        capture_output=True,
        check=False,
        timeout=10,
    )


def _attempts(tmp_path: Path) -> int:
    return int((tmp_path / "gh-count.txt").read_text(encoding="utf-8"))


def test_json_get_retries_http_502_and_returns_the_successful_response(tmp_path: Path):
    result = _run(tmp_path, "transient_then_success", 'gh_api_get_retry "repos/example"')
    assert result.returncode == 0
    assert result.stdout == '{"ok":true}'
    assert _attempts(tmp_path) == 3


def test_artifact_download_retries_without_leaving_a_partial_file(tmp_path: Path):
    output = tmp_path / "artifact.zip"
    env = _fake_gh(tmp_path)
    env["GH_FAKE_MODE"] = "artifact_retry"
    env["GH_API_OUTPUT_FILE"] = str(output)
    command = 'source "$GH_API_RETRY_HELPER"; gh_api_get_retry_to_file "$GH_API_OUTPUT_FILE" "repos/example/artifact/zip"; cat "$GH_API_OUTPUT_FILE"'
    result = subprocess.run(
        ["bash", "-c", command],
        cwd=ROOT,
        env=env,
        text=True,
        capture_output=True,
        check=False,
        timeout=10,
    )
    assert result.returncode == 0
    assert result.stdout == "artifact-payload"
    assert output.read_text(encoding="utf-8") == "artifact-payload"
    assert _attempts(tmp_path) == 2


def test_non_transient_authentication_error_fails_without_retrying(tmp_path: Path):
    result = _run(tmp_path, "unauthorized", 'gh_api_get_retry "repos/example"')
    assert result.returncode == 1
    assert "HTTP 401" in result.stderr
    assert _attempts(tmp_path) == 1


def test_missing_resource_is_distinguished_from_transient_api_failure(tmp_path: Path):
    result = _run(tmp_path, "not_found", 'gh_api_get_retry "repos/example"')
    assert result.returncode == 44
    assert _attempts(tmp_path) == 1


def test_retry_exhaustion_fails_closed_instead_of_approving_the_release(tmp_path: Path):
    result = _run(tmp_path, "transient_forever", 'gh_api_get_retry "repos/example"')
    assert result.returncode == 75
    assert "refusing to bypass the release gate" in result.stderr
    assert _attempts(tmp_path) == 3
