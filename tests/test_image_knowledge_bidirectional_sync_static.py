from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_windows_image_knowledge_has_per_shop_delta_state_and_conflict_safe_apply():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    assert "SyncDirty" in service
    assert "CloudRevision" in service
    assert "VisualImageKnowledgeSyncTombstone" in service
    assert "VisualImageKnowledgeSyncState" in service
    assert "BuildCloudSyncRequest" in service
    assert "ApplyCloudSyncResponse" in service
    assert "response[\"shop_key\"]" in service
    assert "TryDeleteManagedImage" in service
    assert "since_revision" in service
    assert "base_revision" in service
    assert "pendingImageBytes" in service
    assert ".OrderBy(x => x.Item1)" in service
    assert '.ThenBy(x => Clean((string)x.Item4["local_id"], 80).Length > 0 ? 0 : 1)' in service
    assert "SyncImageKnowledgeAsync" in sync
    assert '"/api/runtime/v1/bot-web/image-knowledge/sync"' in sync
    assert '"X-Shop-Key"' in sync
    assert "state.Shop.ShopKey" in sync


def test_cloud_image_knowledge_is_bound_to_client_shop_and_uses_revisioned_tombstones():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    binding = read("services/api-control-plane/bot_client_shop_binding.py")
    assert "shop_key TEXT NOT NULL DEFAULT ''" in api
    assert "seller TEXT NOT NULL DEFAULT ''" in api
    assert "bot_web_image_knowledge_sync_state" in api
    assert "bot_web_image_knowledge_tombstones" in api
    assert "UNIQUE(client_id,shop_key,image_sha256)" in api
    assert "legacy_unbound_count" in api
    assert "quarantined" in api
    assert '@router.post("/api/bot-web/image-knowledge/migrate-legacy")' in api
    assert "data.confirmed" in api
    assert "_require_image_shop_scope" in api
    assert "shop_scope_mismatch" in api
    save = api.split("def web_image_knowledge_save", 1)[1].split("@router.", 1)[0]
    assert "SELECT revision FROM bot_web_image_knowledge_tombstones" in save
    assert "int(tombstone[\"revision\"] or 0) if tombstone else 0" in save
    assert "test_web_image_save_cannot_resurrect_a_tombstone_with_an_old_base_revision" in read("tests/test_bot_web_conversation_api.py")
    assert "seller_scope_mismatch" in api
    assert '@router.post("/api/runtime/v1/bot-web/image-knowledge/sync")' in api
    assert "base_revision" in api
    assert "conflicts" in api
    assert "revision" in api
    assert "upserts: List[Dict[str, Any]] = Field(default_factory=list, max_length=5)" in api
    scoped_cleanup = binding.split("TOKEN_SCOPED_STATE_TABLES", 1)[1].split(")", 1)[0]
    assert "bot_web_image_knowledge" not in scoped_cleanup
    assert "bot_web_image_knowledge_tombstones" not in scoped_cleanup
    assert "bot_web_image_knowledge_sync_state" not in scoped_cleanup
    # The records and cursors remain partitioned by ShopKey, so token rebinds
    # hide the old shop rather than destroying its image knowledge.


def test_web_image_knowledge_uses_the_same_shop_scoped_cloud_records_as_windows_sync():
    script = read("services/api-control-plane/static/bot-web-v2.js")
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    assert "imageKnowledgeScope()" in script
    assert "shop_key" in script
    assert "base_revision" in script
    assert "imageKnowledgeScopeQuery()" in script
    assert "migrateLegacyImageKnowledgeBtn" in script
    assert "shop_key: str = Query" in api
    assert "seller: str = Query" in api
    assert "def web_image_knowledge_list(" in api
    assert "def web_image_knowledge_save(" in api
    assert "async def web_image_knowledge_save_http(" in api
    assert "async def runtime_image_knowledge_sync_http(" in api
    assert "_parse_bounded_json_body(" in api
    assert "request, ImageKnowledgeSaveInput, _MAX_IMAGE_KNOWLEDGE_JSON_BODY_BYTES" in api
    assert "request, ImageKnowledgeSyncInput, _MAX_IMAGE_KNOWLEDGE_JSON_BODY_BYTES" in api
    assert "def web_image_knowledge_delete(" in api


def test_original_buyer_images_are_captured_from_shop_cache_sent_and_rendered_in_bot_web():
    turns = read("src/Bot/ChromeNs/ConversationContextStore.cs")
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    console = read("services/api-control-plane/bot_web_console.py")
    conversation = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    script = read("services/api-control-plane/static/bot-web-v2.js")
    assert "public bool HasImage" in turns
    assert "TryGetCompletedCachedImagePath" in cache
    assert "MessageKeyMatches(messageKey, x.MessageKey)" in cache
    assert 'requestedMessageKey.EndsWith("|" + cachedMessageKey' in cache
    assert "AttachmentBytes" in sync
    assert '["data_base64"]' in sync
    assert '["attachment"]' in sync
    assert "attachment_bytes BLOB" in console
    assert "_decode_message_attachment" in console
    decoder = console.split("def _decode_message_attachment", 1)[1].split("def _save_message", 1)[0]
    assert "raise HTTPException(status_code=409" in decoder
    assert "raise HTTPException(status_code=422" in decoder
    assert "bot_web_conversation_message_attachment" in console
    assert "attachment_bytes" not in conversation.split("def web_conversation_messages", 1)[1].split(
        "def web_mark_conversation_read", 1
    )[0]
    assert "loadMessageAttachments" in script
    assert "importImageKnowledgeFromMessage" in script
    assert "/attachment?" in script
    assert "new File([bytes]" in script



def test_web_mirror_includes_empty_caption_images_and_replays_full_retained_history():
    turns = read("src/Bot/ChromeNs/ConversationContextStore.cs")
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    mirror = turns.split("public static List<ConversationMirrorSnapshot> GetMirrorConversationSnapshots", 1)[1]
    assert "maxTurns <= 0 ? int.MaxValue" in mirror
    assert "|| t.HasImage" in mirror
    assert "LastFullConversationMirrorScanUtc" in sync
    assert "fullMirrorScan ? 0 : 100" in sync
    assert "TimeSpan.FromMinutes(1)" in sync
    assert "if (fullMirrorScan)" in sync


