from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_server_ocr_starts_after_image_cache_without_waiting_for_reply_generation():
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    prime = cache[cache.index("public static void Prime("):cache.index("private static void StartOcrPrewarm")]
    prewarm = cache[cache.index("private static void StartOcrPrewarm"):cache.index("private static void EnsureCleanupTimer")]

    assert "StartOcrPrewarm(record, downloadTaskToPrewarm);" in prime
    assert "Task.Run(async () =>" in prewarm
    assert "await downloadTask.ConfigureAwait(false)" in prewarm
    assert "LocalOcrService.TryRecognizeAsync(" in prewarm
    assert "CancellationToken.None" in prewarm
    assert "LocalOcrService.IsServerOcrConfigured(shop.SellerNick, record.ShopKey)" in prewarm

    safety = read("src/Bot/ChromeNs/IncomingMessageSafety.cs")
    assert "VisionImageCacheService.Prime(message, messageText, shopKey, browserClient);" in safety


def test_successful_server_ocr_completion_enqueues_image_knowledge_for_all_buyer_messages():
    ocr = read("src/Bot/ChromeNs/LocalOcrService.cs")
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    auto = read("src/Bot/ChromeNs/VisualImageKnowledgeAutoImportService.cs")

    assert "VisionImageCacheService.OnOcrCompleted(imagePath, sellerNick, shopKey, cachedResult)" in ocr
    assert "VisionImageCacheService.OnOcrCompleted(imagePath, sellerNick, shopKey, result)" in ocr
    assert "NormalizedImageSha256, ocr.ImageSha256" in cache
    assert "VisualKnowledgeLearningService.RecordOcrEvidence(" in cache
    assert "VisualImageKnowledgeAutoImportService.Enqueue(" in cache
    assert "Status = 'pending'" in auto
    assert "SaveAutomatic(" in auto
    assert "BuildOcrFallbackHitInfo(job.OcrText)" in auto


def test_same_shop_same_image_ocr_upload_is_shared_and_cancellation_only_stops_waiting():
    service = read("src/Bot/ChromeNs/LocalOcrService.cs")
    assert "ConcurrentDictionary<string, Lazy<Task<LocalOcrResult>>>" in service
    assert 'var inFlightKey = scopeKey + "|" + sha256;' in service
    assert "InFlight.GetOrAdd(inFlightKey, candidate)" in service
    assert "RecognizeAndCacheAsync(imagePath, sellerNick, shopKey, sha256, timeoutMs)" in service
    assert "后台共享任务继续执行" in service
    assert "AwaitSharedTaskAsync(sharedTask, cancellationToken)" in service


def test_premerge_queue_and_rule_execution_are_logged_separately():
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    assert "买家消息预合并规则开始" in coordinator
    assert "买家消息预合并规则完成" in coordinator
    assert "买家消息合并队列派发" in coordinator
    assert "durationMs=" in coordinator
    assert "queueMs=" in coordinator

def test_background_ocr_prewarm_is_bounded_and_leaves_capacity_for_foreground_requests():
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    prewarm = cache[cache.index("private static void StartOcrPrewarm"):cache.index("private static void EnsureCleanupTimer")]
    assert "MaxConcurrentOcrPrewarms = 1" in cache
    assert "MaxPendingOcrPrewarms = 8" in cache
    assert "Interlocked.Increment(ref _ocrPrewarmPending)" in prewarm
    assert "Interlocked.Decrement(ref _ocrPrewarmPending)" in prewarm
    assert "await OcrPrewarmSlots.WaitAsync()" in prewarm
    assert "if (ocrSlotAcquired) OcrPrewarmSlots.Release()" in prewarm
    assert "跳过后台预热并保留前台按需OCR" in prewarm

