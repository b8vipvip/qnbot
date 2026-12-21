from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_version_update_status_polling_is_adaptive_and_stops_off_page():
    script = read("services/api-control-plane/static/version-update.js")
    scheduler = script.split("function scheduleVersionUpdatePoll()", 1)[1].split(
        "const originalRefreshCurrent", 1
    )[0]
    assert "const delay=busy?5000:30000" in scheduler
    assert '["queued","running"].includes(String(update.state||""))' in scheduler
    assert "pkg.downloading&&!pkg.ready" in scheduler
    assert 'if(state.currentPage==="version-update")await loadVersionUpdate()' in scheduler
    assert "setTimeout" in scheduler


def test_runtime_access_log_records_response_size_type_and_route_template_only():
    middleware = read("services/api-control-plane/server_runtime_logs.py")
    block = middleware.split('@control_plane.app.middleware("http")', 1)[1].split(
        "except Exception as exc:", 1
    )[0]
    assert 'endpoint = request.scope.get("route")' in block
    assert 'getattr(endpoint, "path", None)' in block
    assert 'result.headers.get("content-length", "unknown")' in block
    assert 'result.headers.get("content-type", "unknown")' in block
    assert "response_bytes=%s content_type=%s" in block
    assert "request.url.query" not in block
    assert "request.body" not in block
    assert "Authorization" not in block
    assert "Cookie" not in block