def test_message_attachment_storage_is_cleared_on_withdrawal_and_never_returned_inline():
    console = read("services/api-control-plane/bot_web_console.py")
    snapshot = console.split("def bot_web_snapshot", 1)[1].split("@router.get", 1)[0]
    save = console.split("def _save_message", 1)[1].split("def _apply_command_results", 1)[0]
    assert "attachment_bytes" not in snapshot
    assert "CASE WHEN excluded.withdrawn=1 THEN NULL" in save
    assert "attachment_bytes=COALESCE" not in save
    assert "image_base64" in console



def test_sync_preserves_local_edits_and_deletes_that_race_with_cloud_responses():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    upsert = service.split("private static void ApplyCloudUpsert", 1)[1].split(
        "private static void ApplyCloudDelete", 1
    )[0]
    delete = service.split("private static void ApplyCloudDelete", 1)[1].split(
        "private static VisualImageKnowledgeSyncState SelectSyncState", 1
    )[0]
    assert "local.SyncDirty" in upsert
    assert "local.UpdatedAtTicks > cloudUpdatedAt || localContentChanged" in upsert
    assert "localDelete != null && localDelete.SyncDirty" in upsert
    assert "localDelete.DeletedAtTicks > cloudUpdatedAt" not in upsert
    assert "Save(shop.ShopKey, seller, entry, temp)" in upsert
    assert upsert.index("lock (Sync)") < upsert.index("Save(shop.ShopKey, seller, entry, temp)")
    assert "set Enabled=?,SyncDirty=0,CloudRevision=?" in upsert
    assert "cloudEnabled ? 1 : 0" in upsert
    assert "IsStaleCloudImageRevision(old.CloudRevision, revision)" in delete
    assert "MaxCloudImageRevision(old.CloudRevision, revision)" in delete
    assert "old.UpdatedAtTicks > deletedAt" not in delete
    assert "localDelete != null && localDelete.SyncDirty" in delete
    assert "localDelete.DeletedAtTicks > deletedAt" not in delete
    assert "CloudRevision=?" in delete


def test_image_knowledge_scope_check_and_revision_mutation_share_sqlite_transaction():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    assert "def _require_image_shop_scope(client_id: int, shop_key: str, seller: str, conn=None)" in api
    assert "return _require_image_shop_scope(client_id, shop_key, seller, owned)" in api
    for name in (
        "web_image_knowledge_save",
        "web_image_knowledge_delete",
        "web_image_knowledge_migrate_legacy",
        "runtime_image_knowledge_sync",
    ):
        body = api.split("def " + name, 1)[1].split("@router.", 1)[0]
        assert 'conn.execute("BEGIN IMMEDIATE")' in body
        assert "_require_image_shop_scope(" in body and ", conn)" in body
    listing = api.split("def web_image_knowledge_list", 1)[1].split("@router.", 1)[0]
    image = api.split("def web_image_knowledge_image", 1)[1].split("@router.", 1)[0]
    assert 'conn.execute("BEGIN")' in listing and "_require_image_shop_scope" in listing
    assert 'conn.execute("BEGIN")' in image and "_require_image_shop_scope" in image


def test_cloud_image_sync_streams_event_metadata_before_loading_page_blobs():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    sync = api.split("def runtime_image_knowledge_sync", 1)[1].split(
        "@router.", 1
    )[0]
    assert "SELECT revision,'upsert' AS kind,id FROM bot_web_image_knowledge" in sync
    assert "UNION ALL" in sync
    assert "for event in events:" in sync
    assert "length(image_bytes) AS image_size" in sync
    assert "SELECT * FROM bot_web_image_knowledge" in sync
    assert "event_rows" not in sync and "delete_rows" not in sync
    assert "events = conn.execute" in sync
    assert "idx_bot_web_image_knowledge_scope_revision" in api
    integration = read("tests/test_bot_web_conversation_api.py")
    assert "test_runtime_image_sync_streams_revision_events_and_returns_bounded_blob_pages" in integration


def test_out_of_order_image_events_never_lower_cloud_revision_or_resurrect_deletes():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    upsert = service.split("private static void ApplyCloudUpsert", 1)[1].split(
        "private static void ApplyCloudDelete", 1
    )[0]
    delete = service.split("private static void ApplyCloudDelete", 1)[1].split(
        "internal static long MaxCloudImageRevision", 1
    )[0]
    reconcile = service.split("private static bool ReconcileDeletedImageByHash", 1)[1].split(
        "private static void RekeyLocalDuplicateForCloudUpsert", 1
    )[0]
    assert "internal static long MaxCloudImageRevision" in service
    assert "internal static bool IsStaleCloudImageRevision" in service
    assert "IsStaleCloudImageRevision(local.CloudRevision, revision)" in upsert
    assert "IsStaleCloudImageRevision(localDelete.CloudRevision, revision)" in upsert
    assert "MaxCloudImageRevision(local.CloudRevision, revision)" in upsert
    assert "MaxCloudImageRevision(localDelete.CloudRevision, revision)" in upsert
    assert "IsStaleCloudImageRevision(old.CloudRevision, revision)" in delete
    assert "IsStaleCloudImageRevision(localDelete.CloudRevision, revision)" in delete
    assert "MaxCloudImageRevision(old.CloudRevision, revision)" in delete
    assert "MaxCloudImageRevision(localDelete.CloudRevision, revision)" in delete
    assert "tombstones.Any(x => IsStaleCloudImageRevision(x.CloudRevision, revision))" in reconcile
    assert "MaxCloudImageRevision(canonicalTombstone.CloudRevision, revision)" in reconcile
    assert "MaxCloudImageRevision(latest.CloudRevision, revision)" in reconcile
    assert "MaxCloudImageRevision(local.CloudRevision, revision)" in service.split(
        "private static void RekeyLocalDuplicateForCloudUpsert", 1
    )[1].split("private static void ApplyCloudUpsert", 1)[0]


