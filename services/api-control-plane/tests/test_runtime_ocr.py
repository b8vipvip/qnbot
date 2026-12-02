from __future__ import annotations

import asyncio
import io
from pathlib import Path
from types import SimpleNamespace

from PIL import Image
import pytest
from fastapi import HTTPException

import runtime_ocr


def test_runtime_ocr_admission_is_bounded_and_observable():
    assert runtime_ocr._MAX_QUEUED_REQUESTS == 8
    assert runtime_ocr._QUEUE_WAIT_TIMEOUT_SECONDS == 5.0
    assert runtime_ocr._queued_request_count() == 0



def _png_bytes() -> bytes:
    buffer = io.BytesIO()
    Image.new("RGB", (8, 8), "white").save(buffer, format="PNG")
    return buffer.getvalue()


def test_validate_image_rejects_non_image():
    with pytest.raises(ValueError, match="有效图片"):
        runtime_ocr._validate_image(b"not-an-image")


def test_run_ocr_returns_text_and_average_confidence(monkeypatch):
    class FakeEngine:
        def __call__(self, raw):
            assert raw.startswith(b"\x89PNG")
            return SimpleNamespace(txts=[" 第一行 ", "第二行"], scores=[0.8, 1.0])

    monkeypatch.setattr(runtime_ocr, "_get_engine", lambda: FakeEngine())
    result = runtime_ocr._run_ocr(_png_bytes())
    assert result["ok"] is True
    assert result["text"] == "第一行\n第二行"
    assert result["confidence"] == 0.9
    assert result["engine"] == "RapidOCR/ONNXRuntime"


def test_install_is_idempotent(monkeypatch):
    routes = []

    class FakeApp:
        def _route(self, method, path):
            def decorate(func):
                routes.append((method, path, func))
                return func
            return decorate

        def get(self, path):
            return self._route("GET", path)

        def put(self, path):
            return self._route("PUT", path)

        def post(self, path):
            return self._route("POST", path)

    fake = SimpleNamespace(
        app=FakeApp(),
        require_client=lambda: {"name": "test"},
        require_admin=lambda: "admin",
    )
    monkeypatch.setattr(runtime_ocr, "_INSTALLED", False)
    runtime_ocr.install(fake)
    runtime_ocr.install(fake)
    assert [(method, path) for method, path, _ in routes] == [
        ("GET", "/api/admin/ocr/settings"),
        ("GET", "/api/admin/ocr/tasks"),
        ("GET", "/api/admin/ocr/tasks/{task_id}"),
        ("PUT", "/api/admin/ocr/settings"),
        ("POST", "/api/admin/ocr/settings/reset"),
        ("POST", "/api/runtime/v1/ocr"),
    ]


def test_server_container_includes_runtime_and_prefetches_ocr_models():
    dockerfile = (Path(__file__).resolve().parents[1] / "Dockerfile").read_text(encoding="utf-8")
    copy_lines = [line for line in dockerfile.splitlines() if line.startswith("COPY ")]
    assert any("runtime_ocr.py" in line for line in copy_lines)
    assert "rapidocr download_models" in dockerfile
    assert "RapidOCR default models initialized" in dockerfile
    assert dockerfile.index("rapidocr download_models") < dockerfile.index("USER appuser")


def test_validate_image_rejects_oversized_pixel_dimensions_before_verify(monkeypatch):
    class OversizedImage:
        size = (5001, 5000)

        def __enter__(self):
            return self

        def __exit__(self, exc_type, exc, traceback):
            return False

        def verify(self):
            raise AssertionError("pixel guard must run before decoder verification")

    monkeypatch.setattr(runtime_ocr.Image, "open", lambda *_args, **_kwargs: OversizedImage())
    with pytest.raises(ValueError, match="2500 万像素"):
        runtime_ocr._validate_image(b"synthetic-image")

def test_ocr_admission_rejects_requests_when_bounded_queue_is_full(monkeypatch):
    monkeypatch.setattr(runtime_ocr, "_ACTIVE_REQUESTS", 1)
    monkeypatch.setattr(runtime_ocr, "_WAITING_REQUESTS", runtime_ocr._MAX_QUEUED_REQUESTS)

    async def run():
        with pytest.raises(HTTPException) as caught:
            await runtime_ocr._acquire_ocr_slot(1)
        assert caught.value.status_code == 429

    asyncio.run(run())
    assert runtime_ocr._WAITING_REQUESTS == runtime_ocr._MAX_QUEUED_REQUESTS


def test_ocr_admission_timeout_releases_waiting_counter(monkeypatch):
    monkeypatch.setattr(runtime_ocr, "_ACTIVE_REQUESTS", 1)
    monkeypatch.setattr(runtime_ocr, "_WAITING_REQUESTS", 0)
    monkeypatch.setattr(runtime_ocr, "_QUEUE_WAIT_TIMEOUT_SECONDS", 0.05)

    async def run():
        with pytest.raises(HTTPException) as caught:
            await runtime_ocr._acquire_ocr_slot(1)
        assert caught.value.status_code == 429
        assert "超时" in str(caught.value.detail)

    asyncio.run(run())
    assert runtime_ocr._WAITING_REQUESTS == 0


def test_ocr_admission_cancellation_releases_waiting_counter(monkeypatch):
    monkeypatch.setattr(runtime_ocr, "_ACTIVE_REQUESTS", 1)
    monkeypatch.setattr(runtime_ocr, "_WAITING_REQUESTS", 0)

    async def run():
        task = asyncio.create_task(runtime_ocr._acquire_ocr_slot(1))
        await asyncio.sleep(0.05)
        assert runtime_ocr._WAITING_REQUESTS == 1
        task.cancel()
        with pytest.raises(asyncio.CancelledError):
            await task
        assert runtime_ocr._WAITING_REQUESTS == 0

    asyncio.run(run())


def test_ocr_admission_hands_off_released_slot_to_waiter(monkeypatch):
    monkeypatch.setattr(runtime_ocr, "_ACTIVE_REQUESTS", 1)
    monkeypatch.setattr(runtime_ocr, "_WAITING_REQUESTS", 0)

    async def run():
        task = asyncio.create_task(runtime_ocr._acquire_ocr_slot(1))
        await asyncio.sleep(0.05)
        assert runtime_ocr._WAITING_REQUESTS == 1
        runtime_ocr._release_ocr_slot()
        await asyncio.wait_for(task, timeout=1)
        assert runtime_ocr._ACTIVE_REQUESTS == 1
        assert runtime_ocr._WAITING_REQUESTS == 0
        runtime_ocr._release_ocr_slot()

    asyncio.run(run())

def test_bounded_body_reader_accepts_exact_limit_without_buffering_request_body():
    class FakeRequest:
        async def stream(self):
            yield b"1234"
            yield b"5678"

    result = asyncio.run(runtime_ocr._read_bounded_body(FakeRequest(), 8))
    assert result == b"12345678"


def test_bounded_body_reader_stops_at_first_oversized_chunk():
    class FakeRequest:
        def __init__(self):
            self.consumed = 0

        async def stream(self):
            for chunk in (b"1234", b"5678", b"not-read"):
                self.consumed += 1
                yield chunk

    request = FakeRequest()

    async def run():
        with pytest.raises(HTTPException) as caught:
            await runtime_ocr._read_bounded_body(request, 6)
        assert caught.value.status_code == 413

    asyncio.run(run())
    assert request.consumed == 2
