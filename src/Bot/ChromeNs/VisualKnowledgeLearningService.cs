using Bot.ChatRecord;
using Bot.Common;
using BotLib;
using BotLib.Db.Sqlite;
using Bot.ShopScope;
using Bot.Knowledge;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Bot.ChromeNs
{
    internal sealed class VisualKnowledgeObservationEntity
    {
        [PrimaryKey] public string EntityId { get; set; }
        public string ShopKey { get; set; }
        public string Seller { get; set; }
        public string Buyer { get; set; }
        public string MessageKey { get; set; }
        public string VisualQuestion { get; set; }
        public string VisualSummary { get; set; }
        public string VisualTags { get; set; }
        public string GeneratedAnswer { get; set; }
        public string OcrImageSha256 { get; set; }
        public string SourceAttachmentId { get; set; }
        public string SourceAttachmentSha256 { get; set; }
        public string SourceAttachmentMime { get; set; }
        public long SourceAttachmentBytes { get; set; }
        public long SourceAttachmentStoredAtTicks { get; set; }
        public string VisionImageSha256 { get; set; }
        public string OcrText { get; set; }
        public double OcrConfidence { get; set; }
        public string OcrEngine { get; set; }
        public string MatchedImageKnowledgeId { get; set; }
        public double ImageKnowledgeScore { get; set; }
        public string Status { get; set;}
        public string LearnedKnowledgeId { get; set; }
        public long ObservedAtTicks { get; set; }
        public long UpdatedAtTicks { get; set; }
    }

    internal sealed class VisualKnowledgeEntryEntity
    {
        [PrimaryKey] public string EntityId { get; set; }
        public string ShopKey { get; set; }
        public string Seller { get; set; }
        public string VisualQuestion { get; set; }
        public string VisualSummary { get; set; }
        public string VisualTags { get; set; }
        public string Answer { get; set; }
        public string SourceType { get; set; }
        public int Confirmations { get; set; }
        public bool Enabled { get; set; }
        public long CreatedAtTicks { get; set; }
        public long UpdatedAtTicks { get; set; }
    }

    internal sealed class VisualKnowledgeMatch
    {
        public string KnowledgeId { get; set; }
        public string Answer { get; set; }
        public string VisualQuestion { get; set; }
        public string VisualSummary { get; set; }
        public string VisualTags { get; set; }
        public double Score { get; set; }
    }

    internal static class VisualKnowledgeLearningService
    {
        public const int BuyerQuietMinutes = 5;
        public const int SellerQuietSeconds = 30;
        public const int ObservationRetentionDays = 30;
        public const int MaxObservations = 2000;
        public const int MaxKnowledgeEntriesPerSeller = 500;
        public const double MatchThreshold = 0.74;

        private static readonly object DbSync = new object();
        private static readonly object InitSync = new object();
        private static readonly object TimerScheduleSync = new object();
        private static readonly ConcurrentDictionary<string, Timer> Timers =
            new ConcurrentDictionary<string, Timer>(StringComparer.Ordinal);
        private static int _initialized;
        private static int _schemaReady;

        internal static void RecordOcrEvidence(
            string shopKey, string seller, string buyer, QNChatMessage message, string messageKey,
            LocalOcrResult ocr, string matchedImageKnowledgeId, double imageKnowledgeScore,
            string matchedImageDescription, string leaseJobId = null, string leaseToken = null)
        {
            shopKey = Clean(shopKey, 200);
            seller = Clean(seller, 160);
            buyer = Clean(buyer, 160);
            messageKey = Clean(messageKey, 500);
            if (shopKey.Length == 0 || seller.Length == 0 || buyer.Length == 0
                || messageKey.Length == 0 || ocr == null || !ocr.Success) return;
            var leaseFenced = !string.IsNullOrWhiteSpace(leaseJobId)
                || !string.IsNullOrWhiteSpace(leaseToken);
            if (leaseFenced && (string.IsNullOrWhiteSpace(leaseJobId)
                || string.IsNullOrWhiteSpace(leaseToken)))
                throw new InvalidOperationException("图片OCR证据关联缺少完整任务租约。");
            EnsureInitialized();
            BackfillLegacyShopRows(shopKey, seller);
            var observedAt = GetMessageTime(message);
            if (observedAt == DateTime.MinValue || observedAt > DateTime.Now.AddMinutes(2))
                observedAt = DateTime.Now;
            // Fast check captures an in-memory withdrawal signal. The row status is
            // checked again under DbSync below so a concurrently committed tombstone wins.
            var withdrawn = VisionImageCacheService.IsMessageKeyWithdrawn(
                seller, buyer, messageKey, shopKey);
            lock (DbSync)
            {
                var entity = SelectObservations(
                    "where ShopKey=? and Seller=? and Buyer=? and MessageKey=? order by UpdatedAtTicks desc limit 1",
                    shopKey, seller, buyer, messageKey).FirstOrDefault();
                if (entity != null
                    && string.Equals(entity.Status, "图片已撤回", StringComparison.Ordinal))
                    withdrawn = true;
                if (entity == null)
                {
                    entity = new VisualKnowledgeObservationEntity
                    {
                        EntityId = Guid.NewGuid().ToString("N"),
                        ShopKey = shopKey,
                        Seller = seller,
                        Buyer = buyer,
                        MessageKey = messageKey,
                        ObservedAtTicks = observedAt.Ticks,
                        Status = withdrawn ? "图片已撤回" : "仅OCR证据",
                        LearnedKnowledgeId = string.Empty
                    };
                }
                entity.OcrImageSha256 = Clean(ocr.ImageSha256, 64);
                entity.OcrText = Clean(ocr.Text, 12000);
                entity.OcrConfidence = NormalizeConfidence(ocr.Confidence);
                entity.OcrEngine = Clean(ocr.Engine, 80);
                // A later multimodal OCR pass may not carry the earlier OCR-first match
                // object. Empty input must not erase the already persisted message-to-image
                // knowledge link.
                if (!string.IsNullOrWhiteSpace(matchedImageKnowledgeId))
                {
                    entity.MatchedImageKnowledgeId = Clean(matchedImageKnowledgeId, 80);
                    entity.ImageKnowledgeScore = double.IsNaN(imageKnowledgeScore) || double.IsInfinity(imageKnowledgeScore)
                        ? 0d : Math.Max(0d, Math.Min(1d, imageKnowledgeScore));
                }
                if (string.IsNullOrWhiteSpace(entity.VisualSummary)
                    && !string.IsNullOrWhiteSpace(matchedImageDescription))
                    entity.VisualSummary = Redact(Clean(matchedImageDescription, 1600));
                if (!string.IsNullOrWhiteSpace(matchedImageKnowledgeId)
                    && (entity.VisualTags ?? string.Empty).IndexOf("image-knowledge", StringComparison.OrdinalIgnoreCase) < 0)
                    entity.VisualTags = NormalizeTags((entity.VisualTags ?? string.Empty) + ",image-knowledge");
                if (!withdrawn && string.Equals(entity.Status, "仅原图附件证据", StringComparison.Ordinal))
                    entity.Status = "仅OCR证据";
                if (!withdrawn && !string.IsNullOrWhiteSpace(entity.VisionImageSha256)
                    && !string.Equals(entity.VisionImageSha256, entity.OcrImageSha256, StringComparison.OrdinalIgnoreCase))
                    entity.Status = "原始附件与OCR图像不一致";
                // Withdrawal is terminal and outranks every OCR/attachment diagnostic.
                if (withdrawn) entity.Status = "图片已撤回";
                entity.UpdatedAtTicks = DateTime.Now.Ticks;
                DbHelper.Db.RunInTransaction(conn =>
                {
                    // The OCR-to-message-to-knowledge edge is committed only while the
                    // exact auto-import worker still owns its durable lease. This closes
                    // the check-then-write race after image knowledge has been saved.
                    if (leaseFenced)
                    {
                        var activeLease = conn.ExecuteScalar<int>(
                            "select count(1) from VisualImageKnowledgeAutoImportJob where JobId = ? and Status = ? and LeaseToken = ?",
                            leaseJobId, "processing", leaseToken);
                        if (activeLease != 1)
                            throw new OperationCanceledException("图片OCR证据关联任务租约已失效，拒绝旧执行者写入原始消息关联。");
                    }
                    conn.InsertOrReplace(entity);
                });
            }

            // One authoritative post-OCR enqueue point covers every server OCR path
            // (OCR-first decisions, multimodal vision requests and cache prewarm).
            // The durable queue is keyed by ShopKey + native message key, so callers
            // that also enqueue from the cache callback remain idempotent.
            if (!leaseFenced && !withdrawn && !string.IsNullOrWhiteSpace(ocr.ImageSha256)
                && Regex.IsMatch(ocr.ImageSha256.Trim(), "^[a-fA-F0-9]{64}$"))
            {
                try
                {
                    VisualImageKnowledgeAutoImportService.Enqueue(
                        shopKey, seller, buyer, messageKey, ocr);
                }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("服务端OCR完成后创建图片知识自动入库任务失败: "
                        + ex.GetType().Name + " " + Clean(ex.Message, 160), 10);
                }
            }
        }

        internal static void RecordSourceAttachmentReference(
            string shopKey, string seller, string buyer, string messageKey,
            string attachmentId, string sourceSha256, string sourceMime, long sourceBytes,
            string normalizedImageSha256, long storedAtTicks)
        {
            var exactShopKey = Clean(shopKey, 200);
            var exactSeller = Clean(seller, 160);
            var shop = ShopContextLocator.ResolveRuntimeByShopKey(exactShopKey);
            if (shop == null
                || !string.Equals(shop.ShopKey, exactShopKey, StringComparison.Ordinal)
                || !string.Equals((shop.SellerNick ?? string.Empty).Trim(), exactSeller, StringComparison.Ordinal))
                throw new InvalidOperationException("原始图片附件引用无法绑定唯一店铺作用域。");
            using (ShopSettingsScope.Enter(shop, false))
                RecordSourceAttachmentReferenceInScope(
                    exactShopKey, exactSeller, buyer, messageKey, attachmentId,
                    sourceSha256, sourceMime, sourceBytes, normalizedImageSha256, storedAtTicks);
        }

        private static void RecordSourceAttachmentReferenceInScope(
            string shopKey, string seller, string buyer, string messageKey,
            string attachmentId, string sourceSha256, string sourceMime, long sourceBytes,
            string normalizedImageSha256, long storedAtTicks)
        {
            shopKey = Clean(shopKey, 200);
            seller = Clean(seller, 160);
            buyer = Clean(buyer, 160);
            messageKey = Clean(messageKey, 500);
            attachmentId = Clean(attachmentId, 64).ToLowerInvariant();
            sourceSha256 = Clean(sourceSha256, 64).ToLowerInvariant();
            sourceMime = Clean(sourceMime, 40).ToLowerInvariant();
            normalizedImageSha256 = Clean(normalizedImageSha256, 64).ToLowerInvariant();
            if (shopKey.Length == 0 || seller.Length == 0 || buyer.Length == 0 || messageKey.Length == 0
                || !Regex.IsMatch(attachmentId, "^[a-f0-9]{64}$")
                || !Regex.IsMatch(sourceSha256, "^[a-f0-9]{64}$")
                || !Regex.IsMatch(normalizedImageSha256, "^[a-f0-9]{64}$")
                || !sourceMime.StartsWith("image/", StringComparison.Ordinal)
                || sourceBytes <= 0 || sourceBytes > 20L * 1024L * 1024L
                || !VisionImageCacheService.IsSourceAttachmentCurrent(
                    shopKey, seller, messageKey, attachmentId, sourceSha256))
                throw new InvalidOperationException("原始图片附件引用未通过店铺、消息、哈希或文件存在性校验。");

            EnsureInitialized();
            BackfillLegacyShopRows(shopKey, seller);
            lock (DbSync)
            {
                // Recheck under the same database lock as the withdrawal tombstone write.
                // The caller also holds the attachment file lease, so a concurrent delete
                // cannot race this reference commit or resurrect a withdrawn source.
                var withdrawn = VisionImageCacheService.IsMessageKeyWithdrawn(
                    seller, buyer, messageKey, shopKey);
                if (withdrawn) return;
                var entity = SelectObservations(
                    "where ShopKey=? and Seller=? and Buyer=? and MessageKey=? order by UpdatedAtTicks desc limit 1",
                    shopKey, seller, buyer, messageKey).FirstOrDefault();
                if (entity == null)
                {
                    entity = new VisualKnowledgeObservationEntity
                    {
                        EntityId = Guid.NewGuid().ToString("N"),
                        ShopKey = shopKey,
                        Seller = seller,
                        Buyer = buyer,
                        MessageKey = messageKey,
                        ObservedAtTicks = DateTime.Now.Ticks,
                        Status = withdrawn ? "图片已撤回" : "仅原图附件证据",
                        LearnedKnowledgeId = string.Empty
                    };
                }
                if (!string.IsNullOrWhiteSpace(entity.SourceAttachmentSha256)
                    && !string.Equals(entity.SourceAttachmentSha256, sourceSha256, StringComparison.OrdinalIgnoreCase))
                {
                    entity.SourceAttachmentId = string.Empty;
                    entity.SourceAttachmentSha256 = string.Empty;
                    entity.SourceAttachmentMime = string.Empty;
                    entity.SourceAttachmentBytes = 0;
                    entity.SourceAttachmentStoredAtTicks = 0;
                    entity.VisionImageSha256 = string.Empty;
                    entity.Status = withdrawn ? "图片已撤回" : "原始附件身份冲突";
                }
                else
                {
                    entity.SourceAttachmentId = attachmentId;
                    entity.SourceAttachmentSha256 = sourceSha256;
                    entity.SourceAttachmentMime = sourceMime;
                    entity.SourceAttachmentBytes = sourceBytes;
                    entity.SourceAttachmentStoredAtTicks = storedAtTicks > 0 ? storedAtTicks : DateTime.UtcNow.Ticks;
                    entity.VisionImageSha256 = normalizedImageSha256;
                    if (withdrawn) entity.Status = "图片已撤回";
                    else if (string.IsNullOrWhiteSpace(entity.Status)
                        || string.Equals(entity.Status, "原始附件不可验证", StringComparison.Ordinal))
                        entity.Status = "仅原图附件证据";
                }
                entity.UpdatedAtTicks = DateTime.Now.Ticks;
                DbHelper.Db.SaveRecordsInTransaction(new List<object> { entity });
            }
        }

        internal static void MarkSourceAttachmentDeleted(string shopKey, string seller, string messageKey)
        {
            shopKey = Clean(shopKey, 200);
            seller = Clean(seller, 160);
            messageKey = Clean(messageKey, 500);
            if (shopKey.Length == 0 || seller.Length == 0 || messageKey.Length == 0) return;
            try
            {
                EnsureSchema();
                lock (DbSync)
                {
                    var rows = SelectObservations(
                        "where ShopKey=? and Seller=? and MessageKey=? and Status=?",
                        shopKey, seller, messageKey, "图片已撤回");
                    var updates = new List<object>();
                    foreach (var row in rows)
                    {
                        // Keep the digest/MIME/size as an audit tombstone, but remove the
                        // local file pointer so future cleanup does not revisit it forever.
                        row.SourceAttachmentId = string.Empty;
                        row.UpdatedAtTicks = DateTime.Now.Ticks;
                        updates.Add(row);
                    }
                    if (updates.Count > 0) DbHelper.Db.SaveRecordsInTransaction(updates);
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("写入已撤回原始附件清理回执失败: " + ex.GetType().Name, 10);
            }
        }

        internal static void CleanupWithdrawnSourceAttachments(string shopKey)
        {
            shopKey = Clean(shopKey, 200);
            if (shopKey.Length == 0) return;
            ShopContext shop;
            try
            {
                // Resolve the persisted profile by its exact ShopKey. This also works
                // after restart while the corresponding Qianniu window is offline.
                shop = ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
                if (shop == null || !string.Equals(shop.ShopKey, shopKey, StringComparison.Ordinal))
                    return;
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("无法按精确ShopKey恢复图片附件清理作用域: " + ex.GetType().Name, 10);
                return;
            }

            using (ShopSettingsScope.Enter(shop, false))
            {
                List<VisualKnowledgeObservationEntity> pending;
                try
                {
                    EnsureSchema();
                    lock (DbSync)
                    {
                        pending = SelectObservations(
                            "where ShopKey=? and Status=? and coalesce(SourceAttachmentId,'') <> ''",
                            shopKey, "图片已撤回");
                    }
                }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("读取待清理的已撤回原图附件失败: " + ex.GetType().Name, 10);
                    return;
                }
                foreach (var row in pending)
                {
                    if (row == null || string.IsNullOrWhiteSpace(row.Seller) || string.IsNullOrWhiteSpace(row.MessageKey))
                        continue;
                    if (VisionImageCacheService.DeleteSourceAttachment(shopKey, row.Seller, row.MessageKey))
                        MarkSourceAttachmentDeleted(shopKey, row.Seller, row.MessageKey);
                }
            }
        }

        internal static bool TryMarkSourceAttachmentExpired(
            string shopKey, string attachmentId, DateTime retentionCutoffUtc, DateTime attachmentLastWriteUtc)
        {
            shopKey = Clean(shopKey, 200);
            attachmentId = Clean(attachmentId, 64).ToLowerInvariant();
            if (shopKey.Length == 0 || !Regex.IsMatch(attachmentId, "^[a-f0-9]{64}$"))
                return false;
            ShopContext shop;
            try
            {
                shop = ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
                if (shop == null || !string.Equals(shop.ShopKey, shopKey, StringComparison.Ordinal))
                    return false;
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("无法按精确ShopKey检查原图附件过期条件: " + ex.GetType().Name, 10);
                return false;
            }

            using (ShopSettingsScope.Enter(shop, false))
            {
                try
                {
                    EnsureSchema();
                    lock (DbSync)
                    {
                        var rows = SelectObservations(
                            "where ShopKey=? and SourceAttachmentId=?",
                            shopKey, attachmentId);
                        var cutoffUtc = retentionCutoffUtc.ToUniversalTime();
                        if (rows.Count == 0)
                            return attachmentLastWriteUtc.ToUniversalTime() <= cutoffUtc;
                        var cutoffTicks = cutoffUtc.Ticks;
                        foreach (var row in rows)
                        {
                            if (row == null) return false;
                            if (string.Equals(row.Status, "图片已撤回", StringComparison.Ordinal))
                                continue;
                            // A still-running manual-learning timer owns its source evidence.
                            // Once the 30-day retention window expires, stale observations
                            // without an active learner can release the bytes regardless of
                            // whether they were eventually learned or remained OCR-only.
                            if (string.Equals(row.Status, "等待人工接待结束", StringComparison.Ordinal)
                                && Timers.ContainsKey(row.EntityId))
                                return false;
                            var knownStatus = string.Equals(row.Status, "仅OCR证据", StringComparison.Ordinal)
                                || string.Equals(row.Status, "仅原图附件证据", StringComparison.Ordinal)
                                || string.Equals(row.Status, "原始附件不可验证", StringComparison.Ordinal)
                                || string.Equals(row.Status, "原始附件与OCR图像不一致", StringComparison.Ordinal)
                                || string.Equals(row.Status, "等待人工接待结束", StringComparison.Ordinal)
                                || string.Equals(row.Status, "已学习", StringComparison.Ordinal)
                                || string.Equals(row.Status, "已通过人工即时回复学习", StringComparison.Ordinal);
                            var storedAtTicks = row.SourceAttachmentStoredAtTicks > 0
                                ? row.SourceAttachmentStoredAtTicks
                                : attachmentLastWriteUtc.ToUniversalTime().Ticks;
                            if (!knownStatus || storedAtTicks <= 0 || storedAtTicks > cutoffTicks)
                                return false;
                        }

                        // Keep SHA/MIME/size/timestamp as immutable audit metadata, but clear
                        // the file pointer before deletion so a failed delete is safely retried
                        // later as an unreferenced file rather than a broken active evidence link.
                        var updates = new List<object>();
                        foreach (var row in rows)
                        {
                            row.SourceAttachmentId = string.Empty;
                            row.UpdatedAtTicks = DateTime.Now.Ticks;
                            updates.Add(row);
                        }
                        DbHelper.Db.SaveRecordsInTransaction(updates);
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("释放已完成视觉学习的过期原图附件引用失败: " + ex.GetType().Name, 10);
                    return false;
                }
            }
        }

        internal static void RecordSourceAttachmentUnavailable(
            string shopKey, string seller, string buyer, string messageKey)
        {
            var exactShopKey = Clean(shopKey, 200);
            var exactSeller = Clean(seller, 160);
            var shop = ShopContextLocator.ResolveRuntimeByShopKey(exactShopKey);
            if (shop == null
                || !string.Equals(shop.ShopKey, exactShopKey, StringComparison.Ordinal)
                || !string.Equals((shop.SellerNick ?? string.Empty).Trim(), exactSeller, StringComparison.Ordinal))
                return;
            using (ShopSettingsScope.Enter(shop, false))
                RecordSourceAttachmentUnavailableInScope(exactShopKey, exactSeller, buyer, messageKey);
        }

        private static void RecordSourceAttachmentUnavailableInScope(
            string shopKey, string seller, string buyer, string messageKey)
        {
            shopKey = Clean(shopKey, 200);
            seller = Clean(seller, 160);
            buyer = Clean(buyer, 160);
            messageKey = Clean(messageKey, 500);
            if (shopKey.Length == 0 || seller.Length == 0 || buyer.Length == 0 || messageKey.Length == 0)
                return;
            try
            {
                EnsureInitialized();
                lock (DbSync)
                {
                    var entity = SelectObservations(
                        "where ShopKey=? and Seller=? and Buyer=? and MessageKey=? order by UpdatedAtTicks desc limit 1",
                        shopKey, seller, buyer, messageKey).FirstOrDefault();
                    if (entity == null) return;
                    entity.SourceAttachmentId = string.Empty;
                    entity.SourceAttachmentSha256 = string.Empty;
                    entity.SourceAttachmentMime = string.Empty;
                    entity.SourceAttachmentBytes = 0;
                    entity.SourceAttachmentStoredAtTicks = 0;
                    entity.VisionImageSha256 = string.Empty;
                    if (!string.Equals(entity.Status, "图片已撤回", StringComparison.Ordinal))
                        entity.Status = "原始附件不可验证";
                    entity.UpdatedAtTicks = DateTime.Now.Ticks;
                    DbHelper.Db.SaveRecordsInTransaction(new List<object> { entity });
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("原始图片附件失效状态写入失败: " + ex.GetType().Name, 10);
            }
        }

        public static void RecordVisionAnalysis(
            string shopKey,
            string seller,
            string buyer,
            QNChatMessage message,
            string messageKey,
            string visualQuestion,
            string visualSummary,
            string visualTags,
            string generatedAnswer)
        {
            shopKey = Clean(shopKey, 200);
            seller = Clean(seller, 160);
            buyer = Clean(buyer, 160);
            visualQuestion = Clean(visualQuestion, 500);
            visualSummary = Redact(Clean(visualSummary, 1600));
            visualTags = NormalizeTags(Redact(visualTags));
            generatedAnswer = Clean(generatedAnswer, 1200);
            if (shopKey.Length == 0 || seller.Length == 0 || buyer.Length == 0 || visualSummary.Length == 0) return;

            EnsureInitialized();
            BackfillLegacyShopRows(shopKey, seller);
            var withdrawn = VisionImageCacheService.IsMessageKeyWithdrawn(
                seller, buyer, messageKey, shopKey);
            var observedAt = GetMessageTime(message);
            if (observedAt == DateTime.MinValue || observedAt > DateTime.Now.AddMinutes(2)) observedAt = DateTime.Now;
            var entity = new VisualKnowledgeObservationEntity
            {
                EntityId = Guid.NewGuid().ToString("N"),
                ShopKey = shopKey,
                Seller = seller,
                Buyer = buyer,
                MessageKey = Clean(messageKey, 500),
                VisualQuestion = visualQuestion,
                VisualSummary = visualSummary,
                VisualTags = visualTags,
                GeneratedAnswer = generatedAnswer,
                Status = withdrawn ? "图片已撤回" : "等待人工接待结束",
                LearnedKnowledgeId = string.Empty,
                ObservedAtTicks = observedAt.Ticks,
                UpdatedAtTicks = DateTime.Now.Ticks
            };

            lock (DbSync)
            {
                if (!string.IsNullOrWhiteSpace(entity.MessageKey))
                {
                    var old = SelectObservations("where ShopKey = ? and Seller = ? and Buyer = ? and MessageKey = ? order by UpdatedAtTicks desc limit 1",
                        shopKey, seller, buyer, entity.MessageKey).FirstOrDefault();
                    if (old != null)
                    {
                        old.VisualQuestion = entity.VisualQuestion;
                        old.VisualSummary = entity.VisualSummary;
                        old.VisualTags = entity.VisualTags;
                        old.GeneratedAnswer = entity.GeneratedAnswer;
                        if (withdrawn) old.Status = "图片已撤回";
                        else if (string.Equals(old.Status, "仅OCR证据", StringComparison.Ordinal)
                            || string.Equals(old.Status, "仅原图附件证据", StringComparison.Ordinal))
                            old.Status = "等待人工接待结束";
                        if (!string.IsNullOrWhiteSpace(old.VisionImageSha256)
                            && !string.Equals(old.VisionImageSha256, old.OcrImageSha256, StringComparison.OrdinalIgnoreCase))
                            old.Status = "原始附件与OCR图像不一致";
                        old.UpdatedAtTicks = DateTime.Now.Ticks;
                        entity = old;
                    }
                }
                DbHelper.Db.SaveRecordsInTransaction(new List<object> { entity });
            }
            if (string.Equals(entity.Status, "等待人工接待结束", StringComparison.Ordinal))
                Schedule(entity.EntityId, TimeSpan.FromMinutes(BuyerQuietMinutes));
            Cleanup();
            Log.Info("已记录视觉知识学习候选: seller=" + seller + ", buyer=" + buyer + ", summary=" + Short(visualSummary, 120));
        }

        internal static string BuildImageMessageEvidenceReference(string shopKey, string messageKey)
        {
            shopKey = shopKey ?? string.Empty;
            messageKey = messageKey ?? string.Empty;
            if (string.IsNullOrWhiteSpace(shopKey) || string.IsNullOrWhiteSpace(messageKey)) return string.Empty;
            // Preserve the exact canonical bytes used by the original evidence builder.
            var canonical = "image-message|" + shopKey + "|" + messageKey;
            using (var sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(canonical)))
                    .Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        // Revalidate the exact source observation and current curated image match at
        // the Knowledge V2 commit boundary. The model never supplies these identifiers.
        internal static bool IsCurrentMatchedImageEvidence(
            string shopKey, string seller, string imageKnowledgeId, string imageMessageRef,
            string expectedImageSha256 = null)
        {
            shopKey = Clean(shopKey, 200);
            seller = Clean(seller, 160);
            imageKnowledgeId = Clean(imageKnowledgeId, 80);
            imageMessageRef = Clean(imageMessageRef, 64).ToLowerInvariant();
            if (shopKey.Length == 0 || seller.Length == 0 || imageKnowledgeId.Length == 0
                || !Regex.IsMatch(imageMessageRef, "^[a-f0-9]{64}$"))
                return false;

            VisualKnowledgeObservationEntity observation;
            try
            {
                EnsureInitialized();
                lock (DbSync)
                {
                    var candidates = SelectObservations(
                        "where ShopKey = ? and Seller = ? and MatchedImageKnowledgeId = ?",
                        shopKey, seller, imageKnowledgeId)
                        .Where(x => x != null
                            && !string.IsNullOrWhiteSpace(x.MessageKey)
                            && string.Equals(BuildImageMessageEvidenceReference(shopKey, x.MessageKey),
                                imageMessageRef, StringComparison.Ordinal))
                        .ToList();
                    if (candidates.Count == 0
                        || candidates.Any(x => string.Equals(x.Status, "图片已撤回", StringComparison.Ordinal)))
                        return false;
                    observation = candidates.OrderByDescending(x => x.UpdatedAtTicks)
                        .ThenByDescending(x => x.ObservedAtTicks).FirstOrDefault();
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("复核Knowledge V2图片来源失败，按缺少证据处理：" + ex.GetType().Name, 10);
                return false;
            }

            if (!HasCurrentSourceAttachment(observation)
                || !string.Equals(observation.ShopKey, shopKey, StringComparison.Ordinal)
                || !string.Equals(observation.Seller, seller, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(expectedImageSha256)
                    && !string.Equals(observation.OcrImageSha256, expectedImageSha256,
                        StringComparison.OrdinalIgnoreCase))
                || IsObservationWithdrawn(shopKey, seller, observation.Buyer, observation.MessageKey)
                || VisionImageCacheService.IsMessageKeyWithdrawn(
                    seller, observation.Buyer, observation.MessageKey, shopKey))
                return false;

            VisualImageKnowledgeMatch currentMatch;
            return VisualImageKnowledgeService.TryMatch(
                    shopKey, seller, observation.OcrText, observation.OcrImageSha256,
                    observation.OcrConfidence, out currentMatch)
                && currentMatch != null
                && string.Equals(currentMatch.KnowledgeId, imageKnowledgeId, StringComparison.Ordinal);
        }

        private static bool HasCurrentSourceAttachment(VisualKnowledgeObservationEntity observation)
        {
            if (observation == null
                || string.IsNullOrWhiteSpace(observation.ShopKey)
                || string.IsNullOrWhiteSpace(observation.Seller)
                || string.IsNullOrWhiteSpace(observation.MessageKey)
                || string.IsNullOrWhiteSpace(observation.OcrImageSha256)
                || string.IsNullOrWhiteSpace(observation.SourceAttachmentId)
                || string.IsNullOrWhiteSpace(observation.SourceAttachmentSha256)
                || observation.SourceAttachmentBytes <= 0
                || string.IsNullOrWhiteSpace(observation.VisionImageSha256)
                || !string.Equals(observation.OcrImageSha256, observation.VisionImageSha256,
                    StringComparison.OrdinalIgnoreCase))
                return false;
            return VisionImageCacheService.IsSourceAttachmentCurrent(
                observation.ShopKey, observation.Seller, observation.MessageKey,
                observation.SourceAttachmentId, observation.SourceAttachmentSha256);
        }

        internal static bool IsObservationWithdrawn(
            string shopKey, string seller, string buyer, string messageKey)
        {
            shopKey = Clean(shopKey, 200);
            seller = Clean(seller, 160);
            buyer = Clean(buyer, 160);
            messageKey = Clean(messageKey, 500);
            if (shopKey.Length == 0 || seller.Length == 0 || buyer.Length == 0 || messageKey.Length == 0)
                return true;
            try
            {
                EnsureSchema();
                lock (DbSync)
                {
                    var observations = SelectObservations(
                        "where ShopKey = ? and Seller = ? and MessageKey = ? order by UpdatedAtTicks desc",
                        shopKey, seller, messageKey);
                    if (observations.Count == 0) return false;
                    // Message keys are expected to be unique within one shop/seller. If legacy
                    // alias rows exist, inspect all of them: a newer active duplicate must never
                    // hide an older withdrawal tombstone for the same source message.
                    return observations.Any(observation =>
                        !string.Equals(observation.Buyer, buyer, StringComparison.OrdinalIgnoreCase)
                            && !BuyerIdentityAliasService.AreEquivalent(seller, observation.Buyer, buyer)
                        || string.Equals(observation.Status, "图片已撤回", StringComparison.Ordinal));
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("检查视觉证据撤回状态失败，按撤回处理：" + ex.Message, 10);
                return true;
            }
        }

        internal static VisualKnowledgeObservationEntity GetObservationForMessageKeys(
            string shopKey, string seller, string buyer, IEnumerable<string> messageKeys)
        {
            shopKey = Clean(shopKey, 200);
            seller = Clean(seller, 160);
            buyer = Clean(buyer, 160);
            var keys = (messageKeys ?? Enumerable.Empty<string>())
                .Select(x => Clean(x, 500))
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .Take(32)
                .ToList();
            if (shopKey.Length == 0 || seller.Length == 0 || buyer.Length == 0 || keys.Count == 0)
                return null;
            try
            {
                EnsureInitialized();
                BackfillLegacyShopRows(shopKey, seller);
                var placeholders = string.Join(",", keys.Select(_ => "?"));
                var args = new List<object> { shopKey, seller };
                args.AddRange(keys.Cast<object>());
                lock (DbSync)
                {
                    return SelectObservations(
                            "where ShopKey = ? and Seller = ? and MessageKey in (" + placeholders + ")",
                            args.ToArray())
                        .Where(x => x != null && SameBuyerForWithdrawal(seller, x.Buyer, buyer))
                        .OrderByDescending(x => x.ObservedAtTicks)
                        .ThenByDescending(x => x.UpdatedAtTicks)
                        .FirstOrDefault();
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("读取指定会话图片证据失败，按缺少证据处理：" + ex.GetType().Name, 10);
                return null;
            }
        }

        private static bool SameBuyerForWithdrawal(string seller, string left, string right)
        {
            if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return true;
            try { return BuyerIdentityAliasService.AreEquivalent(seller, left, right); }
            catch { return false; }
        }

        internal static string FindLatestObservationMessageKey(
            string shopKey, string seller, string buyer, DateTime notBefore, DateTime notAfter)
        {
            shopKey = Clean(shopKey, 200);
            seller = Clean(seller, 160);
            buyer = Clean(buyer, 160);
            if (shopKey.Length == 0 || seller.Length == 0 || buyer.Length == 0
                || notBefore == DateTime.MinValue || notAfter < notBefore)
                return string.Empty;
            try
            {
                EnsureInitialized();
                lock (DbSync)
                {
                    return SelectObservations(
                            "where ShopKey=? and Seller=? and ObservedAtTicks>=? and ObservedAtTicks<=? order by ObservedAtTicks desc, UpdatedAtTicks desc",
                            shopKey, seller, notBefore.Ticks, notAfter.Ticks)
                        .Where(x => x != null
                            // Include an existing withdrawal tombstone. Duplicate/replayed
                            // notices must resolve to the same latest image key, not skip it
                            // and accidentally withdraw an older unrelated image.
                            && SameBuyerForWithdrawal(seller, x.Buyer, buyer)
                            && !string.IsNullOrWhiteSpace(x.MessageKey))
                        .Select(x => Clean(x.MessageKey, 500))
                        .FirstOrDefault() ?? string.Empty;
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("从持久化视觉观察记录恢复撤回图片消息身份失败：" + ex.Message, 10);
                return string.Empty;
            }
        }

        internal static bool MarkObservationWithdrawn(
            string shopKey, string seller, string buyer, string messageKey)
        {
            shopKey = Clean(shopKey, 200);
            seller = Clean(seller, 160);
            buyer = Clean(buyer, 160);
            messageKey = Clean(messageKey, 500);
            if (shopKey.Length == 0 || seller.Length == 0 || buyer.Length == 0 || messageKey.Length == 0)
                return false;

            try
            {
                var shop = ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
                if (shop == null || !string.Equals(shop.ShopKey, shopKey, StringComparison.Ordinal))
                    return false;
                using (ShopSettingsScope.Enter(shop, false))
                    return MarkObservationWithdrawnInScope(shopKey, seller, buyer, messageKey);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("按精确店铺作用域记录图片撤回失败: " + ex.GetType().Name, 10);
                return false;
            }
        }

        private static bool MarkObservationWithdrawnInScope(
            string shopKey, string seller, string buyer, string messageKey)
        {
            EnsureInitialized();
            var observationIds = new List<string>();
            lock (DbSync)
            {
                var matching = SelectObservations(
                    "where ShopKey = ? and Seller = ? and MessageKey = ? order by UpdatedAtTicks desc",
                    shopKey, seller, messageKey)
                    .Where(x => x != null && SameBuyerForWithdrawal(seller, x.Buyer, buyer))
                    .ToList();
                var now = DateTime.Now.Ticks;
                if (matching.Count == 0)
                {
                    matching.Add(new VisualKnowledgeObservationEntity
                    {
                        EntityId = Guid.NewGuid().ToString("N"),
                        ShopKey = shopKey,
                        Seller = seller,
                        Buyer = buyer,
                        MessageKey = messageKey,
                        Status = "图片已撤回",
                        LearnedKnowledgeId = string.Empty,
                        ObservedAtTicks = now,
                        UpdatedAtTicks = now
                    });
                }

                var updates = new List<object>();
                var disabledKnowledgeIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var observation in matching)
                {
                    observation.Status = "图片已撤回";
                    observation.UpdatedAtTicks = now;
                    updates.Add(observation);
                    observationIds.Add(observation.EntityId);

                    var knowledgeId = (observation.LearnedKnowledgeId ?? string.Empty).Trim();
                    if (knowledgeId.Length == 0 || !disabledKnowledgeIds.Add(knowledgeId)) continue;

                    // One visual FAQ may be supported by several independent buyer images.
                    // Withdrawing one source must not disable the shared entry while another
                    // non-withdrawn learned observation still supports the same knowledge ID.
                    var hasOtherLiveEvidence = SelectObservations(
                            "where ShopKey = ? and Seller = ? and LearnedKnowledgeId = ?",
                            shopKey, seller, knowledgeId)
                        .Any(other => other != null
                            && !string.Equals(other.EntityId, observation.EntityId, StringComparison.Ordinal)
                            && !string.Equals(other.MessageKey, messageKey, StringComparison.Ordinal)
                            && !string.Equals(other.Status, "图片已撤回", StringComparison.Ordinal)
                            && (string.Equals(other.Status, "已学习", StringComparison.Ordinal)
                                || string.Equals(other.Status, "已通过人工即时回复学习", StringComparison.Ordinal))
                            && !VisionImageCacheService.IsMessageKeyWithdrawn(
                                seller, other.Buyer, other.MessageKey, shopKey));
                    if (hasOtherLiveEvidence) continue;

                    var learned = SelectKnowledge("where EntityId = ? limit 1", knowledgeId).FirstOrDefault();
                    if (learned != null && learned.Enabled)
                    {
                        // The last live source was withdrawn. Preserve the disabled entry
                        // and its history; a later independent observation may re-learn it.
                        learned.Enabled = false;
                        learned.UpdatedAtTicks = now;
                        updates.Add(learned);
                    }
                }
                DbHelper.Db.SaveRecordsInTransaction(updates);
            }

            // Retry deletion here as well as at the message ingress boundary. The
            // durable tombstone remains authoritative even if file deletion is transient.
            if (VisionImageCacheService.DeleteSourceAttachment(shopKey, seller, messageKey))
                MarkSourceAttachmentDeleted(shopKey, seller, messageKey);
            else
                Log.ErrorWithMaxCount("图片撤回墓碑已持久化，原始附件删除待后台重试: shop=" + shopKey
                    + ", messageKey=" + Clean(messageKey, 100), 10);

            foreach (var observationId in observationIds)
            {
                Timer timer;
                lock (TimerScheduleSync) Timers.TryRemove(observationId, out timer);
                DisposeObservationTimer(timer);
            }

            // A Knowledge V2 fact may have been published while the withdrawal was
            // racing an asynchronous learning pass. Revoke every fact tied to this
            // exact image-message reference; the immutable revision retains provenance.
            // The caller keeps its durable import job retryable until this step succeeds.
            var knowledgeV2Revoked = true;
            try
            {
                var imageMessageRef = BuildImageMessageEvidenceReference(shopKey, messageKey);
                if (string.IsNullOrWhiteSpace(imageMessageRef))
                    throw new InvalidOperationException("图片撤回缺少可用于撤销Knowledge V2的消息证据引用。");
                KnowledgeEngineV2Repository.DisableKnowledgeByWithdrawnImageEvidence(
                    seller, shopKey, imageMessageRef);
            }
            catch (Exception ex)
            {
                knowledgeV2Revoked = false;
                Log.ErrorWithMaxCount("撤回图片对应的Knowledge V2知识失效处理失败，保留重试: " + ex.GetType().Name, 10);
            }
            return knowledgeV2Revoked;
        }

        internal static bool TrySaveManualVisualKnowledge(
            VisualKnowledgeObservationEntity observation,
            VisualKnowledgeEntryEntity knowledge)
        {
            if (observation == null || knowledge == null
                || string.IsNullOrWhiteSpace(observation.EntityId)
                || string.IsNullOrWhiteSpace(observation.MessageKey))
                return false;
            try
            {
                EnsureInitialized();
                lock (DbSync)
                {
                    var current = SelectObservations(
                        "where EntityId = ? limit 1", observation.EntityId).FirstOrDefault();
                    if (current == null
                        || string.Equals(current.Status, "图片已撤回", StringComparison.Ordinal)
                        || !string.Equals(current.ShopKey, observation.ShopKey, StringComparison.Ordinal)
                        || !string.Equals(current.Seller, observation.Seller, StringComparison.Ordinal)
                        || !string.Equals(current.MessageKey, observation.MessageKey, StringComparison.Ordinal)
                        || !SameBuyerForWithdrawal(
                            current.Seller, current.Buyer, observation.Buyer)
                        || !string.Equals(knowledge.ShopKey, current.ShopKey, StringComparison.Ordinal)
                        || !string.Equals(knowledge.Seller, current.Seller, StringComparison.OrdinalIgnoreCase)
                        || !HasCurrentSourceAttachment(current)
                        || VisionImageCacheService.IsMessageKeyWithdrawn(
                            current.Seller, current.Buyer, current.MessageKey, current.ShopKey))
                        return false;

                    var sameMessageRows = SelectObservations(
                        "where ShopKey = ? and Seller = ? and MessageKey = ?",
                        current.ShopKey, current.Seller, current.MessageKey);
                    if (sameMessageRows.Any(x =>
                        string.Equals(x.Status, "图片已撤回", StringComparison.Ordinal)
                        || !SameBuyerForWithdrawal(current.Seller, x.Buyer, current.Buyer)))
                        return false;

                    var now = DateTime.Now.Ticks;
                    current.Status = "已通过人工即时回复学习";
                    current.LearnedKnowledgeId = knowledge.EntityId;
                    current.UpdatedAtTicks = now;
                    knowledge.Enabled = true;
                    knowledge.UpdatedAtTicks = now;
                    DbHelper.Db.SaveRecordsInTransaction(new List<object> { knowledge, current });
                    return true;
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("人工视觉知识最终撤回复核失败，已阻止写入：" + ex.Message, 10);
                return false;
            }
        }

        public static bool TryFindMatch(
            string shopKey,
            string seller,
            string visualQuestion,
            string visualSummary,
            string visualTags,
            out VisualKnowledgeMatch match)
        {
            match = null;
            shopKey = Clean(shopKey, 200);
            seller = Clean(seller, 160);
            visualQuestion = Clean(visualQuestion, 500);
            visualSummary = Redact(Clean(visualSummary, 1600));
            visualTags = NormalizeTags(Redact(visualTags));
            if (shopKey.Length == 0 || seller.Length == 0 || visualSummary.Length == 0) return false;

            EnsureInitialized();
            BackfillLegacyShopRows(shopKey, seller);
            List<VisualKnowledgeEntryEntity> entries;
            lock (DbSync)
            {
                entries = SelectKnowledge("where ShopKey = ? and Seller = ? and Enabled = 1 order by UpdatedAtTicks desc limit " + MaxKnowledgeEntriesPerSeller, shopKey, seller);
            }

            VisualKnowledgeEntryEntity best = null;
            var bestScore = 0.0;
            foreach (var entry in entries)
            {
                var score = Similarity(visualQuestion, visualSummary, visualTags,
                    entry.VisualQuestion, entry.VisualSummary, entry.VisualTags);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = entry;
                }
            }
            if (best == null || bestScore < MatchThreshold) return false;

            match = new VisualKnowledgeMatch
            {
                KnowledgeId = best.EntityId,
                Answer = best.Answer,
                VisualQuestion = best.VisualQuestion,
                VisualSummary = best.VisualSummary,
                VisualTags = best.VisualTags,
                Score = bestScore
            };
            Log.Info("命中视觉人工知识: shopKey=" + shopKey + ", seller=" + seller + ", knowledgeId=" + best.EntityId
                + ", score=" + bestScore.ToString("0.00", CultureInfo.InvariantCulture));
            return true;
        }

        private static void EnsureInitialized()
        {
            if (Volatile.Read(ref _initialized) != 0) return;
            lock (InitSync)
            {
                if (Volatile.Read(ref _initialized) != 0) return;
                // Do not publish the initialized flag until schema creation and pending
                // recovery both complete. A transient SQLite failure must be retryable
                // on the next image/learning event rather than disabling recovery forever.
                EnsureSchema();
                if (!ResumePending()) return;
                Volatile.Write(ref _initialized, 1);
            }
        }

        private static void Schedule(string id, TimeSpan due)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            var ms = (int)Math.Min(int.MaxValue, Math.Max(1000, due.TotalMilliseconds));
            Timer scheduled = null;
            scheduled = new Timer(_ => { Task.Run(() => RunObservationTimer(id, scheduled)); },
                null, Timeout.Infinite, Timeout.Infinite);
            Timer previous;
            lock (TimerScheduleSync)
            {
                Timers.TryGetValue(id, out previous);
                Timers[id] = scheduled;
                scheduled.Change(ms, Timeout.Infinite);
            }
            DisposeObservationTimer(previous);
        }

        private static void RunObservationTimer(string id, Timer scheduled)
        {
            // A disposed timer may already have queued work. Claim the exact
            // registration on the worker immediately before evaluating.
            var current = (ICollection<KeyValuePair<string, Timer>>)Timers;
            if (!current.Remove(new KeyValuePair<string, Timer>(id, scheduled))) return;
            DisposeObservationTimer(scheduled);
            FinalizeObservation(id);
        }

        private static void DisposeObservationTimer(Timer timer)
        {
            if (timer == null) return;
            try { timer.Dispose(); } catch { }
        }

        private static void FinalizeObservation(string id)
        {
            var observation = LoadObservation(id);
            if (observation == null || observation.Status != "等待人工接待结束") return;
            ShopContext shop;
            try { shop = ShopContextLocator.ResolveRuntimeByShopKey(observation.ShopKey); }
            catch { Schedule(id, TimeSpan.FromMinutes(1)); return; }
            if (shop == null || !string.Equals(shop.ShopKey, observation.ShopKey, StringComparison.Ordinal)
                || !string.Equals(shop.SellerNick, observation.Seller, StringComparison.Ordinal))
            {
                Schedule(id, TimeSpan.FromMinutes(1));
                return;
            }
            using (ShopSettingsScope.Enter(shop))
            {
            if (!HasCurrentSourceAttachment(observation))
            {
                UpdateObservationStatus(observation, "原始附件缺失或与OCR来源不一致，需人工复核", string.Empty);
                return;
            }
            var turns = ConversationContextStore.GetRecentTurns(observation.Seller, observation.Buyer, string.Empty, 24)
                .Where(x => x != null && x.Timestamp != DateTime.MinValue)
                .OrderBy(x => x.PreciseTimeTicks > 0 ? x.PreciseTimeTicks : x.Timestamp.Ticks)
                .ToList();

            // Bind the learning candidate to the exact native buyer image message.
            // A nearby timestamp alone is not sufficient: otherwise two images or a
            // later buyer turn can cause one human answer to be learned against the wrong image.
            var sourceTurn = FindUniqueImageSourceTurn(
                turns, observation.MessageKey, observation.ShopKey);
            if (sourceTurn == null || sourceTurn.Role != "user" || sourceTurn.Withdrawn)
            {
                UpdateObservationStatus(observation, "原始图片消息无法唯一匹配，需人工复核", string.Empty);
                return;
            }
            var sourceIndex = turns.IndexOf(sourceTurn);
            if (sourceIndex < 0)
            {
                UpdateObservationStatus(observation, "原始图片消息不在当前会话证据窗口，需人工复核", string.Empty);
                return;
            }

            var afterSource = turns.Skip(sourceIndex + 1).ToList();
            var lastBuyer = afterSource.Where(x => x.Role == "user")
                .OrderByDescending(x => x.PreciseTimeTicks > 0 ? x.PreciseTimeTicks : x.Timestamp.Ticks)
                .FirstOrDefault();
            if (lastBuyer != null)
            {
                var remaining = TimeSpan.FromMinutes(BuyerQuietMinutes) - (DateTime.Now - lastBuyer.Timestamp);
                if (remaining > TimeSpan.Zero) { Schedule(id, remaining); return; }
            }

            var lastSeller = afterSource.Where(x => x.Role == "assistant")
                .OrderByDescending(x => x.PreciseTimeTicks > 0 ? x.PreciseTimeTicks : x.Timestamp.Ticks)
                .FirstOrDefault();
            if (lastSeller != null)
            {
                var remaining = TimeSpan.FromSeconds(SellerQuietSeconds) - (DateTime.Now - lastSeller.Timestamp);
                if (remaining > TimeSpan.Zero) { Schedule(id, remaining); return; }
            }

            // The first later buyer message closes this image's evidence window.
            // Only a contiguous human seller reply sequence inside that window can teach it.
            var replyWindow = afterSource.TakeWhile(x => x.Role != "user").ToList();
            Predicate<ConversationContextTurn> isHumanReply = x =>
                x != null && x.Role == "assistant" && !x.Withdrawn
                && !IsBotReply(x.Text)
                && !IsKnownBotReply(observation, x.Text)
                && !string.IsNullOrWhiteSpace(x.Text);
            var firstHumanIndex = replyWindow.FindIndex(isHumanReply);
            if (firstHumanIndex < 0)
            {
                UpdateObservationStatus(observation, "未发现与原图消息相邻的人工确认回复", string.Empty);
                return;
            }
            var bundleEnd = firstHumanIndex;
            while (bundleEnd + 1 < replyWindow.Count && isHumanReply(replyWindow[bundleEnd + 1]))
                bundleEnd++;
            var humanReplyTurns = replyWindow.Skip(firstHumanIndex)
                .Take(bundleEnd - firstHumanIndex + 1).ToList();
            if (humanReplyTurns.Count == 0 || humanReplyTurns.Count > 4)
            {
                UpdateObservationStatus(observation, "人工回复序列不连续或超出证据上限，需人工复核", string.Empty);
                return;
            }

            var answer = StripAi(Clean(string.Join("\n", humanReplyTurns
                .Select(x => Clean(x.Text, 1200))
                .Where(x => !string.IsNullOrWhiteSpace(x))), 1200));
            if (answer.Length == 0 || ContainsHighRisk(answer))
            {
                UpdateObservationStatus(observation, "人工回复不适合自动学习", string.Empty);
                return;
            }

            var knowledge = UpsertKnowledge(observation, answer);
            if (knowledge == null)
            {
                var latest = LoadObservation(id);
                if (latest == null || !string.Equals(latest.Status, "等待人工接待结束", StringComparison.Ordinal))
                    return;
            }
            UpdateObservationStatus(observation,
                knowledge == null ? "视觉知识写入失败" : "已学习",
                knowledge == null ? string.Empty : knowledge.EntityId);
            if (knowledge != null)
            {
                Log.Info("视觉人工知识学习完成: shopKey=" + observation.ShopKey + ", seller=" + observation.Seller + ", buyer=" + observation.Buyer
                    + ", knowledgeId=" + knowledge.EntityId + ", answer=" + Short(answer, 120));
            }
            }
        }

        private static ConversationContextTurn FindUniqueImageSourceTurn(
            IEnumerable<ConversationContextTurn> turns, string messageKey, string shopKey)
        {
            messageKey = (messageKey ?? string.Empty).Trim();
            shopKey = (shopKey ?? string.Empty).Trim();
            if (messageKey.Length == 0 || shopKey.Length == 0) return null;
            // ConversationContextStore prefixes its canonical MessageKey with the
            // resolved ShopKey. The cache observation stores the raw native key.
            var scopedMessageKey = shopKey + "|" + messageKey;
            var matches = (turns ?? Enumerable.Empty<ConversationContextTurn>())
                .Where(x => x != null && x.Role == "user" && !x.Withdrawn)
                .Where(x => string.Equals((x.MessageKey ?? string.Empty).Trim(),
                        scopedMessageKey, StringComparison.Ordinal)
                    || string.Equals((x.MessageKey ?? string.Empty).Trim(),
                        messageKey, StringComparison.Ordinal)
                    || (x.NativeAliases ?? new string[0]).Any(alias =>
                        string.Equals((alias ?? string.Empty).Trim(), messageKey, StringComparison.Ordinal)))
                .Distinct()
                .Take(2)
                .ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        private static bool IsKnownBotReply(VisualKnowledgeObservationEntity observation, string text)
        {
            try
            {
                return SendDeliveryWatchdog.IsKnownBotAnswer(
                    observation.Seller, observation.Buyer, text, observation.ShopKey);
            }
            catch
            {
                // If authorship cannot be verified, do not treat the message as human evidence.
                return true;
            }
        }

        private static VisualKnowledgeEntryEntity UpsertKnowledge(VisualKnowledgeObservationEntity observation, string answer)
        {
            try
            {
                lock (DbSync)
                {
                    var currentObservation = SelectObservations(
                        "where EntityId = ? limit 1", observation.EntityId).FirstOrDefault();
                    if (currentObservation == null
                        || !string.Equals(currentObservation.Status, "等待人工接待结束", StringComparison.Ordinal))
                        return null;
                    var entries = SelectKnowledge("where ShopKey = ? and Seller = ? and Enabled = 1 order by UpdatedAtTicks desc limit "
                        + MaxKnowledgeEntriesPerSeller, observation.ShopKey, observation.Seller);
                    VisualKnowledgeEntryEntity best = null;
                    var bestScore = 0.0;
                    foreach (var entry in entries)
                    {
                        var score = Similarity(currentObservation.VisualQuestion, currentObservation.VisualSummary, currentObservation.VisualTags,
                            entry.VisualQuestion, entry.VisualSummary, entry.VisualTags);
                        if (score > bestScore) { bestScore = score; best = entry; }
                    }
                    var now = DateTime.Now.Ticks;
                    if (best != null && bestScore >= 0.70)
                    {
                        best.VisualQuestion = PreferLonger(best.VisualQuestion, currentObservation.VisualQuestion);
                        best.VisualSummary = PreferLonger(best.VisualSummary, currentObservation.VisualSummary);
                        best.VisualTags = MergeTags(best.VisualTags, currentObservation.VisualTags);
                        best.Answer = answer;
                        best.SourceType = "视觉人工学习";
                        best.Confirmations = Math.Max(1, best.Confirmations) + 1;
                        best.Enabled = true;
                        best.UpdatedAtTicks = now;
                        currentObservation.Status = "已学习";
                        currentObservation.LearnedKnowledgeId = best.EntityId;
                        currentObservation.UpdatedAtTicks = now;
                        // Persist the knowledge and its exact source observation atomically.
                        // Withdrawal can then either win before this transaction or disable
                        // the linked entry after it; it cannot race between the two writes.
                        DbHelper.Db.SaveRecordsInTransaction(new List<object> { best, currentObservation });
                        return best;
                    }

                    var created = new VisualKnowledgeEntryEntity
                    {
                        EntityId = Guid.NewGuid().ToString("N"),
                        ShopKey = observation.ShopKey,
                        Seller = observation.Seller,
                        VisualQuestion = currentObservation.VisualQuestion,
                        VisualSummary = currentObservation.VisualSummary,
                        VisualTags = currentObservation.VisualTags,
                        Answer = answer,
                        SourceType = "视觉人工学习",
                        Confirmations = 1,
                        Enabled = true,
                        CreatedAtTicks = now,
                        UpdatedAtTicks = now
                    };
                    currentObservation.Status = "已学习";
                    currentObservation.LearnedKnowledgeId = created.EntityId;
                    currentObservation.UpdatedAtTicks = now;
                    DbHelper.Db.SaveRecordsInTransaction(new List<object> { created, currentObservation });
                    DbHelper.Db.Execute("delete from VisualKnowledgeEntryEntity where ShopKey = ? and Seller = ? and EntityId not in "
                        + "(select EntityId from VisualKnowledgeEntryEntity where ShopKey = ? and Seller = ? order by UpdatedAtTicks desc limit "
                        + MaxKnowledgeEntriesPerSeller + ")", observation.ShopKey, observation.Seller, observation.ShopKey, observation.Seller);
                    return created;
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("写入视觉人工知识失败：" + ex.Message, 20);
                return null;
            }
        }

        private static void UpdateObservationStatus(VisualKnowledgeObservationEntity item, string status, string knowledgeId)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.EntityId)) return;
            lock (DbSync)
            {
                var current = SelectObservations("where EntityId = ? limit 1", item.EntityId).FirstOrDefault();
                if (current == null
                    || !string.Equals(current.Status, "等待人工接待结束", StringComparison.Ordinal))
                    return;
                current.Status = status;
                current.LearnedKnowledgeId = knowledgeId ?? string.Empty;
                current.UpdatedAtTicks = DateTime.Now.Ticks;
                DbHelper.Db.SaveRecordsInTransaction(new List<object> { current });
            }
        }

        private static VisualKnowledgeObservationEntity LoadObservation(string id)
        {
            EnsureSchema();
            lock (DbSync) return SelectObservations("where EntityId = ? limit 1", id).FirstOrDefault();
        }

        private static List<VisualKnowledgeObservationEntity> SelectObservations(string clause, params object[] args)
        {
            return (DbHelper.Db.Select(typeof(VisualKnowledgeObservationEntity), clause, args) ?? new List<object>())
                .OfType<VisualKnowledgeObservationEntity>().ToList();
        }

        private static List<VisualKnowledgeEntryEntity> SelectKnowledge(string clause, params object[] args)
        {
            return (DbHelper.Db.Select(typeof(VisualKnowledgeEntryEntity), clause, args) ?? new List<object>())
                .OfType<VisualKnowledgeEntryEntity>().ToList();
        }

        private static bool ResumePending()
        {
            try
            {
                // Cleanup uses the same 30-day retention as the observation store. Then
                // recover every still-retained pending item: limiting this to the last
                // 24 hours or 200 rows stranded candidates after a long outage or a busy shop.
                Cleanup();
                List<VisualKnowledgeObservationEntity> pending;
                lock (DbSync)
                {
                    pending = SelectObservations(
                        "where Status = ? and UpdatedAtTicks >= ? order by UpdatedAtTicks desc limit " + MaxObservations,
                        "等待人工接待结束", DateTime.Now.AddDays(-ObservationRetentionDays).Ticks);
                }
                foreach (var item in pending)
                {
                    if (string.IsNullOrWhiteSpace(item.ShopKey))
                    {
                        try
                        {
                            var shop = ShopContextLocator.ResolveRuntimeBySellerNick(item.Seller);
                            if (shop == null || string.IsNullOrWhiteSpace(shop.ShopKey)) continue;
                            item.ShopKey = shop.ShopKey;
                            lock (DbSync) DbHelper.Db.SaveRecordsInTransaction(new List<object> { item });
                        }
                        catch (AmbiguousShopIdentityException) { continue; }
                        catch { continue; }
                    }
                    BackfillLegacyShopRows(item.ShopKey, item.Seller);
                    var observedAt = FromTicks(item.ObservedAtTicks);
                    if (observedAt == DateTime.MinValue)
                    {
                        // Never learn from an observation whose source timestamp is corrupt:
                        // doing so could associate an unrelated recent human reply with it.
                        UpdateObservationStatus(item, "观察时间无效，需人工复核", string.Empty);
                        continue;
                    }
                    var due = TimeSpan.FromMinutes(BuyerQuietMinutes) - (DateTime.Now - observedAt);
                    Schedule(item.EntityId, due > TimeSpan.Zero ? due : TimeSpan.FromSeconds(5));
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("恢复视觉知识学习任务失败，初始化将保留为可重试状态：" + ex.Message, 10);
                return false;
            }
        }

        private static void EnsureSchema()
        {
            if (Volatile.Read(ref _schemaReady) != 0) return;
            lock (DbSync)
            {
                if (_schemaReady != 0) return;
                DbHelper.Db.Execute("create table if not exists VisualKnowledgeObservationEntity (EntityId text primary key not null,ShopKey text,Seller text,Buyer text,MessageKey text,VisualQuestion text,VisualSummary text,VisualTags text,GeneratedAnswer text,OcrImageSha256 text,SourceAttachmentId text,SourceAttachmentSha256 text,SourceAttachmentMime text,SourceAttachmentBytes integer not null default 0,SourceAttachmentStoredAtTicks integer not null default 0,VisionImageSha256 text,OcrText text,OcrConfidence real not null default 0,OcrEngine text,MatchedImageKnowledgeId text,ImageKnowledgeScore real not null default 0,Status text,LearnedKnowledgeId text,ObservedAtTicks integer not null default 0,UpdatedAtTicks integer not null default 0)");
                try { DbHelper.Db.Execute("alter table VisualKnowledgeObservationEntity add column ShopKey text"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualKnowledgeObservationEntity add column OcrImageSha256 text"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualKnowledgeObservationEntity add column SourceAttachmentId text"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualKnowledgeObservationEntity add column SourceAttachmentSha256 text"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualKnowledgeObservationEntity add column SourceAttachmentMime text"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualKnowledgeObservationEntity add column SourceAttachmentBytes integer not null default 0"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualKnowledgeObservationEntity add column SourceAttachmentStoredAtTicks integer not null default 0"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualKnowledgeObservationEntity add column VisionImageSha256 text"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualKnowledgeObservationEntity add column OcrText text"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualKnowledgeObservationEntity add column OcrConfidence real not null default 0"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualKnowledgeObservationEntity add column OcrEngine text"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualKnowledgeObservationEntity add column MatchedImageKnowledgeId text"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualKnowledgeObservationEntity add column ImageKnowledgeScore real not null default 0"); } catch { }
                DbHelper.Db.Execute("create index if not exists IX_VisualKnowledgeObservation_ShopSellerBuyer on VisualKnowledgeObservationEntity(ShopKey,Seller,Buyer,ObservedAtTicks)");
                DbHelper.Db.Execute("create table if not exists VisualKnowledgeEntryEntity (EntityId text primary key not null,ShopKey text,Seller text,VisualQuestion text,VisualSummary text,VisualTags text,Answer text,SourceType text,Confirmations integer not null default 0,Enabled integer not null default 1,CreatedAtTicks integer not null default 0,UpdatedAtTicks integer not null default 0)");
                try { DbHelper.Db.Execute("alter table VisualKnowledgeEntryEntity add column ShopKey text"); } catch { }
                DbHelper.Db.Execute("create index if not exists IX_VisualKnowledgeEntry_ShopSeller on VisualKnowledgeEntryEntity(ShopKey,Seller,Enabled,UpdatedAtTicks)");
                Volatile.Write(ref _schemaReady, 1);
            }
        }

        private static void BackfillLegacyShopRows(string shopKey, string seller)
        {
            shopKey = (shopKey ?? string.Empty).Trim();
            seller = (seller ?? string.Empty).Trim();
            if (shopKey.Length == 0 || seller.Length == 0) return;
            try
            {
                var resolved = ShopContextLocator.ResolveRuntimeBySellerNick(seller);
                if (resolved == null || !string.Equals(resolved.ShopKey, shopKey, StringComparison.Ordinal))
                    return;
                lock (DbSync)
                {
                    DbHelper.Db.Execute(
                        "update VisualKnowledgeObservationEntity set ShopKey = ? where Seller = ? and (ShopKey is null or ShopKey = '')",
                        shopKey, seller);
                    DbHelper.Db.Execute(
                        "update VisualKnowledgeEntryEntity set ShopKey = ? where Seller = ? and (ShopKey is null or ShopKey = '')",
                        shopKey, seller);
                }
            }
            catch (AmbiguousShopIdentityException)
            {
                // Legacy visual knowledge remains unassigned when the seller nickname is shared.
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("迁移旧版视觉知识店铺归属失败: " + ex.Message, 5);
            }
        }

        private static void Cleanup()
        {
            try
            {
                lock (DbSync)
                {
                    // A withdrawal is a durable safety tombstone, not an ordinary observation.
                    // Keep it after the 30-day learning window so replayed history or a late
                    // OCR retry cannot resurrect a knowledge entry learned from withdrawn media.
                    DbHelper.Db.Execute(
                        "delete from VisualKnowledgeObservationEntity where coalesce(Status,'') <> ? and UpdatedAtTicks < ?",
                        "图片已撤回", DateTime.Now.AddDays(-ObservationRetentionDays).Ticks);
                    // Bound ordinary observations independently; never evict withdrawal tombstones
                    // to satisfy the normal 2,000-row retention cap.
                    DbHelper.Db.Execute(
                        "delete from VisualKnowledgeObservationEntity where coalesce(Status,'') <> ? and EntityId not in (select EntityId from VisualKnowledgeObservationEntity where coalesce(Status,'') <> ? order by UpdatedAtTicks desc limit " + MaxObservations + ")",
                        "图片已撤回", "图片已撤回");
                }
            }
            catch (Exception ex) { Log.ErrorWithMaxCount("清理视觉知识学习记录失败：" + ex.Message, 10); }
        }

        private static double Similarity(string q1, string s1, string t1, string q2, string s2, string t2)
        {
            var a = SplitTags(t1);
            var b = SplitTags(t2);
            var common = a.Intersect(b).Count();
            var union = a.Union(b).Count();
            var tagScore = union == 0 ? 0 : (double)common / union;
            var summaryScore = BigramSimilarity(Normalize(s1), Normalize(s2));
            var questionScore = BigramSimilarity(Normalize(q1), Normalize(q2));
            var score = Math.Max(summaryScore * 0.70 + tagScore * 0.30, questionScore * 0.75 + tagScore * 0.25);
            if (a.Count > 0 && b.Count > 0 && common == 0 && score < 0.88) score *= 0.72;
            return Math.Max(0, Math.Min(1, score));
        }

        private static double BigramSimilarity(string a, string b)
        {
            if (a.Length == 0 || b.Length == 0) return 0;
            if (a == b) return 1;
            var aa = Bigrams(a); var bb = Bigrams(b);
            if (aa.Count == 0 || bb.Count == 0) return 0;
            return (2.0 * aa.Intersect(bb).Count()) / (aa.Count + bb.Count);
        }

        private static HashSet<string> Bigrams(string value)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i + 1 < value.Length; i++) set.Add(value.Substring(i, 2));
            return set;
        }

        private static HashSet<string> SplitTags(string value)
        {
            return new HashSet<string>((value ?? string.Empty)
                .Split(new[] { ',', '，', ';', '；', '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(Normalize).Where(x => x.Length >= 2), StringComparer.Ordinal);
        }

        private static double NormalizeConfidence(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return 0d;
            return Math.Max(0d, Math.Min(1d, value));
        }

        private static string NormalizeTags(string value) { return string.Join(",", SplitTags(value).Take(20)); }
        private static string MergeTags(string a, string b) { return string.Join(",", SplitTags(a).Union(SplitTags(b)).Take(20)); }
        private static string PreferLonger(string a, string b) { a = a ?? string.Empty; b = b ?? string.Empty; return b.Length > a.Length ? b : a; }
        private static bool IsBotReply(string value) { return BotMessageSuffixService.IsBotAuthoredEcho(value); }

        private static bool ContainsHighRisk(string value)
        {
            var terms = new[] { "退款", "退货", "赔偿", "投诉", "差评", "举报", "仲裁", "身份证", "银行卡", "验证码", "密码", "订单隐私", "订单号", "手机号", "账号安全", "封号", "解封", "法律", "报警" };
            return terms.Any(x => (value ?? string.Empty).IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static DateTime GetMessageTime(QNChatMessage message)
        {
            if (message == null) return DateTime.MinValue;
            DateTime result;
            if (TryParseTime(message.sendTime, out result)) return result;
            if (TryParseTime(message.sortTimeMicrosecond, out result)) return result;
            return DateTime.MinValue;
        }

        private static bool TryParseTime(string value, out DateTime result)
        {
            result = DateTime.MinValue;
            if (string.IsNullOrWhiteSpace(value)) return false;
            long raw;
            if (long.TryParse(value.Trim(), out raw))
            {
                try
                {
                    if (raw > 1000000000000000L) result = DateTimeOffset.FromUnixTimeMilliseconds(raw / 1000L).LocalDateTime;
                    else if (raw > 100000000000L) result = DateTimeOffset.FromUnixTimeMilliseconds(raw).LocalDateTime;
                    else if (raw > 1000000000L) result = DateTimeOffset.FromUnixTimeSeconds(raw).LocalDateTime;
                    if (result != DateTime.MinValue) return true;
                }
                catch { }
            }
            DateTimeOffset dto;
            if (DateTimeOffset.TryParse(value, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out dto)
                || DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out dto))
            {
                result = dto.LocalDateTime;
                return true;
            }
            return false;
        }

        private static DateTime FromTicks(long ticks) { try { return ticks > 0 ? new DateTime(ticks) : DateTime.MinValue; } catch { return DateTime.MinValue; } }
        private static string StripAi(string value) { return BotMessageSuffixService.StripConfiguredSuffixAndTransportMarker(value); }
        private static string Normalize(string value) { return Regex.Replace((value ?? string.Empty).Trim().ToLowerInvariant(), @"[\s\p{P}\p{S}]+", string.Empty); }
        private static string Clean(string value, int max) { value = (value ?? string.Empty).Trim(); return max > 0 && value.Length > max ? value.Substring(0, max).Trim() : value; }
        private static string Short(string value, int max) { value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim(); return value.Length > max ? value.Substring(0, max) + "..." : value; }
        private static string Redact(string value)
        {
            value = value ?? string.Empty;
            value = Regex.Replace(value, @"(?<!\d)1\d{10}(?!\d)", "[手机号]");
            value = Regex.Replace(value, @"(?<!\d)\d{8,}(?!\d)", "[编号]");
            value = Regex.Replace(value, @"(?i)(验证码|校验码)[：:\s]*\d{4,8}", "$1：[已脱敏]");
            return value;
        }
    }
}