def test_cloud_cursor_rollback_triggers_full_shop_reconciliation():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    assert "initial_revision" in api
    assert "def _current_image_revision(conn, client_id: int, shop_key: str)" in api
    assert "legacy_events" in api
    assert "revision = _current_image_revision(conn, client_id, shop_key) + 1" in api
    assert "since_revision > initial_revision" in api
    assert '"reset_cursor": True' in api
    assert 'response.Value<bool?>("reset_cursor") == true' in service
    assert "set SyncDirty=1,CloudRevision=0 where ShopKey=? and Seller=? and IdentityRetiredOnly=0" in service
    assert "LastCloudRevision,UpdatedAtTicks) values(?,?,0,?)" in service


def test_image_knowledge_sync_is_not_blocked_by_message_mirror_failures():
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    once = sync.split("private static async Task SyncOnceAsync", 1)[1].split(
        "private static async Task SyncImageKnowledgeAsync", 1
    )[0]
    assert "本店 Bot Web消息镜像同步失败；图片知识同步仍将独立执行" in once
    assert once.index("catch (Exception ex)") < once.index("await SyncImageKnowledgeAsync")
    assert "await SyncImageKnowledgeAsync(state, serverUrl, token)" in once


def test_generic_file_ids_are_not_misclassified_as_original_buyer_images():
    safety = read("src/Bot/ChromeNs/IncomingMessageSafety.cs")
    turns = read("src/Bot/ChromeNs/ConversationContextStore.cs")
    helper = turns.split("private static bool IsImageMessage", 1)[1].split(
        "private static string[] GetNativeMessageAliases", 1
    )[0]
    assert "internal static bool IsImageMessage(QNChatMessage message, string messageText)" in safety
    assert "IncomingMessageSafety.IsImageMessage(message, messageText)" in helper
    assert "VisionImageResolver.ExtractUrl(message)" not in helper
    assert "original.header.summary" in safety
    assert "original.header.title" in safety



def test_plain_text_image_mentions_are_not_treated_as_media_attachments():
    safety = read("src/Bot/ChromeNs/IncomingMessageSafety.cs")
    detect = safety.split("private static string DetectUnsupportedType", 1)[1].split(
        "private static bool IsExplicitImagePlaceholder", 1
    )[0]
    placeholder = safety.split("private static bool IsExplicitImagePlaceholder", 1)[1].split(
        "private static string DetectUnsupportedType", 1
    )[0]
    assert "ContainsMarker(imageMetadata, \"图片\", \"image\", \"photo\")" in detect
    assert "IsExplicitImagePlaceholder(messageText)" in detect
    assert "IsExplicitImagePlaceholder(message.summary)" in detect
    assert "ContainsMarker(combined, \"图片\", \"image\", \"photo\")" not in detect
    assert 'value == "[图片]"' in placeholder
    assert 'value == "图片消息"' in placeholder
    assert 'value == "图片"' not in placeholder
    assert 'value == "image"' not in placeholder



def test_windows_sqlite_enforces_shopkey_image_knowledge_id_and_hash_boundaries():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    save = service.split("public static VisualImageKnowledgeEntry Save", 1)[1].split(
        "public static bool Delete", 1
    )[0]
    assert 'Select("where EntityId = ? limit 1", entry.EntityId)' in save
    assert "globalId.ShopKey" in save
    assert "图片知识ID已属于其他ShopKey" in save
    assert 'where ShopKey = ? and ImageSha256 = ? and EntityId <> ? limit 1' in save
    assert "当前ShopKey已存在这张图片" in save
    final_write = save.split("            try\n            {", 1)[1].split("            catch", 1)[0]
    assert "currentGlobalId" in final_write
    assert "currentDuplicate" in final_write
    assert final_write.index("currentDuplicate") < final_write.index("RunInTransaction")
    assert "conn.InsertOrReplace(entry)" in final_write


def test_captioned_buyer_images_keep_their_question_and_offer_import_action():
    safety = read("src/Bot/ChromeNs/IncomingMessageSafety.cs")
    display = safety.split("public static string GetDisplayText", 1)[1].split(
        "public static bool IsMediaPlaceholder", 1
    )[0]
    preserve = safety.split("private static string PreserveImageCaption", 1)[1].split(
        "public static bool IsMediaPlaceholder", 1
    )[0]
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    menu = mirror.split("private ContextMenu BuildMessageMirrorBuyerContextMenu", 1)[1].split(
        "private async Task AddBuyerDirectAnswerFromMirror", 1
    )[0]
    assert "PreserveImageCaption(messageText)" in display
    assert 'caption + " [图片]"' in preserve
    assert "turn.HasImage" in menu
    assert 'Header = "导入图片知识"' in menu


def test_web_mirror_only_treats_real_image_flags_or_exact_media_placeholders_as_attachments():
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    capture = sync.split("var normalizedPlaceholder =", 1)[1].split("if (turn.Withdrawn", 1)[0]
    assert "var isImage = turn.HasImage" in capture
    assert 'string.Equals(normalizedPlaceholder, "[图片]"' in capture
    assert 'string.Equals(normalizedPlaceholder, "图片消息"' in capture
    assert 'string.Equals(normalizedPlaceholder, "[image]"' in capture
    assert 'text.IndexOf("[图片]"' not in capture
    assert 'text.IndexOf("图片消息"' not in capture


def test_windows_buyer_image_import_menu_does_not_match_image_mentions_in_plain_text():
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    menu = mirror.split("private ContextMenu BuildMessageMirrorBuyerContextMenu", 1)[1].split(
        "private async Task AddBuyerDirectAnswerFromMirror", 1
    )[0]
    assert "turn.HasImage" in menu
    assert 'string.Equals(normalizedQuestion, "[图片]"' in menu
    assert 'string.Equals(normalizedQuestion, "图片消息"' in menu
    assert 'question.IndexOf("[图片]"' not in menu
    assert 'question.IndexOf("图片消息"' not in menu


