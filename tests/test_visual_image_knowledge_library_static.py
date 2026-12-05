import sqlite3
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_image_knowledge_is_persisted_with_shop_scope_and_managed_image_files():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    targets = read("src/Directory.Build.targets")

    for field in ("ShopKey", "Seller", "ImageSha256", "ImagePath", "ImageName", "OcrText", "HitInfo", "Description"):
        assert field in service
    assert "ResolveRuntimeByShopKey(shopKey)" in service
    assert "string.Equals(shop.ShopKey, shopKey" in service
    assert "ShopKey is the authoritative identity" in service
    assert 'Paths.GetKnowledgeRoot(shop)' in service
    assert "VisualImageKnowledgeEntry" in service
    assert "create unique index if not exists UX_VisualImageKnowledge_ShopSellerImage" in service
    assert "MaxImageBytes = 8 * 1024 * 1024" in service
    assert "VisualImageKnowledgeService.cs" in targets


def test_image_knowledge_matches_ocr_while_ignoring_per_buyer_identifiers():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    match = service.split("public static bool TryMatch", 1)[1].split("private static string BuildContext", 1)[0]
    normalize = service.split("private static string Normalize", 1)[1].split("private static ShopContext ResolveScope", 1)[0]
    assert "TextSimilarity(ocrText, item.OcrText)" in match
    assert "string.Equals(item.ImageSha256, imageSha256" in match
    assert "MatchThreshold = 0.78d" in service
    assert "ocrConfidence < 0.55d" in match
    assert "Ignore numeric/mixed identifiers" in normalize
    assert r"\d{4,}" in normalize


def test_image_description_is_context_not_a_direct_reply_and_detects_wrong_device_page():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    context = service.split("private static string BuildContext", 1)[1].split("private static double TextSimilarity", 1)[0]
    for text in ("不是客服回复", "不代表买家已完成此前要求", "同一客服、同一买家", "另一种设备或页面", "请买家重新发送正确界面"):
        assert text in context


def test_ocr_image_knowledge_match_precedes_knowledge_v2_and_is_context_only_without_approved_answer():
    decision = read("src/Bot/ChromeNs/OcrFirstKnowledgeDecisionService.cs")
    assert decision.index("VisualImageKnowledgeService.TryMatch") < decision.index("KnowledgeEngineV2Service.ResolveWithEvidence")
    assert "(visualMatch == null && imageKnowledgeMatch == null)" in decision
    assert "imageKnowledgeMatch.ContextText" in decision
    assert "imageKnowledgeMatch.Description" in decision
    assert "decision.CanDirectReply" in decision


def test_image_knowledge_context_reaches_multimodal_and_ocr_text_ai():
    vision = read("src/Bot/ChromeNs/VisionRequestService.cs")
    for text in ("MatchedImageKnowledgeId", "ApplyImageKnowledgeContext(result, localDecision)",
                 "ApplyImageKnowledgeContext(repaired, localDecision)", "ApprovedV2KnowledgeEvidence",
                 "result.ApprovedV2KnowledgeEvidence = localDecision.ApprovedV2KnowledgeEvidence",
                 "已匹配的人工图片知识说明", "请买家重新发送正确界面"):
        assert text in vision


def test_image_knowledge_editor_uploads_then_automatically_runs_server_ocr_and_saves():
    page = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    for text in ("上传图片", "图片名称", "图片预览", "OCR 识别结果（可编辑、可删除文字）",
                 "图片说明（用于后续图片匹配和上下文理解）", "await RecognizeImageAsync();",
                 "LocalOcrService.TryRecognizeAsync", "VisualImageKnowledgeService.Save",
                 "保存", "ImportImageFile"):
        assert text in page
    assert "_recognizeButton" not in page
    assert "识别图片" not in page
    for legacy_field in ("规则名称", "应用名称", "页面名称", "必需 OCR 关键词",
                         "可选关键词", "排除关键词", "字段提取规则", "启用此规则"):
        assert legacy_field not in page



