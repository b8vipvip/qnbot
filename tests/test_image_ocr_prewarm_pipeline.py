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