def test_missing_image_queue_head_cannot_starve_later_valid_records():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    request = service.split("public static JObject BuildCloudSyncRequest", 1)[1].split("public static void ApplyCloudSyncResponse", 1)[0]
    assert "order by UpdatedAtTicks asc, EntityId asc" in request
    assert "order by UpdatedAtTicks asc limit 50" not in request
    assert "if (upserts.Count >= 5 || pendingImageBytes >= 8L * 1024L * 1024L) break;" in request
    assert "pendingImageBytes + bytes.Length > 8L * 1024L * 1024L" in request
    assert request.index("if (upserts.Count >= 5") < request.index("File.ReadAllBytes")


def test_duplicate_image_conflict_rekeys_atomically_without_deleting_local_file():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    helper = read("src/BotLib/Db/Sqlite/SQLiteHelper.cs")
    apply = service.split("public static void ApplyCloudSyncResponse", 1)[1].split(
        "private static void RekeyLocalDuplicateForCloudUpsert", 1
    )[0]
    rekey = service.split("private static void RekeyLocalDuplicateForCloudUpsert", 1)[1].split(
        "private static void ApplyCloudUpsert", 1
    )[0]
    upsert = service.split("private static void ApplyCloudUpsert", 1)[1].split(
        "private static void ApplyCloudDelete", 1
    )[0]
    assert "RemoveLocalDuplicate" not in service
    assert "ApplyCloudUpsert(shop, seller, data, duplicateLocalId)" in apply
    assert "RekeyLocalDuplicateForCloudUpsert(" in upsert
    assert upsert.index("ComputeSha256(bytes)") < upsert.index("RekeyLocalDuplicateForCloudUpsert(")
    assert upsert.index("VisionImageResolver.DetectMime(bytes)") < upsert.index("RekeyLocalDuplicateForCloudUpsert(")
    assert "DbHelper.Db.RunInTransaction" in rekey
    assert "update VisualImageKnowledgeEntry set EntityId=?,CloudRevision=?" in rekey
    assert "delete from VisualImageKnowledgeSyncTombstone" in rekey
    assert '"update VisualImageKnowledgeEntry set EntityId=?,CloudRevision=?' in rekey
    assert "TryDeleteManagedImage" not in rekey
    assert "public void RunInTransaction(Action<SQLiteConnection> action)" in helper
    assert "conn.RunInTransaction(() => action(conn))" in helper
    assert "conn.Execute(" in rekey


def test_image_delete_tombstone_is_atomic_and_survives_duplicate_id_cloud_restore():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    delete = service.split("public static bool Delete", 1)[1].split("public static JObject BuildCloudSyncRequest", 1)[0]
    reconcile = service.split("private static bool ReconcileDeletedImageByHash", 1)[1].split(
        "private static void RekeyLocalDuplicateForCloudUpsert", 1
    )[0]
    tombstone = service.split("internal sealed class VisualImageKnowledgeSyncTombstone", 1)[1].split(
        "internal sealed class VisualImageKnowledgeSyncState", 1
    )[0]
    assert "ImageSha256" in tombstone
    assert "DbHelper.Db.RunInTransaction(conn =>" in delete
    assert "item.ImageSha256" in delete
    assert "delete from VisualImageKnowledgeEntry" in delete
    assert "where ShopKey=? and Seller=? and ImageSha256=?" in reconcile
    assert "pendingTombstones = tombstones.Where(x => x.SyncDirty).ToList()" in reconcile
    assert "if (pendingTombstones.Count == 0)" in reconcile
    assert "set EntityId=?,SyncDirty=1,CloudRevision=?,ImageSha256=?" in reconcile
    assert "delete from VisualImageKnowledgeEntry" in reconcile
    assert "ReconcileDeletedImageByHash(shop, seller, id, sha, revision)" in service
    assert "add column ImageSha256 text not null default ''" in service


def test_image_save_and_remote_delete_commit_row_and_tombstone_as_single_sqlite_transactions():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    save = service.split("public static VisualImageKnowledgeEntry Save", 1)[1].split(
        "public static bool Delete", 1
    )[0]
    delete = service.split("public static bool Delete", 1)[1].split(
        "public static JObject BuildCloudSyncRequest", 1
    )[0]
    remote_delete = service.split("private static void ApplyCloudDelete", 1)[1].split(
        "private static VisualImageKnowledgeSyncState SelectSyncState", 1
    )[0]
    assert "DbHelper.Db.RunInTransaction(conn =>" in save
    assert "conn.InsertOrReplace(entry)" in save
    assert "delete from VisualImageKnowledgeSyncTombstone" in save
    assert "DbHelper.Db.RunInTransaction(conn =>" in delete
    assert "insert or replace into VisualImageKnowledgeSyncTombstone" in delete
    assert "delete from VisualImageKnowledgeEntry" in delete
    assert "DbHelper.Db.RunInTransaction(conn =>" in remote_delete
    assert "ImageSha256" in remote_delete
    assert "TryDeleteManagedImageIfUnreferenced(old.ImagePath, GetImageDirectory(shop), shop.ShopKey)" in remote_delete


def test_reusing_deleted_image_id_carries_tombstone_revision_into_explicit_restore():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    save = service.split("public static VisualImageKnowledgeEntry Save", 1)[1].split(
        "public static bool Delete", 1
    )[0]
    assert "VisualImageKnowledgeSyncTombstone oldTombstone;" in save
    assert 'SelectTombstones(' in save
    assert '"where EntityId = ? and ShopKey = ? and Seller = ? limit 1"' in save
    assert "oldTombstone == null ? 0 : oldTombstone.CloudRevision" in save
    assert "entry.CloudRevision = Math.Max" in save