def test_image_hit_info_rules_are_persisted_synced_and_authoritative():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    page = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    api = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    web_html = read("services/api-control-plane/static/bot-web.html")
    web_js = read("services/api-control-plane/static/bot-web-v2.js")

    assert "TryParseHitInfoRules" in service
    assert "TryMatchHitInfo" in service
    assert "alternative (OR)" in service
    assert "排除规则" in service
    assert "rules.Alternatives" in service
    assert "rule.All(term => normalizedOcr.Contains(term))" in service
    assert "rules.Required" not in service and "rules.Excluded" not in service
    assert "An explicitly configured hit rule is authoritative" in service
    assert '["hit_info"] = pending.HitInfo' in service
    assert 'data["hit_info"]' in service
    assert "HitInfo = cloudHitInfo" in service
    assert "add column HitInfo text not null default ''" in service
    assert 'TextColumn("命中信息", "HitInfo"' in page
    assert "行与行之间是或" in page and "表示这些关键词必须同时出现在买家图片 OCR 中" in page
    assert "行内关键词必须全部命中" in page
    assert 'HitInfo = _hitInfo.Text' in page
    assert "_hitInfo.Text = item == null ? string.Empty : item.HitInfo ?? string.Empty" in page
    assert 'hit_info TEXT NOT NULL DEFAULT' in api
    assert 'hit_info: str = Field(default="", max_length=12016)' in api
    assert 'description: str = Field(default="", max_length=1200)' in api
    assert 'description = _safe_text(data.description, 1200)' in api
    assert 'if not description:' not in api.split('def web_image_knowledge_save(', 1)[1].split('@router.post("/api/bot-web/image-knowledge")', 1)[0]
    sync = api.split("def runtime_image_knowledge_sync(", 1)[1]
    assert '_safe_text(item.get("hit_info"), 12016)' in sync
    assert 'if not description:' not in sync
    assert "public const int MaxHitInfoChars = MaxOcrChars + 16;" in service
    assert '"hit_info": row["hit_info"] or ""' in api
    assert 'id="imageKnowledgeHitInfo"' in web_html
    assert "行与行之间是或" in web_html and "表示且" in web_html
    assert "音乐VIP|年卡|158元" in web_html
    assert 'maxlength="12016"' in web_html.split('id="imageKnowledgeHitInfo"', 1)[1].split("</textarea>", 1)[0]
    assert 'id="imageKnowledgeDescription"' in web_html
    assert 'required' not in web_html.split('id="imageKnowledgeDescription"', 1)[1].split("</textarea>", 1)[0]
    assert '请填写图片说明' not in web_js
    assert 'hit_info:$("imageKnowledgeHitInfo").value' in web_js
    assert '$("imageKnowledgeHitInfo").value=item.hit_info||""' in web_js



def test_successful_server_ocr_automatically_creates_enabled_image_knowledge_with_ai_or_ocr_fallback():
    ocr = read("src/Bot/ChromeNs/LocalOcrService.cs")
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    auto = read("src/Bot/ChromeNs/VisualImageKnowledgeAutoImportService.cs")
    image = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    app = read("src/Bot/App.xaml.cs")
    targets = read("src/Directory.Build.targets")

    assert "ChromeNs\\VisualImageKnowledgeAutoImportService.cs" in targets
    assert ocr.count("VisionImageCacheService.OnOcrCompleted(imagePath, sellerNick, shopKey") == 2
    assert "downloaded.NormalizedImageSha256, ocr.ImageSha256" in cache
    callback = cache.split("internal static void OnOcrCompleted", 1)[1].split("public static async Task<string> TryGetCachedImagePathAsync", 1)[0]
    assert "VisualKnowledgeLearningService.RecordOcrEvidence(" in cache
    assert "VisualImageKnowledgeAutoImportService.Enqueue(" in callback
    assert callback.index("VisualImageKnowledgeAutoImportService.Enqueue(") < callback.index("Task.Run(() =>")
    record_ocr = learning.split("internal static void RecordOcrEvidence(", 1)[1].split(
        "internal static void RecordSourceAttachmentReference(", 1
    )[0]
    assert "VisualImageKnowledgeAutoImportService.Enqueue(" in record_ocr
    assert 'Regex.IsMatch(ocr.ImageSha256.Trim(), "^[a-fA-F0-9]{64}$")' in record_ocr
    assert "服务端OCR完成后创建图片知识自动入库任务失败" in record_ocr
    assert "create table if not exists VisualImageKnowledgeAutoImportJob" in auto
    assert "RecoverStaleProcessing();" in auto
    assert "ProcessingLeaseMinutes = 5" in auto
    assert "ProcessingHeartbeatSeconds = 60" in auto
    assert "using (var heartbeat = new ProcessingHeartbeat(job.JobId, job.LeaseToken))" in auto
    assert "RefreshProcessingLease(jobId, leaseToken)" in auto
    assert "where JobId = ? and Status = ? and LeaseToken = ?" in auto
    assert "add column LeaseToken text not null default ''" in auto
    assert "DateTime.Now.AddMinutes(-ProcessingLeaseMinutes).Ticks" in auto
    assert "AiEndpointStore.GetVisionEnabledEndpoints()" in auto
    assert "改用完整OCR结果入库" in auto
    assert "BuildOcrFallbackHitInfo(job.OcrText)" in auto
    assert "if (!usedFallback && !VisualImageKnowledgeService.IsValidHitInfoRules(hitInfo))" in auto
    fallback = auto.split("private static string BuildOcrFallbackHitInfo(", 1)[1].split(
        "private static string RedactSensitiveText(", 1
    )[0]
    assert 'Regex.Replace(safeText, @"[\\r\\n]+", " ")' in fallback
    assert 'Regex.Replace(safeText, @"[:：]", " ")' in fallback
    assert "return Limit(safeText, MaxHitInfoChars);" in fallback
    assert '"任一命中：" + safeText' not in fallback
    assert 'string.Join("|", terms)' not in fallback
    assert "var description = usedFallback ? string.Empty : metadata.Description;" in auto
    assert "Description = Limit(description, VisualImageKnowledgeService.MaxDescriptionChars)" in auto
    assert "Enabled = true" in auto
    assert "VisualImageKnowledgeService.SaveAutomatic(" in auto
    assert "RecordKnowledgeLink(job, saved)" in auto
    assert "VisualKnowledgeLearningService.MarkObservationWithdrawn(" in auto
    assert "TryGetCachedImagePathAsync(" in auto
    assert "IsMessageKeyWithdrawn(" in auto
    retry = auto.split("private static bool MarkRetry(", 1)[1].split(
        "private static bool MarkTerminal(", 1
    )[0]
    assert '"retry"' in retry
    assert "LeaseToken = ''" in retry
    assert "where JobId = ? and Status = ? and LeaseToken = ?" in retry
    assert "job.Attempts >= MaxAttempts" not in retry
    assert "one-hour ceiling" in retry
    assert "VisualImageKnowledgeAutoImportService.InitializeForApp()" in app
    assert "internal static VisualImageKnowledgeEntry SaveAutomatic(" in image
    assert "if (existing != null)" in image
    assert "return null;" in image
    assert "Description.Length == 0" not in image




