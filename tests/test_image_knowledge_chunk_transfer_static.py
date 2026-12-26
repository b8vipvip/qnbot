from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_chunk_transfer_routes_are_registered_and_schema_is_initialized():
    bootstrap = read("services/api-control-plane/bootstrap.py")
    module = read("services/api-control-plane/image_knowledge_chunk_transfer.py")
    assert "import image_knowledge_chunk_transfer" in bootstrap
    assert "image_knowledge_chunk_transfer.install(control_plane)" in bootstrap
    assert "image_knowledge_chunk_transfer.init_db()" in bootstrap
    assert "bot_web_image_upload_sessions" in module
    assert "bot_web_image_upload_chunks" in module
    assert "PRIMARY KEY(client_id,shop_key,upload_id,offset_bytes)" in module


def test_chunk_upload_enforces_shop_scope_hashes_bounds_and_idempotency():
    module = read("services/api-control-plane/image_knowledge_chunk_transfer.py")
    assert 'Depends(core._runtime_client)' in module
    assert "from bot_shop_authorization import request_shop_id" in module
    assert "return request_shop_id(request)" in module
    assert "image_api._require_image_shop_id_scope" in module
    assert "hashlib.sha256(payload).hexdigest()" in module
    assert "x_chunk_sha256.lower()" in module
    assert "offset % _CHUNK_BYTES != 0" in module
    assert "offset + len(payload) > total" in module
    assert 'if int(existing["chunk_bytes"]) == len(payload) and existing["chunk_sha256"] == digest:' in module
    assert "AND offset_bytes + chunk_bytes > ?" in module
    assert "ON DELETE CASCADE" in module


def test_upload_completion_requires_contiguous_chunks_and_full_sha_before_commit():
    module = read("services/api-control-plane/image_knowledge_chunk_transfer.py")
    assert 'if int(chunk["offset_bytes"]) != len(assembled):' in module
    assert 'if len(assembled) != int(row["total_bytes"]):' in module
    assert 'if hashlib.sha256(assembled).hexdigest() != row["image_sha256"]:' in module
    assert "image_api.runtime_image_knowledge_sync(data, request, client)" in module
    assert 'if row["state"] == "completed":' in module
    assert "result_json" in module


def test_range_download_supports_partial_and_suffix_ranges_with_shop_scope():
    module = read("services/api-control-plane/image_knowledge_chunk_transfer.py")
    assert '@router.get("/api/runtime/v1/bot-web/image-knowledge/{image_id}/blob")' in module
    assert 'alias="Range"' in module
    assert '"Accept-Ranges": "bytes"' in module
    assert '"Content-Range": f"bytes {start}-{end}/{size}"' in module
    assert 'status_code=206' in module
    assert 'status_code=416' in module
    assert 'image_api._safe_image_id(image_id)' in module


def test_chunk_sessions_are_expiring_and_cancellable_without_cross_shop_access():
    module = read("services/api-control-plane/image_knowledge_chunk_transfer.py")
    assert "_SESSION_TTL_SECONDS = 24 * 60 * 60" in module
    assert "expires_at<=?" in module
    assert "def cancel_upload(" in module
    assert "def _session(" in module
    assert "row[\"seller\"]" in module
    assert "def _shop(" in module


def test_range_download_negotiation_omits_base64_for_deltas_and_conflicts():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    assert "prefer_range_download: bool = False" in api
    assert 'getattr(data, "prefer_range_download", False)' in api
    assert 'and not getattr(data, "prefer_range_download", False)' in api
    assert "_image_row_payload(row, not known_image" in api


def test_chunk_upload_complete_acknowledges_its_own_blob_without_echoing_base64():
    module = read("services/api-control-plane/image_knowledge_chunk_transfer.py")
    complete = module.split("def complete_upload(", 1)[1].split(
        "@router.delete", 1
    )[0]
    assert 'known_images=[{"id": row["image_id"], "image_sha256": row["image_sha256"]}]' in complete
    assert "image_api.runtime_image_knowledge_sync(data, request, client)" in complete


def test_chunk_upload_scope_uses_explicit_shop_id_helper():
    module = read("services/api-control-plane/image_knowledge_chunk_transfer.py")
    assert "image_api._require_image_shop_id_scope(client_id, shop_key, seller, conn)" in module