def test_duplicate_id_conflict_mapping_is_applied_before_same_revision_cloud_delta_upsert():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    apply = service.split("public static void ApplyCloudSyncResponse", 1)[1].split(
        "private static bool ReconcileDeletedImageByHash", 1
    )[0]
    assert ".OrderBy(x => x.Item1)" in apply
    assert '.ThenBy(x => Clean((string)x.Item4["local_id"], 80).Length > 0 ? 0 : 1)' in apply
    assert "Re-key the local duplicate first" in apply


def test_stale_base_revision_still_returns_duplicate_id_mapping_and_client_has_hash_fallback():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    server = api.split("def runtime_image_knowledge_sync", 1)[1].split(
        "def web_image_knowledge_list", 1
    )[0]
    mismatch = server.split("if current_revision != base_revision:", 1)[1].split(
        "now = _now()", 1
    )[0]
    client = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    rekey = client.split("private static void RekeyLocalDuplicateForCloudUpsert", 1)[1].split(
        "private static void ApplyCloudUpsert", 1
    )[0]
    assert "duplicate = conn.execute(" in mismatch
    assert '"local_id":image_id' in mismatch
    assert "if (local == null)" in rekey
    assert "where ShopKey=? and Seller=? and ImageSha256=? and EntityId<>?" in rekey
    assert "duplicates.Count > 1" in rekey
    assert "拒绝自动选择并覆盖" in rekey


def test_invalid_image_sync_timestamps_fail_closed_instead_of_becoming_now():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    outbound = service.split("private static string ToUtcIso", 1)[1].split(
        "private static string ExtensionForMime", 1
    )[0]
    assert "DateTimeOffset.TryParse(value ?? string.Empty, CultureInfo.InvariantCulture" in outbound
    assert "DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal" in outbound
    assert "throw new InvalidOperationException" in outbound
    assert "DateTime.Now.Ticks" not in outbound
    assert "DateTime.UtcNow.ToString" not in outbound
    assert "拒绝以当前时间覆盖云端版本" in outbound
    assert "保留本地状态并等待重试" in outbound


def test_invalid_old_image_tombstone_cannot_starve_later_valid_deletes():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    build = service.split("public static JObject BuildCloudSyncRequest", 1)[1].split(
        "public static void ApplyCloudSyncResponse", 1
    )[0]
    assert "order by DeletedAtTicks asc, EntityId asc" in build
    assert "order by DeletedAtTicks asc limit 50" not in build
    assert "foreach (var tombstone in tombstones)" in build
    assert "if (deletes.Count >= 50) break;" in build
    assert "ToUtcIso(tombstone.DeletedAtTicks)" in build
    assert "保留该记录并继续处理后续删除" in build


def test_image_sync_rejects_invalid_revision_timestamp_and_enabled_metadata():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    revision = api.split("def _sync_revision", 1)[1].split("def _sync_timestamp", 1)[0]
    timestamp = api.split("def _sync_timestamp", 1)[1].split("class ImageKnowledgeSaveInput", 1)[0]
    sync = api.split("def runtime_image_knowledge_sync", 1)[1].split(
        "def web_image_knowledge_list", 1
    )[0]
    assert "value < 0" in revision
    assert "HTTPException(status_code=400" in revision
    assert "datetime.fromisoformat(normalized)" in timestamp
    assert "parsed.tzinfo is None" in timestamp
    assert "astimezone(timezone.utc)" in timestamp
    assert 'updated_at = _sync_timestamp(item.get("updated_at"), "updated_at", now)' in sync
    assert 'deleted_at = _sync_timestamp(item.get("deleted_at"), "deleted_at", _now())' in sync
    assert 'base_revision = _sync_revision(item.get("base_revision"), "base_revision")' in sync
    assert "if not isinstance(enabled_value, bool)" in sync
    assert "1 if enabled_value else 0" in sync
    assert "max(0, int(item.get(\"base_revision\") or 0))" not in sync


def test_pending_image_delete_wins_without_comparing_unsynchronized_device_clocks():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    reconcile = service.split("private static bool ReconcileDeletedImageByHash", 1)[1].split(
        "private static void RekeyLocalDuplicateForCloudUpsert", 1
    )[0]
    upsert = service.split("private static void ApplyCloudUpsert", 1)[1].split(
        "private static void ApplyCloudDelete", 1
    )[0]
    delete = service.split("private static void ApplyCloudDelete", 1)[1].split(
        "private static VisualImageKnowledgeSyncState SelectSyncState", 1
    )[0]
    assert "pendingTombstones = tombstones.Where(x => x.SyncDirty).ToList()" in reconcile
    assert "if (pendingTombstones.Count == 0)" in reconcile
    assert "mergedDeletedAt = pendingTombstones.Max" in reconcile
    assert "ReconcileDeletedImageByHash(shop, seller, id, sha, revision)" in upsert
    assert "localDelete != null && localDelete.SyncDirty" in upsert
    assert "localDelete.DeletedAtTicks > cloudUpdatedAt" not in upsert
    assert "localDelete != null && localDelete.SyncDirty" in delete
    assert "localDelete.DeletedAtTicks > deletedAt" not in delete
    assert "Wall clocks on two Windows devices are not a safe conflict-ordering" in reconcile
    assert "unacknowledged local tombstone is a delete-wins barrier" in reconcile


def test_remote_image_delete_uses_cloud_revision_not_cross_device_wall_clock():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    delete = service.split("private static void ApplyCloudDelete", 1)[1].split(
        "private static VisualImageKnowledgeSyncState SelectSyncState", 1
    )[0]
    assert "IsStaleCloudImageRevision(old.CloudRevision, revision)" in delete
    assert "IsStaleCloudImageRevision(localDelete.CloudRevision, revision)" in delete
    assert "MaxCloudImageRevision(old.CloudRevision, revision)" in delete
    assert "old.UpdatedAtTicks > deletedAt" not in delete
    assert "out-of-order delete" in delete