def test_auto_import_worker_lease_tokens_fence_reclaimed_jobs_and_old_mutations():
    auto = read("src/Bot/ChromeNs/VisualImageKnowledgeAutoImportService.cs")
    image = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    enqueue = auto.split("internal static void Enqueue(", 1)[1].split(
        "private static void EnsureSchema(", 1
    )[0]
    claim = auto.split("private static bool TryMarkProcessing(", 1)[1].split(
        "private static bool IsLeaseCurrent(", 1
    )[0]
    heartbeat = auto.split("private static void RefreshProcessingLease(", 1)[1].split(
        "public static void InitializeForApp(", 1
    )[0]
    recovery = auto.split("private static void RecoverStaleProcessing(", 1)[1].split(
        "private static bool MarkRetry(", 1
    )[0]
    retry = auto.split("private static bool MarkRetry(", 1)[1].split(
        "private static bool MarkTerminal(", 1
    )[0]
    terminal = auto.split("private static bool MarkTerminal(", 1)[1].split(
        "private static List<VisualImageKnowledgeAutoImportJob> SelectJobs(", 1
    )[0]
    process = auto.split("private static async Task ProcessJobAsync(", 1)[1].split(
        "private static bool RecordKnowledgeLink(", 1
    )[0]
    save = image.split("private static VisualImageKnowledgeEntry Save(", 1)[1].split(
        "public static bool Delete(", 1
    )[0]
    save_auto = image.split("internal static VisualImageKnowledgeEntry SaveAutomatic(", 1)[1].split(
        "internal static bool IsValidHitInfoRules(", 1
    )[0]

    assert "insert or ignore into VisualImageKnowledgeAutoImportJob" in enqueue
    assert "Status <> 'processing' or UpdatedAtTicks < ?" in enqueue
    assert "LeaseToken = ''" in enqueue
    assert 'Guid.NewGuid().ToString("N")' in claim
    assert "Attempts = Attempts + 1" in claim
    assert "NextAttemptAtTicks <= ?" in claim
    assert "job.LeaseToken = leaseToken;" in claim
    assert "LeaseToken = ?" in heartbeat
    assert "UpdatedAtTicks < ? and LeaseToken = ?" in recovery
    assert "LeaseToken = ''" in recovery
    assert "where JobId = ? and Status = ? and LeaseToken = ?" in retry
    assert "where JobId = ? and Status = ? and LeaseToken = ?" in terminal
    assert "ExecuteScalar<int>" in auto
    assert "if (!IsLeaseCurrent(job)) return;" in process
    assert process.index("if (!IsLeaseCurrent(job)) return;") < process.index(
        "VisualImageKnowledgeService.SaveAutomatic("
    )
    assert "job.JobId, job.LeaseToken" in process
    assert "requiredLeaseJobId" in save and "requiredLeaseToken" in save
    assert "ExecuteScalar<int>" in save
    assert "拒绝提交旧执行者的知识记录" in save
    assert "return Save(shop.ShopKey, seller, entry, sourceImagePath, leaseJobId, leaseToken);" in save_auto

    db = sqlite3.connect(":memory:")
    db.execute(
        "create table jobs (job_id text primary key, status text, attempts integer, "
        "next_attempt integer, updated_at integer, lease_token text, last_error text)"
    )
    db.execute(
        "insert into jobs values (?, ?, ?, ?, ?, ?, ?)",
        ("image-1", "pending", 0, 0, 0, "", ""),
    )

    claim_sql = (
        "update jobs set status = ?, attempts = attempts + 1, updated_at = ?, "
        "lease_token = ?, last_error = '' where job_id = ? "
        "and (status = ? or status = ?) and next_attempt <= ?"
    )
    assert db.execute(
        claim_sql, ("processing", 100, "old-worker", "image-1", "pending", "retry", 100)
    ).rowcount == 1

    # A stale enqueue must not revoke a lease renewed after its initial read.
    db.execute(
        "update jobs set updated_at = ? where job_id = ? and status = ? and lease_token = ?",
        (200, "image-1", "processing", "old-worker"),
    )
    enqueue_sql = (
        "update jobs set status = 'pending', lease_token = '', next_attempt = ?, updated_at = ? "
        "where job_id = ? and status not in ('completed','cancelled','suppressed') "
        "and (status <> 'processing' or updated_at < ?)"
    )
    assert db.execute(enqueue_sql, (201, 201, "image-1", 150)).rowcount == 0
    assert db.execute(
        "select status, lease_token from jobs where job_id = ?", ("image-1",)
    ).fetchone() == ("processing", "old-worker")

    # Simulate lease timeout and recovery, then a new worker claiming the same job.
    recovery_sql = (
        "update jobs set status = ?, lease_token = '', next_attempt = ?, updated_at = ?, "
        "last_error = ? where job_id = ? and status = ? and updated_at < ? and lease_token = ?"
    )
    assert db.execute(
        recovery_sql,
        ("retry", 200, 200, "lease expired", "image-1", "processing", 250, "old-worker"),
    ).rowcount == 1
    assert db.execute(
        claim_sql, ("processing", 251, "new-worker", "image-1", "pending", "retry", 251)
    ).rowcount == 1
    assert db.execute(
        claim_sql, ("processing", 252, "third-worker", "image-1", "pending", "retry", 252)
    ).rowcount == 0

    # The old worker's delayed heartbeat, retry, and terminal write are fenced out.
    assert db.execute(
        "update jobs set updated_at = ? where job_id = ? and status = ? and lease_token = ?",
        (260, "image-1", "processing", "old-worker"),
    ).rowcount == 0
    assert db.execute(
        "update jobs set status = ?, lease_token = '', next_attempt = ?, updated_at = ?, "
        "last_error = ? where job_id = ? and status = ? and lease_token = ?",
        ("retry", 300, 300, "old retry", "image-1", "processing", "old-worker"),
    ).rowcount == 0
    assert db.execute(
        "update jobs set status = ?, lease_token = '', updated_at = ?, last_error = ? "
        "where job_id = ? and status = ? and lease_token = ?",
        ("completed", 301, "", "image-1", "processing", "old-worker"),
    ).rowcount == 0

    # Only the currently leased worker can renew and complete the job.
    assert db.execute(
        "update jobs set updated_at = ? where job_id = ? and status = ? and lease_token = ?",
        (261, "image-1", "processing", "new-worker"),
    ).rowcount == 1
    assert db.execute(
        "update jobs set status = ?, lease_token = '', updated_at = ?, last_error = ? "
        "where job_id = ? and status = ? and lease_token = ?",
        ("completed", 302, "", "image-1", "processing", "new-worker"),
    ).rowcount == 1
    row = db.execute(
        "select status, lease_token from jobs where job_id = ?", ("image-1",)
    ).fetchone()
    assert row == ("completed", "")



