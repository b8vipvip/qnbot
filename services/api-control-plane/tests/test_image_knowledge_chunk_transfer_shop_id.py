from __future__ import annotations

import importlib.util
import sys
import types
from pathlib import Path
from unittest.mock import patch

import pytest

ROOT = Path(__file__).resolve().parents[1]


def load_module():
    core = types.ModuleType("bot_web_console")
    core._runtime_client = lambda request=None: {"id": 1}
    image_api = types.ModuleType("bot_web_conversation_knowledge")
    spec = importlib.util.spec_from_file_location(
        "image_knowledge_chunk_transfer_shop_id_under_test",
        ROOT / "image_knowledge_chunk_transfer.py",
    )
    module = importlib.util.module_from_spec(spec)
    assert spec and spec.loader
    with patch.dict(sys.modules, {
        "bot_web_console": core,
        "bot_web_conversation_knowledge": image_api,
        spec.name: module,
    }):
        spec.loader.exec_module(module)
    return module


def valid_payload(**overrides):
    payload = {
        "seller": "seller-a",
        "image_id": "image-a",
        "image_sha256": "a" * 64,
        "total_bytes": 10,
        "mime_type": "image/png",
    }
    payload.update(overrides)
    return payload


def test_create_upload_accepts_canonical_shop_id():
    model = load_module().CreateUploadInput(**valid_payload(shop_id="shop-a"))
    assert model.shop_id == "shop-a"
    assert model.shop_key == "shop-a"


def test_create_upload_accepts_legacy_shop_key_alias():
    model = load_module().CreateUploadInput(**valid_payload(shop_key="shop-a"))
    assert model.shop_id == "shop-a"
    assert model.shop_key == "shop-a"


def test_create_upload_rejects_conflicting_shop_identity_aliases():
    with pytest.raises(ValueError, match="shop_id 与旧版 shop_key 店铺身份不一致"):
        load_module().CreateUploadInput(**valid_payload(shop_id="shop-a", shop_key="shop-b"))


def test_create_upload_requires_shop_identity():
    with pytest.raises(ValueError, match="缺少 ShopId"):
        load_module().CreateUploadInput(**valid_payload())


def configure_range_download(monkeypatch, payload=b"abcdefghij"):
    import hashlib
    from types import SimpleNamespace

    module = load_module()
    row = {
        "mime_type": "image/png",
        "image_sha256": hashlib.sha256(payload).hexdigest(),
        "image_bytes": payload,
    }

    class Cursor:
        def fetchone(self):
            return row

    class Connection:
        def __enter__(self):
            return self

        def __exit__(self, exc_type, exc, tb):
            return False

        def execute(self, sql, params=()):
            if sql.strip().startswith("SELECT mime_type,image_sha256,image_bytes"):
                assert params == (1, "shop-a", "seller-a", "image-a")
                return Cursor()
            return Cursor()

    module.core._cp = SimpleNamespace(db=lambda: Connection())
    module._request_shop_id = lambda request: "shop-a"
    scoped = []
    def require_shop(client_id, shop_id, seller, conn):
        scoped.append((client_id, shop_id, seller))
        return seller
    module._shop = require_shop
    module.image_api._safe_image_id = lambda image_id: image_id
    return module, payload, scoped


def test_range_download_returns_full_and_partial_bytes_with_shop_scope(monkeypatch):
    module, payload, scoped = configure_range_download(monkeypatch)
    request = object()

    full = module.download_image_range(
        "image-a", request, "seller-a", client={"id": 1}
    )
    first = module.download_image_range(
        "image-a", request, "seller-a", range_header="bytes=2-5", client={"id": 1}
    )
    suffix = module.download_image_range(
        "image-a", request, "seller-a", range_header="bytes=-3", client={"id": 1}
    )
    clipped = module.download_image_range(
        "image-a", request, "seller-a", range_header="bytes=8-999", client={"id": 1}
    )

    assert full.status_code == 200
    assert full.body == payload
    assert full.headers["accept-ranges"] == "bytes"
    assert full.headers["x-image-sha256"]
    assert first.status_code == 206
    assert first.body == b"cdef"
    assert first.headers["content-range"] == "bytes 2-5/10"
    assert suffix.status_code == 206
    assert suffix.body == b"hij"
    assert suffix.headers["content-range"] == "bytes 7-9/10"
    assert clipped.status_code == 206
    assert clipped.body == b"ij"
    assert clipped.headers["content-range"] == "bytes 8-9/10"
    assert scoped == [(1, "shop-a", "seller-a")] * 4


@pytest.mark.parametrize("range_header", [
    "items=0-2",
    "bytes=",
    "bytes=-0",
    "bytes=10-10",
    "bytes=5-2",
    "bytes=0-1,4-5",
])
def test_range_download_rejects_invalid_and_unsatisfiable_ranges(monkeypatch, range_header):
    module, _, scoped = configure_range_download(monkeypatch)
    with pytest.raises(module.HTTPException) as caught:
        module.download_image_range(
            "image-a", object(), "seller-a", range_header=range_header, client={"id": 1}
        )
    assert caught.value.status_code == 416
    assert caught.value.headers["Content-Range"] == "bytes */10"
    assert scoped == [(1, "shop-a", "seller-a")]


def test_range_download_retries_are_deterministic_and_shop_scope_is_enforced(monkeypatch):
    module, _, scoped = configure_range_download(monkeypatch)
    request = object()
    first = module.download_image_range(
        "image-a", request, "seller-a", range_header="bytes=1-4", client={"id": 1}
    )
    retry = module.download_image_range(
        "image-a", request, "seller-a", range_header="bytes=1-4", client={"id": 1}
    )
    assert (first.status_code, first.body, first.headers["content-range"]) == (
        retry.status_code, retry.body, retry.headers["content-range"]
    )
    assert scoped == [(1, "shop-a", "seller-a")] * 2

    def deny_other_shop(client_id, shop_id, seller, conn):
        raise module.HTTPException(status_code=403, detail="shop scope mismatch")
    module._shop = deny_other_shop
    with pytest.raises(module.HTTPException) as caught:
        module.download_image_range(
            "image-a", request, "seller-a", range_header="bytes=1-4", client={"id": 1}
        )
    assert caught.value.status_code == 403