def test_image_sync_revision_rejects_boolean_and_fractional_json_numbers():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    revision = api.split("def _sync_revision", 1)[1].split("def _sync_timestamp", 1)[0]
    assert "isinstance(value, bool)" in revision
    assert "not isinstance(value, int)" in revision
    assert "revision = int(" not in revision
    assert "必须是整数" in revision
    save_model = api[api.index("class ImageKnowledgeSaveInput"):api.index("class ImageKnowledgeLegacyMigrationInput")]
    sync_model = api[api.index("class ImageKnowledgeSyncInput"):api.index("class ConversationReadInput")]
    save_route = api[api.index("def web_image_knowledge_save("):api.index("@router.", api.index("def web_image_knowledge_save("))]
    sync_route = api[api.index("def runtime_image_knowledge_sync("):api.index("@router.", api.index("def runtime_image_knowledge_sync("))]
    assert "base_revision: Any = 0" in save_model
    assert "since_revision: Any = 0" in sync_model
    assert '_sync_revision(data.base_revision, "base_revision")' in save_route
    assert '_sync_revision(data.since_revision, "since_revision")' in sync_route
    assert "async def web_image_knowledge_save_http" in api
    assert "async def runtime_image_knowledge_sync_http" in api
    assert "_MAX_IMAGE_KNOWLEDGE_JSON_BODY_BYTES = 13 * 1024 * 1024" in api
    assert "await runtime_ocr._read_bounded_body(request, max_bytes)" in api

def test_image_sync_preflights_aggregate_base64_and_preserves_ocr_queue_http_errors():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    assert "_MAX_IMAGE_SYNC_RAW_BYTES = 8 * 1024 * 1024" in api
    assert "_MAX_IMAGE_SYNC_BASE64_CHARS = 11_184_812" in api
    assert "total_raw_bytes += max(0, (len(image_base64) * 3) // 4 - padding)" in api
    assert "total_raw_bytes > _MAX_IMAGE_SYNC_RAW_BYTES" in api
    helper = api.split("def _validate_image_sync_payload_size", 1)[1].split(
        "def _decode_image_payload", 1
    )[0]
    assert "if not isinstance(image_base64, str)" in helper
    assert "total_chars += len(image_base64)" in helper
    assert "total_chars > _MAX_IMAGE_SYNC_BASE64_CHARS" in helper
    sync = api.split("def runtime_image_knowledge_sync", 1)[1].split("@router.", 1)[0]
    assert "_validate_image_sync_payload_size(data.upserts)" in sync
    recognize = api.split('@router.post("/api/bot-web/image-knowledge/recognize")', 1)[1].split(
        '@router.get("/api/bot-web/image-knowledge")', 1
    )[0]
    assert "except HTTPException:" in recognize
    assert recognize.index("except HTTPException:") < recognize.index("except Exception as exc:")

def test_web_image_recognize_uses_the_same_bounded_stream_reader():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    recognize = api.split('@router.post("/api/bot-web/image-knowledge/recognize")', 1)[1].split(
        '@router.get("/api/bot-web/image-knowledge")', 1
    )[0]
    assert "_read_bounded_body(request, 8 * 1024 * 1024)" in recognize
    assert "await request.body()" not in recognize


def test_saving_an_already_managed_image_rechecks_and_locks_source_hash_through_commit():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    save = service.split("public static VisualImageKnowledgeEntry Save", 1)[1].split("public static bool Delete", 1)[0]
    assert "FileStream samePathGuard = null;" in save
    assert "new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.Read)" in save
    assert "ComputeSha256(samePathGuard)" in save
    assert save.index("ComputeSha256(samePathGuard)") < save.index("DbHelper.Db.RunInTransaction")
    assert "samePathGuard.Dispose();" in save
    assert "private static string ComputeSha256(Stream stream)" in service


def test_deleting_image_knowledge_disables_dependent_knowledge_and_is_retryable():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    delete = service.split("public static bool Delete(string shopKey, string seller, string id)", 1)[1].split("/// <summary>", 1)[0]
    revoke = repository.split("internal static int DisableKnowledgeByDeletedImageKnowledge(", 1)[1].split("internal static int DisableKnowledgeByWithdrawnImageEvidence(", 1)[0]
    assert "SelectTombstones(\"where EntityId = ? and ShopKey = ? and Seller = ? limit 1\"" in delete
    assert "ReconcileDeletedImageKnowledge(shop, id)" in delete
    assert "TryDeleteManagedImagesForEntity" in delete
    revoke_flow = service.split("private static void ReconcileDeletedImageKnowledge(", 1)[1].split("private static List<VisualImageKnowledgeSyncTombstone> SelectTombstones", 1)[0]
    assert "DisableKnowledgeByDeletedImageKnowledge" in revoke_flow
    assert "using (ShopSettingsScope.Enter(shop))" in revoke_flow
    shared = repository.split("private static int DisableKnowledgeByImageEvidenceRevocation(", 1)[1].split("internal static int DisableKnowledgeByWithdrawnImageEvidence(", 1)[0]
    assert '"image_knowledge_deleted"' in revoke
    assert '"image-knowledge-deleted:"' in revoke
    assert 'Action = action' in shared
    assert "MessageRecordId = messagePrefix + string.Join(\",\", revokedImageIds)" in shared
    assert "imageKnowledgeIdSet.Contains" in shared