def test_buyer_image_message_menu_imports_exact_shop_scoped_cached_original():
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    cache = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    bridge = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    assert 'Header = "导入图片知识"' in mirror
    assert "TryGetCachedImagePathAsync" in mirror
    assert "TryGetCachedImagePathAsync" in cache
    assert "ImportBuyerImage" in mirror
    assert "shell.OpenImageKnowledge(imagePath)" in bridge


def test_recent_visual_account_evidence_requires_real_image_flag_or_exact_placeholder():
    context = read("src/Bot/ChromeNs/RecentVisualContextService.cs")
    method = context.split("public static bool TryGetRecentAccountEvidence", 1)[1].split(
        "private static bool IsBotMarked", 1
    )[0]
    assert "turns[i].HasImage" in method
    assert 'string.Equals(text, "[图片]"' in method
    assert 'string.Equals(text, "【图片】"' in method
    assert 'string.Equals(text, "图片消息"' in method
    assert 'text.Contains("[图片]")' not in method
    assert 'text.Contains("【图片】")' not in method


def test_ocr_result_and_curated_image_knowledge_are_persisted_against_exact_buyer_message():
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    ocr_first = read("src/Bot/ChromeNs/OcrFirstKnowledgeDecisionService.cs")
    vision = read("src/Bot/ChromeNs/VisionRequestService.cs")
    for field in ("OcrImageSha256", "OcrText", "OcrConfidence", "OcrEngine",
                  "MatchedImageKnowledgeId", "ImageKnowledgeScore"):
        assert f"public {'double' if field in ('OcrConfidence', 'ImageKnowledgeScore') else 'string'} {field}" in learning
    assert "RecordOcrEvidence(" in learning
    assert 'where ShopKey=? and Seller=? and Buyer=? and MessageKey=?' in learning
    assert "VisualKnowledgeLearningService.RecordOcrEvidence(" in ocr_first
    assert "VisualImageKnowledgeService.TryMatch(" in ocr_first
    assert "VisualKnowledgeLearningService.RecordOcrEvidence(" in vision
    assert "alter table VisualKnowledgeObservationEntity add column OcrText text" in learning
    assert "if (!string.IsNullOrWhiteSpace(matchedImageKnowledgeId))" in learning
    assert "Empty input must not erase the already persisted message-to-image" in learning
    assert 'Status = withdrawn ? "图片已撤回" : "仅OCR证据"' in learning
    assert 'old.Status = "等待人工接待结束"' in learning