def test_cache_cleanup_never_evicts_files_waiting_for_background_ocr():
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    record = cache.split("private sealed class CacheRecord", 1)[1].split(
        "public const int CacheRetentionHours", 1
    )[0]
    cleanup = cache.split("private static void CleanupIfNeeded", 1)[1].split(
        "private static string BuildKey", 1
    )[0]
    admission = cache.split("private static void TrimCompletedRecordsForAdmission", 1)[1].split(
        "private static void CleanupIfNeeded", 1
    )[0]
    assert "public int OcrPrewarmPending;" in record
    assert "Interlocked.Exchange(ref record.OcrPrewarmPending, 1)" in cache
    assert "Interlocked.Exchange(ref record.OcrPrewarmPending, 0)" in cache
    assert "protectedPaths" in cleanup and "protectedFiles" in cleanup
    assert "protectedPaths.Add(Path.GetFullPath(cached.FilePath))" in cleanup
    assert "protectedPaths.Contains(Path.GetFullPath(file.FullName))" in cleanup
    assert "Volatile.Read(ref pair.Value.OcrPrewarmPending) == 0" in cleanup
    assert "Volatile.Read(ref x.Value.OcrPrewarmPending) == 0" in admission


def test_ocr_observation_persists_only_finite_normalized_confidence():
    service = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    assert "entity.OcrConfidence = NormalizeConfidence(ocr.Confidence);" in service
    helper = service.split("private static double NormalizeConfidence", 1)[1].split(
        "private static string NormalizeTags", 1
    )[0]
    assert "double.IsNaN(value)" in helper
    assert "double.IsInfinity(value)" in helper
    assert "return 0d;" in helper
    assert "Math.Max(0d, Math.Min(1d, value))" in helper


def test_original_buyer_attachment_is_archived_before_vision_normalization_with_shop_scoped_bounds():
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    direct = cache[
        cache.index("private static async Task<CacheDownloadResult> DownloadAndPersistDirectAsync"):
        cache.index("private static async Task<byte[]> ReadWithLimitAsync")
    ]
    browser = cache[
        cache.index("private static async Task<CacheDownloadResult> DownloadAndPersistFromBrowserAsync"):
        cache.index("private static bool IsHttpImageUrl")
    ]
    archive = cache[
        cache.index("private static VisionSourceAttachmentReference PersistSourceAttachment"):
        cache.index("private static void RecordSourceAttachmentObservation")
    ]
    assert direct.index("TryPersistSourceAttachment(record, bytes, sourceMime, result)") < direct.index(
        "TryNormalizeForVision("
    )
    assert browser.index("TryPersistSourceAttachment(record, bytes, sourceMime, result)") < browser.index(
        "TryNormalizeForVision("
    )
    assert "GetKnowledgeRoot(shop)" in archive
    assert '"vision-evidence"' in archive
    assert "vision-source-attachment|" in archive
    assert "ComputeFileSha256(temp)" in archive
    assert "FileOptions.WriteThrough" in archive
    assert "MaxSourceAttachmentFiles = 300" in cache
    assert "MaxSourceAttachmentBytes = 512L * 1024L * 1024L" in cache
    assert "SourceAttachmentRetentionDays = 30" in cache
    assert "RecordSourceAttachmentObservation(record, direct);" in cache
    assert "RecordSourceAttachmentObservation(record, browser);" in cache


def test_original_attachment_and_normalized_ocr_digest_are_persisted_and_verified_together():
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    recent = read("src/Bot/ChromeNs/RecentVisualContextService.cs")
    assert "SourceAttachmentId" in learning
    assert "SourceAttachmentSha256" in learning
    assert "SourceAttachmentMime" in learning
    assert "SourceAttachmentBytes" in learning
    assert "VisionImageSha256" in learning
    assert "RecordSourceAttachmentReference(" in learning
    assert "RecordSourceAttachmentUnavailable(" in learning
    assert "entity.OcrImageSha256, entity.VisionImageSha256" not in learning
    assert "VisionImageCacheService.IsSourceAttachmentCurrent(" in learning
    assert "File.Exists(path)" in cache
    assert "ComputeFileSha256(path)" in cache
    assert "IsCurrentMatchedImageEvidence(" in recent
    assert "imageMessageRef" in recent