def test_image_delete_revocation_has_a_durable_retry_outbox():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    delete = service.split("public static bool Delete(string shopKey, string seller, string id)", 1)[1].split("/// <summary>", 1)[0]
    reconcile = service.split("private static void ReconcilePendingDeletedImageKnowledge(", 1)[1].split("private static List<VisualImageKnowledgeSyncTombstone> SelectTombstones", 1)[0]
    schema = service.split("private static void EnsureSchema()", 1)[1]
    assert "DependentKnowledgeRevoked integer not null default 0" in schema
    assert "update VisualImageKnowledgeSyncTombstone set DependentKnowledgeRevoked=0 where DependentKnowledgeRevoked is null" in schema
    assert "update VisualImageKnowledgeSyncTombstone set IdentityRetiredOnly=0 where IdentityRetiredOnly is null" in schema
    assert "update VisualImageKnowledgeSyncTombstone set SyncDirty=1 where SyncDirty is null" in schema
    assert "public bool DependentKnowledgeRevoked { get; set; }" in service
    assert "DependentKnowledgeRevoked = 0" in reconcile
    assert "ReconcilePendingDeletedImageKnowledge(shop);" in service
    assert "ReconcileDeletedImageKnowledge(shop, id);" in delete
    assert "DependentKnowledgeRevoked,IdentityRetiredOnly) values(?,?,?,?,?,1,?,0,0)" in delete
    assert "DependentKnowledgeRevoked=1" in reconcile
    assert "DeletedAtTicks=? and ImageSha256=? and CloudRevision=? and SyncDirty=? and IdentityRetiredOnly=?" in reconcile
    apply = service.split("public static void ApplyCloudSyncResponse", 1)[1].split("private static bool ReconcileDeletedImageByHash", 1)[0]
    assert "ReconcilePendingDeletedImageKnowledge(shop);" in apply


def test_cloud_image_rekey_retires_old_local_identity_through_revoke_outbox():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    rekey = service.split("private static void RekeyLocalDuplicateForCloudUpsert", 1)[1].split("private static void ReconcilePendingDeletedImageKnowledge", 1)[0]
    assert "insert or replace into VisualImageKnowledgeSyncTombstone" in rekey
    assert "localId, shop.ShopKey, seller, imageSha256" in rekey
    assert "SyncDirty,CloudRevision,DependentKnowledgeRevoked,IdentityRetiredOnly) values(?,?,?,?,?,0,?,0,1)" in rekey
    assert "ReconcilePendingDeletedImageKnowledge(shop);" in service


def test_local_image_identity_retirement_does_not_block_canonical_image_by_hash():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    rekey = service.split("private static void RekeyLocalDuplicateForCloudUpsert", 1)[1].split("private static void ReconcilePendingDeletedImageKnowledge", 1)[0]
    by_hash = service.split("private static bool ReconcileDeletedImageByHash", 1)[1].split("private static void RekeyLocalDuplicateForCloudUpsert", 1)[0]
    schema = service.split("private static void EnsureSchema()", 1)[1]
    assert "public bool IdentityRetiredOnly { get; set; }" in service
    assert "IdentityRetiredOnly integer not null default 0" in schema
    assert "DependentKnowledgeRevoked,IdentityRetiredOnly) values(?,?,?,?,?,0,?,0,1)" in rekey
    assert "ImageSha256=? and IdentityRetiredOnly=0" in by_hash
    assert "ImageSha256=?,DependentKnowledgeRevoked=0" in by_hash
    request = service.split("public static JObject BuildCloudSyncRequest", 1)[1].split("public static void ApplyCloudSyncResponse", 1)[0]
    assert "SyncDirty = 1 and IdentityRetiredOnly = 0" in request
    apply = service.split("public static void ApplyCloudSyncResponse", 1)[1].split("private static bool ReconcileDeletedImageByHash", 1)[0]
    assert "SyncDirty=1,CloudRevision=0 where ShopKey=? and Seller=? and IdentityRetiredOnly=0" in apply


def test_disabled_image_knowledge_is_preserved_and_revokes_dependent_facts():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    page = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    save = service.split("public static VisualImageKnowledgeEntry Save(", 1)[1].split("internal static VisualImageKnowledgeEntry SaveAutomatic(", 1)[0]
    assert "public VisualImageKnowledgeEntry() { Enabled = true; }" in service
    assert "entry.Enabled = true;" not in save
    assert "old != null && old.EvidenceRevocationPending" in save
    assert "|| oldTombstone != null || !entry.Enabled" in save
    assert "EvidenceRevocationPending integer not null default 0" in service
    assert "set EvidenceRevocationPending=1 where Enabled=0 and EvidenceRevocationPending=0" in service
    assert "ReconcilePendingDisabledImageKnowledge(shop);" in service
    request = service.split("public static JObject BuildCloudSyncRequest", 1)[1].split("public static void ApplyCloudSyncResponse", 1)[0]
    apply = service.split("public static void ApplyCloudSyncResponse", 1)[1].split("private static bool ReconcileDeletedImageByHash", 1)[0]
    assert "ReconcilePendingDisabledImageKnowledge(shop);" in request
    assert "ReconcilePendingDisabledImageKnowledge(shop);" in apply
    assert "UpdatedAtTicks=? and EvidenceRevocationPending=1" in service
    assert "DisableKnowledgeByDisabledImageKnowledge" in service
    assert "ReconcilePendingEvidenceRevocations(_shopKey, _seller)" in page


def test_disabling_image_knowledge_records_a_suppressed_evidence_revocation():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    image = repository.split("internal static int DisableKnowledgeByDisabledImageKnowledge(", 1)[1].split("private static int DisableKnowledgeByImageEvidenceRevocation(", 1)[0]
    shared = repository.split("private static int DisableKnowledgeByImageEvidenceRevocation(", 1)[1].split("internal static int DisableKnowledgeByWithdrawnImageEvidence(", 1)[0]
    assert '"image_knowledge_disabled"' in image
    assert '"image-knowledge-disabled:"' in image
    assert 'Action = action' in shared
    assert "imageKnowledgeIdSet.Contains" in shared


def test_image_restore_and_save_compare_and_swap_preserve_evidence_revocation_state():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    save = service.split("public static VisualImageKnowledgeEntry Save(", 1)[1].split("public static bool Delete(", 1)[0]
    entry_state = service.split("private static bool SameImageEntryState(", 1)[1].split("private static bool SameImageTombstoneState(", 1)[0]
    tomb_state = service.split("private static bool SameImageTombstoneState(", 1)[1].split("private static void TryDeleteManagedImagesForEntity(", 1)[0]
    assert "|| oldTombstone != null || !entry.Enabled" in save
    assert "expected.EvidenceRevocationPending == current.EvidenceRevocationPending" in entry_state
    assert "expected.DependentKnowledgeRevoked == current.DependentKnowledgeRevoked" in tomb_state
    assert "expected.IdentityRetiredOnly == current.IdentityRetiredOnly" in tomb_state


