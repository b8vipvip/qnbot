"""Contract checks for canonical ShopId in image-knowledge JSON payloads.

These model-only tests do not touch production SQLite or authorization records.
"""
import importlib.util
import sys
import types
from pathlib import Path
from unittest.mock import patch

import pytest

ROOT = Path(__file__).resolve().parents[1]


def _load_models():
    core = types.ModuleType("bot_web_console")
    core._web_client = lambda: {"id": 1}
    core._runtime_client = lambda: {"id": 1}
    spec = importlib.util.spec_from_file_location(
        "image_knowledge_shopid_payload_under_test",
        ROOT / "bot_web_conversation_knowledge.py",
    )
    module = importlib.util.module_from_spec(spec)
    assert spec and spec.loader
    with patch.dict(sys.modules, {"bot_web_console": core, spec.name: module}):
        spec.loader.exec_module(module)
    return module


@pytest.mark.parametrize("model_name,extras", [
    ("ImageKnowledgeSaveInput", {
        "seller": "seller-a", "mime_type": "image/png",
        "image_sha256": "a" * 64, "image_base64": "a" * 16,
    }),
    ("ImageKnowledgeSyncInput", {"seller": "seller-a"}),
    ("ImageKnowledgeLegacyMigrationInput", {"seller": "seller-a"}),
])
def test_canonical_legacy_and_dual_payloads(model_name, extras):
    model = getattr(_load_models(), model_name)
    for fields in ({"shop_id": "shop-a"}, {"shop_key": "shop-a"},
                   {"shop_id": "shop-a", "shop_key": "shop-a"}):
        data = model(**extras, **fields)
        assert data.shop_id == "shop-a"
        assert data.shop_key == "shop-a"

    with pytest.raises(ValueError, match="shop_id 与旧版 shop_key"):
        model(**extras, shop_id="shop-a", shop_key="shop-b")

    with pytest.raises(ValueError, match="缺少 ShopId"):
        model(**extras)


def test_runtime_sync_accepts_canonical_only_and_rejects_cross_shop_header(monkeypatch):
    module = _load_models()
    from fastapi import HTTPException
    data = module.ImageKnowledgeSyncInput(shop_id="shop-a", seller="seller-a")
    monkeypatch.setattr(module, "_request_shop_id", lambda request: "shop-b")
    with pytest.raises(HTTPException) as caught:
        module.runtime_image_knowledge_sync(data, object(), {"id": 1})
    assert caught.value.status_code == 409
    assert "ShopId" in caught.value.detail


def test_image_knowledge_routes_use_normalized_canonical_shop_id_after_model_validation():
    source = (ROOT / "bot_web_conversation_knowledge.py").read_text(encoding="utf-8")
    assert "data.shop_key" not in source
    assert "data.shop_id" in source
    assert "header_shop_id = _request_shop_id(request)" in source
    assert "if header_shop_id != data.shop_id:" in source
    assert '"shop_id": data.shop_id, "shop_key": data.shop_id' in source
