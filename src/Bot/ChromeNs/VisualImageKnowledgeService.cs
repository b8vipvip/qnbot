using Bot.Knowledge;
using Bot.ShopScope;
using BotLib;
using BotLib.Db.Sqlite;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Bot.ChromeNs
{
    internal sealed class VisualImageKnowledgeEntry
    {
        public VisualImageKnowledgeEntry() { Enabled = true; }

        [PrimaryKey] public string EntityId { get; set; }
        public string ShopKey { get; set; }
        public string Seller { get; set; }
        public string ImageSha256 { get; set; }
        public string ImagePath { get; set; }
        public string ImageName { get; set; }
        public string OcrText { get; set; }
        public string HitInfo { get; set; }
        public string Description { get; set; }
        public bool Enabled { get; set; }
        public bool EvidenceRevocationPending { get; set; }
        public long CreatedAtTicks { get; set; }
        public long UpdatedAtTicks { get; set; }
        public bool SyncDirty { get; set; }
        public long CloudRevision { get; set; }
        public string CloudImageSha256 { get; set; }
    }

    internal sealed class VisualImageKnowledgeSyncTombstone
    {
        [PrimaryKey] public string EntityId { get; set; }
        public string ShopKey { get; set; }
        public string Seller { get; set; }
        public string ImageSha256 { get; set; }
        public long DeletedAtTicks { get; set; }
        public bool SyncDirty { get; set; }
        public long CloudRevision { get; set; }
        public bool DependentKnowledgeRevoked { get; set; }
        public bool IdentityRetiredOnly { get; set; }
    }

    internal sealed class VisualImageKnowledgeUploadSession
    {
        [PrimaryKey] public string EntityId { get; set; }
        public string ShopKey { get; set; }
        public string Seller { get; set; }
        public string UploadId { get; set; }
        public string ImageSha256 { get; set; }
        public long TotalBytes { get; set; }
        public long BaseRevision { get; set; }
        public long SinceRevision { get; set; }
        public long CreatedAtTicks { get; set; }
    }

    internal sealed class VisualImageKnowledgeSyncState
    {
        [PrimaryKey] public string ShopKey { get; set; }
        public string Seller { get; set; }
        public long LastCloudRevision { get; set; }
        public long UpdatedAtTicks { get; set; }
    }

    internal sealed class VisualImageKnowledgeMatch
    {
        public string KnowledgeId { get; set; }
        public string EvidenceFingerprint { get; set; }
        public string Description { get; set; }
        public string OcrText { get; set; }
        public string HitInfo { get; set; }
        public string MatchedHitInfo { get; set; }
        public string ImageSha256 { get; set; }
        public double Score { get; set; }
        public string ContextText { get; set; }
    }

    /// <summary>
    /// Shop-scoped image knowledge curated by the operator. OCR text is editable and
    /// used as a fallback fingerprint; configured hit-info rules are authoritative, and the description is contextual evidence only,
    /// never a standalone reply or proof that the buyer fulfilled a prior instruction.
    /// </summary>
    internal static class VisualImageKnowledgeService
    {
        public const int MaxImageBytes = 8 * 1024 * 1024;
        public const int MaxOcrChars = 12000;
        public const int MaxDescriptionChars = 1200;
        public const int MaxHitInfoChars = MaxOcrChars + 16;
        public const double MatchThreshold = 0.78d;

        private static readonly object Sync = new object();
        private static readonly ShopScopedPathProvider Paths = new ShopScopedPathProvider();
        private static int _schemaReady;

        public static bool HasVerifiedLocalImage(string shopKey, string seller, string entityId, string imageSha256)
        {
            var shop = ResolveScope(shopKey, seller);
            seller = (shop.SellerNick ?? string.Empty).Trim();
            if (!IsSafeEntityId(entityId) || string.IsNullOrWhiteSpace(imageSha256)) return false;
            EnsureSchema();
            lock (Sync)
            {
                var local = Select("where EntityId=? and ShopKey=? and Seller=? limit 1",
                    entityId, shop.ShopKey, seller).FirstOrDefault();
                if (local == null || !string.Equals(local.ImageSha256, imageSha256, StringComparison.OrdinalIgnoreCase)
                    || !IsManagedImagePath(local.ImagePath, GetImageDirectory(shop)) || !File.Exists(local.ImagePath))
                    return false;
                try { return string.Equals(ComputeSha256(local.ImagePath), imageSha256, StringComparison.OrdinalIgnoreCase); }
                catch { return false; }
            }
        }

        public static string GetRangeDownloadTempPath(string shopKey, string seller, string entityId, string imageSha256)
        {
            var shop = ResolveScope(shopKey, seller);
            if (!IsSafeEntityId(entityId) || string.IsNullOrWhiteSpace(imageSha256)
                || imageSha256.Length != 64 || imageSha256.Any(c => !Uri.IsHexDigit(c)))
                throw new InvalidOperationException("图片知识下载身份或 SHA-256 无效。");
            var root = GetImageDirectory(shop);
            Directory.CreateDirectory(root);
            return Path.Combine(root, ".range-" + entityId + "-" + imageSha256.ToLowerInvariant() + ".part");
        }

        public static int CleanupStaleRangeDownloadTemps(string shopKey, string seller)
        {
            var shop = ResolveScope(shopKey, seller);
            var root = GetImageDirectory(shop);
            if (!Directory.Exists(root)) return 0;
            var removed = 0;
            var cutoffUtc = DateTime.UtcNow.AddHours(-24);
            foreach (var path in Directory.GetFiles(root, ".range-*.part"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(path) >= cutoffUtc) continue;
                    File.Delete(path);
                    removed++;
                }
                catch { }
            }
            return removed;
        }

        public static List<VisualImageKnowledgeEntry> Load(string shopKey, string seller)
        {
            var shop = ResolveScope(shopKey, seller);
            seller = (shop.SellerNick ?? string.Empty).Trim();
            EnsureSchema();
            var imageRoot = GetImageDirectory(shop);
            lock (Sync)
            {
                return Select("where ShopKey = ? and Seller = ? order by UpdatedAtTicks desc",
                    shop.ShopKey, seller)
                    .Select(item =>
                    {
                        if (!IsManagedImagePath(item.ImagePath, imageRoot))
                            item.ImagePath = string.Empty;
                        return item;
                    })
                    .ToList();
            }
        }

        public static VisualImageKnowledgeEntry Save(
            string shopKey,
            string seller,
            VisualImageKnowledgeEntry entry,
            string sourceImagePath)
        {
            return Save(shopKey, seller, entry, sourceImagePath, null, null);
        }

        private static VisualImageKnowledgeEntry Save(
            string shopKey,
            string seller,
            VisualImageKnowledgeEntry entry,
            string sourceImagePath,
            string requiredLeaseJobId,
            string requiredLeaseToken)
        {
            var shop = ResolveScope(shopKey, seller);
            seller = (shop.SellerNick ?? string.Empty).Trim();
            if (entry == null) throw new ArgumentNullException("entry");
            sourceImagePath = (sourceImagePath ?? string.Empty).Trim();
            if (sourceImagePath.Length == 0 || !File.Exists(sourceImagePath))
                throw new InvalidOperationException("请先选择一张有效图片。");

            var info = new FileInfo(sourceImagePath);
            if (info.Length <= 0 || info.Length > MaxImageBytes)
                throw new InvalidOperationException("图片大小必须在 1 字节至 8 MB 之间。");

            var extension = SafeExtension(sourceImagePath);
            var sha256 = ComputeSha256(sourceImagePath);
            if (!string.IsNullOrWhiteSpace(entry.ImageSha256)
                && !string.Equals(entry.ImageSha256.Trim(), sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("图片文件已变化，请重新识别后再保存，避免 OCR 与图片不一致。");

            entry.EntityId = Clean(entry.EntityId, 80);
            entry.EntityId = entry.EntityId.Length == 0 ? Guid.NewGuid().ToString("N") : entry.EntityId;
            if (!IsSafeEntityId(entry.EntityId))
                throw new InvalidOperationException("图片知识ID格式无效，拒绝使用路径分隔符或特殊字符。");
            entry.ShopKey = shop.ShopKey;
            entry.Seller = seller;
            entry.ImageSha256 = sha256;
            entry.ImageName = Clean(entry.ImageName, 180);
            if (entry.ImageName.Length == 0) entry.ImageName = Path.GetFileName(sourceImagePath);
            entry.OcrText = Clean(entry.OcrText, MaxOcrChars);
            entry.HitInfo = Clean(entry.HitInfo, MaxHitInfoChars);
            HitInfoRuleSet configuredHitInfo;
            if (entry.HitInfo.Length > 0 && !TryParseHitInfoRules(entry.HitInfo, out configuredHitInfo))
                throw new InvalidOperationException("命中信息规则无效：每行是一组或条件，同一行用 | 分隔的关键词必须全部命中；不再支持排除规则。");
            // Description is optional for manually curated entries. When upstream
            // vision analysis is unavailable, callers may provide a redacted OCR excerpt;
            // an empty description remains valid for intentionally blank manual entries.
            entry.Description = Clean(entry.Description, MaxDescriptionChars);

            EnsureSchema();
            var imageRoot = GetImageDirectory(shop);
            var targetPath = Path.Combine(imageRoot, entry.EntityId + "-" + sha256.Substring(0, 12) + extension);
            if (!IsManagedImagePath(targetPath, imageRoot))
                throw new InvalidOperationException("图片知识文件路径超出店铺受管目录，已拒绝写入。");
            Directory.CreateDirectory(imageRoot);
            VisualImageKnowledgeEntry old;
            VisualImageKnowledgeSyncTombstone oldTombstone;
            lock (Sync)
            {
                var globalId = Select("where EntityId = ? limit 1", entry.EntityId).FirstOrDefault();
                if (globalId != null
                    && !string.Equals(globalId.ShopKey, shop.ShopKey, StringComparison.Ordinal))
                    throw new InvalidOperationException("图片知识ID已属于其他ShopKey，拒绝跨店覆盖。");

                old = Select("where EntityId = ? and ShopKey = ? and Seller = ? limit 1",
                    entry.EntityId, shop.ShopKey, seller).FirstOrDefault();
                oldTombstone = SelectTombstones(
                    "where EntityId = ? and ShopKey = ? and Seller = ? limit 1",
                    entry.EntityId, shop.ShopKey, seller).FirstOrDefault();
                // The cloud uniqueness boundary is ShopKey + image hash. Enforce the same
                // rule locally so two seller aliases of one shop cannot create divergent copies.
                var duplicate = Select("where ShopKey = ? and ImageSha256 = ? and EntityId <> ? limit 1",
                    shop.ShopKey, sha256, entry.EntityId).FirstOrDefault();
                if (duplicate != null)
                    throw new InvalidOperationException("当前ShopKey已存在这张图片，请编辑已有图片知识。");
            }

            var createdImage = false;
            var replacedImage = false;
            FileStream samePathGuard = null;
            var now = DateTime.Now.Ticks;
            entry.ImagePath = targetPath;
            entry.CreatedAtTicks = old == null ? now : old.CreatedAtTicks;
            entry.UpdatedAtTicks = now;
            // Reusing a deleted stable ID is an explicit restore. Carry the
            // tombstone's acknowledged cloud revision so the server can distinguish
            // that restore from a stale pre-delete upsert.
            entry.CloudRevision = Math.Max(entry.CloudRevision, Math.Max(
                old == null ? 0 : old.CloudRevision,
                oldTombstone == null ? 0 : oldTombstone.CloudRevision));
            // Remember which image bytes are already acknowledged by the cloud.
            // Metadata edits can then be synchronized without re-uploading the blob.
            entry.CloudImageSha256 = old == null ? string.Empty : (old.CloudImageSha256 ?? string.Empty);
            // Preserve an unprocessed disable even if a later upsert re-enables the
            // image before reconciliation; dependent facts still need explicit review.
            entry.EvidenceRevocationPending = (old != null && old.EvidenceRevocationPending)
                || oldTombstone != null || !entry.Enabled;
            entry.SyncDirty = true;
            try
            {
                lock (Sync)
                {
                    // Recheck the captured row/tombstone state and keep file installation
                    // plus the SQLite commit under one lock. A concurrent delete/restore must
                    // never remove a file between this write and the row that references it.
                    var currentOld = Select("where EntityId = ? and ShopKey = ? and Seller = ? limit 1",
                        entry.EntityId, shop.ShopKey, seller).FirstOrDefault();
                    var currentTombstone = SelectTombstones(
                        "where EntityId = ? and ShopKey = ? and Seller = ? limit 1",
                        entry.EntityId, shop.ShopKey, seller).FirstOrDefault();
                    if (!SameImageEntryState(old, currentOld)
                        || !SameImageTombstoneState(oldTombstone, currentTombstone))
                        throw new InvalidOperationException("图片知识在保存期间发生并发修改或删除，请刷新后重试。");

                    var currentGlobalId = Select("where EntityId = ? limit 1", entry.EntityId).FirstOrDefault();
                    if (currentGlobalId != null
                        && !string.Equals(currentGlobalId.ShopKey, shop.ShopKey, StringComparison.Ordinal))
                        throw new InvalidOperationException("图片知识ID已属于其他ShopKey，拒绝跨店覆盖。");
                    var currentDuplicate = Select("where ShopKey = ? and ImageSha256 = ? and EntityId <> ? limit 1",
                        shop.ShopKey, sha256, entry.EntityId).FirstOrDefault();
                    if (currentDuplicate != null)
                        throw new InvalidOperationException("当前ShopKey已存在这张图片，请编辑已有图片知识。");

                    if (!SamePath(sourceImagePath, targetPath))
                    {
                        var targetExists = File.Exists(targetPath);
                        var targetMatches = targetExists
                            && string.Equals(ComputeSha256(targetPath), sha256, StringComparison.OrdinalIgnoreCase);
                        if (!targetMatches)
                        {
                            // If the existing row points at this exact path but claims a different
                            // digest, replacing it would corrupt the still-committed row if the
                            // following SQLite transaction failed. Refuse that ambiguous repair.
                            if (targetExists && currentOld != null && SamePath(currentOld.ImagePath, targetPath)
                                && !string.Equals(currentOld.ImageSha256, sha256, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException("现有图片记录引用了内容哈希不一致的文件，拒绝覆盖；请先修复原图记录。");

                            var tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                            try
                            {
                                File.Copy(sourceImagePath, tempPath, false);
                                if (!string.Equals(ComputeSha256(tempPath), sha256, StringComparison.OrdinalIgnoreCase))
                                    throw new IOException("原图在复制期间发生变化，已拒绝提交不一致的图片文件。");
                                if (targetExists)
                                {
                                    // Same-directory replacement is atomic on the managed image volume.
                                    File.Replace(tempPath, targetPath, null);
                                    replacedImage = true;
                                }
                                else
                                {
                                    File.Move(tempPath, targetPath);
                                    createdImage = true;
                                }
                            }
                            finally
                            {
                                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                            }
                        }
                    }
                    else
                    {
                        if (!File.Exists(targetPath))
                            throw new IOException("图片文件无法保存到当前店铺的知识目录。");
                        // Keep a read-only handle open through the SQLite commit. This
                        // prevents an external writer from changing the already-managed
                        // source file after its SHA-256 was checked but before the row commits.
                        samePathGuard = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (!string.Equals(ComputeSha256(samePathGuard), sha256, StringComparison.OrdinalIgnoreCase))
                            throw new IOException("图片在保存期间发生变化，已拒绝提交与OCR来源不一致的图片知识。");
                    }

                    DbHelper.Db.RunInTransaction(conn =>
                    {
                        // The job lease is checked inside the same SQLite transaction as
                        // the knowledge insert. Recovery/claim cannot interleave between
                        // authorization and commit, so an expired worker cannot publish.
                        if (!string.IsNullOrWhiteSpace(requiredLeaseJobId))
                        {
                            var activeLease = conn.ExecuteScalar<int>(
                                "select count(1) from VisualImageKnowledgeAutoImportJob where JobId = ? and Status = ? and LeaseToken = ?",
                                requiredLeaseJobId, "processing", requiredLeaseToken);
                            if (activeLease != 1)
                                throw new OperationCanceledException("图片知识自动入库任务租约已失效，拒绝提交旧执行者的知识记录。");
                        }
                        conn.InsertOrReplace(entry);
                        conn.Execute("delete from VisualImageKnowledgeSyncTombstone where EntityId = ? and ShopKey = ? and Seller = ?",
                            entry.EntityId, shop.ShopKey, seller);
                    });
                }
            }
            catch
            {
                if (samePathGuard != null)
                {
                    samePathGuard.Dispose();
                    samePathGuard = null;
                }
                // Never delete a path still owned by the previous committed row. If that
                // row referenced this same digest, replacement only repaired its bytes.
                if ((createdImage || replacedImage)
                    && (old == null || !SamePath(old.ImagePath, targetPath)))
                    TryDeleteManagedImageIfUnreferenced(targetPath, imageRoot, shop.ShopKey);
                throw;
            }
            finally
            {
                if (samePathGuard != null) samePathGuard.Dispose();
            }

            if (old != null && !SamePath(old.ImagePath, targetPath))
                TryDeleteManagedImageIfUnreferenced(old.ImagePath, imageRoot, shop.ShopKey);

            Log.Info("图片知识已保存: shopRef="
                + MyWebSocketServer.DiagnosticRef("shop", shop.ShopKey)
                + ", knowledgeId=" + entry.EntityId
                + ", ocrChars=" + entry.OcrText.Length);
            return entry;
        }

        internal static VisualImageKnowledgeEntry FindByImageSha256(
            string shopKey, string seller, string imageSha256)
        {
            var shop = ResolveScope(shopKey, seller);
            seller = (shop.SellerNick ?? string.Empty).Trim();
            imageSha256 = Clean(imageSha256, 64).ToLowerInvariant();
            if (imageSha256.Length != 64) return null;
            EnsureSchema();
            lock (Sync)
            {
                return Select("where ShopKey = ? and Seller = ? and ImageSha256 = ? limit 1",
                    shop.ShopKey, seller, imageSha256).FirstOrDefault();
            }
        }

        internal static VisualImageKnowledgeEntry FindByOcrText(
            string shopKey, string seller, string ocrText)
        {
            var shop = ResolveScope(shopKey, seller);
            seller = (shop.SellerNick ?? string.Empty).Trim();
            var fingerprint = NormalizeOcrForDedup(ocrText);
            if (fingerprint.Length < 2) return null;
            EnsureSchema();
            lock (Sync)
            {
                return FindByOcrTextUnsafe(shop.ShopKey, seller, fingerprint);
            }
        }

        private static VisualImageKnowledgeEntry FindByOcrTextUnsafe(
            string shopKey, string seller, string fingerprint)
        {
            if (string.IsNullOrWhiteSpace(fingerprint) || fingerprint.Length < 2) return null;
            var candidates = Select(
                "where ShopKey = ? and Seller = ? and OcrText is not null and OcrText <> '' order by UpdatedAtTicks desc",
                shopKey, seller);
            return candidates.FirstOrDefault(item => item != null
                && string.Equals(NormalizeOcrForDedup(item.OcrText), fingerprint, StringComparison.Ordinal));
        }

        private static string NormalizeOcrForDedup(string value)
        {
            value = Clean(value, MaxOcrChars);
            try { value = value.Normalize(NormalizationForm.FormKC); }
            catch { /* Keep the original OCR if it contains an invalid Unicode sequence. */ }
            value = value.ToLowerInvariant();
            // Ignore OCR line wrapping and whitespace differences, but retain punctuation,
            // symbols and all digits so different prices and identifiers stay distinct.
            return Regex.Replace(value, @"\s+", string.Empty);
        }

        internal static VisualImageKnowledgeEntry SaveAutomatic(
            string shopKey, string seller, VisualImageKnowledgeEntry entry, string sourceImagePath,
            string leaseJobId, string leaseToken)
        {
            if (string.IsNullOrWhiteSpace(leaseJobId) || string.IsNullOrWhiteSpace(leaseToken))
                throw new InvalidOperationException("图片知识自动入库缺少有效任务租约。");
            var shop = ResolveScope(shopKey, seller);
            seller = (shop.SellerNick ?? string.Empty).Trim();
            if (entry == null) throw new ArgumentNullException("entry");
            sourceImagePath = (sourceImagePath ?? string.Empty).Trim();
            if (sourceImagePath.Length == 0 || !File.Exists(sourceImagePath))
                throw new InvalidOperationException("自动导入图片文件不存在。");
            var imageSha256 = ComputeSha256(sourceImagePath);
            EnsureSchema();
            lock (Sync)
            {
                var existing = Select(
                    "where ShopKey = ? and Seller = ? and ImageSha256 = ? limit 1",
                    shop.ShopKey, seller, imageSha256).FirstOrDefault();
                if (existing != null)
                {
                    // Existing records may have been manually edited or disabled. An
                    // automatic replay is idempotent and must never overwrite that choice.
                    return existing;
                }

                var ocrFingerprint = NormalizeOcrForDedup(entry.OcrText);
                if (ocrFingerprint.Length >= 2)
                {
                    var duplicateByOcr = FindByOcrTextUnsafe(shop.ShopKey, seller, ocrFingerprint);
                    if (duplicateByOcr != null)
                        return duplicateByOcr;
                }

                var deleted = SelectTombstones(
                    "where ShopKey = ? and Seller = ? and ImageSha256 = ? and IdentityRetiredOnly = 0 limit 1",
                    shop.ShopKey, seller, imageSha256).FirstOrDefault();
                if (deleted != null)
                {
                    // Respect an explicit operator deletion. Repeated buyer messages
                    // must not silently resurrect the same image knowledge.
                    return null;
                }

                entry.Enabled = true;
                entry.ShopKey = shop.ShopKey;
                entry.Seller = seller;
                entry.ImageSha256 = imageSha256;
                return Save(shop.ShopKey, seller, entry, sourceImagePath, leaseJobId, leaseToken);
            }
        }

        internal static bool IsValidHitInfoRules(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return true;
            HitInfoRuleSet rules;
            return TryParseHitInfoRules(value, out rules);
        }

        public static bool Delete(string shopKey, string seller, string id)
        {
            var shop = ResolveScope(shopKey, seller);
            seller = (shop.SellerNick ?? string.Empty).Trim();
            id = Clean(id, 80);
            if (id.Length == 0) return false;
            EnsureSchema();
            var imageRoot = GetImageDirectory(shop);
            VisualImageKnowledgeEntry item;
            lock (Sync)
            {
                item = Select("where EntityId = ? and ShopKey = ? and Seller = ? limit 1",
                    id, shop.ShopKey, seller).FirstOrDefault();
                if (item != null)
                {
                    DbHelper.Db.RunInTransaction(conn =>
                    {
                        conn.Execute(
                            "insert or replace into VisualImageKnowledgeSyncTombstone(EntityId,ShopKey,Seller,ImageSha256,DeletedAtTicks,SyncDirty,CloudRevision,DependentKnowledgeRevoked,IdentityRetiredOnly) values(?,?,?,?,?,1,?,0,0)",
                            item.EntityId, shop.ShopKey, seller, item.ImageSha256, DateTime.Now.Ticks, item.CloudRevision);
                        var deleted = conn.Execute(
                            "delete from VisualImageKnowledgeEntry where EntityId = ? and ShopKey = ? and Seller = ?",
                            id, shop.ShopKey, seller);
                        if (deleted != 1)
                            throw new InvalidOperationException("图片知识删除事务未删除唯一记录，已回滚墓碑写入。");
                    });
                }
                else if (!SelectTombstones("where EntityId = ? and ShopKey = ? and Seller = ? limit 1",
                    id, shop.ShopKey, seller).Any())
                {
                    return false;
                }
            }
            // Idempotent retry: if the image row was tombstoned but dependent V2
            // records could not be disabled on the first attempt, repeat the revoke.
            ReconcileDeletedImageKnowledge(shop, id);
            if (item != null)
                TryDeleteManagedImageIfUnreferenced(item.ImagePath, imageRoot, shop.ShopKey);
            else
                TryDeleteManagedImagesForEntity(id, imageRoot, shop.ShopKey);
            Log.Info("图片知识已删除: shopRef="
                + MyWebSocketServer.DiagnosticRef("shop", shop.ShopKey) + ", knowledgeId=" + id);
            return true;
        }

        /// <summary>
        /// Build one bounded delta request. Images are sent one at a time so the normal
        /// three-second status/message sync cannot accidentally create multi-megabyte bursts.
        /// </summary>
        public static JObject BuildCloudSyncRequest(string shopId, string seller)
        {
            var shop = ResolveScope(shopId, seller);
            seller = (shop.SellerNick ?? string.Empty).Trim();
            EnsureSchema();
            ReconcilePendingDeletedImageKnowledge(shop);
            ReconcilePendingDisabledImageKnowledge(shop);
            lock (Sync)
            {
                var state = SelectSyncState(shop.ShopKey, seller);
                // Do not limit the metadata scan to the oldest 50 rows: permanently
                // missing/corrupt files at the head would starve every healthy later row.
                // The outgoing payload is still bounded by count and byte limits below.
                var pendingItems = Select("where ShopKey = ? and Seller = ? and SyncDirty = 1 order by UpdatedAtTicks asc, EntityId asc",
                    shop.ShopKey, seller);
                // Scan all dirty tombstones so one malformed oldest timestamp cannot
                // starve valid deletes behind it. The outgoing batch remains capped at 50.
                var tombstones = SelectTombstones("where ShopKey = ? and Seller = ? and SyncDirty = 1 and IdentityRetiredOnly = 0 order by DeletedAtTicks asc, EntityId asc",
                    shop.ShopKey, seller);
                var upserts = new JArray();
                long pendingImageBytes = 0;
                foreach (var pending in pendingItems)
                {
                    if (upserts.Count >= 5 || pendingImageBytes >= 8L * 1024L * 1024L) break;
                    try
                    {
                        // Legacy rows may predate rule validation; skip only this row so the remaining batch can sync.
                        var hitInfo = pending.HitInfo ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(hitInfo))
                        {
                            HitInfoRuleSet parsedRules;
                            if (!TryParseHitInfoRules(hitInfo, out parsedRules))
                            {
                                Log.ErrorWithMaxCount(
                                    "图片知识命中信息格式无效，跳过该条云同步以免整批失败，请在图片知识编辑窗口修正。id=" + pending.EntityId,
                                    5);
                                continue;
                            }
                        }
                        if (!IsManagedImagePath(pending.ImagePath, GetImageDirectory(shop)) || !File.Exists(pending.ImagePath))
                        {
                            Log.ErrorWithMaxCount("图片知识原图缺失，保留待同步记录并继续处理其他图片: " + pending.EntityId, 5);
                            continue;
                        }
                        var bytes = File.ReadAllBytes(pending.ImagePath);
                        if (bytes.Length <= 0 || bytes.Length > MaxImageBytes)
                        {
                            Log.ErrorWithMaxCount("图片知识原图超过同步大小限制，保留待同步记录: " + pending.EntityId, 5);
                            continue;
                        }
                        var digest = ComputeSha256(bytes);
                        if (!string.Equals(digest, pending.ImageSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            Log.ErrorWithMaxCount("图片知识原图哈希不匹配，拒绝同步损坏数据: " + pending.EntityId, 5);
                            continue;
                        }
                        if (upserts.Count > 0 && pendingImageBytes + bytes.Length > 8L * 1024L * 1024L)
                            continue;
                        upserts.Add(new JObject
                        {
                            ["id"] = pending.EntityId,
                            ["base_revision"] = pending.CloudRevision,
                            ["image_name"] = pending.ImageName ?? Path.GetFileName(pending.ImagePath),
                            ["mime_type"] = VisionImageResolver.DetectMime(bytes),
                            ["image_sha256"] = digest,
                            ["image_base64"] = string.Equals(
                                pending.CloudImageSha256, digest, StringComparison.OrdinalIgnoreCase)
                                ? string.Empty
                                : Convert.ToBase64String(bytes),
                            ["ocr_text"] = pending.OcrText ?? string.Empty,
                            ["hit_info"] = hitInfo,
                            ["description"] = pending.Description ?? string.Empty,
                            ["enabled"] = pending.Enabled,
                            ["updated_at"] = ToUtcIso(pending.UpdatedAtTicks)
                        });
                        pendingImageBytes += bytes.Length;
                    }
                    catch (Exception ex)
                    {
                        Log.ErrorWithMaxCount("读取待同步图片知识失败，跳过此条并继续：" + pending.EntityId + " " + ex.Message, 5);
                    }
                }

                var deletes = new JArray();
                foreach (var tombstone in tombstones)
                {
                    if (deletes.Count >= 50) break;
                    try
                    {
                        var tombstoneId = Clean(tombstone.EntityId, 80);
                        if (tombstoneId.Length == 0)
                            throw new InvalidOperationException("图片知识删除墓碑缺少实体ID。");
                        deletes.Add(new JObject
                        {
                            ["id"] = tombstoneId,
                            ["base_revision"] = tombstone.CloudRevision,
                            ["deleted_at"] = ToUtcIso(tombstone.DeletedAtTicks)
                        });
                    }
                    catch (Exception ex)
                    {
                        Log.ErrorWithMaxCount("图片知识删除墓碑无效，保留该记录并继续处理后续删除: "
                            + tombstone.EntityId + " " + ex.Message, 5);
                    }
                }
                var knownImages = new JArray();
                foreach (var known in Select("where ShopKey = ? and Seller = ? order by EntityId asc",
                    shop.ShopKey, seller))
                {
                    if (known == null || string.IsNullOrWhiteSpace(known.EntityId)
                        || string.IsNullOrWhiteSpace(known.ImageSha256)
                        || !IsManagedImagePath(known.ImagePath, GetImageDirectory(shop))
                        || !File.Exists(known.ImagePath)) continue;
                    knownImages.Add(new JObject
                    {
                        ["id"] = known.EntityId,
                        ["image_sha256"] = known.ImageSha256
                    });
                }
                return new JObject
                {
                    ["shop_id"] = shop.ShopId,
                    ["shop_key"] = shop.ShopId,
                    ["seller"] = seller,
                    ["since_revision"] = state == null ? 0 : state.LastCloudRevision,
                    ["upserts"] = upserts,
                    ["deletes"] = deletes,
                    ["known_images"] = knownImages
                };
            }
        }

        /// <summary>
        /// Apply a server delta/conflict snapshot only after all files have been verified.
        /// Each image is written through a temporary file inside the current shop's managed
        /// directory; Save() then applies the same validation and atomic file ownership rules
        /// as a locally uploaded image.
        /// </summary>
        public static void ApplyCloudSyncResponse(string shopId, string seller, JObject response)
        {
            var shop = ResolveScope(shopId, seller);
            seller = (shop.SellerNick ?? string.Empty).Trim();
            if (response == null) throw new ArgumentNullException(nameof(response));
            var responseShopId = ((string)response["shop_id"] ?? (string)response["shop_key"] ?? string.Empty).Trim();
            var legacyResponseShopId = ((string)response["shop_key"] ?? string.Empty).Trim();
            if (responseShopId.Length == 0
                || !string.Equals(responseShopId, shop.ShopId, StringComparison.Ordinal)
                || (legacyResponseShopId.Length > 0
                    && !string.Equals(responseShopId, legacyResponseShopId, StringComparison.Ordinal)))
                throw new InvalidOperationException("云端图片知识响应的ShopId不匹配。");
            EnsureSchema();

            if (response.Value<bool?>("reset_cursor") == true)
            {
                // The cloud database was restored to a revision older than this desktop's
                // cursor. Re-stage every local record/tombstone and restart from revision 0;
                // otherwise max(cursor) would permanently prevent a full reconciliation.
                lock (Sync)
                {
                    DbHelper.Db.Execute(
                        "update VisualImageKnowledgeEntry set SyncDirty=1,CloudRevision=0,CloudImageSha256='' where ShopKey=? and Seller=?",
                        shop.ShopKey, seller);
                    DbHelper.Db.Execute(
                        "update VisualImageKnowledgeSyncTombstone set SyncDirty=1,CloudRevision=0 where ShopKey=? and Seller=? and IdentityRetiredOnly=0",
                        shop.ShopKey, seller);
                    DbHelper.Db.Execute(
                        "insert or replace into VisualImageKnowledgeSyncState(ShopKey,Seller,LastCloudRevision,UpdatedAtTicks) values(?,?,0,?)",
                        shop.ShopKey, seller, DateTime.Now.Ticks);
                }
                Log.ErrorWithMaxCount("图片知识云端修订号低于本地游标，已启动本店全量重新对账。", 5);
                return;
            }

            var upserts = response["upserts"] as JArray ?? new JArray();
            var deletes = response["deletes"] as JArray ?? new JArray();
            var conflicts = response["conflicts"] as JArray ?? new JArray();
            if (conflicts.Count > 0)
                Log.ErrorWithMaxCount("图片知识检测到另一端并发修改，已按云端版本进行冲突收敛；请检查本轮编辑是否需要重新提交。", 10);

            // Separate upsert/delete arrays are convenient for JSON consumers, but
            // their order must be restored by revision before applying (delete then
            // restore of the same ID must converge to the later restore, not delete).
            var actions = new List<Tuple<long, string, JObject, JObject>>();
            foreach (var item in upserts.OfType<JObject>())
                actions.Add(Tuple.Create(item.Value<long?>("revision") ?? 0, "upsert", item, item));
            foreach (var item in deletes.OfType<JObject>())
                actions.Add(Tuple.Create(item.Value<long?>("revision") ?? 0, "delete", item, item));
            foreach (var wrapper in conflicts.OfType<JObject>())
            {
                var kind = (string)wrapper["kind"] ?? "upsert";
                var data = wrapper["item"] as JObject ?? wrapper;
                actions.Add(Tuple.Create(data.Value<long?>("revision") ?? 0, kind, data, wrapper));
            }
            foreach (var action in actions
                .OrderBy(x => x.Item1)
                // The server may return the same canonical image in both its delta and
                // duplicate-ID conflict list. Re-key the local duplicate first, otherwise
                // the ordinary upsert hits the ShopKey/image-hash unique index and blocks
                // the conflict wrapper that tells us which local ID must be adopted.
                .ThenBy(x => Clean((string)x.Item4["local_id"], 80).Length > 0 ? 0 : 1))
            {
                var kind = action.Item2;
                var data = action.Item3;
                var wrapper = action.Item4;
                var duplicateLocalId = Clean((string)wrapper["local_id"], 80);
                var cloudId = Clean((string)data["id"], 80);
                if (duplicateLocalId.Length > 0 && cloudId.Length > 0
                    && !string.Equals(duplicateLocalId, cloudId, StringComparison.Ordinal))
                {
                    if (!string.Equals(kind, "upsert", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("图片知识重复ID冲突只能由有效云端upsert收敛。");
                    ApplyCloudUpsert(shop, seller, data, duplicateLocalId);
                }
                else if (string.Equals(kind, "delete", StringComparison.OrdinalIgnoreCase))
                    ApplyCloudDelete(shop, seller, data);
                else
                    ApplyCloudUpsert(shop, seller, data);
            }

            // A server-side no-op acknowledgement clears only the exact local
            // version that was sent. A concurrent edit remains dirty for the next
            // cycle; the acknowledgement can never erase newer local work.
            var acknowledged = response["acknowledged"] as JArray ?? new JArray();
            if (acknowledged.Count > 0)
            {
                lock (Sync)
                {
                    foreach (var ack in acknowledged.OfType<JObject>())
                    {
                        var id = Clean((string)ack["id"], 80);
                        var sha = Clean((string)ack["image_sha256"], 64);
                        var local = Select("where EntityId=? and ShopKey=? and Seller=? limit 1",
                            id, shop.ShopKey, seller).FirstOrDefault();
                        if (local == null || !local.SyncDirty) continue;
                        var sameVersion =
                            string.Equals(local.ImageSha256, (string)ack["image_sha256"], StringComparison.OrdinalIgnoreCase)
                            && string.Equals(local.ImageName ?? string.Empty, (string)ack["image_name"] ?? string.Empty, StringComparison.Ordinal)
                            && string.Equals(local.OcrText ?? string.Empty, (string)ack["ocr_text"] ?? string.Empty, StringComparison.Ordinal)
                            && string.Equals(local.HitInfo ?? string.Empty, (string)ack["hit_info"] ?? string.Empty, StringComparison.Ordinal)
                            && string.Equals(local.Description ?? string.Empty, (string)ack["description"] ?? string.Empty, StringComparison.Ordinal)
                            && local.Enabled == (ack.Value<bool?>("enabled") ?? true);
                        if (!sameVersion) continue;
                        DbHelper.Db.Execute(
                            "update VisualImageKnowledgeEntry set SyncDirty=0,CloudRevision=?,CloudImageSha256=? where EntityId=? and ShopKey=? and Seller=? and SyncDirty=1",
                            ack.Value<long?>("revision") ?? 0L, sha, id, shop.ShopKey, seller);
                    }
                }
            }

            var needsBlob = response["needs_blob"] as JArray ?? new JArray();
            if (needsBlob.Count > 0)
            {
                lock (Sync)
                {
                    foreach (var item in needsBlob.OfType<JObject>())
                    {
                        var id = Clean((string)item["id"], 80);
                        var sha = Clean((string)item["image_sha256"], 64);
                        var local = Select("where EntityId=? and ShopKey=? and Seller=? limit 1",
                            id, shop.ShopKey, seller).FirstOrDefault();
                        if (local == null || !local.SyncDirty
                            || !string.Equals(local.ImageSha256, sha, StringComparison.OrdinalIgnoreCase))
                            continue;
                        DbHelper.Db.Execute(
                            "update VisualImageKnowledgeEntry set CloudImageSha256='',SyncDirty=1 where EntityId=? and ShopKey=? and Seller=? and SyncDirty=1",
                            id, shop.ShopKey, seller);
                    }
                }
            }

            var revision = response.Value<long?>("revision") ?? 0;
            lock (Sync)
            {
                var previous = SelectSyncState(shop.ShopKey, seller);
                if (previous != null) revision = Math.Max(revision, previous.LastCloudRevision);
                DbHelper.Db.Execute(
                    "insert or replace into VisualImageKnowledgeSyncState(ShopKey,Seller,LastCloudRevision,UpdatedAtTicks) values(?,?,?,?)",
                    shop.ShopKey, seller, revision, DateTime.Now.Ticks);
            }
            // Remote deletes are evidence revocations too. Apply them immediately
            // after the image DB transaction, then retry durably on later sync cycles.
            ReconcilePendingDeletedImageKnowledge(shop);
            ReconcilePendingDisabledImageKnowledge(shop);
        }

        private static bool ReconcileDeletedImageByHash(
            ShopContext shop, string seller, string cloudId, string imageSha256,
            long revision)
        {
            lock (Sync)
            {
                var tombstones = SelectTombstones(
                    "where ShopKey=? and Seller=? and ImageSha256=? and IdentityRetiredOnly=0 order by DeletedAtTicks desc",
                    shop.ShopKey, seller, imageSha256).Where(x => x != null).ToList();
                if (tombstones.Count == 0) return false;
                // Wall clocks on two Windows devices are not a safe conflict-ordering
                // primitive. An unacknowledged local tombstone is a delete-wins barrier;
                // only an already-acknowledged tombstone may be superseded by a later
                // cloud upsert (an explicit restore).
                var pendingTombstones = tombstones.Where(x => x.SyncDirty).ToList();
                if (pendingTombstones.Count == 0)
                {
                    // An acknowledged tombstone is superseded only by a strictly
                    // newer cloud upsert. Delayed pages must never resurrect an
                    // image whose delete revision is already at or beyond this event.
                    if (tombstones.Any(x => IsStaleCloudImageRevision(x.CloudRevision, revision)))
                        return true;
                    DbHelper.Db.RunInTransaction(conn =>
                    {
                        foreach (var stale in tombstones)
                            conn.Execute("delete from VisualImageKnowledgeSyncTombstone where EntityId=? and ShopKey=? and Seller=?",
                                stale.EntityId, shop.ShopKey, seller);
                    });
                    return false;
                }
                var latest = pendingTombstones.OrderByDescending(x => x.DeletedAtTicks).First();

                var globalCloudId = Select("where EntityId=? limit 1", cloudId).FirstOrDefault();
                if (globalCloudId != null
                    && (!string.Equals(globalCloudId.ShopKey, shop.ShopKey, StringComparison.Ordinal)
                        || !string.Equals(globalCloudId.Seller, seller, StringComparison.Ordinal)))
                    throw new InvalidOperationException("云端规范图片知识ID已被其他店铺或卖家占用，拒绝应用删除墓碑。");

                var canonicalEntry = Select("where EntityId=? and ShopKey=? and Seller=? limit 1",
                    cloudId, shop.ShopKey, seller).FirstOrDefault();
                if (canonicalEntry != null && canonicalEntry.SyncDirty
                    && canonicalEntry.UpdatedAtTicks > latest.DeletedAtTicks)
                {
                    // A deliberate local restore/edit happened after the delete. Remove
                    // the obsolete marker so the next request cannot send an upsert and
                    // delete for the same identity in one batch.
                    DbHelper.Db.RunInTransaction(conn =>
                    {
                        foreach (var stale in tombstones)
                            conn.Execute("delete from VisualImageKnowledgeSyncTombstone where EntityId=? and ShopKey=? and Seller=?",
                                stale.EntityId, shop.ShopKey, seller);
                    });
                    return false;
                }
                var canonicalTombstone = tombstones.FirstOrDefault(x =>
                    string.Equals(x.EntityId, cloudId, StringComparison.Ordinal));
                var mergedDeletedAt = pendingTombstones.Max(x => x.DeletedAtTicks);
                var imageRoot = GetImageDirectory(shop);
                DbHelper.Db.RunInTransaction(conn =>
                {
                    if (canonicalEntry != null)
                        conn.Execute("delete from VisualImageKnowledgeEntry where EntityId=? and ShopKey=? and Seller=?",
                            cloudId, shop.ShopKey, seller);
                    if (canonicalTombstone != null)
                        conn.Execute(
                            "update VisualImageKnowledgeSyncTombstone set DeletedAtTicks=?,SyncDirty=1,CloudRevision=?,ImageSha256=?,DependentKnowledgeRevoked=0 where EntityId=? and ShopKey=? and Seller=?",
                            mergedDeletedAt, MaxCloudImageRevision(canonicalTombstone.CloudRevision, revision),
                            imageSha256, cloudId, shop.ShopKey, seller);
                    else
                    {
                        var changed = conn.Execute(
                            "update VisualImageKnowledgeSyncTombstone set EntityId=?,SyncDirty=1,CloudRevision=?,ImageSha256=?,DependentKnowledgeRevoked=0 where EntityId=? and ShopKey=? and Seller=?",
                            cloudId, MaxCloudImageRevision(latest.CloudRevision, revision),
                            imageSha256, latest.EntityId, shop.ShopKey, seller);
                        if (changed != 1) throw new InvalidOperationException("图片知识删除墓碑规范ID迁移失败，已回滚。");
                    }
                    foreach (var stale in tombstones.Where(x =>
                        !string.Equals(x.EntityId, cloudId, StringComparison.Ordinal)
                        && !string.Equals(x.EntityId, latest.EntityId, StringComparison.Ordinal)))
                        conn.Execute("delete from VisualImageKnowledgeSyncTombstone where EntityId=? and ShopKey=? and Seller=?",
                            stale.EntityId, shop.ShopKey, seller);
                    if (canonicalTombstone != null && !string.Equals(latest.EntityId, cloudId, StringComparison.Ordinal))
                        conn.Execute("delete from VisualImageKnowledgeSyncTombstone where EntityId=? and ShopKey=? and Seller=?",
                            latest.EntityId, shop.ShopKey, seller);
                });
                if (canonicalEntry != null)
                    TryDeleteManagedImageIfUnreferenced(canonicalEntry.ImagePath, imageRoot, shop.ShopKey);
                Log.Info("图片知识删除优先冲突已按图片哈希迁移墓碑，阻止云端副本复活: shopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", shop.ShopKey) + ", knowledgeId=" + cloudId);
                return true;
            }
        }

        private static void RekeyLocalDuplicateForCloudUpsert(
            ShopContext shop, string seller, string localId, string cloudId, string imageSha256, long revision)
        {
            if (string.IsNullOrWhiteSpace(localId) || string.IsNullOrWhiteSpace(cloudId)
                || string.Equals(localId, cloudId, StringComparison.Ordinal)) return;
            lock (Sync)
            {
                var local = string.IsNullOrWhiteSpace(localId) ? null
                    : Select("where EntityId=? and ShopKey=? and Seller=? limit 1",
                        localId, shop.ShopKey, seller).FirstOrDefault();
                if (local == null)
                {
                    // A stale client base_revision can make the server return the canonical
                    // delta without a local_id conflict wrapper. Recover the duplicate by the
                    // already-validated content hash, but only inside this exact ShopKey/seller.
                    var duplicates = Select(
                        "where ShopKey=? and Seller=? and ImageSha256=? and EntityId<>? order by UpdatedAtTicks desc limit 2",
                        shop.ShopKey, seller, imageSha256, cloudId);
                    if (duplicates.Count > 1)
                        throw new InvalidOperationException("同一店铺发现多个相同图片哈希的本地知识记录；拒绝自动选择并覆盖。");
                    local = duplicates.FirstOrDefault();
                    if (local != null) localId = local.EntityId;
                }
                if (local == null) return;
                if (!string.Equals(local.ImageSha256, imageSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("图片知识冲突ID的本地图片哈希与云端规范记录不一致；保留本地文件和记录，等待人工复核。");

                var globalCloudId = Select("where EntityId=? limit 1", cloudId).FirstOrDefault();
                if (globalCloudId != null)
                {
                    if (!string.Equals(globalCloudId.ShopKey, shop.ShopKey, StringComparison.Ordinal)
                        || !string.Equals(globalCloudId.Seller, seller, StringComparison.Ordinal))
                        throw new InvalidOperationException("云端规范图片知识ID已被其他店铺或卖家占用，拒绝覆盖。");
                    throw new InvalidOperationException("本地同时存在冲突ID和云端规范ID；为避免覆盖任一图片知识，已停止自动合并。");
                }

                // Keep the existing ImagePath and SyncDirty metadata. The old file remains
                // owned by the row until the canonical row has been saved successfully.
                // If the following file write or cloud apply fails, the re-keyed row still
                // contains the complete local image and can be retried with the new ID.
                DbHelper.Db.RunInTransaction(conn =>
                {
                    var changed = conn.Execute(
                        "update VisualImageKnowledgeEntry set EntityId=?,CloudRevision=? where EntityId=? and ShopKey=? and Seller=?",
                        cloudId, MaxCloudImageRevision(local.CloudRevision, revision),
                        localId, shop.ShopKey, seller);
                    if (changed != 1)
                        throw new InvalidOperationException("图片知识冲突ID原子迁移未更新唯一记录；已回滚本次迁移。");
                    conn.Execute(
                        "delete from VisualImageKnowledgeSyncTombstone where EntityId=? and ShopKey=? and Seller=?",
                        localId, shop.ShopKey, seller);
                    conn.Execute(
                        "delete from VisualImageKnowledgeSyncTombstone where EntityId=? and ShopKey=? and Seller=?",
                        cloudId, shop.ShopKey, seller);
                    // The local identity is retired, not a cloud delete. Keep a
                    // local-only revocation outbox so any V2 facts still pointing at
                    // the old ID are disabled even if this process restarts mid-sync.
                    conn.Execute(
                        "insert or replace into VisualImageKnowledgeSyncTombstone(EntityId,ShopKey,Seller,ImageSha256,DeletedAtTicks,SyncDirty,CloudRevision,DependentKnowledgeRevoked,IdentityRetiredOnly) values(?,?,?,?,?,0,?,0,1)",
                        localId, shop.ShopKey, seller, imageSha256, DateTime.Now.Ticks,
                        MaxCloudImageRevision(local.CloudRevision, revision));
                });
            }
        }

        private static void ApplyCloudUpsert(ShopContext shop, string seller, JObject data, string duplicateLocalId = null)
        {
            var id = Clean((string)data["id"], 80);
            var base64 = (string)data["image_base64"] ?? string.Empty;
            var expectedSha = Clean((string)data["image_sha256"], 64);
            if (id.Length == 0 || expectedSha.Length != 64)
                throw new InvalidOperationException("云端图片知识缺少有效ID或SHA-256。");
            byte[] bytes;
            if (base64.Length > 0)
            {
                try { bytes = Convert.FromBase64String(base64); }
                catch { throw new InvalidOperationException("云端图片知识Base64无效。"); }
            }
            else
            {
                // Metadata-only delta: reuse a verified local image when the
                // server confirms the exact SHA-256 already held by this shop.
                var reuseId = Clean(duplicateLocalId, 80);
                if (reuseId.Length == 0) reuseId = id;
                var localImage = reuseId.Length > 0
                    ? Select("where EntityId=? and ShopKey=? and Seller=? limit 1",
                        reuseId, shop.ShopKey, seller).FirstOrDefault()
                    : null;
                if (localImage == null)
                    localImage = Select("where ImageSha256=? and ShopKey=? and Seller=? limit 1",
                        expectedSha, shop.ShopKey, seller).FirstOrDefault();
                if (localImage == null
                    || !string.Equals(localImage.ImageSha256, expectedSha, StringComparison.OrdinalIgnoreCase)
                    || !IsManagedImagePath(localImage.ImagePath, GetImageDirectory(shop))
                    || !File.Exists(localImage.ImagePath))
                    throw new InvalidOperationException("云端省略图片数据，但本店不存在匹配SHA-256的本地原图。");
                bytes = File.ReadAllBytes(localImage.ImagePath);
            }
            if (bytes.Length <= 0 || bytes.Length > MaxImageBytes)
                throw new InvalidOperationException("云端图片知识大小无效。");
            var sha = ComputeSha256(bytes);
            if (!string.Equals(sha, expectedSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("云端图片知识SHA-256校验失败。");
            var mime = VisionImageResolver.DetectMime(bytes);
            if (!string.Equals(mime, Clean((string)data["mime_type"], 40), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("云端图片知识MIME与文件内容不匹配。");

            var revision = data.Value<long?>("revision") ?? 0;
            if (revision <= 0)
                throw new InvalidOperationException("云端图片知识缺少有效revision，拒绝应用可能覆盖本地墓碑的快照。");
            var cloudUpdatedAt = ParseUtcTicks((string)data["updated_at"]);
            var imageName = Clean((string)data["image_name"], 180);
            if (imageName.Length == 0) imageName = "图片-" + sha.Substring(0, 12) + ExtensionForMime(mime);
            var cloudOcrText = Clean((string)data["ocr_text"], MaxOcrChars);
            var cloudHitInfo = Clean((string)data["hit_info"], MaxHitInfoChars);
            var cloudDescription = Clean((string)data["description"], MaxDescriptionChars);
            var cloudEnabled = data.Value<bool?>("enabled") ?? true;
            // Validate the entire cloud payload (base64, byte limit, SHA-256 and MIME)
            // before touching the local identity. A malformed response must never delete
            // or re-key the only durable copy of a local image.
            if (ReconcileDeletedImageByHash(shop, seller, id, sha, revision))
                return;
            RekeyLocalDuplicateForCloudUpsert(
                shop, seller, Clean(duplicateLocalId, 80), id, sha, revision);
            var root = GetImageDirectory(shop);
            Directory.CreateDirectory(root);
            var temp = Path.Combine(root, ".sync-" + Guid.NewGuid().ToString("N") + ExtensionForMime(mime));
            lock (Sync)
            {
                var local = Select("where EntityId=? and ShopKey=? and Seller=? limit 1",
                    id, shop.ShopKey, seller).FirstOrDefault();
                var localContentChanged = local != null
                    && (!string.Equals(local.ImageSha256, sha, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(local.ImageName ?? string.Empty, imageName, StringComparison.Ordinal)
                        || !string.Equals(local.OcrText ?? string.Empty, cloudOcrText, StringComparison.Ordinal)
                        || !string.Equals(local.HitInfo ?? string.Empty, cloudHitInfo, StringComparison.Ordinal)
                        || !string.Equals(local.Description ?? string.Empty, cloudDescription, StringComparison.Ordinal)
                        || local.Enabled != cloudEnabled);
                if (local != null && IsStaleCloudImageRevision(local.CloudRevision, revision))
                    return;
                if (local != null && local.SyncDirty
                    && (local.UpdatedAtTicks > cloudUpdatedAt || localContentChanged))
                {
                    // A user edit made while the HTTP request was in flight must not be
                    // overwritten by the acknowledgement of the older payload. Content
                    // comparison also protects against a Windows clock that lags the server.
                    DbHelper.Db.Execute(
                        "update VisualImageKnowledgeEntry set CloudRevision=? where EntityId=? and ShopKey=? and Seller=?",
                        MaxCloudImageRevision(local.CloudRevision, revision), id, shop.ShopKey, seller);
                    return;
                }
                var localDelete = SelectTombstones("where EntityId=? and ShopKey=? and Seller=? limit 1",
                    id, shop.ShopKey, seller).FirstOrDefault();
                if (localDelete != null && localDelete.SyncDirty)
                {
                    // An unacknowledged delete wins regardless of device clock skew.
                    DbHelper.Db.Execute(
                        "update VisualImageKnowledgeSyncTombstone set CloudRevision=? where EntityId=? and ShopKey=? and Seller=?",
                        MaxCloudImageRevision(localDelete.CloudRevision, revision), id, shop.ShopKey, seller);
                    return;
                }
                if (localDelete != null && IsStaleCloudImageRevision(localDelete.CloudRevision, revision))
                    return;

                try
                {
                    File.WriteAllBytes(temp, bytes);
                    var entry = new VisualImageKnowledgeEntry
                    {
                        EntityId = id,
                        ShopKey = shop.ShopKey,
                        Seller = seller,
                        ImageName = imageName,
                        ImageSha256 = sha,
                        OcrText = cloudOcrText,
                        HitInfo = cloudHitInfo,
                        Description = cloudDescription,
                        Enabled = cloudEnabled
                    };
                    // Save() uses the same re-entrant Sync monitor. Holding it across the
                    // guard, file replacement and acknowledgement makes the whole apply
                    // atomic relative to local Save/Delete operations.
                    Save(shop.ShopKey, seller, entry, temp);
                    DbHelper.Db.Execute(
                        "update VisualImageKnowledgeEntry set Enabled=?,SyncDirty=0,CloudRevision=?,CloudImageSha256=? where EntityId=? and ShopKey=? and Seller=?",
                        cloudEnabled ? 1 : 0, revision, sha, id, shop.ShopKey, seller);
                    DbHelper.Db.Execute(
                        "delete from VisualImageKnowledgeSyncTombstone where EntityId=? and ShopKey=? and Seller=?",
                        id, shop.ShopKey, seller);
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }
            }
        }

        private static void ApplyCloudDelete(ShopContext shop, string seller, JObject data)
        {
            var id = Clean((string)data["id"], 80);
            if (id.Length == 0) return;
            var revision = data.Value<long?>("revision") ?? 0;
            if (revision <= 0)
                throw new InvalidOperationException("云端图片知识删除缺少有效revision，拒绝应用不确定的删除/恢复顺序。");
            var deletedAt = ParseUtcTicks((string)data["deleted_at"]);
            VisualImageKnowledgeEntry old;
            lock (Sync)
            {
                old = Select("where EntityId=? and ShopKey=? and Seller=? limit 1",
                    id, shop.ShopKey, seller).FirstOrDefault();
                var localDelete = SelectTombstones("where EntityId=? and ShopKey=? and Seller=? limit 1",
                    id, shop.ShopKey, seller).FirstOrDefault();

                if (old != null && IsStaleCloudImageRevision(old.CloudRevision, revision))
                {
                    // Never let an out-of-order delete roll an already-applied
                    // upsert backwards, whether that row is clean or locally dirty.
                    if (old.SyncDirty)
                        DbHelper.Db.Execute(
                            "update VisualImageKnowledgeEntry set CloudRevision=? where EntityId=? and ShopKey=? and Seller=?",
                            MaxCloudImageRevision(old.CloudRevision, revision), id, shop.ShopKey, seller);
                    return;
                }
                if (localDelete != null && localDelete.SyncDirty)
                {
                    // Preserve an unacknowledged local delete regardless of device clock skew.
                    DbHelper.Db.Execute(
                        "update VisualImageKnowledgeSyncTombstone set CloudRevision=? where EntityId=? and ShopKey=? and Seller=?",
                        MaxCloudImageRevision(localDelete.CloudRevision, revision), id, shop.ShopKey, seller);
                    return;
                }
                if (localDelete != null && IsStaleCloudImageRevision(localDelete.CloudRevision, revision))
                    return;

                var deletedAtTicks = deletedAt > 0 ? deletedAt : DateTime.Now.Ticks;
                var preservedSha = old != null ? old.ImageSha256
                    : localDelete == null ? string.Empty : localDelete.ImageSha256;
                DbHelper.Db.RunInTransaction(conn =>
                {
                    if (old != null)
                        conn.Execute("delete from VisualImageKnowledgeEntry where EntityId=? and ShopKey=? and Seller=?",
                            id, shop.ShopKey, seller);
                    conn.Execute(
                        "insert or replace into VisualImageKnowledgeSyncTombstone(EntityId,ShopKey,Seller,ImageSha256,DeletedAtTicks,SyncDirty,CloudRevision) values(?,?,?,?,?,0,?)",
                        id, shop.ShopKey, seller, preservedSha, deletedAtTicks, revision);
                });
                if (old != null)
                    TryDeleteManagedImageIfUnreferenced(old.ImagePath, GetImageDirectory(shop), shop.ShopKey);
            }
        }

        internal static long MaxCloudImageRevision(long current, long incoming)
        {
            return Math.Max(Math.Max(0L, current), Math.Max(0L, incoming));
        }

        internal static bool IsStaleCloudImageRevision(long current, long incoming)
        {
            return incoming <= 0 || (current > 0 && current >= incoming);
        }

        private static VisualImageKnowledgeSyncState SelectSyncState(string shopKey, string seller)
        {
            return (DbHelper.Db.Select(typeof(VisualImageKnowledgeSyncState),
                "where ShopKey = ? and Seller = ? limit 1", shopKey, seller) ?? new List<object>())
                .OfType<VisualImageKnowledgeSyncState>().FirstOrDefault();
        }

        internal static long GetLastCloudRevision(string shopKey, string seller)
        {
            var shop = ResolveScope(shopKey, seller);
            EnsureSchema();
            lock (Sync)
            {
                var state = SelectSyncState(shop.ShopKey, shop.SellerNick);
                return state == null ? 0L : Math.Max(0L, state.LastCloudRevision);
            }
        }

                internal static VisualImageKnowledgeUploadSession GetUploadSession(string shopKey, string seller, string entityId)
        {
            var shop = ResolveScope(shopKey, seller);
            EnsureSchema();
            lock (Sync)
            {
                return (DbHelper.Db.Select(typeof(VisualImageKnowledgeUploadSession),
                    "where EntityId = ? and ShopKey = ? and Seller = ? limit 1",
                    entityId, shop.ShopKey, shop.SellerNick) ?? new List<object>())
                    .OfType<VisualImageKnowledgeUploadSession>().FirstOrDefault();
            }
        }

        internal static void SaveUploadSession(string shopKey, string seller, VisualImageKnowledgeUploadSession session)
        {
            var shop = ResolveScope(shopKey, seller);
            if (session == null || string.IsNullOrWhiteSpace(session.EntityId)
                || string.IsNullOrWhiteSpace(session.UploadId))
                throw new ArgumentException("图片上传会话数据无效。", nameof(session));
            EnsureSchema();
            lock (Sync)
            {
                DbHelper.Db.Execute(
                    "insert or replace into VisualImageKnowledgeUploadSession(EntityId,ShopKey,Seller,UploadId,ImageSha256,TotalBytes,BaseRevision,SinceRevision,CreatedAtTicks) values(?,?,?,?,?,?,?,?,?)",
                    session.EntityId, shop.ShopKey, shop.SellerNick, session.UploadId,
                    session.ImageSha256 ?? string.Empty, session.TotalBytes,
                    session.BaseRevision, session.SinceRevision, session.CreatedAtTicks);
            }
        }

        internal static void ClearUploadSession(string shopKey, string seller, string entityId)
        {
            var shop = ResolveScope(shopKey, seller);
            EnsureSchema();
            lock (Sync)
            {
                DbHelper.Db.Execute(
                    "delete from VisualImageKnowledgeUploadSession where EntityId=? and ShopKey=? and Seller=?",
                    entityId, shop.ShopKey, shop.SellerNick);
            }
        }

        private static void ReconcilePendingDeletedImageKnowledge(ShopContext shop)
        {
            if (shop == null || string.IsNullOrWhiteSpace(shop.ShopKey)) return;
            var seller = (shop.SellerNick ?? string.Empty).Trim();
            List<VisualImageKnowledgeSyncTombstone> pending;
            lock (Sync)
            {
                pending = SelectTombstones(
                    "where ShopKey = ? and Seller = ? and DependentKnowledgeRevoked = 0 order by DeletedAtTicks asc, EntityId asc",
                    shop.ShopKey, seller)
                    .Where(x => x != null && !string.IsNullOrWhiteSpace(x.EntityId))
                    .ToList();
            }
            if (pending.Count == 0) return;
            try
            {
                using (ShopSettingsScope.Enter(shop))
                {
                    KnowledgeEngineV2Repository.DisableKnowledgeByDeletedImageKnowledge(
                        seller, shop.ShopKey, pending.Select(x => x.EntityId));
                }
                lock (Sync)
                {
                    foreach (var item in pending)
                    {
                        // Mark only the exact tombstone we processed. A restore followed
                        // by a second delete/rekey must leave its newer request pending.
                        DbHelper.Db.Execute(
                            "update VisualImageKnowledgeSyncTombstone set DependentKnowledgeRevoked=1 where EntityId=? and ShopKey=? and Seller=? and DeletedAtTicks=? and ImageSha256=? and CloudRevision=? and SyncDirty=? and IdentityRetiredOnly=? and DependentKnowledgeRevoked=0",
                            item.EntityId, shop.ShopKey, seller, item.DeletedAtTicks, item.ImageSha256,
                            item.CloudRevision, item.SyncDirty, item.IdentityRetiredOnly);
                    }
                }
            }
            catch (Exception ex)
            {
                // Keep the durable outbox flags unset; the next image sync cycle retries.
                Log.ErrorWithMaxCount("图片删除后的知识证据撤销待重试: " + ex.GetType().Name, 10);
            }
        }

        private static void ReconcilePendingDisabledImageKnowledge(ShopContext shop)
        {
            if (shop == null || string.IsNullOrWhiteSpace(shop.ShopKey)) return;
            var seller = (shop.SellerNick ?? string.Empty).Trim();
            List<VisualImageKnowledgeEntry> pending;
            lock (Sync)
            {
                pending = Select("where ShopKey=? and Seller=? and EvidenceRevocationPending=1 order by UpdatedAtTicks asc, EntityId asc",
                    shop.ShopKey, seller)
                    .Where(x => x != null && !string.IsNullOrWhiteSpace(x.EntityId)).ToList();
            }
            if (pending.Count == 0) return;
            try
            {
                using (ShopSettingsScope.Enter(shop))
                {
                    KnowledgeEngineV2Repository.DisableKnowledgeByDisabledImageKnowledge(
                        seller, shop.ShopKey, pending.Select(x => x.EntityId));
                }
                lock (Sync)
                {
                    foreach (var item in pending)
                    {
                        // Do not clear a newer disable/edit request that arrived while
                        // the dependent Knowledge V2 rows were being revoked.
                        DbHelper.Db.Execute(
                            "update VisualImageKnowledgeEntry set EvidenceRevocationPending=0 where EntityId=? and ShopKey=? and Seller=? and UpdatedAtTicks=? and EvidenceRevocationPending=1",
                            item.EntityId, shop.ShopKey, seller, item.UpdatedAtTicks);
                    }
                }
            }
            catch (Exception ex)
            {
                // Keep the durable flag set; the next image save/sync cycle retries.
                Log.ErrorWithMaxCount("停用图片知识后的关联知识撤销待重试: " + ex.GetType().Name, 10);
            }
        }

public static void ReconcilePendingEvidenceRevocations(string shopKey, string seller)
        {
            var shop = ResolveScope(shopKey, seller);
            EnsureSchema();
            ReconcilePendingDeletedImageKnowledge(shop);
            ReconcilePendingDisabledImageKnowledge(shop);
        }

        private static void ReconcileDeletedImageKnowledge(ShopContext shop, string entityId)
        {
            if (shop == null || string.IsNullOrWhiteSpace(shop.ShopKey)
                || string.IsNullOrWhiteSpace(entityId)) return;
            var seller = (shop.SellerNick ?? string.Empty).Trim();
            VisualImageKnowledgeSyncTombstone pending;
            lock (Sync)
            {
                // A same-ID image restore may have removed the tombstone after a
                // pending ID was queued. Do not revoke facts for a restored image.
                pending = SelectTombstones("where EntityId=? and ShopKey=? and Seller=? limit 1",
                    entityId, shop.ShopKey, seller).FirstOrDefault();
                if (pending == null || pending.DependentKnowledgeRevoked) return;
            }
            using (ShopSettingsScope.Enter(shop))
            {
                KnowledgeEngineV2Repository.DisableKnowledgeByDeletedImageKnowledge(
                    seller, shop.ShopKey, entityId);
            }
            lock (Sync)
            {
                // Mark only the exact tombstone we processed. A restore followed by a
                // second delete/rekey must leave its newer revocation request pending.
                DbHelper.Db.Execute(
                    "update VisualImageKnowledgeSyncTombstone set DependentKnowledgeRevoked=1 where EntityId=? and ShopKey=? and Seller=? and DeletedAtTicks=? and ImageSha256=? and CloudRevision=? and SyncDirty=? and IdentityRetiredOnly=? and DependentKnowledgeRevoked=0",
                    entityId, shop.ShopKey, seller, pending.DeletedAtTicks, pending.ImageSha256,
                    pending.CloudRevision, pending.SyncDirty, pending.IdentityRetiredOnly);
            }
        }

        private static List<VisualImageKnowledgeSyncTombstone> SelectTombstones(string clause, params object[] args)
        {
            return (DbHelper.Db.Select(typeof(VisualImageKnowledgeSyncTombstone), clause, args) ?? new List<object>())
                .OfType<VisualImageKnowledgeSyncTombstone>().ToList();
        }

        private static string ToUtcIso(long ticks)
        {
            try
            {
                if (ticks <= 0 || ticks > DateTime.MaxValue.Ticks)
                    throw new ArgumentOutOfRangeException(nameof(ticks));
                return new DateTime(ticks, DateTimeKind.Local).ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("本地图片知识时间戳无效；拒绝以当前时间覆盖云端版本。", ex);
            }
        }

        private static long ParseUtcTicks(string value)
        {
            DateTimeOffset parsed;
            if (!DateTimeOffset.TryParse(value ?? string.Empty, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out parsed))
                throw new InvalidOperationException("云端图片知识时间戳无效；保留本地状态并等待重试。");
            return parsed.LocalDateTime.Ticks;
        }

        private static string ExtensionForMime(string mime)
        {
            switch ((mime ?? string.Empty).ToLowerInvariant())
            {
                case "image/jpeg": return ".jpg";
                case "image/png": return ".png";
                case "image/webp": return ".webp";
                case "image/gif": return ".gif";
                default: throw new InvalidOperationException("不支持的图片MIME类型。");
            }
        }

        private static string ComputeSha256(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(bytes);
                var result = new StringBuilder(hash.Length * 2);
                foreach (var value in hash) result.Append(value.ToString("x2"));
                return result.ToString();
            }
        }

        public static bool HasEntries(string shopKey)
        {
            var shop = ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
            return Load(shop.ShopKey, shop.SellerNick).Count > 0;
        }

        public static bool TryMatch(
            string shopKey,
            string seller,
            string ocrText,
            string imageSha256,
            double ocrConfidence,
            out VisualImageKnowledgeMatch match)
        {
            bool ambiguous;
            return TryMatch(shopKey, seller, ocrText, imageSha256, ocrConfidence, out match, out ambiguous);
        }

        public static bool TryMatch(string shopKey, string seller, string ocrText, string imageSha256,
            double ocrConfidence, out VisualImageKnowledgeMatch match, out bool ambiguous)
        {
            match = null;
            ambiguous = false;
            if (double.IsNaN(ocrConfidence) || double.IsInfinity(ocrConfidence) || ocrConfidence < 0 || ocrConfidence > 1)
                ocrConfidence = 0;
            var shop = ResolveScope(shopKey, seller);
            seller = (shop.SellerNick ?? string.Empty).Trim();
            ocrText = Clean(ocrText, MaxOcrChars);
            imageSha256 = Clean(imageSha256, 64);
            if (ocrText.Length < 4 && imageSha256.Length == 0) return false;

            var entries = Load(shop.ShopKey, seller).Where(x => x != null && x.Enabled).ToList();
            VisualImageKnowledgeEntry best = null;
            var bestScore = 0d;
            var bestMatchedHitInfo = string.Empty;
            var bestMatchMode = string.Empty;
            var bestPriority = 0;
            var contenders = new List<Tuple<VisualImageKnowledgeEntry, double, int>>();
            foreach (var item in entries)
            {
                var exactImage = !string.IsNullOrWhiteSpace(imageSha256)
                    && string.Equals(item.ImageSha256, imageSha256, StringComparison.OrdinalIgnoreCase);
                double score;
                string matchedHitInfo;
                string matchMode;
                if (exactImage)
                {
                    score = 1d;
                    matchedHitInfo = "原图SHA-256精确匹配";
                    matchMode = "image_sha256";
                }
                else if (!string.IsNullOrWhiteSpace(item.HitInfo))
                {
                    // An explicitly configured hit rule is authoritative. Do not fall back
                    // to broad OCR similarity when its positive/exclusion conditions fail.
                    if (ocrConfidence < 0.55d
                        || !TryMatchHitInfo(ocrText, item.HitInfo, out score, out matchedHitInfo))
                        continue;
                    matchMode = "hit_info";
                }
                else
                {
                    score = TextSimilarity(ocrText, item.OcrText);
                    matchedHitInfo = string.Empty;
                    matchMode = "legacy_ocr_similarity";
                }

                var priority = exactImage ? 3 : matchMode == "hit_info" ? 2 : 1;
                if (score < MatchThreshold || (!exactImage && ocrConfidence < 0.55d)) continue;
                contenders.Add(Tuple.Create(item, score, priority));
                if (priority > bestPriority || (priority == bestPriority && score > bestScore))
                {
                    bestPriority = priority;
                    best = item;
                    bestScore = score;
                    bestMatchedHitInfo = matchedHitInfo;
                    bestMatchMode = matchMode;
                }
            }

            if (best == null || bestScore < MatchThreshold) return false;
            // Exact image identity outranks configured hit rules, which outrank
            // fuzzy OCR similarity. Near-tied rules with different descriptions
            // are ambiguous, never an arbitrary first-row win.
            if (contenders.Any(x => !ReferenceEquals(x.Item1, best) && x.Item3 == bestPriority
                && bestScore - x.Item2 <= 0.05d
                && !string.Equals(Clean(x.Item1.Description, MaxDescriptionChars),
                    Clean(best.Description, MaxDescriptionChars), StringComparison.Ordinal)))
            {
                ambiguous = true;
                Log.Info("图片知识存在同级冲突，已拒绝自动选择: shopRef=" + MyWebSocketServer.DiagnosticRef("shop", shop.ShopKey));
                return false;
            }

            var description = Clean(best.Description, MaxDescriptionChars);
            var referenceOcr = Clean(best.OcrText, MaxOcrChars);
            var hitInfo = Clean(best.HitInfo, MaxHitInfoChars);
            match = new VisualImageKnowledgeMatch
            {
                KnowledgeId = best.EntityId,
                EvidenceFingerprint = EvidenceFingerprint(best),
                Description = description,
                OcrText = referenceOcr,
                HitInfo = hitInfo,
                MatchedHitInfo = bestMatchedHitInfo,
                ImageSha256 = best.ImageSha256,
                Score = bestScore,
                ContextText = BuildContext(description, hitInfo, bestMatchedHitInfo, bestScore)
            };
            Log.Info("买家图片命中本店图片知识: shopRef="
                + MyWebSocketServer.DiagnosticRef("shop", shop.ShopKey)
                + ", knowledgeId=" + best.EntityId
                + ", matchMode=" + bestMatchMode
                + ", matchedHitInfoCount=" + (string.IsNullOrWhiteSpace(bestMatchedHitInfo) ? 0 : bestMatchedHitInfo.Split(new[] { '；' }, StringSplitOptions.RemoveEmptyEntries).Length)
                + ", score=" + bestScore.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
            return true;
        }

        private static string EvidenceFingerprint(VisualImageKnowledgeEntry entry)
        {
            using (var sha = SHA256.Create())
            {
                var json = new JObject
                {
                    ["id"] = entry.EntityId, ["shop"] = entry.ShopKey, ["seller"] = entry.Seller,
                    ["sha"] = entry.ImageSha256, ["ocr"] = entry.OcrText, ["hit"] = entry.HitInfo,
                    ["description"] = entry.Description, ["enabled"] = entry.Enabled
                }.ToString(Newtonsoft.Json.Formatting.None);
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(json))).Replace("-", "").ToLowerInvariant();
            }
        }

        internal static bool IsMatchCurrent(string shopKey, string seller, string id, string fingerprint)
        {
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(fingerprint)) return false;
            var shop = ResolveScope(shopKey, seller);
            EnsureSchema();
            lock (Sync)
            {
                var current = Select("where ShopKey = ? and Seller = ? and EntityId = ?", shop.ShopKey, shop.SellerNick, id)
                    .SingleOrDefault();
                return current != null && current.Enabled
                    && string.Equals(EvidenceFingerprint(current), fingerprint, StringComparison.Ordinal);
            }
        }

        private sealed class HitInfoRuleSet
        {
            // Each line is one alternative (OR); all terms within a line must match (AND).
            public readonly List<List<string>> Alternatives = new List<List<string>>();
        }

        private static bool TryParseHitInfoRules(string value, out HitInfoRuleSet rules)
        {
            rules = new HitInfoRuleSet();
            foreach (var rawLine in (value ?? string.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = (rawLine ?? string.Empty).Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;

                var separator = line.IndexOfAny(new[] { '：', ':' });
                if (separator > 0)
                {
                    var prefix = line.Substring(0, separator).Trim().ToLowerInvariant();
                    if (prefix == "排除" || prefix == "不包含" || prefix == "exclude")
                        return false;
                    if (prefix == "必须包含" || prefix == "必含" || prefix == "required"
                        || prefix == "任一" || prefix == "任一命中" || prefix == "any")
                        line = line.Substring(separator + 1).Trim();
                }

                var rawTerms = line.Split(new[] { '|', '｜' }, StringSplitOptions.None);
                var terms = new List<string>();
                foreach (var rawTerm in rawTerms)
                {
                    var term = Normalize(rawTerm);
                    // Do not silently drop an invalid term: doing so would weaken an AND rule.
                    if (term.Length < 2) return false;
                    if (!terms.Contains(term)) terms.Add(term);
                }
                if (terms.Count == 0) return false;
                rules.Alternatives.Add(terms);
            }
            return rules.Alternatives.Count > 0;
        }

        private static bool TryMatchHitInfo(
            string ocrText,
            string hitInfo,
            out double score,
            out string matchedHitInfo)
        {
            score = 0d;
            matchedHitInfo = string.Empty;
            HitInfoRuleSet rules;
            if (!TryParseHitInfoRules(hitInfo, out rules)) return false;
            var normalizedOcr = Normalize(ocrText);
            if (normalizedOcr.Length < 4) return false;

            var matched = new List<string>();
            var matchedRuleCount = 0;
            foreach (var rule in rules.Alternatives)
            {
                // One complete line is sufficient. Every term in that line is required.
                if (!rule.All(term => normalizedOcr.Contains(term))) continue;
                matchedRuleCount++;
                matched.AddRange(rule);
            }
            if (matchedRuleCount == 0) return false;

            var coverage = (double)matchedRuleCount / rules.Alternatives.Count;
            score = Math.Max(MatchThreshold, Math.Min(1d, 0.90d + coverage * 0.10d));
            matchedHitInfo = string.Join("；", matched.Distinct(StringComparer.Ordinal));
            return true;
        }

        private static string BuildContext(
            string description,
            string hitInfo,
            string matchedHitInfo,
            double score)
        {
            return "【已命中本店人工维护的图片知识】"
                + "\n图片说明：" + description
                + (string.IsNullOrWhiteSpace(hitInfo) ? string.Empty : "\n配置的命中信息：" + hitInfo)
                + (string.IsNullOrWhiteSpace(matchedHitInfo) ? string.Empty : "\n本次实际命中：" + matchedHitInfo)
                + "\n匹配分：" + score.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                + "\n这条说明只用于识别图片所属的界面/设备/场景，不是客服回复，也不代表买家已完成此前要求、账号状态或业务结果。"
                + "\n必须结合当前买家文字以及同一客服、同一买家的前序对话判断图片是否符合要求。"
                + "\n如果此前客服要求的是某种设备或页面，而图片说明表明买家发来的是另一种设备或页面，应明确指出不一致并请买家重新发送正确界面。";
        }

        private static double TextSimilarity(string left, string right)
        {
            var aText = Normalize(left);
            var bText = Normalize(right);
            if (aText.Length < 8 || bText.Length < 8) return 0d;
            if (string.Equals(aText, bText, StringComparison.Ordinal)) return 1d;

            var a = Bigrams(aText);
            var b = Bigrams(bText);
            if (a.Count < 5 || b.Count < 5) return 0d;
            var common = a.Intersect(b, StringComparer.Ordinal).Count();
            if (common < 4) return 0d;
            var union = a.Union(b, StringComparer.Ordinal).Count();
            var containment = (double)common / Math.Min(a.Count, b.Count);
            var jaccard = union == 0 ? 0d : (double)common / union;
            return Math.Max(0d, Math.Min(1d, containment * 0.68d + jaccard * 0.32d));
        }

        private static HashSet<string> Bigrams(string value)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i + 1 < value.Length; i++)
                result.Add(value.Substring(i, 2));
            return result;
        }

        private static string Normalize(string value)
        {
            value = (value ?? string.Empty).Trim().ToLowerInvariant();
            // Account IDs, phone numbers, dates and other per-buyer values vary between
            // screenshots. Ignore numeric/mixed identifiers while retaining their OCR labels.
            value = Regex.Replace(value,
                @"(?<![a-z0-9])(?=[a-z0-9_-]{5,}(?![a-z0-9]))(?=[a-z0-9_-]*\d)[a-z0-9_-]+", " ");
            value = Regex.Replace(value, @"(?<!\d)\d{4,}(?!\d)", " ");
            return Regex.Replace(value, @"[\s\p{P}\p{S}]+", string.Empty);
        }

        private static ShopContext ResolveScope(string shopKey, string seller)
        {
            shopKey = Clean(shopKey, 64);
            seller = Clean(seller, 160);
            if (shopKey.Length == 0)
                throw new InvalidOperationException("图片知识必须绑定明确的ShopKey。");

            // ShopKey is the authoritative identity. Seller may be a UI/display alias;
            // every database row is written with the canonical seller from this profile.
            var shop = ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
            if (shop == null
                || !string.Equals(shop.ShopKey, shopKey, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(shop.SellerNick))
                throw new InvalidOperationException("图片知识无法解析权威ShopKey店铺身份，已阻止跨店访问。");
            if (seller.Length > 0
                && !string.Equals(seller, (shop.SellerNick ?? string.Empty).Trim(), StringComparison.Ordinal)
                && !string.Equals(seller, (shop.DisplayName ?? string.Empty).Trim(), StringComparison.Ordinal))
                Log.Info("图片知识请求使用了店铺显示昵称别名，数据仍按权威ShopKey和canonical Seller隔离。");
            return shop;
        }

        private static string GetImageDirectory(ShopContext shop)
        {
            return Path.Combine(Paths.GetKnowledgeRoot(shop), "visual-images");
        }

        private static bool IsSafeEntityId(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 80) return false;
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                    || (c >= '0' && c <= '9') || c == '-' || c == '_'))
                    return false;
            }
            return true;
        }

        private static bool IsManagedImagePath(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root)) return false;
            try
            {
                var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                var fullPath = Path.GetFullPath(path);
                return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static bool SameImageEntryState(
            VisualImageKnowledgeEntry expected, VisualImageKnowledgeEntry current)
        {
            if (expected == null || current == null) return expected == current;
            return string.Equals(expected.EntityId, current.EntityId, StringComparison.Ordinal)
                && string.Equals(expected.ShopKey, current.ShopKey, StringComparison.Ordinal)
                && string.Equals(expected.Seller, current.Seller, StringComparison.Ordinal)
                && string.Equals(expected.ImageSha256, current.ImageSha256, StringComparison.OrdinalIgnoreCase)
                && string.Equals(expected.ImagePath, current.ImagePath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(expected.ImageName, current.ImageName, StringComparison.Ordinal)
                && string.Equals(expected.OcrText, current.OcrText, StringComparison.Ordinal)
                && string.Equals(expected.HitInfo, current.HitInfo, StringComparison.Ordinal)
                && string.Equals(expected.Description, current.Description, StringComparison.Ordinal)
                && expected.Enabled == current.Enabled
                && expected.CreatedAtTicks == current.CreatedAtTicks
                && expected.UpdatedAtTicks == current.UpdatedAtTicks
                && expected.SyncDirty == current.SyncDirty
                && expected.CloudRevision == current.CloudRevision
                && expected.EvidenceRevocationPending == current.EvidenceRevocationPending;
        }

        private static bool SameImageTombstoneState(
            VisualImageKnowledgeSyncTombstone expected, VisualImageKnowledgeSyncTombstone current)
        {
            if (expected == null || current == null) return expected == current;
            return string.Equals(expected.EntityId, current.EntityId, StringComparison.Ordinal)
                && string.Equals(expected.ShopKey, current.ShopKey, StringComparison.Ordinal)
                && string.Equals(expected.Seller, current.Seller, StringComparison.Ordinal)
                && string.Equals(expected.ImageSha256, current.ImageSha256, StringComparison.OrdinalIgnoreCase)
                && expected.DeletedAtTicks == current.DeletedAtTicks
                && expected.SyncDirty == current.SyncDirty
                && expected.CloudRevision == current.CloudRevision
                && expected.DependentKnowledgeRevoked == current.DependentKnowledgeRevoked
                && expected.IdentityRetiredOnly == current.IdentityRetiredOnly;
        }

        private static void TryDeleteManagedImagesForEntity(string entityId, string root, string shopKey)
        {
            if (!Regex.IsMatch(entityId ?? string.Empty, @"^[0-9a-fA-F]{32}$")
                || !Directory.Exists(root)) return;
            try
            {
                foreach (var path in Directory.GetFiles(root, entityId + "-*"))
                    TryDeleteManagedImageIfUnreferenced(path, root, shopKey);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("重试清理已删除图片知识文件失败: " + ex.GetType().Name, 5);
            }
        }

        private static void TryDeleteManagedImageIfUnreferenced(string path, string root, string shopKey)
        {
            if (!IsManagedImagePath(path, root)) return;
            try
            {
                lock (Sync)
                {
                    // A concurrent restore/upsert may already have reused the same
                    // content-addressed path after the old row was deleted.
                    var referenced = Select(
                        "where ShopKey = ? and ImagePath COLLATE NOCASE = ? limit 1",
                        shopKey ?? string.Empty, path).Any();
                    if (!referenced) TryDeleteManagedImage(path, root);
                }
            }
            catch (Exception ex)
            {
                // A failed reference check must leak the old file rather than risk
                // deleting bytes owned by a newly committed knowledge row.
                Log.ErrorWithMaxCount("检查图片文件是否仍被知识记录引用失败，保留文件: " + ex.GetType().Name, 10);
            }
        }

        private static void TryDeleteManagedImage(string path, string root)
        {
            try
            {
                if (IsManagedImagePath(path, root) && File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("清理图片知识文件失败: " + ex.Message, 5);
            }
        }

        private static bool SamePath(string left, string right)
        {
            try
            {
                return string.Equals(Path.GetFullPath(left ?? string.Empty),
                    Path.GetFullPath(right ?? string.Empty), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static string SafeExtension(string path)
        {
            var extension = (Path.GetExtension(path) ?? string.Empty).ToLowerInvariant();
            if (extension == ".jpeg" || extension == ".jpg" || extension == ".png"
                || extension == ".webp" || extension == ".gif")
                return extension;
            throw new InvalidOperationException("仅支持 JPG、PNG、WEBP、GIF 图片。");
        }

        private static string ComputeSha256(string path)
        {
            using (var stream = File.OpenRead(path))
                return ComputeSha256(stream);
        }

        private static string ComputeSha256(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException("stream");
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(stream);
                var result = new StringBuilder(bytes.Length * 2);
                foreach (var item in bytes) result.Append(item.ToString("x2"));
                return result.ToString();
            }
        }

        private static List<VisualImageKnowledgeEntry> Select(string clause, params object[] args)
        {
            return (DbHelper.Db.Select(typeof(VisualImageKnowledgeEntry), clause, args) ?? new List<object>())
                .OfType<VisualImageKnowledgeEntry>().ToList();
        }

        private static void EnsureSchema()
        {
            if (System.Threading.Volatile.Read(ref _schemaReady) != 0) return;
            lock (Sync)
            {
                if (_schemaReady != 0) return;
                DbHelper.Db.Execute("create table if not exists VisualImageKnowledgeEntry (EntityId text primary key not null,ShopKey text not null,Seller text not null,ImageSha256 text not null,ImagePath text not null,ImageName text not null default '',OcrText text,HitInfo text not null default '',Description text not null,Enabled integer not null default 1,CreatedAtTicks integer not null default 0,UpdatedAtTicks integer not null default 0,SyncDirty integer not null default 1,CloudRevision integer not null default 0,CloudImageSha256 text not null default '')");
                try { DbHelper.Db.Execute("alter table VisualImageKnowledgeEntry add column ImageName text not null default ''"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualImageKnowledgeEntry add column HitInfo text not null default ''"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualImageKnowledgeEntry add column SyncDirty integer not null default 1"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualImageKnowledgeEntry add column CloudRevision integer not null default 0"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualImageKnowledgeEntry add column CloudImageSha256 text not null default ''"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualImageKnowledgeEntry add column EvidenceRevocationPending integer not null default 0"); }
                catch (Exception ex)
                {
                    if ((ex.Message ?? string.Empty).IndexOf("duplicate column name", StringComparison.OrdinalIgnoreCase) < 0)
                        throw;
                }
                // SQLiteHelper may pre-create CLR bool columns without SQL defaults. Normalize
                // NULL outbox flags first: C# reads NULL as false, but SQL "= 0" filters exclude it.
                DbHelper.Db.Execute("update VisualImageKnowledgeEntry set SyncDirty=1 where SyncDirty is null");
                DbHelper.Db.Execute("update VisualImageKnowledgeEntry set EvidenceRevocationPending=0 where EvidenceRevocationPending is null");
                // Backfill old disabled image entries so their dependent Knowledge V2
                // facts are revoked once after upgrading from versions without this outbox.
                DbHelper.Db.Execute(
                    "update VisualImageKnowledgeEntry set EvidenceRevocationPending=1 where Enabled=0 and EvidenceRevocationPending=0");
                DbHelper.Db.Execute("create table if not exists VisualImageKnowledgeSyncTombstone (EntityId text primary key not null,ShopKey text not null,Seller text not null,ImageSha256 text not null default '',DeletedAtTicks integer not null default 0,SyncDirty integer not null default 1,CloudRevision integer not null default 0)");
                try { DbHelper.Db.Execute("alter table VisualImageKnowledgeSyncTombstone add column ImageSha256 text not null default ''"); } catch { }
                try { DbHelper.Db.Execute("alter table VisualImageKnowledgeSyncTombstone add column DependentKnowledgeRevoked integer not null default 0"); }
                catch (Exception ex)
                {
                    if ((ex.Message ?? string.Empty).IndexOf("duplicate column name", StringComparison.OrdinalIgnoreCase) < 0)
                        throw;
                }
                try { DbHelper.Db.Execute("alter table VisualImageKnowledgeSyncTombstone add column IdentityRetiredOnly integer not null default 0"); }
                catch (Exception ex)
                {
                    if ((ex.Message ?? string.Empty).IndexOf("duplicate column name", StringComparison.OrdinalIgnoreCase) < 0)
                        throw;
                }
                // ORM-created bool columns can exist without SQL defaults; NULL flags are
                // false in C# but cannot be selected by the outbox's explicit "= 0" predicates.
                DbHelper.Db.Execute("update VisualImageKnowledgeSyncTombstone set SyncDirty=1 where SyncDirty is null");
                DbHelper.Db.Execute("update VisualImageKnowledgeSyncTombstone set DependentKnowledgeRevoked=0 where DependentKnowledgeRevoked is null");
                DbHelper.Db.Execute("update VisualImageKnowledgeSyncTombstone set IdentityRetiredOnly=0 where IdentityRetiredOnly is null");
                DbHelper.Db.Execute("create table if not exists VisualImageKnowledgeSyncState (ShopKey text primary key not null,Seller text not null,LastCloudRevision integer not null default 0,UpdatedAtTicks integer not null default 0)");
                DbHelper.Db.Execute("create table if not exists VisualImageKnowledgeUploadSession (EntityId text not null,ShopKey text not null,Seller text not null,UploadId text not null,ImageSha256 text not null,TotalBytes integer not null,BaseRevision integer not null default 0,SinceRevision integer not null default 0,CreatedAtTicks integer not null default 0,primary key(EntityId,ShopKey,Seller))");
                DbHelper.Db.Execute("create index if not exists IX_VisualImageKnowledge_ShopSeller on VisualImageKnowledgeEntry(ShopKey,Seller,Enabled,UpdatedAtTicks)");
                DbHelper.Db.Execute("create unique index if not exists UX_VisualImageKnowledge_ShopSellerImage on VisualImageKnowledgeEntry(ShopKey,Seller,ImageSha256)");
                System.Threading.Volatile.Write(ref _schemaReady, 1);
            }
        }

        private static string Clean(string value, int max)
        {
            value = (value ?? string.Empty).Trim();
            return value.Length <= max ? value : value.Substring(0, max);
        }
    }
}