def test_source_attachment_failure_or_digest_mismatch_fails_closed_for_verified_image_learning():
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    current = learning.split("internal static bool IsCurrentMatchedImageEvidence(", 1)[1].split(
        "internal static bool IsObservationWithdrawn", 1
    )[0]
    assert "原始附件身份冲突" in learning
    assert "原始附件不可验证" in learning
    assert "SourceAttachmentId" in current
    assert "SourceAttachmentSha256" in current
    assert "VisionImageSha256" in current
    assert "VisionImageCacheService.IsSourceAttachmentCurrent(" in current
    assert "RecordSourceAttachmentUnavailable(" in cache


def test_visual_learning_uses_exact_native_image_turn_and_only_its_adjacent_human_reply_bundle():
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    finalize = learning[
        learning.index("private static void FinalizeObservation("):
        learning.index("private static ConversationContextTurn FindUniqueImageSourceTurn(")
    ]
    resolver = learning[
        learning.index("private static ConversationContextTurn FindUniqueImageSourceTurn("):
        learning.index("private static VisualKnowledgeEntryEntity UpsertKnowledge(")
    ]
    assert "FindUniqueImageSourceTurn(" in finalize
    assert "turns, observation.MessageKey, observation.ShopKey" in finalize
    assert "sourceTurn.Role != \"user\" || sourceTurn.Withdrawn" in finalize
    assert "var replyWindow = afterSource.TakeWhile(x => x.Role != \"user\")" in finalize
    assert "var firstHumanIndex = replyWindow.FindIndex(isHumanReply);" in finalize
    assert 'afterSource.Where(x => x.Role == "user")' in finalize
    assert "SendDeliveryWatchdog.IsKnownBotAnswer(" in resolver
    assert "Take(2)" in resolver
    assert "shopKey + \"|\" + messageKey" in resolver
    assert "matches.Count == 1 ? matches[0] : null" in resolver
    assert "原始图片消息无法唯一匹配" in finalize
    assert "未发现与原图消息相邻的人工确认回复" in finalize


def test_withdrawing_one_image_does_not_disable_visual_knowledge_supported_by_another_live_observation():
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    withdraw = learning[
        learning.index("internal static bool MarkObservationWithdrawn("):
        learning.index("internal static bool TrySaveManualVisualKnowledge(")
    ]
    assert "hasOtherLiveEvidence" in withdraw
    assert "LearnedKnowledgeId = ?" in withdraw
    assert "other.Status, \"已学习\"" in withdraw
    assert "other.Status, \"已通过人工即时回复学习\"" in withdraw
    assert "VisionImageCacheService.IsMessageKeyWithdrawn(" in withdraw
    assert "if (hasOtherLiveEvidence) continue;" in withdraw


def test_visual_learning_and_manual_save_fail_closed_when_raw_source_attachment_is_missing():
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    finalize = learning[
        learning.index("private static void FinalizeObservation("):
        learning.index("private static ConversationContextTurn FindUniqueImageSourceTurn(")
    ]
    manual_start = learning.index("internal static bool TrySaveManualVisualKnowledge(")
    manual = learning[
        manual_start:
        learning.index("public static bool TryFindMatch(", manual_start)
    ]
    assert "HasCurrentSourceAttachment(observation)" in finalize
    assert "原始附件缺失或与OCR来源不一致" in finalize
    assert "HasCurrentSourceAttachment(current)" in manual
    helper = learning.split("private static bool HasCurrentSourceAttachment(", 1)[1].split(
        "internal static bool IsObservationWithdrawn", 1
    )[0]
    assert "SourceAttachmentSha256" in helper
    assert "VisionImageSha256" in helper
    assert "OcrImageSha256, observation.VisionImageSha256" in helper
    assert "VisionImageCacheService.IsSourceAttachmentCurrent(" in helper