def test_visual_learning_restart_recovers_all_pending_observations_within_retention():
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    init = learning.split("private static void EnsureInitialized()", 1)[1].split(
        "private static void Schedule", 1
    )[0]
    resume = learning.split("private static bool ResumePending()", 1)[1].split(
        "private static void EnsureSchema", 1
    )[0]
    assert "InitSync" in init
    assert "Volatile.Read(ref _initialized)" in init
    assert "if (!ResumePending()) return;" in init
    assert "Volatile.Write(ref _initialized, 1)" in init
    assert "Cleanup();" in resume
    assert "DateTime.Now.AddDays(-ObservationRetentionDays).Ticks" in resume
    assert "limit \" + MaxObservations" in resume
    assert "ObservedAtTicks >= ?" not in resume
    assert "AddDays(-1)" not in resume
    assert "观察时间无效，需人工复核" in resume


def test_image_save_verifies_existing_and_temporary_files_before_atomic_commit():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    save = service.split("public static VisualImageKnowledgeEntry Save", 1)[1].split(
        "public static bool Delete", 1
    )[0]
    assert "ComputeSha256(targetPath)" in save
    assert "ComputeSha256(tempPath)" in save
    assert "原图在复制期间发生变化" in save
    assert "File.Replace(tempPath, targetPath, null)" in save
    assert "var replacedImage = false;" in save
    assert "现有图片记录引用了内容哈希不一致的文件" in save
    assert "(createdImage || replacedImage)" in save
    assert "old == null || !SamePath(old.ImagePath, targetPath)" in save

def test_image_knowledge_prioritizes_exact_identity_and_rejects_same_priority_ambiguity():
    service=read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    ocr=read("src/Bot/ChromeNs/OcrFirstKnowledgeDecisionService.cs")
    public=read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert 'var priority = exactImage ? 3 : matchMode == "hit_info" ? 2 : 1;' in service
    assert "bestScore - x.Item2 <= 0.05d" in service
    assert "ambiguous = true;" in service
    assert "if (ambiguousImageMatch)" in ocr
    assert "double.IsNaN(ocr.Confidence)" in ocr
    assert "observedEvidenceText ?? evidenceText" in public
    assert "query.ProductEvidenceConflict = true;" in public

def test_image_knowledge_entity_ids_cannot_escape_the_managed_image_root():
    source = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    save = source[source.index("public static VisualImageKnowledgeEntry Save("):source.index("public static bool Delete(")]
    assert "if (!IsSafeEntityId(entry.EntityId))" in save
    assert "if (!IsManagedImagePath(targetPath, imageRoot))" in save

    validator = source[source.index("private static bool IsSafeEntityId"):source.index("private static bool IsManagedImagePath")]
    assert "c == '-'" in validator and "c == '_'" in validator
    assert "c >= '0' && c <= '9'" in validator

def test_image_save_delete_and_cloud_cleanup_are_fenced_against_concurrent_restore():
    source = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    save = source.split("public static VisualImageKnowledgeEntry Save", 1)[1].split(
        "public static bool Delete", 1
    )[0]
    delete = source.split("public static bool Delete", 1)[1].split(
        "public static JObject BuildCloudSyncRequest", 1
    )[0]
    helper = source.split("private static void TryDeleteManagedImageIfUnreferenced", 1)[1].split(
        "private static void TryDeleteManagedImage(", 1
    )[0]

    assert "SameImageEntryState(old, currentOld)" in save
    assert "SameImageTombstoneState(oldTombstone, currentTombstone)" in save
    assert "图片知识在保存期间发生并发修改或删除" in save
    assert save.index("File.Copy(sourceImagePath, tempPath, false)") < save.index("DbHelper.Db.RunInTransaction")
    assert "TryDeleteManagedImageIfUnreferenced(targetPath, imageRoot, shop.ShopKey)" in save
    assert "TryDeleteManagedImageIfUnreferenced(old.ImagePath, imageRoot, shop.ShopKey)" in save
    assert "TryDeleteManagedImageIfUnreferenced(item.ImagePath, imageRoot, shop.ShopKey)" in delete
    assert '"where ShopKey = ? and ImagePath COLLATE NOCASE = ? limit 1"' in helper
    assert "shopKey ?? string.Empty, path" in helper
    assert "if (!referenced) TryDeleteManagedImage(path, root)" in helper
    assert "TryDeleteManagedImageIfUnreferenced(old.ImagePath, GetImageDirectory(shop), shop.ShopKey)" in source

