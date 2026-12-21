from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def test_resumable_image_transfer_protocol_documents_security_and_recovery_contract():
    doc = (ROOT / "docs/image-knowledge-chunk-transfer-protocol.md").read_text(encoding="utf-8")
    for required in (
        "client_id + shop_key + seller + image_id + sha256 + total_bytes",
        "Content-Range",
        "X-Chunk-SHA256",
        "base_revision",
        "Range: bytes=start-end",
        "ETag",
        "服务端重启后 session 和已确认 offset 恢复",
        "旧客户端仍可走 JSON/Base64",
        "ShopKey",
    ):
        assert required in doc


def test_chunk_transfer_protocol_requires_fail_closed_scope_validation():
    doc = (ROOT / "docs/image-knowledge-chunk-transfer-protocol.md").read_text(encoding="utf-8")
    assert "每次创建、查询、写入、完成、取消和下载请求都重新校验" in doc
    assert "不同 digest 创建新会话" in doc
    assert "不覆盖云端新版本" in doc
    assert "未协商前不得切换协议" in doc
