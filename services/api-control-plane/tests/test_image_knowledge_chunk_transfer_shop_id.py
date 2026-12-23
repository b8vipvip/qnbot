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