def test_cloud_image_sync_rejects_missing_revision_before_touching_local_state():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    upsert = service.split("private static void ApplyCloudUpsert", 1)[1].split(
        "private static void ApplyCloudDelete", 1
    )[0]
    delete = service.split("private static void ApplyCloudDelete", 1)[1].split(
        "private static VisualImageKnowledgeSyncState SelectSyncState", 1
    )[0]
    assert "if (revision <= 0)" in upsert
    assert "if (revision <= 0)" in delete
    assert upsert.index("if (revision <= 0)") < upsert.index("ReconcileDeletedImageByHash")
    assert delete.index("if (revision <= 0)") < delete.index("lock (Sync)")
    assert "return incoming <= 0 || (current > 0 && current >= incoming);" in service


def test_image_sync_logs_revision_and_payload_sizes_without_sensitive_data():
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    assert "requestSinceRevision" in sync
    assert "requestImageBytesApprox" in sync
    assert "responseCurrentRevision" in sync
    assert "responseImageBytesApprox" in sync
    assert "appliedRevision" in sync
    assert "Hash(state.Shop.ShopKey).Substring(0, 12)" in sync
    assert "GetLastCloudRevision" in service
    assert "Authorization" not in sync.split("图片知识云同步流量诊断:", 1)[1].split(";", 1)[0]


def test_image_knowledge_replay_is_idempotent_and_forbidden_sync_is_backed_off():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    assert "acknowledged: List[Dict[str, Any]]" in api
    assert "if unchanged:" in api
    assert '"acknowledged": acknowledged' in api
    assert 'response["acknowledged"]' in service
    assert "sameVersion" in service
    assert "ImageKnowledgeForbiddenUntilUtc" in sync
    assert "ImageKnowledgeForbiddenCount" in sync
    assert "HttpStatusCode.Forbidden" in sync


def test_image_sync_advertises_local_hashes_and_omits_known_image_blobs():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    assert "known_images: List[Dict[str, Any]]" in api
    assert "known_image_hashes" in api
    assert "known_image = client_has_image(row)" in api
    assert "if not known_image:" in api
    assert '"known_images"] = knownImages' in service
    assert "Metadata-only delta" in service
    assert "expectedSha" in service


def test_image_blob_reuse_is_scoped_by_sha256_not_record_id():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    assert "known_image_hashes" in api
    assert "return str(row[\"image_sha256\"] or \"\").lower() in known_image_hashes" in api
    assert 'Select("where ImageSha256=? and ShopKey=? and Seller=? limit 1"' in service


def test_incremental_upload_omits_known_cloud_blob_and_can_request_missing_blob():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    assert "elif current and not tombstone and current_revision == base_revision" in api
    assert '"needs_blob": needs_blob' in api
    assert "pending.CloudImageSha256, digest" in service
    assert 'response["needs_blob"]' in service
    needs_blob = service.split('var needsBlob = response["needs_blob"]', 1)[1].split(
        "var revision = response.Value<long?>", 1
    )[0]
    assert "local.ImageSha256, sha" in needs_blob
    assert (
        "set CloudImageSha256='',SyncDirty=1 where EntityId=? and ShopKey=? and Seller=? and SyncDirty=1"
        in needs_blob
    )
    assert "CloudRevision" not in needs_blob


def test_cloud_acknowledged_image_hash_is_persisted_for_upload_deduplication():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    assert "CloudImageSha256" in service
    assert "add column CloudImageSha256" in service
    assert "pending.CloudImageSha256, digest" in service
    assert "CloudImageSha256=?" in service
    assert "CloudImageSha256=''" in service


def test_image_sync_blob_hash_deduplication_remains_shop_scoped():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    assert "known_image_hashes" in api
    assert "WHERE client_id=? AND shop_key=? AND id=?" in api
    assert "where ImageSha256=? and ShopKey=? and Seller=? limit 1" in service
    assert "ShopKey=? and Seller=?" in service


def test_resumable_image_upload_endpoints_are_shop_scoped_and_durable():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    assert '"/api/runtime/v1/bot-web/image-knowledge/uploads"' in api
    assert '"/api/runtime/v1/bot-web/image-knowledge/uploads/{session_id}"' in api
    assert '"/api/runtime/v1/bot-web/image-knowledge/uploads/{session_id}/complete"' in api
    assert "CREATE TABLE IF NOT EXISTS bot_image_upload_sessions" in api
    assert "CREATE TABLE IF NOT EXISTS bot_image_upload_chunks" in api
    assert "_upload_session_or_404(conn, session_id, client_id, shop_key)" in api
    assert "_require_image_shop_scope(client_id, shop_key, row[\"seller\"], conn)" in api
    assert "x-chunk-sha256" in api
    assert "Content-Range" in api
    assert "hmac.compare_digest(digest" in api


def test_resumable_image_upload_validates_full_blob_before_cas_commit():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    complete = api.split("def complete_image_upload_session(", 1)[1].split(
        "@router.delete(\"/api/runtime/v1/bot-web/image-knowledge/uploads/{session_id}\")", 1
    )[0]
    assert "offset != total" in complete
    assert "row[\"image_sha256\"]" in complete
    assert "current_revision != int(row[\"base_revision\"])" in complete
    assert "status='committed',committed_revision=?" in complete
    assert "MIME与文件签名不匹配" in complete


def test_image_content_download_supports_range_and_etag():
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    download = api.split("def download_image_knowledge_content(", 1)[1]
    assert 'request.headers.get("range")' in download
    assert '"Accept-Ranges":"bytes"' in download
    assert '"ETag":etag' in download
    assert "Content-Range" in download
    assert "status_code=416" in download
