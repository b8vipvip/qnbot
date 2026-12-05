from __future__ import annotations

import importlib.util
import sys
import types
from pathlib import Path
from unittest.mock import patch

import pytest
from fastapi import HTTPException

ROOT = Path(__file__).resolve().parents[1]
core = types.ModuleType("bot_web_console")
core._web_client = lambda request=None: {"id": 1}
core._runtime_client = lambda request=None: {"id": 1}
spec = importlib.util.spec_from_file_location(
    "bot_web_conversation_knowledge_validation_under_test",
    ROOT / "bot_web_conversation_knowledge.py",
)
module = importlib.util.module_from_spec(spec)
assert spec and spec.loader
with patch.dict(sys.modules, {"bot_web_console": core, spec.name: module}):
    spec.loader.exec_module(module)


@pytest.mark.parametrize(
    "value",
    [
        "排除：会员",
        "不包含:账号中心",
        "exclude:account",
        "# 只有说明，没有正向规则",
        "必须包含：12345678",
        "音乐VIP||年卡",
        "音乐VIP|A",
    ],
)
def test_image_hit_info_rejects_exclusions_and_incomplete_and_rules(value):
    with pytest.raises(HTTPException) as caught:
        module._validate_image_hit_info(value)
    assert caught.value.status_code == 400


@pytest.mark.parametrize(
    "value",
    [
        "",
        "会员",
        "必须包含：账号中心",
        "任一命中：会员状态|超级VIP",
        "required: account center",
        "# comment\n音乐VIP|年卡|158元\n音乐VIP|双端会员|扫码支付",
    ],
)
def test_image_hit_info_accepts_or_of_and_rule_lines(value):
    module._validate_image_hit_info(value)

@pytest.mark.parametrize(
    "value",
    ["../escape", r"..\\escape", "C:\\temp", "folder/name", "id:name", "id.with.dot", "id space"],
)
def test_image_knowledge_ids_reject_path_separators_and_special_characters(value):
    with pytest.raises(HTTPException) as caught:
        module._safe_image_id(value)
    assert caught.value.status_code == 400


def test_image_knowledge_ids_allow_stable_tokens_and_empty_create_ids():
    assert module._safe_image_id("image-knowledge_123") == "image-knowledge_123"
    assert module._safe_image_id("", allow_empty=True) == ""

def test_image_sync_payload_preflight_rejects_non_string_image_data():
    with pytest.raises(HTTPException) as caught:
        module._validate_image_sync_payload_size([{"image_base64": ["not", "base64"]}])
    assert caught.value.status_code == 400


def test_image_sync_payload_preflight_caps_aggregate_base64_before_decoding(monkeypatch):
    monkeypatch.setattr(module, "_MAX_IMAGE_SYNC_BASE64_CHARS", 12)
    monkeypatch.setattr(module, "_MAX_IMAGE_SYNC_RAW_BYTES", 100)
    # Exactly 12 encoded characters, but only 7 decoded bytes (1 + 6).
    assert module._validate_image_sync_payload_size([
        {"image_base64": "YQ=="}, {"image_base64": "YmJiYmJi"}
    ]) == 7
    with pytest.raises(HTTPException) as caught:
        module._validate_image_sync_payload_size([
            {"image_base64": "YWFhYWFh"}, {"image_base64": "YmJiYmJi"}
        ])
    assert caught.value.status_code == 413
    assert "Base64" in caught.value.detail

def test_image_knowledge_json_uploads_are_incrementally_bounded_before_model_parsing():
    class FakeRequest:
        def __init__(self, chunks):
            self.chunks = chunks
            self.consumed = 0

        async def stream(self):
            for chunk in self.chunks:
                self.consumed += 1
                yield chunk

    async def run_exact_limit():
        request = FakeRequest([b'{"shop_key":"shop-a",', b'"seller":"seller-a"}'])
        parsed = await module._parse_bounded_json_body(
            request, module.ImageKnowledgeLegacyMigrationInput, 64
        )
        assert parsed.shop_key == "shop-a"
        assert request.consumed == 2

    async def run_oversized():
        request = FakeRequest([b"x" * 8, b"y" * 8, b"not-read"])
        with pytest.raises(HTTPException) as caught:
            await module._parse_bounded_json_body(
                request, module.ImageKnowledgeLegacyMigrationInput, 12
            )
        assert caught.value.status_code == 413
        assert request.consumed == 2

    import asyncio
    asyncio.run(run_exact_limit())
    asyncio.run(run_oversized())

def test_image_sync_preflight_caps_decoded_bytes_not_only_base64_characters(monkeypatch):
    monkeypatch.setattr(module, "_MAX_IMAGE_SYNC_BASE64_CHARS", 100)
    monkeypatch.setattr(module, "_MAX_IMAGE_SYNC_RAW_BYTES", 8)
    assert module._validate_image_sync_payload_size([{"image_base64": "a" * 8}]) == 6
    with pytest.raises(HTTPException) as caught:
        module._validate_image_sync_payload_size([{"image_base64": "a" * 12}])
    assert caught.value.status_code == 413
