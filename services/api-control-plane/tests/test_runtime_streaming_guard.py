from __future__ import annotations

import json
from pathlib import Path
from types import SimpleNamespace

from fastapi import FastAPI

import runtime_streaming_guard as guard


ROOT = Path(__file__).resolve().parents[1]
REPO_ROOT = ROOT.parents[1]


def test_extract_delta_reads_openai_chat_stream_content():
    payload = json.dumps(
        {
            "choices": [
                {
                    "index": 0,
                    "delta": {"content": "你好"},
                    "finish_reason": None,
                }
            ]
        },
        ensure_ascii=False,
    )
    assert guard._extract_delta(payload) == "你好"


def test_extract_delta_ignores_role_only_event():
    payload = json.dumps({"choices": [{"delta": {"role": "assistant"}}]})
    assert guard._extract_delta(payload) == ""


def test_finish_reason_detection_requires_real_finish_value():
    assert guard._has_finish_reason(json.dumps({"choices": [{"finish_reason": "stop"}]})) is True
    assert guard._has_finish_reason(json.dumps({"choices": [{"finish_reason": None}]})) is False
    assert guard._has_finish_reason(json.dumps({"choices": [{"delta": {"content": "继续"}}]})) is False


def test_chat2api_streaming_gets_browser_bridge_budget_without_slowing_normal_providers():
    chat_provider = {"name": "chat2api", "base_url": "https://chat2api.mv3.cn"}
    normal_provider = {"name": "normal-relay", "base_url": "https://relay.example.test/v1"}

    assert guard._is_chat2api_provider(chat_provider) is True
    assert guard._is_chat2api_provider(normal_provider) is False
    assert guard._streaming_budget_cap([(chat_provider, "model", "chat")]) >= 90
    assert guard._streaming_budget_cap([(normal_provider, "model", "chat")]) == guard.runtime_routing_guard.RUNTIME_TOTAL_BUDGET_SECONDS
    assert guard._stream_timeouts_for_provider(chat_provider)[0] >= 60
    assert guard._stream_timeouts_for_provider(chat_provider)[1] >= 35
    assert guard._stream_timeouts_for_provider(normal_provider) == (
        guard.STREAM_FIRST_EVENT_TIMEOUT_SECONDS,
        guard.STREAM_IDLE_TIMEOUT_SECONDS,
    )


def test_synthetic_chunk_is_valid_openai_sse_data():
    chunk = guard._synthetic_chunk("fallback-model", "完整答案").decode("utf-8")
    assert chunk.startswith("data: ")
    assert chunk.endswith("\n\n")
    body = json.loads(chunk[len("data: ") :].strip())
    assert body["object"] == "chat.completion.chunk"
    assert body["model"] == "fallback-model"
    assert body["choices"][0]["delta"]["content"] == "完整答案"


def test_abort_marker_is_private_and_can_be_transported_as_sse_delta():
    assert guard.STREAM_ABORT_MARKER == "[[QN_STREAM_ABORTED]]"
    chunk = guard._synthetic_chunk("model", guard.STREAM_ABORT_MARKER).decode("utf-8")
    body = json.loads(chunk[len("data: ") :].strip())
    assert body["choices"][0]["delta"]["content"] == guard.STREAM_ABORT_MARKER


def test_install_registers_streaming_middleware():
    app = FastAPI()
    before = len(app.user_middleware)
    cp = SimpleNamespace(app=app)
    guard.install(cp)
    assert len(app.user_middleware) == before + 1


def test_streaming_source_commits_only_after_real_text_and_blocks_partial_eof():
    source = Path(guard.__file__).read_text(encoding="utf-8")
    assert 'if route[2] == "chat"' in source
    assert "if not first_text_seen and delta:" in source
    assert "committed = True" in source
    assert "clean_finish_seen" in source
    assert "STREAM_ABORT_MARKER" in source
    assert "control_plane.dispatch_chat" not in source
    assert "runtime_routing_guard.dispatch_chat" in source
    assert 'allowed_protocols={"chat"}' in source
    assert "remaining = int(deadline - time.monotonic())" in source
    assert "if remaining >= 5:" in source
    assert '"text/event-stream"' in source
    assert '"X-Accel-Buffering": "no"' in source


def test_buyer_streaming_client_passes_generation_budget_to_control_plane():
    source = (REPO_ROOT / "src" / "Bot" / "ChromeNs" / "BuyerStreamingReplyPipeline.cs").read_text(encoding="utf-8")
    method = source.split("private static async Task<StreamResult> StreamOneAsync", 1)[1]
    assert '["timeout_seconds"] = BuyerStreamingReplyPipeline.TotalAiBudgetSeconds' in method


def test_streaming_waits_are_capped_by_remaining_total_budget():
    source = Path(guard.__file__).read_text(encoding="utf-8")
    assert "total_budget = min(requested_budget, _streaming_budget_cap(routes))" in source
    assert "if remaining <= 0:" in source
    assert "wait_deadline = min(" in source
    assert "wait_remaining = wait_deadline - time.monotonic()" in source
    assert "_stream_timeouts_for_provider(provider)" in source


def test_long_first_token_wait_emits_sse_heartbeats_for_reverse_proxies():
    source = Path(guard.__file__).read_text(encoding="utf-8")
    assert "first_text_deadline" in source
    assert "asyncio.create_task(iterator.__anext__())" in source
    assert "asyncio.wait(" in source
    assert 'yield b": ping\\n\\n"' in source
    assert '"X-Accel-Buffering": "no"' in source


def test_bootstrap_installs_streaming_guard_and_ci_packages_module():
    bootstrap = (ROOT / "bootstrap.py").read_text(encoding="utf-8")
    workflow = (REPO_ROOT / ".github" / "workflows" / "api-control-plane-ci.yml").read_text(encoding="utf-8")
    assert "import runtime_streaming_guard" in bootstrap
    assert "runtime_streaming_guard.install(control_plane)" in bootstrap
    assert "services/api-control-plane/runtime_streaming_guard.py" in workflow



def test_streaming_auth_failure_blocks_remaining_models_for_same_provider():
    source = Path(guard.__file__).read_text(encoding="utf-8")
    assert "blocked_provider_ids = set()" in source
    assert 'if provider.get("id") in blocked_provider_ids:' in source
    assert "if response.status_code in (401, 403):" in source
    assert 'blocked_provider_ids.add(provider["id"])' in source
    assert '"provider_authentication_failed" if response.status_code == 401' in source
    assert "Stop trying alternate URLs for this provider too." in source