def test_image_knowledge_can_open_knowledge_v2_records_that_reference_it():
    page = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    shell = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    assert 'CreateButton("查看关联知识")' in page
    assert "_openKnowledgeSearch(_selected.EntityId)" in page
    assert "OpenImageKnowledgeReferences)" in shell
    assert 'SelectNav("知识")' in shell
    assert "hub.ApplyGlobalSearch(imageKnowledgeId)" in shell


def test_auto_import_does_not_complete_a_withdrawn_image_until_revocation_is_durable():
    auto = read("src/Bot/ChromeNs/VisualImageKnowledgeAutoImportService.cs")
    drain = auto.split("private static async Task DrainAsync()", 1)[1].split(
        "private static async Task ProcessJobAsync", 1
    )[0]
    link = auto.split("private static bool RecordKnowledgeLink(", 1)[1].split(
        "private static bool TryFinalizeWithdrawnJob", 1
    )[0]
    assert "catch (Exception ex)" in drain
    assert "MarkRetry(job," in drain
    assert "if (withdrawn && !VisualKnowledgeLearningService.MarkObservationWithdrawn(" in link
    assert "throw new IOException(\"图片消息已撤回" in link
    assert link.index("MarkObservationWithdrawn") < link.index("throw new IOException")


def test_auto_import_withdrawal_exits_retry_until_observation_and_knowledge_v2_revocation_are_durable():
    auto = read("src/Bot/ChromeNs/VisualImageKnowledgeAutoImportService.cs")
    process = auto.split("private static async Task ProcessJobAsync", 1)[1].split(
        "private static bool RecordKnowledgeLink", 1
    )[0]
    finalize = auto.split("private static bool TryFinalizeWithdrawnJob", 1)[1].split(
        "private static async Task<AiMetadata>", 1
    )[0]
    link = auto.split("private static bool RecordKnowledgeLink", 1)[1].split(
        "private static bool TryFinalizeWithdrawnJob", 1
    )[0]
    assert process.count("TryFinalizeWithdrawnJob(job,") == 3
    assert "MarkTerminal(job, \"cancelled\"" in finalize
    assert finalize.index("MarkObservationWithdrawn") < finalize.index("MarkTerminal")
    assert "throw new IOException" in finalize
    assert "return withdrawn;" in link
    assert "MarkObservationWithdrawn" in link
    assert "existingWasWithdrawn ? \"cancelled\" : \"completed\"" in process
    assert "savedWasWithdrawn ? \"cancelled\" : \"completed\"" in process


def test_ocr_observation_write_rechecks_withdrawal_under_db_lock_and_tombstone_wins():
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    record = learning.split("internal static void RecordOcrEvidence(", 1)[1].split(
        "internal static void RecordSourceAttachmentReference(", 1
    )[0]
    assert record.index("withdrawn = VisionImageCacheService.IsMessageKeyWithdrawn(") < record.index(
        "lock (DbSync)"
    )
    assert record.index('string.Equals(entity.Status, "图片已撤回", StringComparison.Ordinal)') > record.index(
        "lock (DbSync)"
    )
    assert record.index("withdrawn = true;") < record.index("DbHelper.Db.RunInTransaction")
    assert "conn.InsertOrReplace(entity)" in record
    assert record.index("if (!withdrawn && !string.IsNullOrWhiteSpace(entity.VisionImageSha256)") < record.index(
        'if (withdrawn) entity.Status = "图片已撤回";'
    )
    assert 'if (withdrawn) entity.Status = "图片已撤回";' in record


def test_withdrawal_reports_failure_when_knowledge_v2_revoke_cannot_complete():
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    withdraw = learning.split("private static bool MarkObservationWithdrawnInScope(", 1)[1].split(
        "internal static bool TrySaveManualVisualKnowledge(", 1
    )[0]
    revoke = repository.split("internal static int DisableKnowledgeByWithdrawnImageEvidence(", 1)[1].split(
        "internal static bool TrySetEditorRecordsEnabled(", 1
    )[0]
    assert "var knowledgeV2Revoked = true;" in withdraw
    assert "knowledgeV2Revoked = false;" in withdraw
    assert "return knowledgeV2Revoked;" in withdraw
    assert "保留重试" in withdraw
    assert "throw new InvalidOperationException(\"图片撤回的Knowledge V2店铺作用域不匹配。\");" in revoke
    assert "KnowledgeEngineV2Service.ReplaceSnapshot(seller, null);" in revoke
    assert "if (disabled > 0) KnowledgeEngineV2Service.ReplaceSnapshot" not in revoke
    assert "idempotent retry must repair that stale cache" in revoke