def test_original_attachment_retention_is_enforced_even_when_no_new_images_arrive():
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    assert "SourceAttachmentCleanupTimer = new Timer(" in cache
    assert "TimeSpan.FromMinutes(10), TimeSpan.FromHours(1)" in cache
    cleanup = cache.split("private static void CleanupAllSourceAttachments()", 1)[1].split(
        "internal static bool IsSourceAttachmentCurrent", 1
    )[0]
    assert "provider.ShopsRoot" in cleanup
    assert 'Path.Combine(shopRoot, "knowledge", "vision-evidence")' in cleanup
    assert "TrimSourceAttachments(directory, null, shopKey);" in cleanup
    trim = cache.split("private static void TrimSourceAttachments", 1)[1].split(
        "private static void CleanupAllSourceAttachments", 1
    )[0]
    assert "SourceAttachmentRetentionDays" in trim
    assert "MaxSourceAttachmentFiles" in trim
    assert "MaxSourceAttachmentBytes" in trim
    assert "TryDeleteExpiredSourceAttachment(file, shopKey, cutoff)" in trim


def test_original_attachment_archive_has_global_multi_shop_disk_cap():
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    assert "MaxGlobalSourceAttachmentFiles = 5000" in cache
    assert "MaxGlobalSourceAttachmentBytes = 2L * 1024L * 1024L * 1024L" in cache
    cleanup = cache.split("private static void CleanupAllSourceAttachments()", 1)[1].split(
        "internal static bool IsSourceAttachmentCurrent", 1
    )[0]
    assert 'allFiles.AddRange(new DirectoryInfo(directory).GetFiles("*.source")' in cleanup
    assert "Select(file => Tuple.Create(file, shopKey))" in cleanup
    assert "CrossProcessAtomicStateFile.Acquire(" in cleanup
    assert "VisionSourceAttachmentGlobalCleanup" in cleanup
    trim_global = cache.split("private static void TrimGlobalSourceAttachments(", 1)[1].split(
        "internal static void TrimGlobalSourceAttachmentsForTesting", 1
    )[0]
    assert "TrimGlobalSourceAttachments(allFiles, MaxGlobalSourceAttachmentFiles" in cleanup
    assert "OrderByDescending(x => x.Item1.LastWriteTimeUtc)" in trim_global
    assert "TryDeleteExpiredSourceAttachment(file, item.Item2, retentionCutoffUtc)" in trim_global
    assert "MaxGlobalSourceAttachmentFiles" in cleanup
    assert "MaxGlobalSourceAttachmentBytes" in cleanup


def test_withdrawal_deletes_raw_attachment_but_keeps_durable_tombstone_and_shared_evidence_checks():
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    withdrawal = cache.split("public static void MarkLatestBuyerImageWithdrawn(", 1)[1].split(
        "public static async Task<VisionImageResult> ResolveAsync", 1
    )[0]
    mark = learning.split("internal static bool MarkObservationWithdrawn(", 1)[1].split(
        "internal static bool TrySaveManualVisualKnowledge(", 1
    )[0]
    delete = cache.split("internal static bool DeleteSourceAttachment(", 1)[1].split(
        "internal static bool IsSourceAttachmentCurrent", 1
    )[0]
    assert "using (ShopSettingsScope.Enter(shop, false))" in withdrawal
    assert "var tombstonePersisted = false;" in withdrawal
    assert "VisualKnowledgeLearningService.MarkObservationWithdrawn(" in withdrawal
    assert "DeleteSourceAttachment(shop.ShopKey, seller, messageKey);" not in withdrawal
    assert "VisionImageCacheService.DeleteSourceAttachment(shopKey, seller, messageKey)" in mark
    assert "VisionImageCacheService.IsMessageKeyWithdrawn(" in mark
    assert "Status = \"图片已撤回\"" in mark
    assert "SourceAttachmentSha256" not in mark or "SourceAttachmentSha256 = string.Empty" not in mark
    assert "vision-source-attachment|" in delete
    assert "File.Delete(path)" in delete
    assert "CrossProcessAtomicStateFile.Acquire(" in delete


