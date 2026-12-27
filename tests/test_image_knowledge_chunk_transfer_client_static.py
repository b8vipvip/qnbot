from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_windows_image_sync_uses_binary_chunks_instead_of_base64_json_upload():
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    assert "UploadImageKnowledgeChunkedAsync" in sync
    assert "ImageKnowledgeChunkBytes = 1024 * 1024" in sync
    assert '"/api/runtime/v1/bot-web/image-knowledge/uploads"' in sync
    assert '"/chunk?offset="' in sync
    assert '"/complete"' in sync
    assert '"X-Chunk-SHA256"' in sync
    assert "application/octet-stream" in sync
    assert "payload[\"upserts\"] = metadataUpserts" in sync
    assert "ComputeImageChunkSha256(imageBytes)" in sync


def test_windows_image_sync_persists_upload_id_and_resumes_from_server_offset():
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    visual = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    assert "GetUploadSession(shopKey, seller, entityId)" in sync
    assert "SaveUploadSession(shopKey, seller, session)" in sync
    assert "ClearUploadSession(shopKey, seller, entityId)" in sync
    assert 'Value<long?>("next_offset")' in sync
    assert "while (nextOffset < imageBytes.Length)" in sync
    assert "VisualImageKnowledgeUploadSession" in visual
    assert "UploadId" in visual
    assert "VisualImageKnowledgeUploadSession GetUploadSession" in visual
    assert "VisualImageKnowledgeUploadSession(EntityId,ShopKey,Seller,UploadId" in visual
    session_init = sync.split("session = new VisualImageKnowledgeUploadSession", 1)[1].split("};", 1)[0]
    assert "ShopKey = shopKey" in session_init
    assert "ShopId = shopKey" not in session_init


def test_windows_image_transfer_validates_image_and_chunk_hashes_and_shop_scope():
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    assert "ComputeImageChunkSha256" in sync
    assert "imageSha" in sync
    assert "state.Shop.ShopId" in sync
    assert "X-Shop-Key" in sync
    assert "X-Chunk-SHA256" in sync
    assert "ImageKnowledgeForbiddenUntilUtc" in sync
    assert "分块传输收到HTTP 403" in sync


def test_windows_client_replays_completion_after_restart_and_keeps_metadata_sync():
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    assert 'statusJson["state"], "completed"' in sync
    assert '"/complete"' in sync
    assert "ApplyCloudSyncResponse(shopKey, seller" in sync
    assert "metadataUpserts.Add(item)" in sync
    assert "payload[\"upserts\"] = metadataUpserts" in sync
    assert "VisualImageKnowledgeService.ClearUploadSession" in sync


def test_windows_client_uses_resumable_range_download_for_cloud_blobs():
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    visual = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    assert 'payload["prefer_range_download"] = true' in sync
    assert "DownloadImageKnowledgeBlobRangeAsync" in sync
    assert "PrepareRangeDownloadedImagesAsync" in sync
    assert 'request.Headers.Range = new RangeHeaderValue(offset, end)' in sync
    assert "HttpStatusCode.PartialContent" in sync
    assert "contentRange.From != offset" in sync
    assert "X-Image-SHA256" in sync
    assert "ComputeImageChunkSha256(File.ReadAllBytes(tempPath))" in sync
    assert "GetRangeDownloadTempPath" in visual
    assert "CleanupStaleRangeDownloadTemps" in visual
    assert "DateTime.UtcNow.AddHours(-24)" in visual
    assert "CleanupStaleRangeDownloadTemps(" in sync
    assert "HasVerifiedLocalImage" in visual
    assert "reusableLocalEntityId" in sync
    assert "(string)conflict[\"local_id\"]" in sync
    assert "FileMode.Append" in sync
    assert "HttpStatusCode.RequestedRangeNotSatisfiable" in sync
    assert "restartedAfterInvalidOffset" in sync
    assert "X-Image-SHA256" in sync
    assert "GetRangeDownloadTempPath" in visual
    assert "stagedDownloadFiles" in sync


def test_image_chunk_upload_uses_canonical_shop_id_and_legacy_alias_with_conflict_validation():
    api = read("services/api-control-plane/image_knowledge_chunk_transfer.py")
    client = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    assert 'shop_id: str = Field(default="", max_length=64)' in api
    assert 'shop_key: str = Field(default="", max_length=64)' in api
    assert "shop_id 与旧版 shop_key 店铺身份不一致" in api
    assert "identity = shop_id or legacy_shop_id" in api
    assert 'if _request_shop_id(request) != data.shop_id:' in api
    assert 'metadata.pop("shop_id", None)' in api
    assert '["shop_id"] = shopKey' in client
    assert '["shop_key"] = shopKey' in client