def test_auto_import_requires_ocr_hash_to_match_exact_shop_scoped_message_image():
    auto = read("src/Bot/ChromeNs/VisualImageKnowledgeAutoImportService.cs")
    process = auto.split("private static async Task ProcessJobAsync", 1)[1].split(
        "private static bool RecordKnowledgeLink", 1
    )[0]
    assert 'Regex.IsMatch((job.OcrImageSha256 ?? string.Empty).Trim(), "^[a-fA-F0-9]{64}$")' in process
    assert "string.Equals(imageSha, job.OcrImageSha256.Trim(), StringComparison.OrdinalIgnoreCase)" in process
    assert process.index("ComputeSha256(imagePath)") < process.index("string.Equals(imageSha, job.OcrImageSha256.Trim()")
    assert process.index("string.Equals(imageSha, job.OcrImageSha256.Trim()") < process.index(
        "VisualImageKnowledgeService.FindByImageSha256("
    )
    assert "禁止把OCR结果关联到其他图片" in process



def test_manual_image_knowledge_runs_vision_ai_after_ocr_and_leaves_description_empty_on_fallback():
    page = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    auto = read("src/Bot/ChromeNs/VisualImageKnowledgeAutoImportService.cs")
    recognize = page.split("private async Task RecognizeImageAsync()", 1)[1].split(
        "private void SetEditorEnabled(bool enabled)", 1
    )[0]
    manual = auto.split("internal static async Task<Tuple<bool, string, string>> AnalyzeForManualAsync(", 1)[1].split(
        "private static async Task<AiMetadata> AnalyzeWithConfiguredVisionAiAsync(", 1
    )[0]
    assert "AnalyzeForManualAsync" in page
    assert recognize.index("LocalOcrService.TryRecognizeAsync") < recognize.index("AnalyzeForManualAsync")
    assert "_hitInfo.Text = metadata == null ? string.Empty : metadata.Item2 ?? string.Empty;" in recognize
    assert "_description.Text = metadata == null ? string.Empty : metadata.Item3 ?? string.Empty;" in recognize
    assert "BuildOcrFallbackHitInfo(ocrText)" in manual
    assert "var fallbackDescription = string.Empty;" in manual
    assert "RedactSensitiveText(ocrText)" not in manual
    assert "return Tuple.Create(false, fallbackHitInfo, fallbackDescription)" in manual
    process = auto.split("private static async Task ProcessJobAsync(", 1)[1].split(
        "private static bool RecordKnowledgeLink(", 1
    )[0]
    assert "var description = usedFallback ? string.Empty : metadata.Description;" in process
    assert "RedactSensitiveText(job.OcrText)" not in process


def test_image_knowledge_page_is_list_first_with_on_demand_original_preview_and_popup_editor():
    page = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    build = page.split("private void Build()", 1)[1].split("private static DataGridTextColumn TextColumn", 1)[0]
    assert 'ButtonColumn("原图", "查看"' in build
    assert 'ButtonColumn("操作", "编辑"' in build
    assert "SearchImages();" in build
    assert "OpenEditorWindow(null);" in build
    assert "KnowledgeEngineV2Semantics.Compact(haystack)" in page
    assert "StringSplitOptions.RemoveEmptyEntries" in page
    assert "previewBorder" not in page
    assert "private void ShowImagePreview(" in page
    assert 'CreateButton("查看图片")' in page
    assert "private UIElement BuildEditorContent()" in page
    assert "window.Content = BuildEditorContent();" in page


def test_auto_import_ocr_observation_link_is_committed_under_the_current_worker_lease():
    auto = read("src/Bot/ChromeNs/VisualImageKnowledgeAutoImportService.cs")
    learning = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    link = auto.split("private static bool RecordKnowledgeLink(", 1)[1].split(
        "private static bool TryFinalizeWithdrawnJob", 1
    )[0]
    record = learning.split("internal static void RecordOcrEvidence(", 1)[1].split(
        "internal static void RecordSourceAttachmentReference(", 1
    )[0]

    assert "job.EntityId" not in link
    assert "entry.EntityId, 1d, entry.Description ?? string.Empty, job.JobId, job.LeaseToken" in link
    assert "string leaseJobId = null, string leaseToken = null" in record
    assert "var leaseFenced = !string.IsNullOrWhiteSpace(leaseJobId)" in record
    assert "DbHelper.Db.RunInTransaction(conn =>" in record
    check = record.index("select count(1) from VisualImageKnowledgeAutoImportJob")
    write = record.index("conn.InsertOrReplace(entity)")
    assert check < write
    assert "拒绝旧执行者写入原始消息关联" in record
    assert "if (!leaseFenced && !withdrawn" in record