def test_withdrawn_attachment_cleanup_is_retryable_and_cannot_rearchive_on_message_replay():
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    persist = cache.split("private static VisionSourceAttachmentReference PersistSourceAttachment(", 1)[1].split(
        "private static void RecordSourceAttachmentObservation", 1
    )[0]
    cleanup = learning.split("internal static void CleanupWithdrawnSourceAttachments(", 1)[1].split(
        "internal static void RecordSourceAttachmentUnavailable", 1
    )[0]
    receipt = learning.split("internal static void MarkSourceAttachmentDeleted(", 1)[1].split(
        "internal static void CleanupWithdrawnSourceAttachments", 1
    )[0]
    assert "IsMessageKeyWithdrawn(record.SellerNick, record.BuyerNick, record.MessageKey, record.ShopKey)" in persist
    assert "coalesce(SourceAttachmentId,'') <> ''" in cleanup
    assert "DeleteSourceAttachment(shopKey, row.Seller, row.MessageKey)" in cleanup
    assert "MarkSourceAttachmentDeleted(shopKey, row.Seller, row.MessageKey)" in cleanup
    assert "row.SourceAttachmentId = string.Empty;" in receipt
    assert "SourceAttachmentSha256 = string.Empty" not in receipt
    assert "CleanupWithdrawnSourceAttachments(shopKey);" in cache


def test_withdrawal_and_idle_cleanup_use_exact_persisted_shop_scope():
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    withdraw = learning.split("internal static bool MarkObservationWithdrawn(", 1)[1].split(
        "private static bool MarkObservationWithdrawnInScope", 1
    )[0]
    cleanup = learning.split("internal static void CleanupWithdrawnSourceAttachments(", 1)[1].split(
        "internal static void RecordSourceAttachmentUnavailable", 1
    )[0]
    for method, operation in (
        (withdraw, "return MarkObservationWithdrawnInScope(shopKey, seller, buyer, messageKey)"),
        (cleanup, "MarkSourceAttachmentDeleted(shopKey, row.Seller, row.MessageKey)"),
    ):
        resolve = method.index("ShopContextLocator.ResolveRuntimeByShopId(shopKey)")
        mismatch = method.index("if (shop == null || !string.Equals(shop.ShopId, shopKey, StringComparison.Ordinal))")
        scope = method.index("using (ShopSettingsScope.Enter(shop, false))")
        assert resolve < mismatch < scope < method.index(operation)
        expected_return = "return false;" if operation.startswith("return MarkObservationWithdrawnInScope") else "return;"
        assert expected_return in method[mismatch:scope]
    assert "where ShopKey=? and Status=?" in cleanup
    assert cleanup.index("DeleteSourceAttachment(shopKey, row.Seller, row.MessageKey)") < cleanup.index(
        "MarkSourceAttachmentDeleted(shopKey, row.Seller, row.MessageKey)"
    )


def test_retention_and_global_caps_never_delete_active_image_evidence():
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    helper = cache.split("private static bool TryDeleteExpiredSourceAttachment(", 1)[1].split(
        "private static void CleanupAllSourceAttachments", 1
    )[0]
    expire = learning.split("internal static bool TryMarkSourceAttachmentExpired(", 1)[1].split(
        "internal static void RecordSourceAttachmentUnavailable", 1
    )[0]
    assert 'CrossProcessAtomicStateFile.Acquire(' in helper
    assert 'VisualKnowledgeLearningService.TryMarkSourceAttachmentExpired(' in helper
    assert 'current.Delete();' in helper
    assert 'if (rows.Count == 0)' in expire
    assert 'attachmentLastWriteUtc.ToUniversalTime() <= cutoffUtc' in expire
    assert 'row.SourceAttachmentId = string.Empty;' in expire
    assert 'storedAtTicks > cutoffTicks' in expire
    assert 'Timers.ContainsKey(row.EntityId)' in expire
    assert 'Status, "已学习"' in expire
    assert 'Status, "已通过人工即时回复学习"' in expire
    trim_global = cache.split("private static void TrimGlobalSourceAttachments(", 1)[1].split(
        "internal static void TrimGlobalSourceAttachmentsForTesting", 1
    )[0]
    assert 'globalCount++' in trim_global


def test_withdrawal_tombstone_is_committed_before_raw_attachment_delete():
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    mark = learning.split("private static bool MarkObservationWithdrawnInScope(", 1)[1].split(
        "internal static bool TrySaveManualVisualKnowledge(", 1
    )[0]
    withdrawal = cache.split("public static void MarkLatestBuyerImageWithdrawn(", 1)[1].split(
        "public static async Task<VisionImageResult> ResolveAsync", 1
    )[0]
    assert mark.index("DbHelper.Db.SaveRecordsInTransaction(updates)") < mark.index(
        "VisionImageCacheService.DeleteSourceAttachment(shopKey, seller, messageKey)"
    )
    assert "return MarkObservationWithdrawnInScope(shopKey, seller, buyer, messageKey);" in learning
    assert "tombstonePersisted = VisualKnowledgeLearningService.MarkObservationWithdrawn(" in withdrawal
    assert "if (!tombstonePersisted)" in withdrawal


def test_source_attachment_reference_commit_is_serialized_with_withdrawal():
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    record = cache.split("private static void RecordSourceAttachmentObservation(", 1)[1].split(
        "private static void TrimSourceAttachments", 1
    )[0]
    reference = learning.split("private static void RecordSourceAttachmentReferenceInScope(", 1)[1].split(
        "internal static void MarkSourceAttachmentDeleted", 1
    )[0]
    assert "CrossProcessAtomicStateFile.Acquire(path, \"VisionSourceAttachment\", 5000)" in record
    assert "IsMessageKeyWithdrawn(record.SellerNick, record.BuyerNick" in record
    assert "RecordSourceAttachmentReference(" in record
    assert reference.index("lock (DbSync)") < reference.index("var withdrawn = VisionImageCacheService.IsMessageKeyWithdrawn(")
    assert reference.index("if (withdrawn) return;") < reference.index("DbHelper.Db.SaveRecordsInTransaction")


def test_source_attachment_persistence_releases_file_lock_before_directory_cleanup():
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    persist = cache.split("private static VisionSourceAttachmentReference PersistSourceAttachment(", 1)[1].split(
        "private static void RecordSourceAttachmentObservation", 1
    )[0]
    file_lock = persist.split('using (var lease = CrossProcessAtomicStateFile.Acquire(path, "VisionSourceAttachment", 5000))', 1)[1].split(
        "TrimSourceAttachments(directory, path, shop.ShopKey)", 1
    )[0]
    assert "File.SetLastWriteTimeUtc(path, DateTime.UtcNow);" in file_lock
    assert "TrimSourceAttachments(directory, path, shop.ShopKey);" in persist
    assert persist.index("TrimSourceAttachments(directory, path, shop.ShopKey);") > persist.index(
        "File.SetLastWriteTimeUtc(path, DateTime.UtcNow);"
    )
    assert "Never acquire the directory cleanup lease while holding a per-file lease" in persist


def test_retention_expires_stale_unlearned_evidence_but_preserves_active_manual_learning():
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    expire = learning.split("internal static bool TryMarkSourceAttachmentExpired(", 1)[1].split(
        "internal static void RecordSourceAttachmentUnavailable", 1
    )[0]
    assert 'Timers.ContainsKey(row.EntityId)' in expire
    assert 'Status, "等待人工接待结束"' in expire
    assert 'Status, "仅原图附件证据"' in expire
    assert 'Status, "仅OCR证据"' in expire
    assert 'storedAtTicks > cutoffTicks' in expire


def test_visual_learning_resolves_exact_persisted_scope_by_canonical_shop_id():
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    assert "ResolveRuntimeByShopKey" not in learning
    assert "ResolveRuntimeByShopId" in learning
    assert "string.Equals(shop.ShopId, exactShopKey, StringComparison.Ordinal)" in learning
    assert "string.Equals(shop.ShopId, shopKey, StringComparison.Ordinal)" in learning
    # Historical SQL/entity field remains the persisted ShopId compatibility key.
    assert '"where ShopKey=? and Seller=? and Buyer=? and MessageKey=?' in learning