def test_image_knowledge_ai_descriptions_redact_personal_identifiers_and_ocr_fallback_stays_in_hit_info():
    auto = read("src/Bot/ChromeNs/VisualImageKnowledgeAutoImportService.cs")
    redact = auto.split("private static string RedactSensitiveText(", 1)[1].split(
        "private static string ExtractMessageContent(", 1
    )[0]
    manual = auto.split("internal static async Task<Tuple<bool, string, string>> AnalyzeForManualAsync(", 1)[1].split(
        "private static async Task<AiMetadata> AnalyzeWithConfiguredVisionAiAsync(", 1
    )[0]
    parse = auto.split("private static AiMetadata ParseMetadata(", 1)[1].split(
        "private static string NormalizeAiHitInfo(", 1
    )[0]
    assert "[邮箱已脱敏]" in redact
    assert "[手机号已脱敏]" in redact
    assert "[身份证号已脱敏]" in redact
    assert "var fallbackDescription = string.Empty;" in manual
    assert "BuildOcrFallbackHitInfo(ocrText)" in manual
    assert "RedactSensitiveText(Convert.ToString(obj[\"description\"]))" in parse
    normalize = auto.split("private static string NormalizeAiHitInfo(", 1)[1].split(
        "private static string BuildOcrFallbackHitInfo(", 1
    )[0]
    assert "RedactSensitiveText(value)" in normalize
    assert "BuildOcrFallbackHitInfo(job.OcrText)" in auto


def test_image_knowledge_list_refreshes_on_activation_and_after_durable_auto_import():
    page = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    worker = read("src/Bot/ChromeNs/VisualImageKnowledgeAutoImportService.cs")
    assert "Loaded += delegate" in page and "RefreshAutomatically();" in page
    assert "SubscribeAutoImportNotifications();" in page
    assert "UnsubscribeAutoImportNotifications();" in page
    assert "VisualImageKnowledgeAutoImportService.KnowledgeCreated += OnAutoImageKnowledgeCreated;" in page
    assert "VisualImageKnowledgeAutoImportService.KnowledgeCreated -= OnAutoImageKnowledgeCreated;" in page
    assert "private bool _autoImportRefreshPending;" in page
    assert "if (_editorWindow != null && _editorWindow.IsVisible)" in page
    assert "_autoImportRefreshPending = true;" in page
    assert "if (IsLoaded && _autoImportRefreshPending)" in page
    assert "internal static event Action<string> KnowledgeCreated;" in worker
    assert "NotifyKnowledgeCreated(job.ShopKey);" in worker
    assert worker.index("if (!MarkTerminal(job, savedWasWithdrawn") < worker.index("NotifyKnowledgeCreated(job.ShopKey);")
    automatic = page.split("private void RefreshAutomatically()", 1)[1].split(
        "private void SubscribeAutoImportNotifications()", 1
    )[0]
    assert "if (_editorWindow != null && _editorWindow.IsVisible) return;" in automatic
    assert "RefreshList(false);" in automatic
    refresh = page.split("private void RefreshList(bool allowEditorClose)", 1)[1].split(
        "private void Build()", 1
    )[0]
    assert "if (_listLoading) return;" in refresh
    assert "_listLoading = true;" in refresh
    assert "_listLoading = false;" in refresh
    assert "if (!allowEditorClose) return;" in refresh


def test_image_knowledge_preview_uses_explicit_row_binding_and_isolated_decoder():
    page = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    column = page.split("private static DataGridTemplateColumn ButtonColumn(", 1)[1].split(
        "private void SetListEnabled(", 1
    )[0]
    handlers = page.split("private static VisualImageKnowledgeEntry ResolveRowEntry(", 1)[1].split(
        "private void OpenEditorWindow(", 1
    )[0]
    preview = page.split("private void ShowImagePreview(", 1)[1].split(
        "private static Button CreateButton(", 1
    )[0]
    assert "factory.SetBinding(FrameworkElement.TagProperty, new System.Windows.Data.Binding());" in column
    assert "button.Tag as VisualImageKnowledgeEntry" in handlers
    assert "button.DataContext as VisualImageKnowledgeEntry" in handlers
    assert "_grid.SelectedItem = item;" in handlers
    assert "没有可用的本地原图" in handlers
    assert "BitmapDecoder.Create(" in preview
    assert "BitmapCacheOption.OnLoad" in preview
    assert "BitmapCreateOptions.IgnoreColorProfile" in preview
    assert "WindowStartupLocation.CenterScreen" in preview
    assert "KnowledgeV2ControlStyle.ApplyWorkspaceWindow(preview)" not in preview
    assert "Log.Info(\"图片知识原图解码失败：" in preview
    assert "Log.Info(\"图片知识预览窗口初始化失败：" in preview


def test_windows_image_knowledge_lifecycle_script_uses_powershell_51_safe_boolean_assertions_and_tests_or_and_matcher():
    script = read("tests/windows/test-visual-image-knowledge-lifecycle.ps1")
    assert "param([bool]$Condition, [string]$Message)" in script
    assert "Assert-True (" in script
    assert "Assert-True -Condition {" not in script
    assert "Any one complete OR row matches when every AND term is present" in script
    assert "A partial row does not match when one AND term is missing" in script
    assert "Terms from separate OR rows cannot be combined" in script
    assert "Full-width vertical bars are accepted as AND separators" in script
    assert "Legacy exclusion rules fail closed" in script

