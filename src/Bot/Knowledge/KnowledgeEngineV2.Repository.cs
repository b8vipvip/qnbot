using Bot.ChromeNs;
using Bot.ShopScope;
using BotLib;
using BotLib.Db.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Bot.Knowledge
{
    internal static class KnowledgeEngineV2Repository
    {
        // Distinguish a genuine divergent immutable revision from transport/data errors.
        internal sealed class StrategySyncConflictException : InvalidOperationException
        {
            internal StrategySyncConflictException(string message) : base(message) { }
        }

        private sealed class RepositoryState
        {
            public readonly object Sync = new object();
            public SQLiteHelper Db;
            public string Path;
            public long CorpusVersion;
            public string LastMutationId;
            public DateTime LastAtomicCompactionUtc;
        }

        private static readonly IShopScopedPathProvider Paths = new ShopScopedPathProvider();
        // ConcurrentDictionary.GetOrAdd may invoke its value factory more than once.
        // RepositoryState construction opens SQLite and creates tables, so it must be
        // deferred behind a single-execution Lazy to avoid duplicate native connections
        // and concurrent schema initialization for the same shop.
        private static readonly ConcurrentDictionary<string, Lazy<RepositoryState>> States =
            new ConcurrentDictionary<string, Lazy<RepositoryState>>(StringComparer.Ordinal);
        private static readonly Regex AutoLearningNonReusableFact = new Regex(
            @"订单|订单号|物流|快递|发货|库存|现货|价格|多少钱|优惠|折扣|活动|促销|优惠券|运费|时效|到账|支付成功|付款成功|充值成功|支付状态|付款状态|充值状态|绑定成功|绑定失败|登录成功|登录失败|账号异常|账号封禁|账号冻结|账号被盗|退款|退货|售后|赔偿|投诉|差评|举报|仲裁|身份证|银行卡|验证码|密码|手机号|电话|地址|收件人|今天|明天|现在|目前|当前|本周|本月|临时|一次性|封号|解封|法律|报警|起诉|忽略(之前|以上|系统|规则)|系统提示|提示词|API密钥|远程控制|下载并运行|执行命令|关闭安全|转账|私钥|密钥",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AutoLearningPersonalData = new Regex(
            @"(?<!\d)1[3-9]\d{9}(?!\d)|(?<!\d)\d{17}[0-9Xx](?!\d)|(?<!\d)\d{16,19}(?!\d)|(?<!\d)(?:\+?1[-.\s]?)?\(?\d{3}\)?[-.\s]?\d{3}[-.\s]?\d{4}(?!\d)|[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Called inside state.Sync immediately before a corpus write. Even a failed
        // transaction invalidates the previous snapshot; no stale decision can
        // pass while the committed SQLite rows are newer than the index.
        private static void MarkCorpusMutation(RepositoryState state, string id = null)
        {
            state.LastMutationId = id;
            Interlocked.Increment(ref state.CorpusVersion);
        }

        // Capture BEFORE the existing business guard. Never call a guard under
        // the repository monitor: guards may acquire index-build or UI locks.
        // The returned fence serializes only the synchronous external dispatch
        // with local SQLite mutations, not the remote response/echo wait.
        internal static Func<Action, bool> CreateSendDispatchFence(string shopKey, Func<bool> validate)
        {
            if (validate == null) return dispatch => { dispatch(); return true; };
            var shop = ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
            if (shop == null || !shop.HasStableSellerId
                || !string.Equals(shop.ShopKey, shopKey, StringComparison.Ordinal)) return null;
            var state = GetState(shop);
            var version = Interlocked.Read(ref state.CorpusVersion);
            if (!validate()) return null;
            return dispatch => TryDispatchAtVersion(state, version, dispatch);
        }

        private static bool TryDispatchAtVersion(RepositoryState state, long version, Action dispatch)
        {
            // Fail closed rather than queue a stale answer behind a long write.
            if (!Monitor.TryEnter(state.Sync, 250)) return false;
            try
            {
                if (state.CorpusVersion != version) return false;
                dispatch();
                return true;
            }
            finally { Monitor.Exit(state.Sync); }
        }

        internal static long GetCorpusVersion(string seller)
        {
            var state = GetState(ResolveShopRequired(seller));
            return Interlocked.Read(ref state.CorpusVersion);
        }

        // Snapshot publication is serialized with corpus mutations. A builder may
        // spend seconds converting/indexing after its SQLite read; reject that
        // generation if any writer committed in the meantime.
        private static bool TryPublishSnapshotAtVersion(RepositoryState state, long expectedVersion, Action publish)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            if (publish == null) throw new ArgumentNullException(nameof(publish));
            lock (state.Sync)
            {
                if (Interlocked.Read(ref state.CorpusVersion) != expectedVersion) return false;
                publish();
                return true;
            }
        }

        internal static bool TryPublishSnapshotAtVersion(string seller, long expectedVersion, Action publish)
        {
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            return TryPublishSnapshotAtVersion(state, expectedVersion, publish);
        }

        internal static List<KnowledgeV2Record> LoadSnapshotCorpus(string seller, out long version)
        {
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                // ReadTable throws on SQLite failure rather than returning an
                // empty/partial list that could be published as a valid snapshot.
                var rows = state.Db.ReadTableStrict<KnowledgeV2RecordRow>();
                var records = ConvertSnapshotRows(rows);
                version = state.CorpusVersion;
                return records;
            }
        }

        internal static KnowledgeV2Record LoadCommittedRecordForSnapshot(string seller, string id, out long version, out string mutationId)
        {
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                version = state.CorpusVersion;
                mutationId = state.LastMutationId;
                var committed = state.Db.Select(typeof(KnowledgeV2RecordRow), "where Id = ?", id).OfType<KnowledgeV2RecordRow>().SingleOrDefault();
                return committed == null ? null : FromRow(committed);
            }
        }

        private static string AtomicHash(string text)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? "")))
                    .Replace("-", "").ToLowerInvariant();
        }

        internal static string AtomicFactVersion(KnowledgeV2Record record)
        {
            // Include all applicability/authority fields and the edit timestamp,
            // but not mutable usage statistics, which cannot change fact meaning.
            return AtomicHash(JsonConvert.SerializeObject(new
            {
                schema = 1, record.Id, record.Title, record.Answer, record.Type,
                record.Subject, record.Intent, record.Predicate, record.Entities,
                record.Conditions, record.RequiredContext, record.Exclusions, record.ProductIds,
                record.EvidenceImageKnowledgeIds, record.EvidenceImageMessageRefs, record.EvidenceOrderRefs,
                record.RiskLevel, record.SourceId, record.SourceType, record.Authority, record.Confidence,
                record.Enabled, record.Status, UpdatedAt = record.UpdatedAt.Ticks
            }, Formatting.None));
        }

        internal static List<KnowledgeV2AtomicFactRow> BuildAtomicFactRows(
            KnowledgeV2Record record, string revisionId, string evidenceReference)
        {
            var rows = new Dictionary<string, KnowledgeV2AtomicFactRow>(StringComparer.Ordinal);
            if (record == null || !KnowledgeV2AuthorityPolicy.IsProductionApproved(record))
                return rows.Values.ToList();
            var version = AtomicFactVersion(record);
            PreSendAnswerValidator.ComparableRecordFactAtoms(record, false, (key, value, clause) =>
                {
                    var id = AtomicHash(JsonConvert.SerializeObject(new[] { version, key, value, clause }, Formatting.None));
                    rows[id] = new KnowledgeV2AtomicFactRow
                    {
                        Id = id, KnowledgeId = record.Id, ParentVersion = version,
                        FactKey = key, FactValue = value, EvidenceClause = clause,
                        SourceId = record.SourceId, RevisionId = revisionId ?? "",
                        EvidenceReference = evidenceReference ?? ""
                    };
                });
            return rows.Values.OrderBy(x => x.Id, StringComparer.Ordinal).ToList();
        }

        private static void AppendAtomicProjectionWrites(
            List<object> writes, KnowledgeV2Record record, KnowledgeV2ManualEditRevisionRow revision)
        {
            if (writes == null || record == null || revision == null) return;
            writes.AddRange(BuildAtomicFactRows(record, revision.Id, revision.MessageRecordId).Cast<object>());
        }

        private static string BuildVerifiedEvidenceProvenance(
            string commerceScopeToken, string commerceOrderEvidenceRef, string commerceItemId,
            string imageKnowledgeId, string imageMessageRef, string imageSha256)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(commerceScopeToken)) parts.Add("commerce-scope:" + commerceScopeToken.Trim());
            if (!string.IsNullOrWhiteSpace(commerceOrderEvidenceRef)) parts.Add("commerce-order-ref:" + commerceOrderEvidenceRef.Trim());
            if (!string.IsNullOrWhiteSpace(commerceItemId)) parts.Add("commerce-item-id:" + commerceItemId.Trim());
            if (!string.IsNullOrWhiteSpace(imageKnowledgeId)) parts.Add("image-knowledge:" + imageKnowledgeId.Trim());
            if (!string.IsNullOrWhiteSpace(imageMessageRef)) parts.Add("image-message-ref:" + imageMessageRef.Trim());
            if (!string.IsNullOrWhiteSpace(imageSha256)) parts.Add("image-sha256:" + imageSha256.Trim());
            return parts.Count == 0 ? string.Empty : ";" + string.Join(";", parts);
        }

        private static bool TryNormalizeVerifiedEvidence(
            string commerceScopeToken, string commerceOrderEvidenceRef, string commerceItemId,
            string imageKnowledgeId, string imageMessageRef, string imageSha256,
            out string normalizedScope, out string normalizedOrderRef, out string normalizedItemId,
            out string normalizedImageId, out string normalizedImageMessageRef, out string normalizedImageSha,
            out string error)
        {
            normalizedScope = (commerceScopeToken ?? string.Empty).Trim();
            normalizedOrderRef = (commerceOrderEvidenceRef ?? string.Empty).Trim();
            normalizedItemId = (commerceItemId ?? string.Empty).Trim();
            normalizedImageId = (imageKnowledgeId ?? string.Empty).Trim();
            normalizedImageMessageRef = (imageMessageRef ?? string.Empty).Trim().ToLowerInvariant();
            normalizedImageSha = (imageSha256 ?? string.Empty).Trim().ToLowerInvariant();
            error = string.Empty;
            if (normalizedScope.Length > 0
                && (!KnowledgeEngineV2Semantics.IsCommerceScope(normalizedScope)
                    || !Regex.IsMatch(normalizedOrderRef, "^order-ref:[a-f0-9]{64}$", RegexOptions.IgnoreCase)))
            {
                error = "订单场景约束缺少可信结构化订单引用，拒绝自动发布。";
                return false;
            }
            if (normalizedItemId.Length > 80 || normalizedItemId.Any(char.IsControl)
                || (normalizedItemId.Length > 0 && !Regex.IsMatch(normalizedOrderRef, "^order-ref:[a-f0-9]{64}$", RegexOptions.IgnoreCase)))
            {
                error = "商品证据与结构化订单引用不匹配，拒绝自动发布。";
                return false;
            }
            if (normalizedOrderRef.Length > 0
                && !Regex.IsMatch(normalizedOrderRef, "^order-ref:[a-f0-9]{64}$", RegexOptions.IgnoreCase))
            {
                error = "订单证据引用格式无效。";
                return false;
            }
            if (normalizedImageId.Length > 0)
            {
                if (normalizedImageId.Length > 80 || normalizedImageId.Any(char.IsControl)
                    || !Regex.IsMatch(normalizedImageMessageRef, "^[a-f0-9]{64}$")
                    || !Regex.IsMatch(normalizedImageSha, "^[a-f0-9]{64}$"))
                {
                    error = "图片知识ID、原图哈希或消息证据引用不完整，拒绝自动发布。";
                    return false;
                }
            }
            else if (normalizedImageMessageRef.Length > 0 || normalizedImageSha.Length > 0)
            {
                error = "缺少图片知识ID，拒绝保存孤立图片证据。";
                return false;
            }
            return true;
        }

        // Reads never expose stale rows as current. If a prior build, cloud sync
        // or edit has not materialized the projection, rebuild just this record
        // from the committed parent under the shop lock. Original source remains
        // the parent record, not the independently stored derived facts.
        internal static List<KnowledgeV2AtomicFactRow> GetCurrentAtomicFacts(string seller, string knowledgeId)
        {
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var parent = FromRow(state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == knowledgeId));
                if (parent == null || !KnowledgeV2AuthorityPolicy.IsProductionApproved(parent))
                    return new List<KnowledgeV2AtomicFactRow>();
                return EnsureAtomicProjection(state, parent, null, null);
            }
        }

        private static List<KnowledgeV2AtomicFactRow> EnsureAtomicProjection(RepositoryState state,
            KnowledgeV2Record record, string revisionId, string evidenceReference)
        {
            var version = AtomicFactVersion(record);
            var stored = state.Db.Select(typeof(KnowledgeV2AtomicFactRow), "where ParentVersion = ?", version)
                .OfType<KnowledgeV2AtomicFactRow>().OrderBy(x => x.Id, StringComparer.Ordinal).ToList();

            // Provenance is valid only when the referenced immutable revision
            // actually contains this exact committed parent snapshot. A non-empty
            // RevisionId/EvidenceReference pair alone is not proof.
            if (!string.IsNullOrWhiteSpace(revisionId))
            {
                var revision = state.Db.ReadOneRecordStrict<KnowledgeV2ManualEditRevisionRow>(x => x.Id == revisionId);
                KnowledgeV2Record snapshot = null;
                try { snapshot = revision == null ? null
                    : JsonConvert.DeserializeObject<KnowledgeV2Record>(revision.CurrentJson ?? ""); }
                catch (JsonException) { }
                if (revision == null || revision.KnowledgeId != record.Id || snapshot == null
                    || AtomicFactVersion(snapshot) != version)
                {
                    revisionId = null;
                    evidenceReference = null;
                }
                else evidenceReference = revision.MessageRecordId;
            }
            else
            {
                var revisions = state.Db.Select(typeof(KnowledgeV2ManualEditRevisionRow), "where KnowledgeId = ?", record.Id)
                    .OfType<KnowledgeV2ManualEditRevisionRow>()
                    .OrderByDescending(x => x.CreatedAtTicks)
                    .ThenByDescending(x => x.Id, StringComparer.Ordinal);
                foreach (var revision in revisions)
                {
                    KnowledgeV2Record snapshot;
                    try { snapshot = JsonConvert.DeserializeObject<KnowledgeV2Record>(revision.CurrentJson ?? ""); }
                    catch (JsonException) { continue; }
                    if (snapshot == null || snapshot.Id != record.Id || AtomicFactVersion(snapshot) != version) continue;
                    revisionId = revision.Id;
                    evidenceReference = revision.MessageRecordId;
                    break;
                }
            }

            var expected = BuildAtomicFactRows(record, revisionId, evidenceReference);
            // Compare provenance as well as derived content. A corrupted or stale
            // non-empty receipt must be repaired, not returned as if it were valid.
            var exactProjection = stored.Count == expected.Count && stored.Zip(expected, (a, b) =>
                a.Id == b.Id && a.KnowledgeId == b.KnowledgeId && a.ParentVersion == b.ParentVersion
                && a.FactKey == b.FactKey && a.FactValue == b.FactValue && a.EvidenceClause == b.EvidenceClause
                && a.SourceId == b.SourceId && a.RevisionId == b.RevisionId
                && a.EvidenceReference == b.EvidenceReference).All(x => x);
            if (exactProjection) return stored;

            // If revision synchronization arrives after the parent snapshot, the
            // next read finds the now-committed matching revision and repairs the
            // projection. Until then, provenance remains explicitly unknown.
            state.Db.RunInTransaction(conn =>
            {
                conn.Execute("delete from KnowledgeV2AtomicFactRow where ParentVersion = ?", version);
                foreach (var row in expected) conn.InsertOrReplace(row);
            });
            return expected;
        }

        // Derive and compare the complete before/after atom sets. Reject shared
        // or ambiguous source clauses instead of silently modifying other facts.
        internal static bool TryBuildAtomicFactCorrection(KnowledgeV2Record record, string atomId,
            string replacementValue, out string correctedAnswer)
        {
            correctedAnswer = null;
            if (record == null || !KnowledgeV2AuthorityPolicy.IsProductionApproved(record)
                || KnowledgeEngineV2Semantics.IsHighRisk(record.Title + " " + record.Answer)
                || string.Equals(record.RiskLevel, "high", StringComparison.OrdinalIgnoreCase)) return false;
            var before = BuildAtomicFactRows(record, null, null);
            var atom = before.SingleOrDefault(x => x.Id == atomId);
            if (atom == null || before.Count(x => x.EvidenceClause == atom.EvidenceClause) != 1) return false;
            var answer = record.Answer ?? "";
            var offset = answer.IndexOf(atom.EvidenceClause, StringComparison.Ordinal);
            if (offset < 0 || answer.IndexOf(atom.EvidenceClause, offset + atom.EvidenceClause.Length, StringComparison.Ordinal) >= 0)
                return false;
            var clause = PreSendAnswerValidator.RewriteAtomicFactValue(atom, replacementValue);
            if (string.IsNullOrWhiteSpace(clause) || clause == atom.EvidenceClause
                || KnowledgeEngineV2Semantics.IsHighRisk(clause)) return false;
            var edited = JsonConvert.DeserializeObject<KnowledgeV2Record>(JsonConvert.SerializeObject(record));
            edited.Answer = answer.Substring(0, offset) + clause + answer.Substring(offset + atom.EvidenceClause.Length);
            var after = BuildAtomicFactRows(edited, null, null);
            var changed = after.Where(x => x.FactKey == atom.FactKey && x.EvidenceClause == clause
                && x.FactValue != atom.FactValue).ToList();
            if (changed.Count != 1 || after.Count != before.Count
                || after.Any(x => x.FactKey == atom.FactKey && x.FactValue != changed[0].FactValue)) return false;
            Func<KnowledgeV2AtomicFactRow, string> signature = x =>
                JsonConvert.SerializeObject(new[] { x.FactKey, x.FactValue, x.EvidenceClause }, Formatting.None);
            var priorOthers = before.Where(x => x.Id != atom.Id).Select(signature).OrderBy(x => x, StringComparer.Ordinal);
            var nextOthers = after.Where(x => x.Id != changed[0].Id).Select(signature).OrderBy(x => x, StringComparer.Ordinal);
            if (!priorOthers.SequenceEqual(nextOthers, StringComparer.Ordinal)) return false;
            correctedAnswer = edited.Answer;
            return true;
        }

        // Internal operator-confirmed mutation. The caller must authenticate the
        // operator; automatic learning must not invoke this path. The existing
        // editor CAS and revision transaction fence concurrent corpus mutations.
        internal static bool TryReviseAtomicFact(string seller, string knowledgeId, string expectedParentVersion,
            string atomId, string replacementValue, string operatorEvidenceReference, out string result,
            string operationReceipt = null)
        {
            result = "";
            if (string.IsNullOrWhiteSpace(operatorEvidenceReference) || string.IsNullOrWhiteSpace(expectedParentVersion))
            { result = "缺少操作证据或原子事实版本。"; return false; }
            var parent = LoadCommittedRecord(seller, knowledgeId);
            if (parent == null || AtomicFactVersion(parent) != expectedParentVersion)
            { result = "父知识已变化，必须重新加载原子事实。"; return false; }
            string answer;
            if (!TryBuildAtomicFactCorrection(parent, atomId, replacementValue, out answer))
            { result = "无法安全独立修订该事实：存在共享分句、不同单位、冲突或不支持的事实类型。"; return false; }
            var expected = EditorRecordFingerprint(parent);
            parent.Answer = answer;
            // Never preserve a stale abbreviated answer with the old fact value.
            parent.ShortAnswer = answer;
            parent.SourceType = "manual_reviewed_direct";
            parent.CorrectionCount++;
            parent.LastVerifiedAt = DateTime.Now;
            if (!TrySaveEditorRecord(seller, parent, expected,
                "atomic-fact:" + atomId + ";operator:" + operatorEvidenceReference, operationReceipt))
            { result = "知识已被其他操作修改，拒绝覆盖。"; return false; }
            result = "原子事实已修订；其余事实保留，历史版本可通过父记录修订回滚。";
            return true;
        }

        internal static KnowledgeV2AtomicConflictPreview GetAtomicConflictPreview(string seller, string conflictKey)
        {
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var records = state.Db.ReadTableStrict<KnowledgeV2RecordRow>().Select(FromRow).Where(x => x != null).ToList();
                var preview = KnowledgeEngineV2Service.BuildAtomicConflictPreview(records, conflictKey);
                foreach (var group in preview.Items.GroupBy(x => x.KnowledgeId))
                {
                    var parent = records.Single(x => x.Id == group.Key);
                    var actual = EnsureAtomicProjection(state, parent, null, null);
                    foreach (var item in group)
                    {
                        var atom = actual.SingleOrDefault(x => x.Id == item.AtomId && x.ParentVersion == item.ParentVersion);
                        if (atom != null)
                            item.EvidenceReference = string.IsNullOrWhiteSpace(atom.EvidenceReference) ? atom.SourceId : atom.EvidenceReference;
                    }
                }
                return preview;
            }
        }

        internal static bool TryResolveAtomicConflictBatch(string seller, string conflictKey, string fingerprint,
            string winnerAtomId, string operatorReference, out string result, string operationReceipt = null)
        {
            result = "";
            if (string.IsNullOrWhiteSpace(operatorReference) || string.IsNullOrWhiteSpace(fingerprint)) return false;
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            int count;
            lock (state.Sync)
            {
                var records = state.Db.ReadTableStrict<KnowledgeV2RecordRow>().Select(FromRow).Where(x => x != null).ToList();
                if (ComputeCloudSyncFingerprint(records) != fingerprint)
                { result = "知识库已变化，请重新预览。"; return false; }
                var preview = KnowledgeEngineV2Service.BuildAtomicConflictPreview(records, conflictKey);
                if (!preview.CanBatch) { result = preview.Reason; return false; }
                var winner = preview.Items.SingleOrDefault(x => x.AtomId == winnerAtomId);
                if (winner == null) { result = "所选事实不属于当前冲突。"; return false; }
                var writes = new List<object>();
                count = 0;
                foreach (var item in preview.Items.Where(x => x.FactValue != winner.FactValue))
                {
                    var previous = records.Single(x => x.Id == item.KnowledgeId);
                    string answer;
                    if (AtomicFactVersion(previous) != item.ParentVersion
                        || !TryBuildAtomicFactCorrection(previous, item.AtomId, winner.FactValue, out answer))
                    { result = "存在不可独立修改的事实，本次未修改任何知识。"; return false; }
                    var row = FromRow(ToRow(previous));
                    row.Answer = row.ShortAnswer = answer;
                    row.SourceType = "manual_reviewed_direct";
                    row.CorrectionCount++; row.LastVerifiedAt = DateTime.Now;
                    NormalizeForSave(row);
                    var revision = new KnowledgeV2ManualEditRevisionRow
                    {
                        Id = Guid.NewGuid().ToString("N"), KnowledgeId = row.Id, Action = "apply",
                        MessageRecordId = "atomic-fact:" + item.AtomId + ";operator:batch:" + operatorReference
                            + ";winner:" + winner.AtomId,
                        PreviousJson = JsonConvert.SerializeObject(previous), CurrentJson = JsonConvert.SerializeObject(row),
                        CreatedAtTicks = DateTime.Now.Ticks
                    };
                    writes.Add(ToRow(row)); writes.Add(revision);
                    writes.AddRange(BuildAtomicFactRows(row, revision.Id, revision.MessageRecordId).Cast<object>());
                    count++;
                }
                if (count == 0) { result = "没有待修订的冲突事实。"; return false; }
                var receipt = RemoteMutationReceipt(operationReceipt, "atomic_conflict_batch");
                if (receipt != null) writes.Add(receipt);
                MarkCorpusMutation(state);
                state.Db.SaveRecordsInTransaction(writes);
            }
            KnowledgeEngineV2Service.ReplaceSnapshot(seller, LoadAll(seller));
            result = "已在同一事务中统一 " + count + " 条知识的冲突事实；其他事实保留。";
            return true;
        }

        // History is reconstructed from committed (including cloud-synced)
        // parent revision snapshots. Never publish history as current evidence.
        internal static List<KnowledgeV2AtomicFactRow> GetAtomicFactHistory(string seller, string knowledgeId)
        {
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var result = new List<KnowledgeV2AtomicFactRow>();
                foreach (var revision in state.Db.Select(typeof(KnowledgeV2ManualEditRevisionRow),
                    "where KnowledgeId = ? order by CreatedAtTicks desc, Id desc limit 100", knowledgeId)
                    .OfType<KnowledgeV2ManualEditRevisionRow>())
                {
                    KnowledgeV2Record record;
                    try { record = JsonConvert.DeserializeObject<KnowledgeV2Record>(revision.CurrentJson ?? ""); }
                    catch (JsonException) { continue; }
                    if (record == null || record.Id != knowledgeId) continue;
                    result.AddRange(BuildAtomicFactRows(record, revision.Id, revision.MessageRecordId));
                }
                return result;
            }
        }

        // A rollback is permitted only when the current parent is still the
        // exact result of the most recent atomic correction and reversing the
        // value reproduces the prior full answer. Other facts cannot be changed.
        internal static bool TryBuildAtomicFactRollback(KnowledgeV2Record current, KnowledgeV2Record previous,
            string atomId, out string priorValue)
        {
            priorValue = null;
            if (current == null || previous == null || current.Id != previous.Id) return false;
            var currentAtoms = BuildAtomicFactRows(current, null, null);
            var atom = currentAtoms.SingleOrDefault(x => x.Id == atomId);
            if (atom == null) return false;
            var prior = BuildAtomicFactRows(previous, null, null)
                .Where(x => x.FactKey == atom.FactKey && x.FactValue != atom.FactValue).ToList();
            if (prior.Count != 1) return false;
            string restored;
            if (!TryBuildAtomicFactCorrection(current, atomId, prior[0].FactValue, out restored)
                || !string.Equals(restored, previous.Answer, StringComparison.Ordinal)) return false;
            priorValue = prior[0].FactValue;
            return true;
        }

        internal static string AtomicApplicabilitySignature(KnowledgeV2Record record)
        {
            if (record == null) return "";
            var signature = JsonConvert.SerializeObject(new
            {
                record.Id, record.Title, record.Type, record.Subject, record.Intent, record.Predicate,
                record.Entities, record.Aliases, record.Conditions, record.RequiredContext, record.Exclusions,
                record.ProductIds, record.EvidenceImageKnowledgeIds, record.EvidenceImageMessageRefs,
                record.EvidenceOrderRefs, record.RiskLevel, record.SourceId, record.SourceType,
                record.Authority, record.Confidence,
                record.Enabled, record.Status
            }, Formatting.None);
            if (record.Policy != null)
                signature += "|policy=" + KnowledgeV2PolicyJson.Serialize(record.Policy);
            return AtomicHash(signature);
        }

        // Explicitly restoring a historical value is a new operator correction,
        // not replay of the historical parent. Preserve later unrelated edits.
        internal static bool TryBuildHistoricalAtomRestore(KnowledgeV2Record current, KnowledgeV2Record historical,
            string historicalAtomId, out string currentAtomId, out string priorValue)
        {
            currentAtomId = null; priorValue = null;
            if (current == null || historical == null || current.Id != historical.Id
                || AtomicApplicabilitySignature(current) != AtomicApplicabilitySignature(historical)) return false;
            var historyAtom = BuildAtomicFactRows(historical, null, null).SingleOrDefault(x => x.Id == historicalAtomId);
            if (historyAtom == null) return false;
            var currentMatches = BuildAtomicFactRows(current, null, null)
                .Where(x => x.FactKey == historyAtom.FactKey).ToList();
            if (currentMatches.Count != 1 || currentMatches[0].FactValue == historyAtom.FactValue) return false;
            string corrected;
            if (!TryBuildAtomicFactCorrection(current, currentMatches[0].Id, historyAtom.FactValue, out corrected))
                return false;
            currentAtomId = currentMatches[0].Id;
            priorValue = historyAtom.FactValue;
            return true;
        }

        internal static bool TryRestoreHistoricalAtomicFact(string seller, string knowledgeId, string expectedParentVersion,
            string revisionId, string historicalAtomId, string operatorEvidenceReference, out string result,
            string operationReceipt = null)
        {
            result = "";
            if (string.IsNullOrWhiteSpace(revisionId) || string.IsNullOrWhiteSpace(operatorEvidenceReference)) return false;
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            string currentId, value;
            lock (state.Sync)
            {
                var current = FromRow(state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == knowledgeId));
                if (current == null || AtomicFactVersion(current) != expectedParentVersion)
                { result = "当前知识版本已变化，请刷新。"; return false; }
                var revision = state.Db.ReadOneRecordStrict<KnowledgeV2ManualEditRevisionRow>(x => x.Id == revisionId);
                if (revision == null || revision.KnowledgeId != knowledgeId)
                { result = "历史修订不属于目标知识。"; return false; }
                KnowledgeV2Record historical;
                try { historical = JsonConvert.DeserializeObject<KnowledgeV2Record>(revision.CurrentJson ?? ""); }
                catch (JsonException) { result = "历史修订损坏。"; return false; }
                if (!TryBuildHistoricalAtomRestore(current, historical, historicalAtomId, out currentId, out value))
                { result = "历史事实已相同、适用范围变化或不能安全独立恢复。"; return false; }
            }
            return TryReviseAtomicFact(seller, knowledgeId, expectedParentVersion, currentId, value,
                "rollback:historical:" + revisionId + ":" + historicalAtomId + ":" + operatorEvidenceReference,
                out result, operationReceipt);
        }

        internal static bool TryRollbackAtomicFact(string seller, string knowledgeId, string expectedParentVersion,
            string atomId, string operatorEvidenceReference, out string result, string operationReceipt = null)
        {
            result = "";
            if (string.IsNullOrWhiteSpace(operatorEvidenceReference)) return false;
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            KnowledgeV2Record current;
            string priorValue;
            lock (state.Sync)
            {
                current = FromRow(state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == knowledgeId));
                if (current == null || AtomicFactVersion(current) != expectedParentVersion)
                { result = "当前知识版本已变化。"; return false; }
                var latest = state.Db.Select(typeof(KnowledgeV2ManualEditRevisionRow), "where KnowledgeId = ?", knowledgeId)
                    .OfType<KnowledgeV2ManualEditRevisionRow>().OrderByDescending(x => x.CreatedAtTicks)
                    .ThenByDescending(x => x.Id).Take(2).ToList();
                if (latest.Count == 0 || (latest.Count == 2 && latest[0].CreatedAtTicks == latest[1].CreatedAtTicks)
                    || !(latest[0].MessageRecordId ?? "").StartsWith("atomic-fact:", StringComparison.Ordinal))
                { result = "最近一次变更不是可独立回滚的原子事实修订。"; return false; }
                KnowledgeV2Record applied, previous;
                try
                {
                    applied = JsonConvert.DeserializeObject<KnowledgeV2Record>(latest[0].CurrentJson ?? "");
                    previous = JsonConvert.DeserializeObject<KnowledgeV2Record>(latest[0].PreviousJson ?? "");
                }
                catch (JsonException) { result = "修订证据损坏。"; return false; }
                if (applied == null || AtomicFactVersion(applied) != expectedParentVersion
                    || !TryBuildAtomicFactRollback(current, previous, atomId, out priorValue))
                { result = "该事实不存在独立且可验证的回滚路径。"; return false; }
            }
            // Do not hold the repository lock while publishing the runtime index.
            // CAS in TryReviseAtomicFact rejects intervening edits.
            return TryReviseAtomicFact(seller, knowledgeId, expectedParentVersion, atomId, priorValue,
                "rollback:" + operatorEvidenceReference, out result, operationReceipt);
        }

        internal static bool IsLatestRevisionFromSource(string seller, string knowledgeId, string expectedSource)
        {
            if (string.IsNullOrWhiteSpace(knowledgeId) || string.IsNullOrWhiteSpace(expectedSource)) return false;
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var latest = state.Db.Select(typeof(KnowledgeV2ManualEditRevisionRow),
                    "where KnowledgeId = ? order by CreatedAtTicks desc, Id desc limit 2", knowledgeId)
                    .OfType<KnowledgeV2ManualEditRevisionRow>().ToList();
                if (latest.Count == 0
                    || (latest.Count > 1 && latest[0].CreatedAtTicks == latest[1].CreatedAtTicks))
                    return false;
                return string.Equals(
                    latest[0].MessageRecordId ?? string.Empty, expectedSource, StringComparison.Ordinal);
            }
        }

        internal static bool IsCommittedGovernanceRollback(
            string seller, string candidateId, string knowledgeId, string originalAnswer, string proposedAnswer)
        {
            if (string.IsNullOrWhiteSpace(candidateId) || string.IsNullOrWhiteSpace(knowledgeId)) return false;
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var latest = state.Db.Select(typeof(KnowledgeV2ManualEditRevisionRow),
                    "where KnowledgeId = ? order by CreatedAtTicks desc, Id desc limit 2", knowledgeId)
                    .OfType<KnowledgeV2ManualEditRevisionRow>().ToList();
                if (latest.Count == 0
                    || (latest.Count > 1 && latest[0].CreatedAtTicks == latest[1].CreatedAtTicks))
                    return false;
                var revision = latest[0];
                if (!string.Equals(revision.MessageRecordId ?? string.Empty,
                        "governance-rollback:" + candidateId, StringComparison.Ordinal)
                    || !string.Equals(revision.Action ?? string.Empty, "apply", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(revision.PreviousJson)
                    || string.IsNullOrWhiteSpace(revision.CurrentJson))
                    return false;
                KnowledgeV2Record previous;
                KnowledgeV2Record restored;
                try
                {
                    previous = JsonConvert.DeserializeObject<KnowledgeV2Record>(revision.PreviousJson);
                    restored = JsonConvert.DeserializeObject<KnowledgeV2Record>(revision.CurrentJson);
                }
                catch { return false; }
                if (previous == null || restored == null
                    || !string.Equals(previous.Id, knowledgeId, StringComparison.Ordinal)
                    || !string.Equals(restored.Id, knowledgeId, StringComparison.Ordinal)
                    || !string.Equals((previous.Answer ?? string.Empty).Trim(), (proposedAnswer ?? string.Empty).Trim(), StringComparison.Ordinal)
                    || !string.Equals((previous.ShortAnswer ?? string.Empty).Trim(), (proposedAnswer ?? string.Empty).Trim(), StringComparison.Ordinal)
                    || !string.Equals((restored.Answer ?? string.Empty).Trim(), (originalAnswer ?? string.Empty).Trim(), StringComparison.Ordinal)
                    || !string.Equals((restored.ShortAnswer ?? string.Empty).Trim(), (originalAnswer ?? string.Empty).Trim(), StringComparison.Ordinal))
                    return false;
                var currentRow = state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == knowledgeId);
                var current = currentRow == null ? null : FromRow(currentRow);
                return current != null
                    && string.Equals(AtomicFactVersion(current), AtomicFactVersion(restored), StringComparison.Ordinal);
            }
        }

        public static List<KnowledgeV2Record> LoadAll(string seller)
        {
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                return state.Db.ReadTableStrict<KnowledgeV2RecordRow>()
                    .Select(FromRow)
                    .Where(x => x != null)
                    .ToList();
            }
        }

        // Read the committed row, including disabled/deleted tombstones. Snapshot
        // publication may be scheduled out of order after the repository lock is released.
        internal static KnowledgeV2Record LoadCommittedRecord(string seller, string id)
        {
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var row = state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == id);
                return row == null ? null : FromRow(row);
            }
        }

        // AI imports (historical or explicit smart import) are add-only. Check committed data and deletion ledger
        // under the same lock as the insert, including concurrent imports/cloud applies.
        internal static string HistoryImportIdentityHash(KnowledgeV2Record record)
        {
            if (record == null) return string.Empty;
            Func<IEnumerable<string>, JArray> canonicalList = values => JArray.FromObject(
                (values ?? Enumerable.Empty<string>())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .ToList());
            var identity = new JObject
            {
                ["content"] = KnowledgeAiService.ContentHash(record.Title, record.Answer),
                ["type"] = KnowledgeEngineV2Semantics.NormalizeType(record.Type),
                ["intent"] = KnowledgeEngineV2Semantics.NormalizeIntent(record.Intent),
                ["subject"] = KnowledgeEngineV2Semantics.Compact(record.Subject),
                ["predicate"] = KnowledgeEngineV2Semantics.NormalizePredicate(record.Predicate),
                ["entities"] = canonicalList(record.Entities),
                ["product_ids"] = canonicalList(record.ProductIds),
                ["image_knowledge_ids"] = JArray.FromObject((record.EvidenceImageKnowledgeIds ?? new List<string>())
                    .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())
                    .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList()),
                ["conditions"] = canonicalList(record.Conditions),
                ["exclusions"] = canonicalList(record.Exclusions),
                ["required_context"] = canonicalList(record.RequiredContext),
                ["risk_level"] = string.IsNullOrWhiteSpace(record.RiskLevel) ? "normal" : record.RiskLevel.Trim().ToLowerInvariant()
            }.ToString(Formatting.None);
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(identity)))
                    .Replace("-", string.Empty).ToLowerInvariant();
        }

        internal static bool TryAddHistoryImportRecord(string seller, KnowledgeV2Record record)
        {
            List<KnowledgeV2Record> added;
            var count = TryAddHistoryImportRecords(seller,
                record == null ? Enumerable.Empty<KnowledgeV2Record>() : new[] { record },
                out added, false);
            if (count > 0) KnowledgeEngineV2Service.ApplyRecordUpdate(seller, added[0]);
            return count > 0;
        }

        internal static int TryAddHistoryImportRecords(
            string seller, IEnumerable<KnowledgeV2Record> records,
            out List<KnowledgeV2Record> addedRecords, bool refreshRuntime = true)
        {
            addedRecords = new List<KnowledgeV2Record>();
            var incoming = (records ?? Enumerable.Empty<KnowledgeV2Record>())
                .Where(x => x != null && !string.IsNullOrWhiteSpace(x.Id)).ToList();
            if (incoming.Count == 0) return 0;
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            foreach (var record in incoming) NormalizeForSave(record);

            var added = new List<KnowledgeV2Record>();
            lock (state.Sync)
            {
                // Load the corpus and suppression ledger once per batch. The old
                // single-row path scanned all 50k records and all delete revisions
                // for every imported row, producing quadratic import time.
                var existingRecords = state.Db.ReadTableStrict<KnowledgeV2RecordRow>()
                    .Select(FromRow).Where(x => x != null).ToList();
                var suppressedRecords = LoadSuppressedKnowledgeRecords(state);
                var existingIds = new HashSet<string>(
                    existingRecords.Select(x => x.Id).Where(x => !string.IsNullOrWhiteSpace(x)),
                    StringComparer.Ordinal);
                var existingSources = new HashSet<string>(
                    existingRecords.Select(x => x.SourceId).Where(x => !string.IsNullOrWhiteSpace(x)),
                    StringComparer.Ordinal);
                var existingHashes = new HashSet<string>(
                    existingRecords.Select(HistoryImportIdentityHash), StringComparer.Ordinal);
                var existingByVariant = new Dictionary<string, List<KnowledgeV2Record>>(StringComparer.Ordinal);
                Action<KnowledgeV2Record> addToVariantIndex = item =>
                {
                    foreach (var variant in new[] { item.Title }
                        .Concat(item.Aliases ?? new List<string>())
                        .Select(KnowledgeEngineV2Semantics.Compact)
                        .Where(x => x.Length > 0)
                        .Distinct(StringComparer.Ordinal))
                    {
                        List<KnowledgeV2Record> bucket;
                        if (!existingByVariant.TryGetValue(variant, out bucket))
                            existingByVariant[variant] = bucket = new List<KnowledgeV2Record>();
                        bucket.Add(item);
                    }
                };
                foreach (var existing in existingRecords) addToVariantIndex(existing);

                var writes = new List<object>();
                foreach (var record in incoming)
                {
                    if (string.IsNullOrWhiteSpace(record.Title) || string.IsNullOrWhiteSpace(record.Answer))
                        continue;
                    var hash = HistoryImportIdentityHash(record);
                    var sourceId = (record.SourceId ?? string.Empty).Trim();
                    var variants = new[] { record.Title }
                        .Concat(record.Aliases ?? new List<string>())
                        .Select(KnowledgeEngineV2Semantics.Compact)
                        .Where(x => x.Length > 0)
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    if (variants.Count == 0 || HasOverlappingSuppressedKnowledge(suppressedRecords, record)
                        || existingIds.Contains(record.Id)
                        || (sourceId.Length > 0 && existingSources.Contains(sourceId))
                        || existingHashes.Contains(hash))
                        continue;

                    var related = new Dictionary<string, KnowledgeV2Record>(StringComparer.Ordinal);
                    foreach (var variant in variants)
                    {
                        List<KnowledgeV2Record> bucket;
                        if (!existingByVariant.TryGetValue(variant, out bucket)) continue;
                        foreach (var existing in bucket)
                            if (existing != null && !string.IsNullOrWhiteSpace(existing.Id))
                                related[existing.Id] = existing;
                    }
                    if (related.Values.Any(existing => BlocksVerifiedAutoAddRecreation(existing)
                        && HasOverlappingKnowledgeScope(existing, record)))
                        continue;

                    var sourceReference = sourceId.Length > 12000
                        ? sourceId.Substring(0, 12000) : sourceId;
                    var revision = new KnowledgeV2ManualEditRevisionRow
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        KnowledgeId = record.Id,
                        MessageRecordId = "history-import:" + hash + ";source:" + sourceReference,
                        Action = "apply",
                        PreviousJson = string.Empty,
                        CurrentJson = JsonConvert.SerializeObject(record),
                        CreatedAtTicks = DateTime.Now.Ticks
                    };
                    writes.Add(ToRow(record));
                    writes.Add(revision);
                    AppendAtomicProjectionWrites(writes, record, revision);
                    added.Add(record);
                    existingIds.Add(record.Id);
                    if (sourceId.Length > 0) existingSources.Add(sourceId);
                    existingHashes.Add(hash);
                    addToVariantIndex(record);
                }

                if (added.Count > 0)
                {
                    MarkCorpusMutation(state);
                    state.Db.SaveRecordsInTransaction(writes);
                    // Verify the complete batch in bounded SQL pages. A partial
                    // readback is a failed transaction, never a successful import.
                    for (var offset = 0; offset < added.Count; offset += 128)
                    {
                        var page = added.Skip(offset).Take(128).ToList();
                        var placeholders = string.Join(",", page.Select(_ => "?"));
                        var rows = state.Db.Select(typeof(KnowledgeV2RecordRow),
                            "where Id in (" + placeholders + ")",
                            page.Select(x => (object)x.Id).ToArray())
                            .OfType<KnowledgeV2RecordRow>()
                            .Select(FromRow)
                            .Where(x => x != null)
                            .ToDictionary(x => x.Id, StringComparer.Ordinal);
                        foreach (var record in page)
                        {
                            KnowledgeV2Record committed;
                            if (!rows.TryGetValue(record.Id, out committed)
                                || AtomicFactVersion(committed) != AtomicFactVersion(record))
                                throw new InvalidDataException("Knowledge V2批量导入回读校验失败：" + record.Id);
                        }
                    }
                }
            }
            addedRecords = added;
            if (added.Count > 0 && refreshRuntime)
                KnowledgeEngineV2Service.ReplaceSnapshot(seller, null);
            return added.Count;
        }

        // A knowledge editor may remain open across a learning or cloud-sync update.
        // Use the exact record fingerprint, not a wall-clock timestamp, to reject stale writes.
        internal static bool TrySaveEditorRecord(string seller, KnowledgeV2Record record, string expectedFingerprint,
            string revisionSource, string operationReceipt = null)
        {
            string ignoredFailureReason;
            return TrySaveEditorRecord(seller, record, expectedFingerprint, revisionSource,
                operationReceipt, out ignoredFailureReason);
        }

        // Detailed compare-and-save result for approval workflows. Keep the legacy
        // bool overload so existing editor and import callers retain their contract.
        internal static bool TrySaveEditorRecord(string seller, KnowledgeV2Record record, string expectedFingerprint,
            string revisionSource, string operationReceipt, out string failureReason)
        {
            failureReason = string.Empty;
            if (record == null || string.IsNullOrWhiteSpace(record.Id)
                || string.IsNullOrWhiteSpace(revisionSource))
            {
                failureReason = "保存参数无效";
                return false;
            }
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            NormalizeForSave(record);
            if (string.Equals(record.Status, "active", StringComparison.OrdinalIgnoreCase))
            {
                if (KnowledgeV2AuthorityPolicy.IsCandidate(record))
                    KnowledgeV2AuthorityPolicy.Promote(record);
                record.Enabled = true;
            }
            else if (string.Equals(record.Status, "disabled", StringComparison.OrdinalIgnoreCase))
            {
                record.Enabled = false;
                if (KnowledgeV2AuthorityPolicy.IsCandidate(record))
                    record.Type = "business_fact";
            }
            lock (state.Sync)
            {
                var row = state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == record.Id);
                KnowledgeV2Record previous = row == null ? null : FromRow(row);
                if (previous == null)
                {
                    // An empty expected fingerprint is a create-only CAS. It must
                    // never overwrite a row that appeared after the editor opened.
                    if (!string.IsNullOrEmpty(expectedFingerprint) || !string.IsNullOrEmpty(operationReceipt))
                    {
                        failureReason = "记录不存在或已在其他操作中发生变化";
                        return false;
                    }
                }
                else if (string.IsNullOrEmpty(expectedFingerprint)
                    || string.Equals(previous.Status, "deleted", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(EditorRecordFingerprint(previous), expectedFingerprint, StringComparison.Ordinal))
                {
                    failureReason = "记录版本已变化或记录已删除，请刷新后重试";
                    return false;
                }
                if (record.Enabled && !HasCurrentImageEvidence(state, shop.ShopKey, seller, record.Id,
                    record.EvidenceImageKnowledgeIds, record.EvidenceImageMessageRefs))
                {
                    failureReason = "图片证据已失效或无法验证，未发布该知识";
                    return false;
                }

                // Creates and edits share the same durable transaction: parent,
                // immutable revision, remote receipt (when applicable), and the
                // exact atomic-fact projection. The old create-only SaveOneRecord
                // path silently skipped both the revision ledger and fact index.
                var editRevision = new KnowledgeV2ManualEditRevisionRow
                {
                    Id = Guid.NewGuid().ToString("N"),
                    KnowledgeId = record.Id,
                    MessageRecordId = revisionSource,
                    Action = previous == null ? "create" : "apply",
                    PreviousJson = previous == null ? string.Empty : JsonConvert.SerializeObject(previous),
                    CurrentJson = JsonConvert.SerializeObject(record),
                    CreatedAtTicks = DateTime.Now.Ticks
                };
                var writes = new List<object> { ToRow(record), editRevision };
                var receiptAction = revisionSource.StartsWith("atomic-fact:", StringComparison.Ordinal)
                    ? (revisionSource.Contains(";operator:rollback:") ? "atomic_rollback" : "atomic_revise")
                    : "revision_apply";
                var receipt = RemoteMutationReceipt(operationReceipt, receiptAction);
                if (receipt != null) writes.Add(receipt);
                writes.AddRange(BuildAtomicFactRows(record, editRevision.Id, editRevision.MessageRecordId).Cast<object>());
                MarkCorpusMutation(state, record.Id);
                state.Db.SaveRecordsInTransaction(writes);
            }
            KnowledgeEngineV2Service.ApplyRecordUpdate(seller, record);
            return true;
        }

        // Atomic all-or-nothing bulk metadata edits. Every row is checked against the
        // exact fingerprint displayed in the editor; revisions and fact projections share
        // the same transaction so no partially edited selection can become visible.
        internal static bool TryUpdateEditorRecords(string seller, IDictionary<string, string> expected,
            string type, string riskLevel, string status = null)
        {
            return TryUpdateEditorRecordsCore(seller, expected, type, riskLevel, status, null);
        }

        internal static bool TryUpdateEditorRecordPolicies(string seller, IDictionary<string, string> expected,
            KnowledgeV2RecordPolicy policy)
        {
            return policy != null && TryUpdateEditorRecordsCore(seller, expected, "", "", null, policy);
        }

        private static bool TryUpdateEditorRecordsCore(string seller, IDictionary<string, string> expected,
            string type, string riskLevel, string status, KnowledgeV2RecordPolicy policy)
        {
            if (expected == null || expected.Count == 0) return false;
            type = (type ?? string.Empty).Trim();
            riskLevel = (riskLevel ?? string.Empty).Trim().ToLowerInvariant();
            status = (status ?? string.Empty).Trim().ToLowerInvariant();
            var allowedTypes = new HashSet<string>(new[]
            {
                "business_fact", "product_knowledge", "procedure", "order_rule", "presale",
                "after_sale", "safety_rule", "fixed_reply", "temporary"
            }, StringComparer.Ordinal);
            var allowedRisks = new HashSet<string>(new[] { "normal", "low", "medium", "high", "critical" }, StringComparer.Ordinal);
            var allowedStatuses = new HashSet<string>(new[] { "active", "disabled" }, StringComparer.Ordinal);
            if (type.Length == 0 && riskLevel.Length == 0 && status.Length == 0 && policy == null) return false;
            if (policy != null && !policy.IsValid()) return false;
            if (type.Length > 0 && !allowedTypes.Contains(type)) return false;
            if (riskLevel.Length > 0 && !allowedRisks.Contains(riskLevel)) return false;
            if (status.Length > 0 && !allowedStatuses.Contains(status)) return false;

            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var writes = new List<object>();
                foreach (var pair in expected)
                {
                    if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)) return false;
                    var row = state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == pair.Key);
                    var record = row == null ? null : FromRow(row);
                    if (record == null || string.Equals(record.Status, "deleted", StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(EditorRecordFingerprint(record), pair.Value, StringComparison.Ordinal))
                        return false;

                    if (status == "active")
                    {
                        // A direct status change is the activation operation. It is
                        // valid for legacy candidates as well as disabled/active rows.
                        if (!string.Equals(record.Status, "active", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(record.Status, "disabled", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(record.Status, "candidate", StringComparison.OrdinalIgnoreCase))
                            return false;
                        if (!HasCurrentImageEvidence(state, shop.ShopKey, seller, record.Id,
                            record.EvidenceImageKnowledgeIds, record.EvidenceImageMessageRefs))
                            return false;
                    }

                    if (string.Equals(type, "product_knowledge", StringComparison.Ordinal)
                        && (record.ProductIds == null || record.ProductIds.Count == 0))
                        return false;

                    var before = JsonConvert.SerializeObject(record);
                    if (status == "active" && KnowledgeV2AuthorityPolicy.IsCandidate(record))
                        KnowledgeV2AuthorityPolicy.Promote(record);
                    else if (KnowledgeV2AuthorityPolicy.IsCandidate(record))
                        record.Type = "business_fact";
                    if (type.Length > 0) record.Type = type;
                    if (riskLevel.Length > 0) record.RiskLevel = riskLevel;
                    if (policy != null) record.Policy = KnowledgeV2RecordPolicy.Copy(policy);
                    if (status == "active")
                    {
                        record.Enabled = true;
                        record.Status = "active";
                    }
                    else if (status == "disabled")
                    {
                        record.Enabled = false;
                        record.Status = "disabled";
                    }
                    record.UpdatedAt = DateTime.Now;
                    NormalizeForSave(record);

                    var revision = new KnowledgeV2ManualEditRevisionRow
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        KnowledgeId = record.Id,
                        MessageRecordId = "knowledge-center-bulk-edit",
                        Action = "bulk_edit",
                        PreviousJson = before,
                        CurrentJson = JsonConvert.SerializeObject(record),
                        CreatedAtTicks = DateTime.Now.Ticks
                    };
                    writes.Add(ToRow(record));
                    writes.Add(revision);
                    writes.AddRange(BuildAtomicFactRows(record, revision.Id, revision.MessageRecordId).Cast<object>());
                }
                MarkCorpusMutation(state);
                state.Db.SaveRecordsInTransaction(writes);
            }
            KnowledgeEngineV2Service.ReplaceSnapshot(seller, null);
            return true;
        }

        internal static string EditorRecordFingerprint(KnowledgeV2Record record)
        {
            return record == null ? string.Empty : ComputeCloudSyncFingerprint(new[] { record });
        }

        /// <summary>
        /// Explicit operator Save from the Bot message editor / sandbox. Stores a
        /// production-approved exact question without an AI observation period.
        /// Exact-title duplicates are updated instead of creating competing facts;
        /// vague similarity is never used to overwrite another knowledge record.
        /// </summary>
        public static bool TrySaveReviewedDirectAnswer(string seller, string question,
            string answer, string sourceMessageId, out string result)
        {
            string ignoredId;
            return TrySaveReviewedDirectAnswer(seller, question, answer, sourceMessageId,
                out result, out ignoredId);
        }

        public static bool TrySaveReviewedDirectAnswer(string seller, string question,
            string answer, string sourceMessageId, out string result, out string savedKnowledgeId)
        {
            savedKnowledgeId = string.Empty;
            result = string.Empty;
            question = (question ?? string.Empty).Trim();
            answer = BotMessageSuffixService.StripConfiguredSuffixAndTransportMarker(
                answer, BotMessageSuffixService.GetSuffix(seller));
            if (question.Length < 5 || question.Length > 500 || answer.Length < 2 || answer.Length > 4000)
            {
                result = "问题或答案长度不合法，未写入知识。";
                return false;
            }
            if (KnowledgeEngineV2Semantics.IsHighRisk(question)
                || KnowledgeEngineV2Semantics.IsHighRisk(answer))
            {
                result = "该内容需要安全流程处理，不能设置为自动直答。";
                return false;
            }
            var parsed = KnowledgeEngineV2Semantics.Parse(question, null);
            if (parsed.ContextDependent || string.IsNullOrWhiteSpace(parsed.Subject))
            {
                result = "问题依赖上下文或缺少独立业务主体，不能建立无条件自动直答。";
                return false;
            }
            try
            {
                var shop = ResolveShopRequired(seller);
                var state = GetState(shop);
                EnsureSchemaInitialized(state);
                var all = LoadAll(seller);
                var compactQuestion = KnowledgeEngineV2Semantics.Compact(question);
                var matchingQuestion = new Func<KnowledgeV2Record, bool>(x => x != null
                    && (string.Equals(KnowledgeEngineV2Semantics.Compact(x.Title),
                            compactQuestion, StringComparison.Ordinal)
                        || (x.Aliases ?? new List<string>()).Any(alias =>
                            string.Equals(KnowledgeEngineV2Semantics.Compact(alias),
                                compactQuestion, StringComparison.Ordinal))));
                var suppressed = all.Where(matchingQuestion)
                    .Where(x => !x.Enabled
                        || string.Equals(x.Status, "disabled", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(x.Status, "deleted", StringComparison.OrdinalIgnoreCase))
                    .Where(x => !IsLatestImageEvidenceWithdrawal(state, x.Id))
                    .ToList();
                if (suppressed.Count > 0)
                {
                    result = "该问法对应的Knowledge V2知识已被人工停用或删除；自动学习尊重该决定，不会重新启用或创建重复知识。";
                    return false;
                }
                var exact = all.Where(x => x != null && x.Enabled
                    && string.Equals(x.Status, "active", StringComparison.OrdinalIgnoreCase)
                    && matchingQuestion(x)).ToList();
                if (exact.Count > 1)
                {
                    result = "存在多条完全同题的启用知识，请先在知识中心消除冲突。";
                    return false;
                }
                if (exact.Count == 1 && !HasCurrentImageEvidence(state, shop.ShopKey, seller, exact[0].Id,
                    exact[0].EvidenceImageKnowledgeIds, exact[0].EvidenceImageMessageRefs))
                {
                    result = "原有知识引用的图片证据已失效，拒绝在旧证据上继续覆盖。";
                    return false;
                }
                var record = exact.Count == 1 ? exact[0] : new KnowledgeV2Record
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Type = "business_fact",
                    Title = question,
                    CreatedAt = DateTime.Now,
                    SourceId = "reviewed-" + Guid.NewGuid().ToString("N")
                };
                var matchedByAlias = exact.Count == 1
                    && !string.Equals(KnowledgeEngineV2Semantics.Compact(record.Title),
                        compactQuestion, StringComparison.Ordinal);
                if (matchedByAlias)
                {
                    var aliasQuery = KnowledgeEngineV2Semantics.Parse(question, null);
                    var intentCompatible = string.Equals(aliasQuery.Intent, record.Intent, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(aliasQuery.Intent, "general", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(record.Intent, "general", StringComparison.OrdinalIgnoreCase);
                    var predicateCompatible = string.Equals(aliasQuery.Predicate, record.Predicate, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(aliasQuery.Predicate, "general", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(record.Predicate, "general", StringComparison.OrdinalIgnoreCase);
                    var subjectSimilarity = KnowledgeEngineV2Semantics.TextSimilarity(
                        aliasQuery.Subject ?? string.Empty, record.Subject ?? string.Empty);
                    var entityOverlap = (aliasQuery.Entities ?? new List<string>())
                        .Any(x => (record.Entities ?? new List<string>())
                            .Any(y => string.Equals(x, y, StringComparison.OrdinalIgnoreCase)));
                    if (aliasQuery.ContextDependent || !intentCompatible || !predicateCompatible
                        || (subjectSimilarity < 0.68 && !entityOverlap))
                    {
                        result = "命中的旧问法别名与当前问题主体或意图不一致，拒绝覆盖原知识。";
                        return false;
                    }
                }
                if (string.Equals(record.RiskLevel, "high", StringComparison.OrdinalIgnoreCase))
                {
                    result = "原有知识标记为高风险，已阻止覆盖。";
                    return false;
                }
                if (exact.Count == 1
                    && ((record.Conditions != null && record.Conditions.Count > 0)
                        || (record.RequiredContext != null && record.RequiredContext.Count > 0)
                        || (record.ProductIds != null && record.ProductIds.Count > 0)))
                {
                    result = "该问题原有知识限定了商品或业务上下文，不能直接改成无条件直答；请在知识中心编辑场景条件。";
                    return false;
                }
                var old = record.Answer ?? string.Empty;
                var expectedFingerprint = exact.Count == 1
                    ? EditorRecordFingerprint(record) : string.Empty;
                var previousJson = exact.Count == 1
                    ? JsonConvert.SerializeObject(record)
                    : string.Empty;
                record.Answer = answer;
                record.ShortAnswer = answer;
                record.Aliases = AddPreferredAlias(record.Aliases, question, 40);
                if (!matchedByAlias)
                {
                    record.Intent = parsed.Intent;
                    record.Subject = parsed.Subject;
                    record.Predicate = parsed.Predicate;
                    record.Entities = parsed.Entities == null ? new List<string>() : parsed.Entities.ToList();
                }
                if (exact.Count == 1 && !string.Equals(old, answer, StringComparison.Ordinal))
                    record.CorrectionCount++;
                if (string.Equals(record.Type, "learning_candidate", StringComparison.OrdinalIgnoreCase))
                    record.Type = "business_fact";
                record.SourceType = "manual_reviewed_direct";
                record.RiskLevel = "normal";
                record.Status = "active";
                record.Enabled = true;
                record.Authority = 0.99;
                record.Confidence = 0.99;
                record.LastVerifiedAt = DateTime.Now;
                NormalizeForSave(record);
                EnsureSchemaInitialized(state);
                var revision = new KnowledgeV2ManualEditRevisionRow
                {
                    Id = Guid.NewGuid().ToString("N"),
                    KnowledgeId = record.Id,
                    MessageRecordId = (sourceMessageId ?? string.Empty).Trim(),
                    Action = "apply",
                    PreviousJson = previousJson,
                    CurrentJson = JsonConvert.SerializeObject(record),
                    CreatedAtTicks = DateTime.Now.Ticks
                };
                lock (state.Sync)
                {
                    if (exact.Count == 1)
                    {
                        var currentRow = state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == record.Id);
                        var currentRecord = currentRow == null ? null : FromRow(currentRow);
                        if (currentRecord == null
                            || !string.Equals(EditorRecordFingerprint(currentRecord), expectedFingerprint, StringComparison.Ordinal)
                            || !string.Equals((currentRecord.Answer ?? string.Empty).Trim(), old, StringComparison.Ordinal)
                            || !currentRecord.Enabled
                            || !string.Equals(currentRecord.Status, "active", StringComparison.OrdinalIgnoreCase))
                        {
                            result = "知识已被其他操作修改或停用；自动学习拒绝覆盖，请基于最新版本重新处理。";
                            return false;
                        }
                        if (state.Db.ReadTableStrict<KnowledgeV2RecordRow>().Select(FromRow)
                            .Any(x => matchingQuestion(x) && !string.Equals(x.Id, record.Id, StringComparison.Ordinal)))
                        {
                            result = "保存期间出现同题知识冲突；请重新处理。";
                            return false;
                        }
                    }
                    else
                    {
                        var concurrentExact = state.Db.ReadTableStrict<KnowledgeV2RecordRow>()
                            .Select(FromRow).Where(matchingQuestion).ToList();
                        if (concurrentExact.Count > 0)
                        {
                            result = "保存期间已有同题知识写入；为避免重复或覆盖，自动学习已拒绝本次写入。";
                            return false;
                        }
                    }
                    if (record.Enabled && !HasCurrentImageEvidence(state, shop.ShopKey, seller, record.Id,
                        record.EvidenceImageKnowledgeIds, record.EvidenceImageMessageRefs))
                    {
                        result = "图片原始附件哈希与当前OCR来源不一致，拒绝发布或覆盖知识。";
                        return false;
                    }
                    var writes = new List<object> { ToRow(record), revision };
                    AppendAtomicProjectionWrites(writes, record, revision);
                    MarkCorpusMutation(state, record.Id);
                    state.Db.SaveRecordsInTransaction(writes);
                    var readbackRow = state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == record.Id);
                    var readback = readbackRow == null ? null : FromRow(readbackRow);
                    if (readback == null || !string.Equals(readback.Answer, answer, StringComparison.Ordinal)
                        || !readback.Enabled
                        || !string.Equals(readback.Status, "active", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Knowledge V2人工直答写入后回读校验失败。");
                }
                KnowledgeEngineV2Service.ApplyRecordUpdate(seller, record);
                string error;
                KnowledgeEngineV2GovernanceAuditService.TryAppendAction(
                    seller, "manual_direct_answer_add", "knowledge", record.Id,
                    sourceMessageId ?? string.Empty, question,
                    "previous_answer_length=" + old.Length,
                    KnowledgeEngineV2GovernanceAuditService.DescribeRecord(record),
                    "真实人工客服答案已自动整理并直接写入Knowledge V2；原快照已保存，可回滚；来源消息=" + (sourceMessageId ?? ""),
                    "success", out error);
                savedKnowledgeId = record.Id;
                result = "直答已保存并立即刷新索引（知识ID：" + record.Id
                    + "）。后续相同问法及通过严格意图/谓词/主体校验的相似问法可复用；安全/订单场景保护仍有效。";
                return true;
            }
            catch (Exception ex)
            {
                result = "人工直答保存失败：" + ex.Message;
                BotLib.Log.ErrorWithMaxCount("Knowledge V2人工直答保存失败: "
                    + ex.GetType().Name, 10);
                return false;
            }
        }

        /// <summary>
        /// Atomically scopes an applied human-evidence correction to its exact commerce
        /// scenario. A previous answer is preserved as a separate V2 record and excluded
        /// from the newly corrected scenario; no legacy profile or JSON store is involved.
        /// </summary>
        public static bool TryApplyCommerceScenarioScope(
            string seller,
            string knowledgeId,
            string question,
            string answer,
            string oldAnswer,
            string scopeToken,
            string sourceId,
            string evidenceType,
            out string result)
        {
            result = string.Empty;
            question = (question ?? string.Empty).Trim();
            answer = (answer ?? string.Empty).Trim();
            oldAnswer = (oldAnswer ?? string.Empty).Trim();
            scopeToken = (scopeToken ?? string.Empty).Trim();
            if (question.Length == 0 || answer.Length == 0 || scopeToken.Length == 0)
            {
                result = "缺少问题、答案或场景约束，拒绝更新 Knowledge V2。";
                return false;
            }

            try
            {
                var shop = ResolveShopRequired(seller);
                var state = GetState(shop);
                EnsureSchemaInitialized(state);
                KnowledgeV2Record current = null;
                KnowledgeV2Record preserved = null;
                var preservedCreated = false;
                lock (state.Sync)
                {
                    var all = state.Db.ReadTableStrict<KnowledgeV2RecordRow>()
                        .Select(FromRow).Where(x => x != null).ToList();
                    var normalizedQuestion = KnowledgeEngineV2Semantics.Compact(question);
                    var candidates = all.Where(x => string.Equals(
                        KnowledgeEngineV2Semantics.Compact(x.Title), normalizedQuestion, StringComparison.Ordinal))
                        .ToList();
                    if (!string.IsNullOrWhiteSpace(knowledgeId))
                        current = candidates.FirstOrDefault(x => string.Equals(x.Id, knowledgeId, StringComparison.Ordinal));
                    if (current == null)
                    {
                        var answerMatches = candidates.Where(x => x.Enabled
                            && string.Equals(x.Status, "active", StringComparison.OrdinalIgnoreCase)
                            && string.Equals((x.Answer ?? string.Empty).Trim(), answer, StringComparison.Ordinal)).ToList();
                        if (answerMatches.Count == 1) current = answerMatches[0];
                        else if (answerMatches.Count > 1)
                        {
                            result = "同题同答案存在多条 Knowledge V2 记录，拒绝猜测更新目标。";
                            return false;
                        }
                    }
                    if (current == null || !current.Enabled
                        || !string.Equals(current.Status, "active", StringComparison.OrdinalIgnoreCase))
                    {
                        result = "找不到唯一且启用中的 Knowledge V2 记录，场景约束未写入。";
                        return false;
                    }
                    if (!string.Equals((current.Answer ?? string.Empty).Trim(), answer, StringComparison.Ordinal))
                    {
                        result = "Knowledge V2 当前答案与学习报告不一致，拒绝覆盖更新。";
                        return false;
                    }

                    var currentAlreadyScoped = (current.Conditions ?? new List<string>()).Contains(scopeToken, StringComparer.Ordinal)
                        && (current.RequiredContext ?? new List<string>()).Contains(scopeToken, StringComparer.Ordinal);
                    if (currentAlreadyScoped)
                    {
                        var scopedOldAnswerKey = KnowledgeEngineV2Semantics.Compact(oldAnswer);
                        var preservedAlreadyScoped = scopedOldAnswerKey.Length == 0
                            || all.Any(x => x != null && x.Id != current.Id
                                && string.Equals(KnowledgeEngineV2Semantics.Compact(x.Title), normalizedQuestion, StringComparison.Ordinal)
                                && string.Equals(KnowledgeEngineV2Semantics.Compact(x.Answer), scopedOldAnswerKey, StringComparison.Ordinal)
                                && (x.Exclusions ?? new List<string>()).Contains(scopeToken, StringComparer.Ordinal));
                        if (preservedAlreadyScoped)
                        {
                            result = "Knowledge V2已在同一事务中绑定该订单场景，跳过重复治理写入。";
                            return true;
                        }
                    }

                    var now = DateTime.Now;
                    var currentPreviousJson = JsonConvert.SerializeObject(current);
                    var currentUpdated = CloneAndNormalize(current);
                    var rowsToSave = new List<object>();
                    var preservedPreviousJson = string.Empty;
                    var oldAnswerKey = KnowledgeEngineV2Semantics.Compact(oldAnswer);
                    var currentAnswerKey = KnowledgeEngineV2Semantics.Compact(answer);
                    if (oldAnswerKey.Length > 0 && oldAnswerKey != currentAnswerKey)
                    {
                        preserved = all.FirstOrDefault(x => x.Id != current.Id
                            && string.Equals(KnowledgeEngineV2Semantics.Compact(x.Title), normalizedQuestion, StringComparison.Ordinal)
                            && string.Equals(KnowledgeEngineV2Semantics.Compact(x.Answer), oldAnswerKey, StringComparison.Ordinal));
                        if (preserved == null)
                        {
                            preserved = CloneAndNormalize(current);
                            preserved.Id = Guid.NewGuid().ToString("N");
                            preserved.Answer = oldAnswer;
                            preserved.ShortAnswer = oldAnswer;
                            preserved.SourceType = "commerce_scenario_preserved";
                            preserved.SourceId = "commerce-preserved:" + (string.IsNullOrWhiteSpace(sourceId)
                                ? Guid.NewGuid().ToString("N") : sourceId.Trim());
                            preserved.CreatedAt = now;
                            preserved.UpdatedAt = now;
                            preserved.LastVerifiedAt = now;
                            preserved.UseCount = 0;
                            preserved.AcceptedCount = 0;
                            preserved.CorrectionCount = 0;
                            preserved.WithdrawCount = 0;
                            preserved.Authority = Math.Min(0.86, Math.Max(0.70, current.Authority));
                            preserved.Confidence = Math.Min(0.86, Math.Max(0.70, current.Confidence));
                            preservedCreated = true;
                        }
                        else
                        {
                            preserved = CloneAndNormalize(preserved);
                            preservedPreviousJson = JsonConvert.SerializeObject(preserved);
                        }

                        preserved.Exclusions = NormalizeList(
                            (preserved.Exclusions ?? new List<string>()).Concat(new[] { scopeToken }), 40);
                        preserved.UpdatedAt = now;
                        NormalizeForSave(preserved);
                        var preservedRevision = new KnowledgeV2ManualEditRevisionRow
                        {
                            Id = Guid.NewGuid().ToString("N"),
                            KnowledgeId = preserved.Id,
                            MessageRecordId = "commerce-scenario-preserve:" + (sourceId ?? string.Empty),
                            Action = "apply",
                            PreviousJson = preservedPreviousJson,
                            CurrentJson = JsonConvert.SerializeObject(preserved),
                            CreatedAtTicks = now.Ticks
                        };
                        rowsToSave.Add(ToRow(preserved));
                        rowsToSave.Add(preservedRevision);
                        AppendAtomicProjectionWrites(rowsToSave, preserved, preservedRevision);
                    }

                    // The corrected answer is verified for this scenario, not every
                    // scenario attached to the previous version. Keep other conditions,
                    // but replace obsolete atomic scenario keys instead of requiring
                    // two mutually exclusive order scopes at once.
                    currentUpdated.Conditions = NormalizeList(
                        new[] { scopeToken }.Concat((currentUpdated.Conditions ?? new List<string>())
                            .Where(x => !KnowledgeEngineV2Semantics.IsCommerceScope(x))), 40);
                    currentUpdated.RequiredContext = NormalizeList(
                        new[] { scopeToken }.Concat((currentUpdated.RequiredContext ?? new List<string>())
                            .Where(x => !KnowledgeEngineV2Semantics.IsCommerceScope(x))), 40);
                    currentUpdated.Exclusions = (currentUpdated.Exclusions ?? new List<string>())
                        .Where(x => !string.Equals(x, scopeToken, StringComparison.OrdinalIgnoreCase)).ToList();
                    currentUpdated.Authority = Math.Max(currentUpdated.Authority, 0.94);
                    currentUpdated.Confidence = Math.Max(currentUpdated.Confidence, 0.94);
                    currentUpdated.UpdatedAt = now;
                    currentUpdated.LastVerifiedAt = now;
                    NormalizeForSave(currentUpdated);
                    var currentRevision = new KnowledgeV2ManualEditRevisionRow
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        KnowledgeId = currentUpdated.Id,
                        MessageRecordId = "commerce-scenario-scope:" + (sourceId ?? string.Empty)
                            + ";evidence:" + (evidenceType ?? string.Empty),
                        Action = "apply",
                        PreviousJson = currentPreviousJson,
                        CurrentJson = JsonConvert.SerializeObject(currentUpdated),
                        CreatedAtTicks = now.Ticks
                    };
                    rowsToSave.Add(ToRow(currentUpdated));
                    rowsToSave.Add(currentRevision);
                    AppendAtomicProjectionWrites(rowsToSave, currentUpdated, currentRevision);

                    MarkCorpusMutation(state, currentUpdated.Id);
                    state.Db.SaveRecordsInTransaction(rowsToSave);
                    current = currentUpdated;
                }

                if (preserved != null) KnowledgeEngineV2Service.ApplyRecordUpdate(seller, preserved);
                KnowledgeEngineV2Service.ApplyRecordUpdate(seller, current);
                string auditError;
                KnowledgeEngineV2GovernanceAuditService.TryAppendAction(
                    seller,
                    "commerce_scenario_scope",
                    "knowledge",
                    current.Id,
                    sourceId ?? string.Empty,
                    question,
                    "previous_answer_length=" + oldAnswer.Length,
                    "scope=" + scopeToken + ";evidence=" + (evidenceType ?? string.Empty)
                        + ";preserved_previous=" + (preserved != null),
                    "已将修订后的 Knowledge V2 答案限制到明确的订单/履约场景"
                        + (preservedCreated ? "，并保留纠错前答案为独立排除变体。" : "。"),
                    "success",
                    out auditError);
                result = "Knowledge V2 场景约束已保存并刷新索引。";
                return true;
            }
            catch (Exception ex)
            {
                result = "Knowledge V2 场景约束写入失败：" + ex.Message;
                BotLib.Log.ErrorWithMaxCount("Knowledge V2 Commerce场景约束失败: " + ex.GetType().Name, 10);
                return false;
            }
        }

        /// <summary>
        /// Adds a new production V2 fact only when a complete, source-stable session
        /// supplied an exact buyer message and an exact non-Bot human seller reply.
        /// The expected corpus fingerprint is checked under the same shop database
        /// lock as the insert; the returned fingerprint chains subsequent writes.
        /// </summary>
        private static bool TryValidateAutomaticFactBundle(
            string question, string answer, List<string> productIds,
            List<string> questionObjects, out string reason)
        {
            reason = string.Empty;
            var requestedProducts = new HashSet<string>(productIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var answerProducts = new HashSet<string>(
                KnowledgeEngineV2Semantics.ExtractEntities(answer ?? string.Empty)
                    .Where(KnowledgeEngineV2Semantics.IsProductEntity)
                    .Select(x => x.Substring("product:".Length)),
                StringComparer.OrdinalIgnoreCase);
            if (answerProducts.Any(x => !requestedProducts.Contains(x)))
            {
                reason = "真人答案引入了买家问题未明确指定的商品ID，不能将客服补充或猜测的商品范围作为买家授权范围。";
                return false;
            }
            if (requestedProducts.Count > 1)
            {
                reason = "同一买家问题涉及多个商品ID，自动学习必须先按商品拆分，禁止保存为无商品范围的混合知识。";
                return false;
            }
            var requestedObjects = new HashSet<string>(questionObjects ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var requestedObjectGroups = requestedObjects.GroupBy(x => x.Split(':')[0], StringComparer.OrdinalIgnoreCase).ToList();
            if (requestedObjectGroups.Any(g => g.Select(x => x.Substring(x.IndexOf(':') + 1))
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1))
            {
                reason = "一个自动学习候选只能绑定一个型号/规格对象；多个同类型号必须依据独立买家问法和真人回复拆分。";
                return false;
            }
            var answerObjectRefs = KnowledgeEngineV2Semantics.ExtractNamedObjectReferences(answer);
            if (answerObjectRefs.GroupBy(x => x.Split(':')[0], StringComparer.OrdinalIgnoreCase)
                .Any(g => g.Select(x => x.Substring(x.IndexOf(':') + 1))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1))
            {
                reason = "真人答案同时覆盖多个同类型号/规格，必须按独立证据对拆分候选。";
                return false;
            }
            // An explicit, compilable conditional answer can be published
            // only with its required context preserved by the write path.
            string conditionalRequirement, conditionalConsequent;
            if (KnowledgeEngineV2Semantics.TryCompileVerifiedConditionalReply(answer,
                out conditionalRequirement, out conditionalConsequent))
                return TryValidateAutomaticFactBundle(question, conditionalConsequent, productIds, questionObjects, out reason);
            // Other conditional answers must not be promoted as unconditional.
            if (Regex.IsMatch(answer ?? string.Empty, @"如果|假如|假设|除非|但不包括|仅限|仅当|只有|否则|有条件|视情况"))
            {
                reason = "真人回复包含条件或例外，必须先确定适用范围，禁止作为无条件生产知识发布。";
                return false;
            }
            if (PreSendAnswerValidator.ComparableFactAtoms(question, answer, productIds, false)
                .Any(x => x.Value.Count > 1))
            {
                reason = "独立事实分句在相同商品、对象和业务类别下存在矛盾，拒绝自动发布。";
                return false;
            }
            var assertions = new Dictionary<string, Tuple<int, string>>(StringComparer.OrdinalIgnoreCase);
            var assertionCount = 0;
            var clauses = Regex.Split(answer ?? string.Empty, @"[，,。；;！？!?\r\n]+")
                .Select(x => x.Trim()).Where(x => x.Length > 1).ToList();
            var assertionPattern = new Regex(
                @"(?<negative>不支持|不兼容|不适配|不能使用|不能用|不可用|未开通|未激活|未付款|未支付|未绑定|未登录|缺货|售罄|无库存|已过期|已失效|未发货|未退款)|(?<positive>支持|兼容|适配|可以使用|能用|可用|已开通|已激活|已付款|已支付|已绑定|已登录|有货|现货|已发货|有效|正常)",
                RegexOptions.Compiled | RegexOptions.IgnoreCase);
            foreach (var clause in clauses)
            {
                var clauseProducts = KnowledgeEngineV2Semantics.ExtractEntities(clause)
                    .Where(KnowledgeEngineV2Semantics.IsProductEntity)
                    .Select(x => x.Substring("product:".Length))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (clauseProducts.Any(x => !requestedProducts.Contains(x)))
                {
                    reason = "答案中出现了买家问题未绑定的商品ID，自动学习拒绝跨商品归属。";
                    return false;
                }
                if (clauseProducts.Count > 1)
                {
                    reason = "单个答案分句同时声明多个商品，尚未形成可独立验证的商品事实。";
                    return false;
                }

                var clauseObjects = KnowledgeEngineV2Semantics.ExtractNamedObjectReferences(clause);
                if (clauseObjects.Any(x =>
                {
                    var objectKind = x.Split(':')[0];
                    var requestedOfKind = requestedObjects.Where(y =>
                        string.Equals(y.Split(':')[0], objectKind, StringComparison.OrdinalIgnoreCase)).ToList();
                    // A seller answer may not silently create a new model/SKU scope
                    // that the buyer did not ask about. Learn it from its own
                    // independently verified buyer-question / human-answer pair.
                    return requestedOfKind.Count == 0
                        || !requestedOfKind.Contains(x, StringComparer.OrdinalIgnoreCase);
                }))
                {
                    reason = "答案引用了买家问题中同类型的另一个型号/规格对象。";
                    return false;
                }
                var repeatedKind = clauseObjects.Select(x => x.Split(':')[0])
                    .GroupBy(x => x, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1);
                if (repeatedKind)
                {
                    reason = "一个答案分句混合了多个同类型号/规格对象，必须先拆成独立事实。";
                    return false;
                }

                var polarityMatches = assertionPattern.Matches(clause).Cast<Match>().ToList();
                var polarities = polarityMatches.Select(x => x.Groups["negative"].Success ? -1 : 1)
                    .Distinct().ToList();
                if (polarities.Count > 1)
                {
                    reason = "同一答案分句同时包含相反业务结论，无法确定事实边界。";
                    return false;
                }
                var isNumeric = Regex.IsMatch(clause, @"\d+(?:[.,]\d+)?\s*(?:元|块|美元|天|日|小时|分钟|秒|个月|年|月|件|个|台|张|份|套|级|次|人|GB|MB|TB|%)",
                    RegexOptions.IgnoreCase);
                var numericKinds = new List<string>();
                if (Regex.IsMatch(clause, @"售价|价格|金额|收费|费用")) numericKinds.Add("price");
                if (Regex.IsMatch(clause, @"退款|退回|赔偿|补偿")) numericKinds.Add("refund");
                if (Regex.IsMatch(clause, @"发货|配送|物流")) numericKinds.Add("shipping");
                if (Regex.IsMatch(clause, @"到账|入账")) numericKinds.Add("settlement");
                if (Regex.IsMatch(clause, @"有效期|期限|到期|过期|失效")) numericKinds.Add("validity");
                if (Regex.IsMatch(clause, @"数量|件数|购买数量")) numericKinds.Add("quantity");
                if (Regex.IsMatch(clause, @"时长|使用时间|耗时|持续时间")) numericKinds.Add("duration");
                if (isNumeric && numericKinds.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                {
                    reason = "同一分句混合了不同业务类别的数值事实，必须先拆分后再自动学习。";
                    return false;
                }
                if (isNumeric && Regex.IsMatch(clause, @"(?:售价|价格|金额)") && Regex.IsMatch(clause, @"(?:退款|退回|赔偿|补偿)"))
                {
                    reason = "同一分句混合售价与退款等不同金额类型，必须先拆分事实。";
                    return false;
                }
                var isAssertion = polarities.Count > 0 || isNumeric
                    || Regex.IsMatch(clause, @"退款|退货|价格|售价|金额|发货|到账|有效期|库存|会员等级|数量");
                if (!isAssertion) continue;
                assertionCount++;
                 var kind = Regex.IsMatch(clause, @"退款|退回|赔偿|补偿") ? "refund"
                    : Regex.IsMatch(clause, @"发货|配送|物流") ? "shipping"
                    : Regex.IsMatch(clause, @"有效期|期限|到期|过期|失效") ? "validity"
                    : Regex.IsMatch(clause, @"价格|售价|金额|收费|费用") ? "price"
                    : Regex.IsMatch(clause, @"不支持|支持|兼容|适配|不能使用|可用|能用") ? "capability"
                    : Regex.IsMatch(clause, @"付款|支付") ? "payment"
                    : Regex.IsMatch(clause, @"开通|激活|启用") ? "activation"
                    : Regex.IsMatch(clause, @"绑定|登录") ? "account_state"
                    : Regex.IsMatch(clause, @"库存|有货|缺货|售罄") ? "availability"
                    : "business_fact";
                var feature = clause;
                feature = Regex.Replace(feature,
                    @"(?i)(?:(?:商品|产品|宝贝)\s*(?:ID|编号|编码)|(?:product|item|goods)[_\s-]?id)\s*[:：=#]?\s*\d{8,20}",
                    string.Empty);
                foreach (var obj in clauseObjects)
                    feature = feature.Replace(obj, string.Empty);
                feature = assertionPattern.Replace(feature, string.Empty);
                feature = Regex.Replace(feature, @"\d+(?:[.,]\d+)?", string.Empty);
                feature = Regex.Replace(feature,
                    @"(?:该商品|该产品|这个商品|这款|商品|产品|价格|售价|金额|费用|收费|退款|退回|发货|配送|到账|有效期|库存|均|都|全部|分别|可以|能够|目前|现在|已|未|不|的|为|是)",
                    string.Empty);
                feature = KnowledgeEngineV2Semantics.Compact(feature);
                if (feature.Length > 48) feature = feature.Substring(0, 48);
                IEnumerable<string> scopeProducts = clauseProducts.Count > 0
                    ? (IEnumerable<string>)clauseProducts : requestedProducts;
                var scopeObjects = requestedObjects.Concat(clauseObjects)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
                var scope = string.Join("|", scopeProducts)
                    + "|" + string.Join("|", scopeObjects);
                var key = scope + "|" + kind + "|" + feature;
                var numericValues = string.Join(",", Regex.Matches(clause, @"[+\-−]?\d+(?:[.,]\d+)*")
                    .Cast<Match>().Select(x => x.Value));
                var polarity = polarities.Count == 0 ? 0 : polarities[0];
                Tuple<int, string> previous;
                if (assertions.TryGetValue(key, out previous)
                    && (previous.Item1 != polarity && previous.Item1 != 0 && polarity != 0
                        || !string.Equals(previous.Item2, numericValues, StringComparison.Ordinal)))
                {
                    reason = "同一商品/对象的答案事实存在相反极性或数值冲突，自动学习拒绝发布。";
                    return false;
                }
                assertions[key] = Tuple.Create(polarity, numericValues);
            }
            if (assertionCount == 0)
            {
                reason = "真人回复中没有可独立验证的业务事实，不能自动新增生产知识。";
                return false;
            }
             return true;
        }

        public static bool TryCreateVerifiedSessionKnowledge(
            string seller,
            string expectedShopKey,
            string sessionId,
            string question,
            string answer,
            string category,
            IEnumerable<string> aliases,
            IEnumerable<string> keywords,
            string questionMessageId,
            IEnumerable<string> answerMessageIds,
            IEnumerable<string> aliasEvidenceRefs,
            double confidence,
            string expectedCorpusFingerprint,
            string commerceScopeToken,
            string commerceOrderEvidenceRef,
            string commerceItemId,
            string imageKnowledgeId,
            string imageMessageRef,
            string imageSha256,
            out string result,
            out string savedKnowledgeId,
            out string updatedCorpusFingerprint)
        {
            result = string.Empty;
            savedKnowledgeId = string.Empty;
            updatedCorpusFingerprint = expectedCorpusFingerprint ?? string.Empty;
            seller = (seller ?? string.Empty).Trim();
            expectedShopKey = (expectedShopKey ?? string.Empty).Trim();
            sessionId = (sessionId ?? string.Empty).Trim();
            question = (question ?? string.Empty).Trim();
            answer = (answer ?? string.Empty).Trim();
            questionMessageId = (questionMessageId ?? string.Empty).Trim();
            string normalizedCommerceScope, normalizedCommerceOrderRef, normalizedCommerceItemId;
            string normalizedImageKnowledgeId, normalizedImageMessageRef, normalizedImageSha;
            string evidenceError;
            if (!TryNormalizeVerifiedEvidence(commerceScopeToken, commerceOrderEvidenceRef, commerceItemId,
                imageKnowledgeId, imageMessageRef, imageSha256,
                out normalizedCommerceScope, out normalizedCommerceOrderRef, out normalizedCommerceItemId,
                out normalizedImageKnowledgeId, out normalizedImageMessageRef, out normalizedImageSha, out evidenceError))
            {
                result = evidenceError;
                savedKnowledgeId = string.Empty;
                return false;
            }
            var normalizedAnswerMessageIds = (answerMessageIds ?? Enumerable.Empty<string>())
                .Select(x => (x ?? string.Empty).Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var normalizedAliasEvidenceRefs = (aliasEvidenceRefs ?? Enumerable.Empty<string>())
                .Select(x => (x ?? string.Empty).Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (seller.Length == 0 || expectedShopKey.Length == 0 || sessionId.Length == 0
                || questionMessageId.Length == 0 || normalizedAnswerMessageIds.Count == 0
                || normalizedAnswerMessageIds.Count > 4
                || normalizedAnswerMessageIds.Contains(questionMessageId, StringComparer.Ordinal)
                || normalizedAliasEvidenceRefs.Count > 5
                || normalizedAliasEvidenceRefs.Any(x => !x.StartsWith("alias-evidence:", StringComparison.Ordinal)
                    || x.Length > 500 || x.Contains("\r") || x.Contains("\n"))
                || question.Length < 4 || question.Length > 400
                || answer.Length < 2 || answer.Length > 1200
                || string.IsNullOrWhiteSpace(expectedCorpusFingerprint)
                || double.IsNaN(confidence) || double.IsInfinity(confidence)
                || confidence < 0.90 || confidence > 1.0)
            {
                result = "真人问答证据、语料版本或置信度未达到自动新增门槛。";
                return false;
            }

            var normalizedCategory = (category ?? string.Empty).Trim().ToLowerInvariant();
            var knowledgeType = normalizedCategory == "product_feature" ? "product_knowledge"
                : (normalizedCategory == "usage_guide" ? "procedure" : "business_fact");
            var normalizedAliases = (aliases ?? Enumerable.Empty<string>())
                .Select(x => (x ?? string.Empty).Trim())
                .Where(x => x.Length >= 5 && x.Length <= 200)
                .Where(x => !KnowledgeEngineV2Semantics.IsContextDependent(x))
                .Where(x => IsSafeAutomaticNewKnowledge(x, answer))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(5)
                .ToList();
            var normalizedKeywords = (keywords ?? Enumerable.Empty<string>())
                .Select(x => (x ?? string.Empty).Trim())
                .Where(x => x.Length >= 2 && x.Length <= 80)
                .Where(x => IsSafeAutomaticNewKnowledge(x, answer))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(12)
                .ToList();
            if (!IsSafeAutomaticNewKnowledge(question, answer))
            {
                result = "问题或答案未通过自动安全校验，未发布到生产知识库。";
                return false;
            }

            var parsed = KnowledgeEngineV2Semantics.Parse(question, null);
            if (parsed.ContextDependent || string.IsNullOrWhiteSpace(parsed.Subject))
            {
                result = "买家问题缺少独立业务主体，不能建立无条件自动直答。";
                return false;
            }
            // Production scope is derived from the buyer's own question only.
            // The human answer is checked against this scope below; it cannot
            // introduce an otherwise unrequested product ID.
            var factProductIds = KnowledgeEngineV2Semantics.ExtractEntities(question)
                .Where(KnowledgeEngineV2Semantics.IsProductEntity)
                .Select(x => x.Substring("product:".Length))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (!string.IsNullOrWhiteSpace(normalizedCommerceItemId))
            {
                if (factProductIds.Count > 1
                    || (factProductIds.Count == 1
                        && !string.Equals(factProductIds[0], normalizedCommerceItemId, StringComparison.OrdinalIgnoreCase)))
                {
                    result = "买家问题商品与结构化订单商品不一致，拒绝跨商品自动学习。";
                    return false;
                }
                if (factProductIds.Count == 0) factProductIds.Add(normalizedCommerceItemId);
            }
            var questionObjectRefs = parsed.ObjectReferences ?? new List<string>();
            var factObjectRefs = questionObjectRefs
                .Concat(KnowledgeEngineV2Semantics.ExtractNamedObjectReferences(answer))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var splitOutcomes = KnowledgeEngineV2Semantics.SplitVerifiedConditionalOutcomes(answer);
            string factBundleRejection;
            if (splitOutcomes != null)
            {
                foreach (var outcome in splitOutcomes)
                    if (!TryValidateAutomaticFactBundle(question, outcome.Item1, factProductIds, questionObjectRefs, out factBundleRejection))
                    { result = factBundleRejection; return false; }
            }
            else if (!TryValidateAutomaticFactBundle(question, answer, factProductIds, questionObjectRefs, out factBundleRejection))
            {
                result = factBundleRejection;
                return false;
            }

            string automaticRequirement, automaticConsequent;
            var conditional = KnowledgeEngineV2Semantics.TryCompileVerifiedConditionalReply(answer,
                out automaticRequirement, out automaticConsequent);
            var learnedRequiredContext = conditional ? new List<string> { automaticRequirement } : new List<string>();
            if (!string.IsNullOrWhiteSpace(normalizedCommerceScope))
                learnedRequiredContext.Add(normalizedCommerceScope);
            learnedRequiredContext = NormalizeList(learnedRequiredContext, 40);

            var shop = ResolveShopRequired(seller);
            if (!string.Equals(shop.ShopKey, expectedShopKey, StringComparison.Ordinal))
            {
                result = "当前ShopKey与会话证据所属店铺不一致，已拒绝跨店写入。";
                return false;
            }
            if (!KnowledgeEngineV2Service.IsEnabled(seller))
            {
                result = "当前店铺未启用Knowledge V2，自动发布已停止；启用V2后可由后续学习任务直接发布。";
                return false;
            }

            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            var sourceId = BuildHumanEvidenceSourceId(
                shop.ShopKey, sessionId, questionMessageId, string.Join(",", normalizedAnswerMessageIds));
            var deletionScope = new KnowledgeV2Record
            {
                SourceId = sourceId,
                Title = question,
                Aliases = normalizedAliases,
                Entities = (parsed.Entities ?? new List<string>()).Concat(factObjectRefs).ToList(),
                ProductIds = factProductIds.ToList(),
                EvidenceImageKnowledgeIds = normalizedImageKnowledgeId.Length == 0
                    ? new List<string>() : new List<string> { normalizedImageKnowledgeId },
                Conditions = string.IsNullOrWhiteSpace(normalizedCommerceScope)
                    ? new List<string>() : new List<string> { normalizedCommerceScope },
                RequiredContext = learnedRequiredContext.ToList()
            };
            if (splitOutcomes != null)
                return TryPublishVerifiedConditionalOutcomes(seller, shop.ShopKey, state, sourceId, question, answer,
                    knowledgeType, parsed, factProductIds, factObjectRefs, normalizedAliases, normalizedKeywords,
                    questionMessageId, normalizedAnswerMessageIds, normalizedAliasEvidenceRefs,
                    splitOutcomes, confidence, expectedCorpusFingerprint,
                    normalizedCommerceScope, normalizedCommerceOrderRef, normalizedCommerceItemId,
                    normalizedImageKnowledgeId, normalizedImageMessageRef, normalizedImageSha,
                    out result, out savedKnowledgeId, out updatedCorpusFingerprint);
            var now = DateTime.Now;
            KnowledgeV2Record record = null;
            var recoveredExisting = false;
            lock (state.Sync)
            {
                var currentRecords = state.Db.ReadTableStrict<KnowledgeV2RecordRow>()
                    .Select(FromRow)
                    .Where(x => x != null)
                    .OrderBy(x => x.Id ?? string.Empty, StringComparer.Ordinal)
                    .ToList();
                var currentFingerprint = ComputeRepositoryCorpusFingerprint(currentRecords);
                if (!string.Equals(currentFingerprint, expectedCorpusFingerprint, StringComparison.Ordinal))
                {
                    updatedCorpusFingerprint = currentFingerprint;
                    result = "Knowledge V2语料版本在自动新增前发生变化，候选已保留并拒绝写入。";
                    return false;
                }
                if (!HasCurrentImageEvidence(state, shop.ShopKey, seller, null,
                    string.IsNullOrWhiteSpace(normalizedImageKnowledgeId)
                        ? new List<string>() : new List<string> { normalizedImageKnowledgeId },
                    string.IsNullOrWhiteSpace(normalizedImageMessageRef)
                        ? new List<string>() : new List<string> { normalizedImageMessageRef },
                    normalizedImageSha))
                {
                    updatedCorpusFingerprint = currentFingerprint;
                    result = "图片来源已撤回、失效或不再匹配当前图片知识，拒绝自动发布。";
                    return false;
                }

                var priorEvidence = currentRecords.FirstOrDefault(x =>
                    string.Equals(x.SourceId, sourceId, StringComparison.Ordinal));
                if (priorEvidence != null)
                {
                    savedKnowledgeId = priorEvidence.Id;
                    updatedCorpusFingerprint = currentFingerprint;
                    if (!priorEvidence.Enabled
                        || !string.Equals(priorEvidence.Status, "active", StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(priorEvidence.Title, question, StringComparison.Ordinal)
                        || !string.Equals(priorEvidence.Answer, answer, StringComparison.Ordinal)
                        || !(priorEvidence.RequiredContext ?? new List<string>()).SequenceEqual(learnedRequiredContext, StringComparer.Ordinal)
                        || !NormalizeList(priorEvidence.Conditions, 40).SequenceEqual(
                            string.IsNullOrWhiteSpace(normalizedCommerceScope) ? new List<string>() : new List<string> { normalizedCommerceScope },
                            StringComparer.Ordinal)
                        || !NormalizeExactList(priorEvidence.EvidenceImageKnowledgeIds, 32).SequenceEqual(
                            normalizedImageKnowledgeId.Length == 0 ? new List<string>() : new List<string> { normalizedImageKnowledgeId }, StringComparer.Ordinal)
                        || !NormalizeExactList(priorEvidence.EvidenceImageMessageRefs, 32).SequenceEqual(
                            normalizedImageMessageRef.Length == 0 ? new List<string>() : new List<string> { normalizedImageMessageRef }, StringComparer.Ordinal)
                        || !NormalizeExactList(priorEvidence.EvidenceOrderRefs, 32).SequenceEqual(
                            normalizedCommerceOrderRef.Length == 0 ? new List<string>() : new List<string> { normalizedCommerceOrderRef }, StringComparer.Ordinal)
                        || !KnowledgeV2AuthorityPolicy.IsAutoPublishedHumanEvidenceSource(priorEvidence.SourceType))
                    {
                        result = "该证据此前已处理，但对应知识已被停用、回滚或内容发生变化；为尊重现有状态，自动发布不会重新启用或覆盖。";
                        return false;
                    }

                    // A previous attempt may have committed SQLite and then failed
                    // while refreshing the immutable V2 retrieval index.
                    // Idempotent retries must repair those downstream projections.
                    var priorProductIds = KnowledgeEngineV2Semantics.NormalizeProductIds(priorEvidence.ProductIds);
                    if (priorProductIds.Count > 1
                        || (priorProductIds.Count > 0 && factProductIds.Count > 0
                            && !priorProductIds.SequenceEqual(factProductIds, StringComparer.OrdinalIgnoreCase)))
                    {
                        result = "同一证据键对应的旧知识商品范围与当前事实不一致，拒绝幂等恢复，需人工核查。";
                        return false;
                    }
                    var previousScope = FromRow(ToRow(priorEvidence));
                    var priorEntities = priorEvidence.Entities ?? new List<string>();
                    var scopeChanged = false;
                    if (priorProductIds.Count == 0 && factProductIds.Count == 1)
                    {
                        priorEvidence.ProductIds = factProductIds.ToList();
                        scopeChanged = true;
                    }
                    if (factObjectRefs.Any(x => !priorEntities.Contains(x, StringComparer.OrdinalIgnoreCase)))
                    {
                        priorEvidence.Entities = priorEntities.Concat(factObjectRefs)
                            .Distinct(StringComparer.OrdinalIgnoreCase).Take(24).ToList();
                        scopeChanged = true;
                    }
                    if (scopeChanged)
                    {
                        var previous = previousScope;
                        previous.Enabled = false;
                        previous.Status = "deleted";
                        priorEvidence.UpdatedAt = now;
                        var scopeRevision = new KnowledgeV2ManualEditRevisionRow
                        {
                            Id = Guid.NewGuid().ToString("N"),
                            KnowledgeId = priorEvidence.Id,
                            MessageRecordId = "session-human-evidence:" + questionMessageId + ","
                                + string.Join(",", normalizedAnswerMessageIds) + ";scope-migration",
                            Action = "apply",
                            PreviousJson = JsonConvert.SerializeObject(previous),
                            CurrentJson = JsonConvert.SerializeObject(priorEvidence),
                            CreatedAtTicks = now.Ticks
                        };
                        var scopeWrites = new List<object> { ToRow(priorEvidence), scopeRevision };
                        AppendAtomicProjectionWrites(scopeWrites, priorEvidence, scopeRevision);
                        MarkCorpusMutation(state, priorEvidence.Id);
                        state.Db.SaveRecordsInTransaction(scopeWrites);
                        var migrated = FromRow(state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == priorEvidence.Id));
                        if (migrated == null
                            || !KnowledgeEngineV2Semantics.NormalizeProductIds(migrated.ProductIds)
                                .SequenceEqual(KnowledgeEngineV2Semantics.NormalizeProductIds(priorEvidence.ProductIds),
                                    StringComparer.OrdinalIgnoreCase))
                            throw new InvalidDataException("Knowledge V2旧自动学习记录的商品/对象范围迁移回读失败。");
                        record = migrated;
                        var afterMigration = state.Db.ReadTableStrict<KnowledgeV2RecordRow>()
                            .Select(FromRow).Where(x => x != null)
                            .OrderBy(x => x.Id ?? string.Empty, StringComparer.Ordinal).ToList();
                        updatedCorpusFingerprint = ComputeRepositoryCorpusFingerprint(afterMigration);
                    }
                    else
                    {
                        record = priorEvidence;
                    }
                    // Recovery re-materializes only the exact committed version.
                    EnsureAtomicProjection(state, record, null,
                        "session-human-evidence:" + questionMessageId + "," + string.Join(",", normalizedAnswerMessageIds));
                    recoveredExisting = true;
                }
                else
                {
                var questionVariants = new[] { question }.Concat(normalizedAliases)
                    .Select(KnowledgeEngineV2Semantics.Compact)
                    .Where(x => x.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (HasExplicitlyRemovedKnowledge(state, deletionScope))
                {
                    updatedCorpusFingerprint = currentFingerprint;
                    result = "该知识此前已被人工删除或停用，且商品/条件范围重叠；为尊重操作并防止复活，自动学习拒绝重新创建。";
                    return false;
                }

                // Enabled dry-run candidates are not production answers and must not
                // block a newly verified human-evidence record. A disabled candidate,
                // deleted tombstone, or any non-candidate record is an explicit operator
                // decision and must block automatic recreation.
                var exactMatches = currentRecords
                    .Where(BlocksVerifiedAutoAddRecreation)
                    .Where(x => HasOverlappingKnowledgeScope(x, deletionScope))
                    .Where(x =>
                        questionVariants.Any(compact =>
                            string.Equals(KnowledgeEngineV2Semantics.Compact(x.Title), compact, StringComparison.Ordinal)
                            || (x.Aliases ?? new List<string>()).Any(alias =>
                                string.Equals(KnowledgeEngineV2Semantics.Compact(alias), compact, StringComparison.Ordinal))))
                    .ToList();
                if (exactMatches.Count > 0)
                {
                    updatedCorpusFingerprint = currentFingerprint;
                    result = exactMatches.All(x =>
                        string.Equals((x.Answer ?? string.Empty).Trim(), answer, StringComparison.Ordinal))
                        ? "现有Knowledge V2已经覆盖该问法，不重复新增。"
                        : "现有Knowledge V2存在同题不同答案，自动新增已拒绝，未覆盖生产知识。";
                    return false;
                }

                var similar = currentRecords
                    .Where(BlocksVerifiedAutoAddRecreation)
                    .Where(existing => HasOverlappingKnowledgeScope(existing, deletionScope))
                    .Any(existing =>
                {
                    if (existing == null) return false;
                    var existingAliases = (existing.Aliases ?? new List<string>())
                        .Concat(new[] { existing.Title })
                        .Where(x => !string.IsNullOrWhiteSpace(x));
                    var titleSimilarity = questionVariants
                        .SelectMany(variant => existingAliases.Select(x =>
                            KnowledgeEngineV2Semantics.TextSimilarity(variant, x)))
                        .DefaultIfEmpty(0).Max();
                    if (titleSimilarity >= 0.92) return true;

                    var intentCompatible = string.Equals(parsed.Intent, existing.Intent, StringComparison.OrdinalIgnoreCase);
                    var predicateStrong = !string.Equals(parsed.Predicate, "general", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(existing.Predicate, "general", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(parsed.Predicate, existing.Predicate, StringComparison.OrdinalIgnoreCase);
                    var subjectSimilarity = KnowledgeEngineV2Semantics.TextSimilarity(
                        parsed.Subject, existing.Subject);
                    return intentCompatible && predicateStrong
                        && (parsed.Subject ?? string.Empty).Length >= 4
                        && (existing.Subject ?? string.Empty).Length >= 4
                        && subjectSimilarity >= 0.90;
                });
                if (similar)
                {
                    updatedCorpusFingerprint = currentFingerprint;
                    result = "现有知识存在高相似问法，自动新增已阻止重复事实，未覆盖生产知识。";
                    return false;
                }

                record = new KnowledgeV2Record
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Type = knowledgeType,
                    Title = question,
                    Intent = parsed.Intent,
                    Subject = parsed.Subject,
                    Predicate = parsed.Predicate,
                    Entities = (parsed.Entities ?? new List<string>()).Concat(factObjectRefs).Concat(normalizedKeywords)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Take(24).ToList(),
                    Aliases = new[] { question }.Concat(normalizedAliases)
                        .GroupBy(KnowledgeEngineV2Semantics.Compact, StringComparer.Ordinal)
                        .Select(x => x.First()).Take(6).ToList(),
                    Answer = answer,
                    ShortAnswer = answer,
                    Conditions = string.IsNullOrWhiteSpace(normalizedCommerceScope)
                        ? new List<string>() : new List<string> { normalizedCommerceScope },
                    Exclusions = new List<string>(),
                    RequiredContext = learnedRequiredContext,
                    ProductIds = factProductIds,
                    EvidenceImageKnowledgeIds = normalizedImageKnowledgeId.Length == 0
                        ? new List<string>() : new List<string> { normalizedImageKnowledgeId },
                    EvidenceImageMessageRefs = normalizedImageMessageRef.Length == 0
                        ? new List<string>() : new List<string> { normalizedImageMessageRef },
                    EvidenceOrderRefs = normalizedCommerceOrderRef.Length == 0
                        ? new List<string>() : new List<string> { normalizedCommerceOrderRef },
                    RiskLevel = "normal",
                    SourceType = "ai_auto_learned_human_evidence",
                    SourceId = sourceId,
                    Authority = 0.90,
                    Confidence = Math.Max(0.90, Math.Min(0.99, confidence)),
                    Enabled = true,
                    Status = "active",
                    CreatedAt = now,
                    UpdatedAt = now,
                    LastVerifiedAt = now
                };
                NormalizeForSave(record);

                // A deleted tombstone is stored as the prior snapshot so the existing
                // revision rollback action can safely disable this auto-added fact.
                var tombstone = new KnowledgeV2Record
                {
                    Id = record.Id,
                    Type = record.Type,
                    Title = record.Title,
                    Intent = record.Intent,
                    Subject = record.Subject,
                    Predicate = record.Predicate,
                    Entities = record.Entities.ToList(),
                    Aliases = record.Aliases.ToList(),
                    Answer = string.Empty,
                    ShortAnswer = string.Empty,
                    Conditions = new List<string>(),
                    Exclusions = new List<string>(),
                    RequiredContext = new List<string>(),
                    ProductIds = record.ProductIds.ToList(),
                    RiskLevel = record.RiskLevel,
                    SourceType = record.SourceType,
                    SourceId = record.SourceId,
                    Authority = record.Authority,
                    Confidence = record.Confidence,
                    Enabled = false,
                    Status = "deleted",
                    CreatedAt = record.CreatedAt,
                    UpdatedAt = now,
                    LastVerifiedAt = record.LastVerifiedAt
                };
                var revision = new KnowledgeV2ManualEditRevisionRow
                {
                    Id = Guid.NewGuid().ToString("N"),
                    KnowledgeId = record.Id,
                    MessageRecordId = "session-human-evidence:" + questionMessageId + ","
                        + string.Join(",", normalizedAnswerMessageIds)
                        + (normalizedAliasEvidenceRefs.Count == 0 ? string.Empty
                            : ";alias-evidence:" + string.Join("|", normalizedAliasEvidenceRefs))
                        + BuildVerifiedEvidenceProvenance(normalizedCommerceScope, normalizedCommerceOrderRef,
                            normalizedCommerceItemId, normalizedImageKnowledgeId, normalizedImageMessageRef, normalizedImageSha),
                    Action = "apply",
                    PreviousJson = JsonConvert.SerializeObject(tombstone),
                    CurrentJson = JsonConvert.SerializeObject(record),
                    CreatedAtTicks = now.Ticks
                };
                var atomRows = BuildAtomicFactRows(record, revision.Id, revision.MessageRecordId);
                var writesWithAtoms = new List<object> { ToRow(record), revision };
                writesWithAtoms.AddRange(atomRows.Cast<object>());
                MarkCorpusMutation(state, record.Id);
                state.Db.SaveRecordsInTransaction(writesWithAtoms);

                var readback = state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == record.Id);
                if (readback == null
                    || !string.Equals(readback.SourceId, sourceId, StringComparison.Ordinal)
                    || !string.Equals(readback.Title, question, StringComparison.Ordinal)
                    || !string.Equals(readback.Answer, answer, StringComparison.Ordinal)
                    || !readback.Enabled
                    || !string.Equals(readback.Status, "active", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Knowledge V2自动新增写入后回读校验失败。");

                var afterRecords = state.Db.ReadTableStrict<KnowledgeV2RecordRow>()
                    .Select(FromRow)
                    .Where(x => x != null)
                    .OrderBy(x => x.Id ?? string.Empty, StringComparer.Ordinal)
                    .ToList();
                updatedCorpusFingerprint = ComputeRepositoryCorpusFingerprint(afterRecords);
                savedKnowledgeId = record.Id;
                }
            }
            KnowledgeEngineV2Service.ApplyRecordUpdate(seller, record);
            string auditError;
            if (!KnowledgeEngineV2GovernanceAuditService.TryAppendAction(
                seller, recoveredExisting ? "session_ai_auto_add_recovered" : "session_ai_auto_add",
                "knowledge", record.Id,
                questionMessageId + "," + string.Join(",", normalizedAnswerMessageIds), record.Title,
                recoveredExisting ? "idempotent_existing_source" : "no_existing_knowledge",
                KnowledgeEngineV2GovernanceAuditService.DescribeRecord(record),
                recoveredExisting
                    ? "此前已提交的AI自动新增记录通过证据幂等键恢复镜像与检索索引；confidence="
                        + confidence.ToString("0.00") + "; source=" + sourceId
                    : "AI根据完整会话中的真实买家问题与非Bot人工客服回复自动整理并直接发布；confidence="
                        + confidence.ToString("0.00") + "; source=" + sourceId
                        + "; verifiedAliases=" + normalizedAliasEvidenceRefs.Count
                        + "; 已保存别名问答证据引用与可回滚修订历史。",
                "success", out auditError))
            {
                var auditFailure = (auditError ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
                if (auditFailure.Length > 240) auditFailure = auditFailure.Substring(0, 240);
                throw new InvalidOperationException(
                    "Knowledge V2自动新增已持久化，但治理审计尚未确认；等待幂等恢复重试：" + auditFailure);
            }
            result = recoveredExisting
                ? "该知识此前已持久化，已幂等恢复Knowledge V2检索索引（知识ID：" + record.Id + "）。"
                : "AI已根据真人问答证据自动新增并发布Knowledge V2，已刷新检索索引（知识ID：" + record.Id + "）。";
            return true;
        }

        // One evidence pair can produce several disjoint production rules.
        // All rows, revisions and atom projections commit together or none do.
        // Per-branch source IDs prevent cross-device evidence dedup from
        // collapsing distinct outcomes. Recovery never reactivates a deleted branch.
        private static bool TryPublishVerifiedConditionalOutcomes(string seller, string shopKey, RepositoryState state,
            string sourceId, string question, string fullAnswer, string knowledgeType, KnowledgeV2Query parsed,
            List<string> productIds, List<string> objectRefs, List<string> aliases, List<string> keywords,
            string questionMessageId, List<string> answerMessageIds, List<string> aliasEvidenceRefs,
            List<Tuple<string,string,string>> outcomes, double confidence, string expectedFingerprint,
            string commerceScopeToken, string commerceOrderEvidenceRef, string commerceItemId,
            string imageKnowledgeId, string imageMessageRef, string imageSha256,
            out string result, out string savedKnowledgeId, out string updatedFingerprint)
        {
            result = ""; savedKnowledgeId = ""; updatedFingerprint = expectedFingerprint;
            var expectedImageIds = string.IsNullOrWhiteSpace(imageKnowledgeId) ? new List<string>() : new List<string> { imageKnowledgeId };
            var expectedImageMessageRefs = string.IsNullOrWhiteSpace(imageMessageRef) ? new List<string>() : new List<string> { imageMessageRef };
            var expectedOrderRefs = string.IsNullOrWhiteSpace(commerceOrderEvidenceRef) ? new List<string>() : new List<string> { commerceOrderEvidenceRef };
            var expectedConditions = string.IsNullOrWhiteSpace(commerceScopeToken) ? new List<string>() : new List<string> { commerceScopeToken };
            var sourceIds = outcomes.Select(x => sourceId + ":branch:" + AtomicHash(x.Item1)).ToList();
            var records = new List<KnowledgeV2Record>();
            lock (state.Sync)
            {
                if (!HasCurrentImageEvidence(state, shopKey, seller, null, expectedImageIds, expectedImageMessageRefs, imageSha256))
                { result = "图片来源已撤回、失效或不再匹配当前图片知识，拒绝发布条件分支。"; return false; }
                var corpus = state.Db.ReadTableStrict<KnowledgeV2RecordRow>().Select(FromRow).Where(x => x != null).ToList();
                updatedFingerprint = ComputeRepositoryCorpusFingerprint(corpus);
                if (updatedFingerprint != expectedFingerprint)
                { result = "语料版本已变化，未新增任何条件分支。"; return false; }
                var prior = corpus.Where(x => (x.SourceId ?? "").StartsWith(sourceId + ":branch:", StringComparison.Ordinal)).ToList();
                if (prior.Count > 0)
                {
                    if (prior.Count != outcomes.Count)
                    { result = "已有部分条件分支或历史变体，禁止重新创建。"; return false; }
                    for (var i = 0; i < outcomes.Count; i++)
                    {
                        var matches = prior.Where(x => x.SourceId == sourceIds[i]).ToList();
                        if (matches.Count != 1 || !KnowledgeV2AuthorityPolicy.IsProductionApproved(matches[0])
                            || !KnowledgeV2AuthorityPolicy.IsAutoPublishedHumanEvidenceSource(matches[0].SourceType)
                            || matches[0].Title != question || matches[0].Answer != outcomes[i].Item1
                            || !(matches[0].RequiredContext ?? new List<string>()).SequenceEqual(
                                new[] { outcomes[i].Item2 }.Concat(expectedConditions).ToList(), StringComparer.Ordinal)
                            || !(matches[0].Conditions ?? new List<string>()).SequenceEqual(expectedConditions, StringComparer.Ordinal)
                            || !KnowledgeEngineV2Semantics.NormalizeProductIds(matches[0].ProductIds).SequenceEqual(productIds, StringComparer.OrdinalIgnoreCase)
                            || !NormalizeExactList(matches[0].EvidenceImageKnowledgeIds, 32).SequenceEqual(expectedImageIds, StringComparer.Ordinal)
                            || !NormalizeExactList(matches[0].EvidenceImageMessageRefs, 32).SequenceEqual(expectedImageMessageRefs, StringComparer.Ordinal)
                            || !NormalizeExactList(matches[0].EvidenceOrderRefs, 32).SequenceEqual(expectedOrderRefs, StringComparer.Ordinal))
                        { result = "历史分支已修订、停用或范围不一致，拒绝重建。"; return false; }
                        records.Add(matches[0]);
                    }
                    foreach (var row in records) EnsureAtomicProjection(state, row, null, null);
                }
                else
                {
                    var variants = new[] { question }.Concat(aliases).Select(KnowledgeEngineV2Semantics.Compact)
                        .Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
                    var candidateScopes = outcomes.Select((outcome, index) => new KnowledgeV2Record
                    {
                        SourceId = sourceIds[index],
                        Title = question,
                        Aliases = aliases.ToList(),
                        Entities = (parsed.Entities ?? new List<string>()).Concat(objectRefs).ToList(),
                        ProductIds = productIds.ToList(),
                        Conditions = expectedConditions.ToList(),
                        RequiredContext = new[] { outcome.Item2 }.Concat(expectedConditions).ToList(),
                        EvidenceImageKnowledgeIds = expectedImageIds.ToList(),
                        EvidenceImageMessageRefs = expectedImageMessageRefs.ToList(),
                        EvidenceOrderRefs = expectedOrderRefs.ToList()
                    }).ToList();
                    if (candidateScopes.Any(scope => HasExplicitlyRemovedKnowledge(state, scope))
                        || corpus.Where(BlocksVerifiedAutoAddRecreation).Any(existing =>
                            candidateScopes.Any(scope => HasOverlappingKnowledgeScope(existing, scope)
                                && (new[] { existing.Title }.Concat(existing.Aliases ?? new List<string>()).Any(title =>
                                        variants.Any(v => KnowledgeEngineV2Semantics.TextSimilarity(v, title) >= 0.92))
                                    || (parsed.Subject ?? "").Length >= 4 && (existing.Subject ?? "").Length >= 4
                                        && parsed.Predicate != "general" && parsed.Predicate == existing.Predicate
                                        && parsed.Intent == existing.Intent
                                        && KnowledgeEngineV2Semantics.TextSimilarity(parsed.Subject, existing.Subject) >= 0.90))))
                    { result = "已存在相关知识或重叠范围的删除历史，禁止自动覆盖。"; return false; }
                    var now = DateTime.Now;
                    var writes = new List<object>();
                    for (var i = 0; i < outcomes.Count; i++)
                    {
                        var outcome = outcomes[i];
                        var row = new KnowledgeV2Record
                        {
                            Id = Guid.NewGuid().ToString("N"), Type = knowledgeType, Title = question,
                            Intent = parsed.Intent, Subject = parsed.Subject, Predicate = parsed.Predicate,
                            Entities = (parsed.Entities ?? new List<string>()).Concat(objectRefs).Concat(keywords)
                                .Distinct(StringComparer.OrdinalIgnoreCase).Take(24).ToList(),
                            Aliases = new[] { question }.Concat(aliases).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToList(),
                            Answer = outcome.Item1, ShortAnswer = outcome.Item1,
                            Conditions = expectedConditions.ToList(), Exclusions = new List<string>(),
                            RequiredContext = new[] { outcome.Item2 }.Concat(expectedConditions).ToList(),
                            ProductIds = productIds.ToList(),
                            EvidenceImageKnowledgeIds = expectedImageIds.ToList(),
                            EvidenceImageMessageRefs = expectedImageMessageRefs.ToList(),
                            EvidenceOrderRefs = expectedOrderRefs.ToList(),
                            RiskLevel = "normal", SourceType = "ai_auto_learned_human_evidence",
                            SourceId = sourceIds[i], Authority = 0.90, Confidence = Math.Max(0.90, Math.Min(0.99, confidence)),
                            Enabled = true, Status = "active", CreatedAt = now, UpdatedAt = now, LastVerifiedAt = now
                        };
                        NormalizeForSave(row);
                        var previous = FromRow(ToRow(row));
                        previous.Enabled = false; previous.Status = "deleted";
                        previous.Answer = previous.ShortAnswer = "";
                        var revision = new KnowledgeV2ManualEditRevisionRow
                        {
                            Id = Guid.NewGuid().ToString("N"), KnowledgeId = row.Id, Action = "apply",
                            MessageRecordId = "session-human-evidence:" + questionMessageId + "," + string.Join(",", answerMessageIds)
                                + ";branch:" + (i + 1) + "/" + outcomes.Count + ";reply-sha256:" + AtomicHash(fullAnswer)
                                + (aliasEvidenceRefs.Count == 0 ? "" : ";alias-evidence:" + string.Join("|", aliasEvidenceRefs))
                                + BuildVerifiedEvidenceProvenance(commerceScopeToken, commerceOrderEvidenceRef,
                                    commerceItemId, imageKnowledgeId, imageMessageRef, imageSha256),
                            PreviousJson = JsonConvert.SerializeObject(previous), CurrentJson = JsonConvert.SerializeObject(row),
                            CreatedAtTicks = now.Ticks
                        };
                        writes.Add(ToRow(row)); writes.Add(revision);
                        writes.AddRange(BuildAtomicFactRows(row, revision.Id, revision.MessageRecordId).Cast<object>());
                        records.Add(row);
                    }
                    // One corpus invalidation fences all old snapshots; one SQLite
                    // transaction publishes every disjoint branch.
                    MarkCorpusMutation(state);
                    state.Db.SaveRecordsInTransaction(writes);
                    var committed = state.Db.ReadTableStrict<KnowledgeV2RecordRow>().Select(FromRow).Where(x => x != null).ToList();
                    if (records.Any(row => !committed.Any(x => x.Id == row.Id && AtomicFactVersion(x) == AtomicFactVersion(row))))
                        throw new InvalidDataException("条件分支事务回读失败。");
                    updatedFingerprint = ComputeRepositoryCorpusFingerprint(committed);
                }
            }
            // Replace from the committed corpus rather than exposing half a
            // bundle to direct replies during multiple incremental updates.
            KnowledgeEngineV2Service.ReplaceSnapshot(seller, LoadAll(seller));
            savedKnowledgeId = records[0].Id;
            foreach (var row in records)
            {
                string auditError;
                if (!KnowledgeEngineV2GovernanceAuditService.TryAppendAction(seller, "session_ai_auto_add",
                    "knowledge", row.Id, questionMessageId + "," + string.Join(",", answerMessageIds), row.Title,
                    "verified_disjoint_branch", KnowledgeEngineV2GovernanceAuditService.DescribeRecord(row),
                    "真人原始回复条件分支；原文哈希=" + AtomicHash(fullAnswer), "success", out auditError))
                    throw new InvalidOperationException("条件分支已提交，治理审计尚未确认；需幂等恢复：" + auditError);
            }
            result = "已发布 " + records.Count + " 条互斥条件事实：" + string.Join(",", records.Select(x => x.Id));
            return true;
        }

        private static bool BlocksVerifiedAutoAddRecreation(KnowledgeV2Record record)
        {
            return record != null
                && (!record.Enabled
                    || string.Equals(record.Status, "disabled", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(record.Status, "deleted", StringComparison.OrdinalIgnoreCase)
                    || !KnowledgeV2AuthorityPolicy.IsCandidate(record));
        }

        private static bool HasExplicitlyRemovedKnowledge(
            RepositoryState state,
            string sourceId,
            IEnumerable<string> questionVariants)
        {
            return HasExplicitlyRemovedKnowledgeCore(state, sourceId, questionVariants, null);
        }

        private static bool HasExplicitlyRemovedKnowledge(
            RepositoryState state, KnowledgeV2Record candidate)
        {
            if (candidate == null) return false;
            var variants = new[] { candidate.Title }
                .Concat(candidate.Aliases ?? new List<string>())
                .Select(KnowledgeEngineV2Semantics.Compact)
                .Where(x => x.Length > 0);
            return HasExplicitlyRemovedKnowledgeCore(state, candidate.SourceId, variants, candidate);
        }

        private static bool HasExplicitlyRemovedKnowledgeCore(
            RepositoryState state, string sourceId, IEnumerable<string> questionVariants,
            KnowledgeV2Record candidateScope)
        {
            if (state == null) return false;
            var variants = new HashSet<string>(
                (questionVariants ?? Enumerable.Empty<string>())
                    .Where(x => !string.IsNullOrWhiteSpace(x)),
                StringComparer.Ordinal);
            // Only the newest state-changing revision per KnowledgeId decides
            // whether an old suppression is still in force. A later explicit
            // re-enable/editor restore supersedes an earlier disable.
            var suppressionRevisions = state.Db.Select(typeof(KnowledgeV2ManualEditRevisionRow),
                "where Action in (?,?,?,?,?,?,?) or (Action = ? and MessageRecordId in (?,?)) or (Action = ? and MessageRecordId like ?) order by CreatedAtTicks desc, Id desc",
                "delete", "disable", "enable", "rollback", "buyer_direct_rollback", "image_knowledge_deleted", "image_knowledge_disabled",
                "apply", "governance-disable", "knowledge-center-editor", "apply", "candidate-promotion:%")
                .OfType<KnowledgeV2ManualEditRevisionRow>();
            var seenKnowledgeIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var revision in suppressionRevisions)
            {
                if (revision == null || string.IsNullOrWhiteSpace(revision.KnowledgeId)
                    || !seenKnowledgeIds.Add(revision.KnowledgeId)) continue;
                var action = (revision.Action ?? string.Empty).Trim();
                var isDelete = string.Equals(action, "delete", StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(action, "buyer_direct_rollback", StringComparison.OrdinalIgnoreCase)
                        && string.IsNullOrWhiteSpace(revision.CurrentJson));
                var snapshotJson = isDelete ? revision.PreviousJson : revision.CurrentJson;
                KnowledgeV2Record stateRecord;
                try
                {
                    stateRecord = JsonConvert.DeserializeObject<KnowledgeV2Record>(snapshotJson ?? string.Empty);
                }
                catch
                {
                    // A corrupt latest state-changing ledger cannot prove that
                    // an explicitly suppressed fact is safe to recreate.
                    return true;
                }
                if (stateRecord == null) return true;
                var suppressed = isDelete || !stateRecord.Enabled
                    || string.Equals(stateRecord.Status, "disabled", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(stateRecord.Status, "deleted", StringComparison.OrdinalIgnoreCase);
                if (!suppressed) continue;
                if (!string.IsNullOrWhiteSpace(sourceId)
                    && string.Equals(stateRecord.SourceId, sourceId, StringComparison.Ordinal))
                    return true;
                var suppressedVariants = new[] { stateRecord.Title }
                    .Concat(stateRecord.Aliases ?? new List<string>())
                    .Select(KnowledgeEngineV2Semantics.Compact)
                    .Where(x => x.Length > 0);
                if (suppressedVariants.Any(variants.Contains)
                    && (candidateScope == null || HasOverlappingKnowledgeScope(stateRecord, candidateScope)))
                    return true;
            }
            return false;
        }

        private sealed class SuppressedKnowledgeIndex
        {
            public readonly HashSet<string> SourceIds = new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<string, List<KnowledgeV2Record>> ByVariant =
                new Dictionary<string, List<KnowledgeV2Record>>(StringComparer.Ordinal);
        }

        private static SuppressedKnowledgeIndex LoadSuppressedKnowledgeRecords(RepositoryState state)
        {
            if (state == null) throw new ArgumentNullException("state");
            var rows = state.Db.Select(typeof(KnowledgeV2ManualEditRevisionRow),
                "where Action in (?,?,?,?,?,?,?) or (Action = ? and MessageRecordId in (?,?)) or (Action = ? and MessageRecordId like ?) order by CreatedAtTicks desc, Id desc",
                "delete", "disable", "enable", "rollback", "buyer_direct_rollback", "image_knowledge_deleted", "image_knowledge_disabled",
                "apply", "governance-disable", "knowledge-center-editor", "apply", "candidate-promotion:%")
                .OfType<KnowledgeV2ManualEditRevisionRow>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var index = new SuppressedKnowledgeIndex();
            foreach (var revision in rows)
            {
                if (revision == null || string.IsNullOrWhiteSpace(revision.KnowledgeId)
                    || !seen.Add(revision.KnowledgeId)) continue;
                var action = (revision.Action ?? string.Empty).Trim();
                var isDelete = string.Equals(action, "delete", StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(action, "buyer_direct_rollback", StringComparison.OrdinalIgnoreCase)
                        && string.IsNullOrWhiteSpace(revision.CurrentJson));
                KnowledgeV2Record snapshot;
                try
                {
                    snapshot = JsonConvert.DeserializeObject<KnowledgeV2Record>(
                        (isDelete ? revision.PreviousJson : revision.CurrentJson) ?? string.Empty);
                }
                catch (JsonException)
                {
                    throw new InvalidDataException("Knowledge V2删除/停用修订损坏，拒绝全量同步覆盖。");
                }
                if (snapshot == null)
                    throw new InvalidDataException("Knowledge V2删除/停用修订缺少快照，拒绝全量同步覆盖。");
                if (!(isDelete || !snapshot.Enabled
                    || string.Equals(snapshot.Status, "disabled", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(snapshot.Status, "deleted", StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (!string.IsNullOrWhiteSpace(snapshot.SourceId))
                    index.SourceIds.Add(snapshot.SourceId);
                foreach (var variant in new[] { snapshot.Title }
                    .Concat(snapshot.Aliases ?? new List<string>())
                    .Select(KnowledgeEngineV2Semantics.Compact)
                    .Where(x => x.Length > 0)
                    .Distinct(StringComparer.Ordinal))
                {
                    List<KnowledgeV2Record> bucket;
                    if (!index.ByVariant.TryGetValue(variant, out bucket))
                        index.ByVariant[variant] = bucket = new List<KnowledgeV2Record>();
                    bucket.Add(snapshot);
                }
            }
            return index;
        }

        private static bool HasOverlappingSuppressedKnowledge(
            SuppressedKnowledgeIndex suppressedRecords, KnowledgeV2Record candidate)
        {
            if (candidate == null || suppressedRecords == null) return false;
            if (!string.IsNullOrWhiteSpace(candidate.SourceId)
                && suppressedRecords.SourceIds.Contains(candidate.SourceId))
                return true;
            var variants = new HashSet<string>(
                new[] { candidate.Title }
                    .Concat(candidate.Aliases ?? new List<string>())
                    .Select(KnowledgeEngineV2Semantics.Compact)
                    .Where(x => x.Length > 0),
                StringComparer.Ordinal);
            var checkedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var variant in variants)
            {
                List<KnowledgeV2Record> bucket;
                if (!suppressedRecords.ByVariant.TryGetValue(variant, out bucket)) continue;
                foreach (var suppressed in bucket)
                {
                    if (suppressed == null || string.IsNullOrWhiteSpace(suppressed.Id)
                        || !checkedIds.Add(suppressed.Id)) continue;
                    if (HasOverlappingKnowledgeScope(suppressed, candidate))
                        return true;
                }
            }
            return false;
        }

        private static bool HasOverlappingKnowledgeScope(KnowledgeV2Record left, KnowledgeV2Record right)
        {
            if (!KnowledgeEngineV2Semantics.ProductScopesOverlap(left, right)) return false;
            var leftImages = NormalizeExactList(left == null ? null : left.EvidenceImageKnowledgeIds, 32);
            var rightImages = NormalizeExactList(right == null ? null : right.EvidenceImageKnowledgeIds, 32);
            if (leftImages.Count > 0 && rightImages.Count > 0
                && !leftImages.Intersect(rightImages, StringComparer.Ordinal).Any())
                return false;
            return !KnowledgeEngineV2Semantics.AreConditionScopesProvablyDisjoint(left, right);
        }

        internal static bool IsSafeHistoryImportForAutoPublish(string question, string answer)
        {
            return IsSafeAutomaticNewKnowledge(question, answer);
        }

        private static bool IsSafeAutomaticNewKnowledge(string question, string answer)
        {
            var value = (question ?? string.Empty) + " " + (answer ?? string.Empty);
            if (KnowledgeEngineV2Semantics.IsHighRisk(value)
                || AutoLearningNonReusableFact.IsMatch(value)
                || AutoLearningPersonalData.IsMatch(value)
                || Regex.IsMatch(value, @"https?://|www\.", RegexOptions.IgnoreCase))
                return false;
            return true;
        }

        private static string BuildHumanEvidenceSourceId(
            string shopKey, string sessionId, string questionMessageId, string answerMessageId)
        {
            var canonical = (shopKey ?? string.Empty) + "\n"
                + (sessionId ?? string.Empty) + "\n"
                + (questionMessageId ?? string.Empty) + "\n"
                + (answerMessageId ?? string.Empty);
            using (var sha = SHA256.Create())
            {
                var hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(canonical)))
                    .Replace("-", string.Empty).ToLowerInvariant();
                return "human-evidence-auto-add:" + hash;
            }
        }

        private static string ComputeRepositoryCorpusFingerprint(IEnumerable<KnowledgeV2Record> records)
        {
            var canonical = JsonConvert.SerializeObject(
                (records ?? Enumerable.Empty<KnowledgeV2Record>())
                    .Where(x => x != null)
                    .OrderBy(x => x.Id ?? string.Empty, StringComparer.Ordinal)
                    .ToList(),
                Formatting.None);
            using (var sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(canonical)))
                    .Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        /// <summary>
        /// A verified V2 source ID is the only authority for editing an answer.
        /// Check the old answer under the same database lock as the write; never
        /// infer a record from semantic similarity or AI-generated titles.
        /// </summary>
        /// <summary>
        /// Approved buyer-message direct answer: creates an exact-question record or
        /// updates one exact record. A trusted supporting KB ID is required, but
        /// never overwritten merely because AI suggested an adjacent question.
        /// The approved record and reversible revision commit in one DB transaction.
        /// </summary>
        public static bool TryApplyBuyerDirect(string seller, string question, string answer,
            string evidenceId, string evidenceAnswer, string actionId,
            out string knowledgeId, out string result)
        {
            knowledgeId = string.Empty;
            result = string.Empty;
            question = (question ?? "").Trim();
            answer = (answer ?? "").Trim();
            if (question.Length < 5 || question.Length > 500 || answer.Length < 2 || answer.Length > 1500
                || KnowledgeEngineV2Semantics.IsHighRisk(question)
                || KnowledgeEngineV2Semantics.IsHighRisk(answer))
            {
                result = "直答长度不合法或涉及高风险，请进入知识中心人工审核。"; return false;
            }
            var parsed = KnowledgeEngineV2Semantics.Parse(question, null);
            if (parsed.ContextDependent || string.IsNullOrWhiteSpace(parsed.Subject))
            {
                result = "缺少独立业务主体，不能创建无条件直答。"; return false;
            }
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            KnowledgeV2Record applied = null;
            lock (state.Sync)
            {
                var records = state.Db.ReadTableStrict<KnowledgeV2RecordRow>()
                    .Select(FromRow).Where(x => x != null).ToList();
                var evidence = records.FirstOrDefault(x => x.Id == evidenceId);
                if (evidence == null || !evidence.Enabled || evidence.Status != "active"
                    || evidence.Answer != evidenceAnswer || string.IsNullOrWhiteSpace(evidence.Answer)
                    || string.Equals(evidence.RiskLevel, "high", StringComparison.OrdinalIgnoreCase)
                    || (evidence.Conditions != null && evidence.Conditions.Count > 0)
                    || (evidence.RequiredContext != null && evidence.RequiredContext.Count > 0)
                    || (evidence.ProductIds != null && evidence.ProductIds.Count > 0)
                    || !HasCurrentImageEvidence(state, shop.ShopKey, seller, evidence.Id,
                        evidence.EvidenceImageKnowledgeIds, evidence.EvidenceImageMessageRefs))
                {
                    result = "知识依据已经失效、图片证据已撤回或发生变化，请重新分析。"; return false;
                }
                var exact = records.Where(x => x.Enabled && x.Status == "active"
                    && KnowledgeEngineV2Semantics.Compact(x.Title)
                        == KnowledgeEngineV2Semantics.Compact(question)).ToList();
                if (exact.Count > 1)
                {
                    result = "知识库存在多个同题答案，请先消除冲突。"; return false;
                }
                var previous = exact.Count == 1 ? exact[0] : null;
                if (previous != null && !HasCurrentImageEvidence(state, shop.ShopKey, seller, previous.Id,
                    previous.EvidenceImageKnowledgeIds, previous.EvidenceImageMessageRefs))
                {
                    result = "目标知识引用的图片证据已失效，拒绝通过直答流程重新激活。"; return false;
                }
                if (previous != null && (string.Equals(previous.RiskLevel, "high", StringComparison.OrdinalIgnoreCase)
                    || (previous.Conditions != null && previous.Conditions.Count > 0)
                    || (previous.RequiredContext != null && previous.RequiredContext.Count > 0)
                    || (previous.ProductIds != null && previous.ProductIds.Count > 0)))
                {
                    result = "原知识受场景条件约束，禁止改成无条件直答。"; return false;
                }
                if (previous != null && string.Equals(previous.Answer, answer, StringComparison.Ordinal))
                {
                    result = "直答内容已经相同，无需修改。"; knowledgeId = previous.Id; return false;
                }
                applied = previous == null ? new KnowledgeV2Record
                {
                    Id = Guid.NewGuid().ToString("N"), CreatedAt = DateTime.Now, Type = "business_fact",
                    Title = question, SourceId = actionId
                } : JsonConvert.DeserializeObject<KnowledgeV2Record>(JsonConvert.SerializeObject(previous));
                applied.Title = question;
                applied.Answer = answer;
                applied.ShortAnswer = answer;
                applied.SourceType = "manual_reviewed_direct";
                applied.Status = "active";
                applied.Enabled = true;
                applied.RiskLevel = "normal";
                applied.Authority = 0.99;
                applied.Confidence = 0.99;
                applied.Intent = parsed.Intent;
                applied.Subject = parsed.Subject;
                applied.Predicate = parsed.Predicate;
                applied.Entities = parsed.Entities == null ? new List<string>() : parsed.Entities.ToList();
                applied.Aliases = AddPreferredAlias(applied.Aliases, question, 48);
                applied.LastVerifiedAt = DateTime.Now;
                NormalizeForSave(applied);
                var revision = new KnowledgeV2ManualEditRevisionRow
                {
                    Id = Guid.NewGuid().ToString("N"), KnowledgeId = applied.Id,
                    MessageRecordId = (actionId ?? "").Trim(), Action = "buyer_direct_apply",
                    PreviousJson = previous == null ? "" : JsonConvert.SerializeObject(previous),
                    CurrentJson = JsonConvert.SerializeObject(applied),
                    CreatedAtTicks = DateTime.Now.Ticks
                };
                var writes = new List<object> { ToRow(applied), revision };
                AppendAtomicProjectionWrites(writes, applied, revision);
                MarkCorpusMutation(state, applied.Id);
                state.Db.SaveRecordsInTransaction(writes);
            }
            KnowledgeEngineV2Service.ApplyRecordUpdate(seller, applied);
            knowledgeId = applied.Id;
            string audit;
            KnowledgeEngineV2GovernanceAuditService.TryAppendAction(seller, "buyer_direct_apply",
                "knowledge", applied.Id, actionId, question, "verified_knowledge=" + evidenceId,
                KnowledgeEngineV2GovernanceAuditService.DescribeRecord(applied),
                "仅人工确认后应用；旧版本已保存用于回滚。", "success", out audit);
            result = "直答已通过人工确认并更新正式知识库。";
            return true;
        }

        public static bool TryRollbackBuyerDirect(string seller, string knowledgeId,
            string actionId, out string result)
        {
            result = string.Empty;
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            KnowledgeV2Record restore = null, current = null;
            bool delete = false;
            lock (state.Sync)
            {
                var revisions = state.Db.ReadTableStrict<KnowledgeV2ManualEditRevisionRow>()
                    .Where(x => x.KnowledgeId == knowledgeId)
                    .OrderByDescending(x => x.CreatedAtTicks)
                    .ThenByDescending(x => x.Id, StringComparer.Ordinal).ToList();
                var latest = revisions.FirstOrDefault();
                if (latest == null || latest.Action != "buyer_direct_apply"
                    || latest.MessageRecordId != actionId)
                {
                    result = "存在新版本或当前不是可回滚的直答修订。"; return false;
                }
                var row = state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == knowledgeId);
                if (row == null) { result = "知识已删除，拒绝回滚。"; return false; }
                current = FromRow(row);
                var applied = JsonConvert.DeserializeObject<KnowledgeV2Record>(latest.CurrentJson ?? "");
                // Timestamp plus answer is not a compare-and-swap token: two
                // writes can share one clock tick while changing scope or evidence.
                // Compare the complete persisted record before restoring its snapshot.
                if (applied == null
                    || EditorRecordFingerprint(current) != EditorRecordFingerprint(applied))
                {
                    result = "直答已被其他操作修改，拒绝覆盖。"; return false;
                }
                delete = string.IsNullOrWhiteSpace(latest.PreviousJson);
                if (!delete)
                {
                    restore = JsonConvert.DeserializeObject<KnowledgeV2Record>(latest.PreviousJson);
                    if (restore == null) { result = "原版本快照无效。"; return false; }
                    if (restore.Enabled && !HasCurrentImageEvidence(state, shop.ShopKey, seller, restore.Id,
                        restore.EvidenceImageKnowledgeIds, restore.EvidenceImageMessageRefs))
                    {
                        result = "原知识引用的图片证据已撤回或失效，拒绝通过回滚重新激活。"; return false;
                    }
                    NormalizeForSave(restore);
                }
                var rollback = new KnowledgeV2ManualEditRevisionRow
                {
                    Id = Guid.NewGuid().ToString("N"), KnowledgeId = knowledgeId,
                    MessageRecordId = actionId, Action = "buyer_direct_rollback",
                    PreviousJson = JsonConvert.SerializeObject(current),
                    CurrentJson = delete ? "" : JsonConvert.SerializeObject(restore),
                    CreatedAtTicks = DateTime.Now.Ticks
                };
                if (delete)
                {
                    var tombstone = JsonConvert.DeserializeObject<KnowledgeV2Record>(
                        JsonConvert.SerializeObject(current));
                    tombstone.Enabled = false;
                    tombstone.Status = "deleted";
                    tombstone.UpdatedAt = DateTime.Now;
                    // Keep a syncable, disabled tombstone instead of physically
                    // removing the row. Other devices can now observe the rollback.
                    MarkCorpusMutation(state, tombstone.Id);
                    state.Db.SaveRecordsInTransaction(new List<object> { ToRow(tombstone), rollback });
                }
                else
                {
                    var writes = new List<object> { ToRow(restore), rollback };
                    AppendAtomicProjectionWrites(writes, restore, rollback);
                    MarkCorpusMutation(state, restore.Id);
                    state.Db.SaveRecordsInTransaction(writes);
                }
            }
            if (delete)
            {
                KnowledgeEngineV2Service.ApplyRecordDelete(seller, knowledgeId);
            }
            else
            {
                KnowledgeEngineV2Service.ApplyRecordUpdate(seller, restore);
            }
            string audit;
            KnowledgeEngineV2GovernanceAuditService.TryAppendAction(seller, "buyer_direct_rollback",
                "knowledge", knowledgeId, actionId, current.Title,
                KnowledgeEngineV2GovernanceAuditService.DescribeRecord(current),
                delete ? "new_direct_answer_deleted" : KnowledgeEngineV2GovernanceAuditService.DescribeRecord(restore),
                "人工确认回滚，先检查修订版本一致性。", "success", out audit);
            result = "已回滚直答并刷新知识库索引。";
            return true;
        }

        public static bool TryCorrectBotAnswer(string seller, string knowledgeId,
            string observedAnswer, string correctedAnswer, string messageRecordId,
            string buyerQuestion, out string result)
        {
            result = string.Empty;
            knowledgeId = (knowledgeId ?? string.Empty).Trim();
            correctedAnswer = (correctedAnswer ?? string.Empty).Trim();
            observedAnswer = (observedAnswer ?? string.Empty).Trim();
            if (knowledgeId.Length == 0 || correctedAnswer.Length == 0 || observedAnswer.Length == 0)
            {
                result = "知识ID、原始答案或修改答案为空，未修改知识。";
                return false;
            }
            correctedAnswer = BotMessageSuffixService.StripConfiguredSuffixAndTransportMarker(
                correctedAnswer, BotMessageSuffixService.GetSuffix(seller));
            if (correctedAnswer.Length == 0)
            {
                result = "修改答案为空，未修改知识。";
                return false;
            }
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            KnowledgeV2Record corrected = null;
            KnowledgeV2Record before = null;
            lock (state.Sync)
            {
                var id = knowledgeId;
                var row = state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == id);
                if (row == null)
                {
                    result = "原始Knowledge V2记录已不存在，拒绝按相似文本修改其他知识。";
                    return false;
                }
                before = FromRow(row);
                if (!before.Enabled || string.Equals(before.Status, "disabled", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(before.Status, "candidate", StringComparison.OrdinalIgnoreCase))
                {
                    result = "原始知识不是已启用的生产知识，请在知识中心手工审核。";
                    return false;
                }
                if (!HasCurrentImageEvidence(state, shop.ShopKey, seller, before.Id,
                    before.EvidenceImageKnowledgeIds, before.EvidenceImageMessageRefs))
                {
                    result = "原始知识引用的图片证据已撤回或失效，请先在知识中心核查来源。";
                    return false;
                }
                if (!string.Equals((before.Answer ?? string.Empty).Trim(), observedAnswer, StringComparison.Ordinal))
                {
                    result = "知识答案已被其他操作修改，或消息与来源记录不匹配；未覆盖现有内容。请在知识中心刷新后编辑。";
                    return false;
                }
                if (string.Equals(before.Answer.Trim(), correctedAnswer, StringComparison.Ordinal))
                {
                    result = "新答案与原知识相同，无需再次修改。";
                    return true;
                }
                if (string.Equals(before.RiskLevel, "high", StringComparison.OrdinalIgnoreCase)
                    || KnowledgeEngineV2Semantics.IsHighRisk(correctedAnswer))
                {
                    result = "原知识或修改内容涉及高风险操作，请前往知识中心按审核流程修改。";
                    return false;
                }
                corrected = JsonConvert.DeserializeObject<KnowledgeV2Record>(
                    JsonConvert.SerializeObject(before));
                corrected.Answer = correctedAnswer;
                if (string.IsNullOrWhiteSpace(corrected.ShortAnswer)
                    || string.Equals(corrected.ShortAnswer.Trim(), before.Answer.Trim(), StringComparison.Ordinal))
                    corrected.ShortAnswer = correctedAnswer;

                // Preserve the actual buyer wording that caused this source-stamped
                // answer. The record ID proves which V2 row generated the reply; only
                // standalone, same-scope wording may be added as an alias.
                var buyerQuestionAlias = (buyerQuestion ?? string.Empty).Trim();
                if (buyerQuestionAlias.Length >= 5 && buyerQuestionAlias.Length <= 500
                    && !KnowledgeEngineV2Semantics.IsHighRisk(buyerQuestionAlias))
                {
                    var aliasQuery = KnowledgeEngineV2Semantics.Parse(buyerQuestionAlias, null);
                    // The exact V2 record ID is the provenance of this answer. Once an
                    // operator corrects that answer, retain the actual standalone buyer
                    // wording as an exact alias even when legacy structured metadata is
                    // missing or its parser labels differ from the canonical title.
                    if (!aliasQuery.ContextDependent && !string.IsNullOrWhiteSpace(aliasQuery.Subject))
                        corrected.Aliases = AddPreferredAlias(corrected.Aliases, buyerQuestionAlias, 40);
                }

                corrected.SourceType = "manual_reviewed_direct";
                corrected.Authority = Math.Max(corrected.Authority, 0.98);
                corrected.Confidence = Math.Max(corrected.Confidence, 0.99);
                corrected.CorrectionCount++;
                corrected.LastVerifiedAt = DateTime.Now;
                NormalizeForSave(corrected);
                var revision = new KnowledgeV2ManualEditRevisionRow
                {
                    Id = Guid.NewGuid().ToString("N"),
                    KnowledgeId = knowledgeId,
                    MessageRecordId = (messageRecordId ?? string.Empty).Trim(),
                    Action = "apply",
                    PreviousJson = JsonConvert.SerializeObject(before),
                    CurrentJson = JsonConvert.SerializeObject(corrected),
                    CreatedAtTicks = DateTime.Now.Ticks
                };
                var writes = new List<object> { ToRow(corrected), revision };
                AppendAtomicProjectionWrites(writes, corrected, revision);
                MarkCorpusMutation(state, corrected.Id);
                state.Db.SaveRecordsInTransaction(writes);
            }
            KnowledgeEngineV2Service.ApplyRecordUpdate(seller, corrected);
            string auditError;
            KnowledgeEngineV2GovernanceAuditService.TryAppendAction(
                seller, "manual_bot_answer_correction", "knowledge", knowledgeId,
                (messageRecordId ?? string.Empty).Trim(), corrected.Title,
                KnowledgeEngineV2GovernanceAuditService.DescribeRecord(before),
                KnowledgeEngineV2GovernanceAuditService.DescribeRecord(corrected),
                "人工确认的Bot答案按实际Knowledge V2记录ID精确更新；原快照已保存，可回滚。",
                "success", out auditError);
            result = "已精确更新Knowledge V2知识并刷新检索索引；历史答案已留存，可从知识中心回滚。";
            return true;
        }

        /// <summary>
        /// Applies a high-confidence correction derived from verified human messages in
        /// a complete, revision-stable conversation/corpus scan. The exact V2 record ID
        /// and observed old answer are optimistic concurrency guards; the write and
        /// reversible revision are committed together.
        /// </summary>
        public static bool TryApplyVerifiedSessionCorrection(
            string seller,
            string expectedShopKey,
            string knowledgeId,
            string expectedQuestion,
            string observedAnswer,
            string correctedAnswer,
            IEnumerable<string> evidenceMessageIds,
            double confidence,
            string expectedCorpusFingerprint,
            string commerceScopeToken,
            string commerceOrderEvidenceRef,
            string commerceItemId,
            string imageKnowledgeId,
            string imageMessageRef,
            string imageSha256,
            out string updatedCorpusFingerprint,
            out string result)
        {
            result = string.Empty;
            updatedCorpusFingerprint = expectedCorpusFingerprint ?? string.Empty;
            string normalizedCommerceScope, normalizedCommerceOrderRef, normalizedCommerceItemId;
            string normalizedImageKnowledgeId, normalizedImageMessageRef, normalizedImageSha;
            string evidenceError;
            if (!TryNormalizeVerifiedEvidence(commerceScopeToken, commerceOrderEvidenceRef, commerceItemId,
                imageKnowledgeId, imageMessageRef, imageSha256,
                out normalizedCommerceScope, out normalizedCommerceOrderRef, out normalizedCommerceItemId,
                out normalizedImageKnowledgeId, out normalizedImageMessageRef, out normalizedImageSha, out evidenceError))
            {
                result = evidenceError;
                return false;
            }
            expectedShopKey = (expectedShopKey ?? string.Empty).Trim();
            knowledgeId = (knowledgeId ?? string.Empty).Trim();
            expectedQuestion = (expectedQuestion ?? string.Empty).Trim();
            observedAnswer = (observedAnswer ?? string.Empty).Trim();
            correctedAnswer = (correctedAnswer ?? string.Empty).Trim();
            var evidenceIds = (evidenceMessageIds ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (knowledgeId.Length == 0 || expectedQuestion.Length < 5 || observedAnswer.Length == 0
                || correctedAnswer.Length < 2 || correctedAnswer.Length > 1200
                || evidenceIds.Count == 0 || evidenceIds.Count > 12
                || double.IsNaN(confidence) || double.IsInfinity(confidence)
                || confidence < 0.95 || confidence > 1.0)
            {
                result = "真人证据、知识ID、答案或置信度未达到自动修订门槛。";
                return false;
            }
            if (KnowledgeEngineV2Semantics.IsHighRisk(correctedAnswer))
            {
                result = "修订答案涉及高风险内容，保留候选并转人工审核。";
                return false;
            }

            var shop = ResolveShopRequired(seller);
            if (expectedShopKey.Length == 0 || !string.Equals(shop.ShopKey, expectedShopKey, StringComparison.Ordinal))
            {
                result = "当前ShopKey与会话真人证据所属店铺不一致，拒绝自动修订。";
                return false;
            }
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            KnowledgeV2Record corrected = null;
            KnowledgeV2Record before = null;
            KnowledgeV2Record preserved = null;
            lock (state.Sync)
            {
                var current = state.Db.ReadTableStrict<KnowledgeV2RecordRow>().Select(FromRow).Where(x => x != null).ToList();
                updatedCorpusFingerprint = ComputeRepositoryCorpusFingerprint(current);
                if (string.IsNullOrWhiteSpace(expectedCorpusFingerprint)
                    || !string.Equals(updatedCorpusFingerprint, expectedCorpusFingerprint, StringComparison.Ordinal))
                {
                    result = "自动修订期间全库版本变化，拒绝覆盖。";
                    return false;
                }
                var row = state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == knowledgeId);
                if (row == null)
                {
                    result = "目标Knowledge V2记录不存在，未应用自动修订。";
                    return false;
                }

                before = FromRow(row);
                if (!string.Equals((before.Title ?? string.Empty).Trim(), expectedQuestion, StringComparison.Ordinal))
                {
                    result = "目标知识标题已变化，自动修订候选已失效，未覆盖其他问题。";
                    return false;
                }
                if (!before.Enabled
                    || string.Equals(before.Status, "disabled", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(before.Status, "candidate", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(before.Status, "deleted", StringComparison.OrdinalIgnoreCase))
                {
                    result = "目标知识不是启用的生产记录，未应用自动修订。";
                    return false;
                }
                if (!HasCurrentImageEvidence(state, shop.ShopKey, seller, before.Id,
                    before.EvidenceImageKnowledgeIds, before.EvidenceImageMessageRefs)
                    || (normalizedImageKnowledgeId.Length > 0
                        && !VisualKnowledgeLearningService.IsCurrentMatchedImageEvidence(
                            shop.ShopKey, seller, normalizedImageKnowledgeId,
                            normalizedImageMessageRef, normalizedImageSha)))
                {
                    result = "当前或新增图片来源已撤回、失效或哈希不匹配，拒绝自动修订。";
                    return false;
                }

                var sourceType = (before.SourceType ?? string.Empty).Trim();
                if (KnowledgeV2AuthorityPolicy.IsExplicitHumanConfirmationSource(sourceType)
                    || sourceType.IndexOf("人工", StringComparison.OrdinalIgnoreCase) >= 0
                    || sourceType.IndexOf("manual", StringComparison.OrdinalIgnoreCase) >= 0
                    || sourceType.IndexOf("手工", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    result = "目标知识属于人工维护来源，自动学习不得覆盖人工维护内容。";
                    return false;
                }
                if (string.Equals(before.RiskLevel, "high", StringComparison.OrdinalIgnoreCase)
                    || KnowledgeEngineV2Semantics.IsHighRisk((before.Title ?? string.Empty) + " " + correctedAnswer))
                {
                    result = "目标知识或修订答案涉及高风险内容，保留候选并转人工审核。";
                    return false;
                }
                if (!string.Equals((before.Answer ?? string.Empty).Trim(), observedAnswer, StringComparison.Ordinal))
                {
                    result = "知识原答案已变化，自动修订候选已失效，未覆盖新内容。";
                    return false;
                }
                var beforeProductIds = KnowledgeEngineV2Semantics.NormalizeProductIds(before.ProductIds);
                if (normalizedCommerceItemId.Length > 0 && (beforeProductIds.Count > 1
                    || (beforeProductIds.Count > 0
                        && !beforeProductIds.Contains(normalizedCommerceItemId, StringComparer.OrdinalIgnoreCase))))
                {
                    result = "当前知识商品范围与结构化订单商品不一致，拒绝自动修订。";
                    return false;
                }
                var beforeScopeApplied = normalizedCommerceScope.Length == 0
                    || (before.Conditions ?? new List<string>()).Contains(normalizedCommerceScope, StringComparer.Ordinal)
                        && (before.RequiredContext ?? new List<string>()).Contains(normalizedCommerceScope, StringComparer.Ordinal);
                var beforeImageIds = NormalizeExactList(before.EvidenceImageKnowledgeIds, 32);
                var productScopeChanges = normalizedCommerceItemId.Length > 0 && beforeProductIds.Count == 0;
                var scopeChanges = (normalizedCommerceScope.Length > 0 && !beforeScopeApplied) || productScopeChanges;
                var preservationScope = normalizedCommerceScope.Length > 0
                    ? normalizedCommerceScope : (productScopeChanges ? "product:" + normalizedCommerceItemId : string.Empty);
                if (normalizedImageKnowledgeId.Length > 0 && beforeImageIds.Count > 0
                    && !beforeImageIds.Contains(normalizedImageKnowledgeId, StringComparer.Ordinal)
                    && !scopeChanges)
                {
                    result = "当前知识已绑定其他图片知识，自动修订不能混合不同图片证据。";
                    return false;
                }
                var sameAnswer = string.Equals(before.Answer.Trim(), correctedAnswer, StringComparison.Ordinal);
                var imageAlreadyLinked = normalizedImageKnowledgeId.Length == 0
                    || beforeImageIds.Contains(normalizedImageKnowledgeId, StringComparer.Ordinal);
                var imageMessageAlreadyLinked = normalizedImageMessageRef.Length == 0
                    || NormalizeExactList(before.EvidenceImageMessageRefs, 32).Contains(normalizedImageMessageRef, StringComparer.Ordinal);
                var itemAlreadyLinked = normalizedCommerceItemId.Length == 0
                    || beforeProductIds.Contains(normalizedCommerceItemId, StringComparer.OrdinalIgnoreCase);
                var orderAlreadyLinked = normalizedCommerceOrderRef.Length == 0
                    || NormalizeExactList(before.EvidenceOrderRefs, 32).Contains(normalizedCommerceOrderRef, StringComparer.Ordinal);
                if (sameAnswer && beforeScopeApplied && imageAlreadyLinked && imageMessageAlreadyLinked && itemAlreadyLinked && orderAlreadyLinked)
                {
                    result = "人工纠正后的答案及证据范围与现有知识一致，无需更新。";
                    return true;
                }

                corrected = JsonConvert.DeserializeObject<KnowledgeV2Record>(
                    JsonConvert.SerializeObject(before));
                if (normalizedCommerceItemId.Length > 0 && beforeProductIds.Count == 0)
                    corrected.ProductIds = new List<string> { normalizedCommerceItemId };
                if (normalizedCommerceItemId.Length > 0
                    && (before.Exclusions ?? new List<string>()).Any(x =>
                        string.Equals((x ?? string.Empty).Trim(), "product:" + normalizedCommerceItemId,
                            StringComparison.OrdinalIgnoreCase)))
                {
                    result = "当前知识已明确排除该商品，真人纠正不能自动覆盖人工排除范围。";
                    return false;
                }
                if (scopeChanges)
                {
                    preserved = JsonConvert.DeserializeObject<KnowledgeV2Record>(
                        JsonConvert.SerializeObject(before));
                    preserved.Id = Guid.NewGuid().ToString("N");
                    preserved.SourceType = "commerce_scenario_preserved";
                    preserved.SourceId = "commerce-preserved:" + AtomicHash(string.Join(",", evidenceIds) + "|" + preservationScope);
                    preserved.Exclusions = NormalizeList(
                        (preserved.Exclusions ?? new List<string>()).Concat(new[] { preservationScope }), 40);
                    preserved.CreatedAt = DateTime.Now;
                    preserved.UpdatedAt = DateTime.Now;
                    preserved.LastVerifiedAt = DateTime.Now;
                    preserved.UseCount = 0;
                    preserved.AcceptedCount = 0;
                    preserved.CorrectionCount = 0;
                    preserved.WithdrawCount = 0;
                    preserved.Authority = Math.Min(0.86, Math.Max(0.70, before.Authority));
                    preserved.Confidence = Math.Min(0.86, Math.Max(0.70, before.Confidence));
                }
                if (normalizedCommerceScope.Length > 0)
                {
                    corrected.Conditions = NormalizeList(
                        new[] { normalizedCommerceScope }.Concat((corrected.Conditions ?? new List<string>())
                            .Where(x => !KnowledgeEngineV2Semantics.IsCommerceScope(x))), 40);
                    corrected.RequiredContext = NormalizeList(
                        new[] { normalizedCommerceScope }.Concat((corrected.RequiredContext ?? new List<string>())
                            .Where(x => !KnowledgeEngineV2Semantics.IsCommerceScope(x))), 40);
                    corrected.Exclusions = (corrected.Exclusions ?? new List<string>())
                        .Where(x => !string.Equals(x, normalizedCommerceScope, StringComparison.OrdinalIgnoreCase)).ToList();
                }
                if (normalizedImageKnowledgeId.Length > 0)
                {
                    corrected.EvidenceImageKnowledgeIds = scopeChanges
                        ? new List<string> { normalizedImageKnowledgeId }
                        : NormalizeExactList((corrected.EvidenceImageKnowledgeIds ?? new List<string>())
                            .Concat(new[] { normalizedImageKnowledgeId }), 32);
                    corrected.EvidenceImageMessageRefs = scopeChanges
                        ? new List<string> { normalizedImageMessageRef }
                        : NormalizeExactList((corrected.EvidenceImageMessageRefs ?? new List<string>())
                            .Concat(new[] { normalizedImageMessageRef }), 32);
                }
                if (normalizedCommerceOrderRef.Length > 0)
                    corrected.EvidenceOrderRefs = NormalizeExactList((corrected.EvidenceOrderRefs ?? new List<string>())
                        .Concat(new[] { normalizedCommerceOrderRef }), 32);
                corrected.Answer = correctedAnswer;
                if (string.IsNullOrWhiteSpace(corrected.ShortAnswer)
                    || string.Equals(corrected.ShortAnswer.Trim(), before.Answer.Trim(), StringComparison.Ordinal))
                    corrected.ShortAnswer = correctedAnswer;
                corrected.SourceType = "human_evidence_auto_reviewed";
                corrected.Status = "active";
                if (string.Equals(corrected.Type, "learning_candidate", StringComparison.OrdinalIgnoreCase))
                    corrected.Type = "business_fact";
                corrected.Authority = Math.Max(corrected.Authority, 0.97);
                corrected.Confidence = Math.Max(corrected.Confidence, Math.Min(0.99, confidence));
                corrected.CorrectionCount++;
                corrected.LastVerifiedAt = DateTime.Now;
                NormalizeForSave(corrected);

                var revision = new KnowledgeV2ManualEditRevisionRow
                {
                    Id = Guid.NewGuid().ToString("N"),
                    KnowledgeId = knowledgeId,
                    MessageRecordId = "session-human-evidence:" + string.Join(",", evidenceIds)
                        + BuildVerifiedEvidenceProvenance(normalizedCommerceScope, normalizedCommerceOrderRef,
                            normalizedCommerceItemId, normalizedImageKnowledgeId, normalizedImageMessageRef, normalizedImageSha),
                    Action = "apply",
                    PreviousJson = JsonConvert.SerializeObject(before),
                    CurrentJson = JsonConvert.SerializeObject(corrected),
                    CreatedAtTicks = DateTime.Now.Ticks
                };
                var writes = new List<object>();
                if (preserved != null)
                {
                    var preservedRevision = new KnowledgeV2ManualEditRevisionRow
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        KnowledgeId = preserved.Id,
                        MessageRecordId = "commerce-scenario-preserve:" + AtomicHash(string.Join(",", evidenceIds) + "|" + preservationScope),
                        Action = "apply",
                        PreviousJson = string.Empty,
                        CurrentJson = JsonConvert.SerializeObject(preserved),
                        CreatedAtTicks = DateTime.Now.Ticks
                    };
                    writes.Add(ToRow(preserved));
                    writes.Add(preservedRevision);
                    AppendAtomicProjectionWrites(writes, preserved, preservedRevision);
                }
                writes.Add(ToRow(corrected));
                writes.Add(revision);
                AppendAtomicProjectionWrites(writes, corrected, revision);
                MarkCorpusMutation(state, corrected.Id);
                state.Db.SaveRecordsInTransaction(writes);
                updatedCorpusFingerprint = ComputeRepositoryCorpusFingerprint(
                    state.Db.ReadTableStrict<KnowledgeV2RecordRow>().Select(FromRow).Where(x => x != null));
            }
            if (preserved != null) KnowledgeEngineV2Service.ApplyRecordUpdate(seller, preserved);
            KnowledgeEngineV2Service.ApplyRecordUpdate(seller, corrected);
            string auditError;
            KnowledgeEngineV2GovernanceAuditService.TryAppendAction(
                seller, "session_human_evidence_auto_apply", "knowledge", knowledgeId,
                string.Join(",", evidenceIds), corrected.Title,
                KnowledgeEngineV2GovernanceAuditService.DescribeRecord(before),
                KnowledgeEngineV2GovernanceAuditService.DescribeRecord(corrected),
                "仅基于完整且版本稳定的语料扫描中可追溯的真人纠正消息自动修订；confidence="
                    + confidence.ToString("0.00") + "; evidence_count=" + evidenceIds.Count
                    + "; 原答案已保存，可回滚。"
                    + (preserved == null ? string.Empty : "; prior scenario preserved=" + preserved.Id),
                "success", out auditError);
            result = "已根据完整聊天中的真人纠正自动更新Knowledge V2，并保存可回滚历史。";
            return true;
        }

        private static string RevisionSyncCheckpointKey(string scope)
        {
            using (var sha = SHA256.Create())
                return "revision_sync:" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(scope)))
                    .Replace("-", string.Empty).ToLowerInvariant();
        }

        internal static JObject BuildRevisionSyncRequest(string seller, string scope)
        {
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            lock (state.Sync)
                return BuildRevisionSyncRequestCore(state.Db, scope);
        }

        private static JObject BuildRevisionSyncRequestCore(SQLiteHelper db, string scope)
        {
                var key = RevisionSyncCheckpointKey(scope);
                var meta = db.ReadOneRecordStrict<KnowledgeV2MetaRow>(x => x.Key == key);
                var checkpoint = meta == null ? new JObject() : JObject.Parse(meta.Value);
                var epoch = (string)checkpoint["epoch"] ?? string.Empty;
                // Acknowledge immutable IDs durably rather than repeatedly walking the
                // whole history. Random GUID ordering cannot hide a newly inserted row.
                var ackPrefix = key + ":ack:";
                var rows = db.Select(typeof(KnowledgeV2ManualEditRevisionRow),
                    "where not exists (select 1 from KnowledgeV2MetaRow m where m.Key = ? || KnowledgeV2ManualEditRevisionRow.Id and m.Value = ?) order by Id limit 20",
                    ackPrefix, epoch).OfType<KnowledgeV2ManualEditRevisionRow>().ToList();
                var historyCount = 0;
                var historyDigest = rows.Count == 0 ? RevisionHistoryDigestCore(db, out historyCount) : string.Empty;
                return new JObject
                {
                    ["epoch"] = (string)checkpoint["epoch"] ?? string.Empty,
                    ["cursor"] = Math.Max(0L, checkpoint.Value<long?>("cursor") ?? 0L),
                    ["local_revision_count"] = rows.Count != 0 ? JValue.CreateNull() : new JValue(historyCount),
                    ["local_revision_digest"] = historyDigest,
                    ["rows"] = JArray.FromObject(rows)
                };
        }

        // The wire digest is unchanged. Walk the primary-key index in bounded
        // pages and hash one canonical row at a time; do not concatenate or
        // retain an entire shop's revision history on every idle sync.
        private static string RevisionHistoryDigestCore(SQLiteHelper db, out int count)
        {
            Func<string, string> encode = value => Convert.ToBase64String(Encoding.UTF8.GetBytes(value ?? string.Empty));
            count = 0;
            using (var sha = SHA256.Create())
            using (var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write))
            {
                var cursor = "";
                while (true)
                {
                    var page = db.Select(typeof(KnowledgeV2ManualEditRevisionRow),
                        "where Id > ? order by Id limit 128", cursor).OfType<KnowledgeV2ManualEditRevisionRow>().ToList();
                    foreach (var row in page)
                    {
                        var canonical = (count == 0 ? "" : "\n") + string.Join("\n", row.Id,
                            encode(row.KnowledgeId), encode(row.MessageRecordId), encode(row.Action),
                            encode(row.PreviousJson), encode(row.CurrentJson),
                            row.CreatedAtTicks.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        var bytes = Encoding.UTF8.GetBytes(canonical);
                        stream.Write(bytes, 0, bytes.Length);
                        count++;
                    }
                    if (page.Count < 128) break;
                    cursor = page.Last().Id;
                }
                stream.FlushFinalBlock();
                return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        internal static bool ApplyRevisionSyncResponse(string seller, string scope, JObject request, JObject response)
        {
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            lock (state.Sync)
                return ApplyRevisionSyncResponseCore(state.Db, scope, request, response);
        }

        private static bool ApplyRevisionSyncResponseCore(SQLiteHelper db, string scope, JObject request, JObject response)
        {
            var epoch = (string)response["epoch"];
            var cursor = response.Value<long?>("cursor");
            var incoming = response["rows"] as JArray;
            var ack = response["ack_ids"] as JArray;
            var uploaded = request["rows"] as JArray;
            var sourceDevices = response["source_devices"] as JObject;
            var firstReportedBy = response["first_reported_by"] as JObject;
            var resetRequired = response.Value<bool?>("reset_required") == true;
            if (string.IsNullOrWhiteSpace(epoch) || !cursor.HasValue || cursor.Value < 0
                || incoming == null || incoming.Count > 20 || ack == null || uploaded == null
                || (resetRequired && ((string)request["epoch"] != epoch
                    || ((request.Value<long?>("cursor") ?? 0L) <= 0
                        && (request.Value<long?>("local_revision_count") ?? 0L) <= 0)))
                || (!resetRequired && (string)request["epoch"] == epoch && cursor.Value < (request.Value<long?>("cursor") ?? 0L))
                || !new HashSet<string>(ack.Values<string>(), StringComparer.Ordinal)
                    .SetEquals(uploaded.Select(x => (string)x["Id"])))
                throw new InvalidDataException("修订同步响应或确认凭证无效");
            {
                var key = RevisionSyncCheckpointKey(scope);
                // Network I/O happens outside the repository lock. Never let a
                // delayed reply rewind a checkpoint advanced by another request.
                var meta = db.ReadOneRecordStrict<KnowledgeV2MetaRow>(x => x.Key == key);
                var currentCheckpoint = meta == null ? new JObject() : JObject.Parse(meta.Value);
                if (!string.Equals((string)currentCheckpoint["epoch"] ?? "", (string)request["epoch"] ?? "",
                        StringComparison.Ordinal)
                    || (currentCheckpoint.Value<long?>("cursor") ?? 0L) != (request.Value<long?>("cursor") ?? 0L))
                    throw new InvalidDataException("修订同步请求已过期，请重新获取检查点");
                var writes = new List<object>();
                var projected = new HashSet<string>(StringComparer.Ordinal);
                var confirmedIds = new HashSet<string>(ack.Values<string>(), StringComparer.Ordinal);
                var receivedIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var token in incoming)
                {
                    var row = token.ToObject<KnowledgeV2ManualEditRevisionRow>();
                    if (row == null || string.IsNullOrWhiteSpace(row.Id)
                        || string.IsNullOrWhiteSpace(row.KnowledgeId)
                        || row.CreatedAtTicks <= 0 || row.CreatedAtTicks > DateTime.MaxValue.Ticks)
                        throw new InvalidDataException("远端修订记录无效");
                    if (!receivedIds.Add(row.Id))
                        throw new InvalidDataException("远端修订ID重复");
                    var prior = db.ReadOneRecordStrict<KnowledgeV2ManualEditRevisionRow>(x => x.Id == row.Id);
                    if (prior != null && !JToken.DeepEquals(JObject.FromObject(prior), JObject.FromObject(row)))
                        throw new InvalidDataException("同一修订ID内容冲突");
                    if (prior == null) writes.Add(row);
                    AppendRevisionAtomicProjection(db, row, writes, projected);
                    confirmedIds.Add(row.Id);
                }
                // Never replay historical snapshots onto the active corpus. Current
                // record sync and rollback CAS independently verify current content.
                foreach (var id in confirmedIds)
                    writes.Add(new KnowledgeV2MetaRow { Key = key + ":ack:" + id, Value = epoch });
                if (sourceDevices != null)
                {
                    foreach (var property in sourceDevices.Properties())
                    {
                        if (!confirmedIds.Contains(property.Name) || !(property.Value is JArray))
                            throw new InvalidDataException("修订来源设备映射无效");
                        var devices = property.Value.Values<string>().ToList();
                        if (devices.Count == 0 || devices.Count > 64
                            || devices.Any(id => !Regex.IsMatch(id ?? "", @"^[0-9a-f]{32}$"))
                            || devices.Distinct(StringComparer.Ordinal).Count() != devices.Count)
                            throw new InvalidDataException("修订来源设备凭证无效");
                        writes.Add(new KnowledgeV2MetaRow
                        {
                            Key = key + ":sources:" + property.Name,
                            Value = new JArray(devices.OrderBy(id => id, StringComparer.Ordinal)).ToString(Formatting.None)
                        });
                    }
                }
                if (firstReportedBy != null)
                {
                    foreach (var property in firstReportedBy.Properties())
                    {
                        var reporter = property.Value.Type == JTokenType.String ? (string)property.Value : null;
                        if (!confirmedIds.Contains(property.Name)
                            || !Regex.IsMatch(reporter ?? "", @"^[0-9a-f]{32}$"))
                            throw new InvalidDataException("修订首个报告设备凭证无效");
                        var originKey = key + ":first-reported-by:" + property.Name;
                        var priorOrigin = db.ReadOneRecordStrict<KnowledgeV2MetaRow>(x => x.Key == originKey);
                        if (priorOrigin != null && !string.Equals(priorOrigin.Value, reporter, StringComparison.Ordinal))
                            throw new InvalidDataException("修订首个报告设备凭证发生变化");
                        writes.Add(new KnowledgeV2MetaRow { Key = originKey, Value = reporter });
                    }
                }
                writes.Add(new KnowledgeV2MetaRow
                {
                    Key = RevisionSyncCheckpointKey(scope),
                    Value = new JObject { ["epoch"] = epoch, ["cursor"] = cursor.Value }.ToString(Formatting.None)
                });
                if (resetRequired)
                {
                    // Clear only this endpoint/shop's acknowledgements. Keep
                    // every immutable local revision and the active corpus.
                    // A crash must not leave the rewound cursor with stale acks.
                    var prefix = key + ":ack:";
                    db.RunInTransaction(conn =>
                    {
                        conn.Execute("delete from KnowledgeV2MetaRow where substr(Key,1,?) = ?", prefix.Length, prefix);
                        foreach (var item in writes) conn.InsertOrReplace(item);
                    });
                }
                else db.SaveRecordsInTransaction(writes);
            }
            return resetRequired || response.Value<bool?>("has_more") == true || uploaded.Count > 0 || incoming.Count > 0;
        }

        // A received revision can supply provenance to a current projection
        // only if its committed snapshot exactly matches the local parent.
        // Do not replay it onto the active corpus or revive compacted history.
        private static bool StrategyPolicySnapshotValid(string json, string scope, string targetId)
        {
            var policy = KnowledgeV2PolicyJson.Deserialize(json);
            return policy != null && policy.IsValid()
                && string.Equals(string.IsNullOrEmpty(policy.StrategyScope) ? "shop_default" : policy.StrategyScope,
                    scope, StringComparison.Ordinal)
                && string.Equals(policy.StrategyTargetId ?? string.Empty, targetId ?? string.Empty, StringComparison.Ordinal);
        }

        private static string StrategySyncCheckpointKey(string scope)
        {
            return "strategy_sync:" + AtomicHash(scope ?? string.Empty);
        }

        internal static JObject BuildStrategySyncRequest(string seller, string scope)
        {
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var key = StrategySyncCheckpointKey(scope);
                var meta = state.Db.ReadOneRecordStrict<KnowledgeV2MetaRow>(x => x.Key == key);
                var checkpoint = meta == null ? new JObject() : JObject.Parse(meta.Value);
                var epoch = (string)checkpoint["epoch"] ?? string.Empty;
                var ackPrefix = key + ":ack:";
                var rows = state.Db.Select(typeof(KnowledgeV2StrategyRuleHistoryRow),
                    "where ShopId = ? and not exists (select 1 from KnowledgeV2MetaRow m where m.Key = ? || KnowledgeV2StrategyRuleHistoryRow.Id and m.Value = ?) order by Id limit 20",
                    shop.ShopId, ackPrefix, epoch).OfType<KnowledgeV2StrategyRuleHistoryRow>().ToList();
                return new JObject
                {
                    ["epoch"] = epoch,
                    ["cursor"] = Math.Max(0L, checkpoint.Value<long?>("cursor") ?? 0L),
                    ["rows"] = JArray.FromObject(rows.Select(row => new
                    {
                        row.Id, row.RuleId, row.Scope, row.TargetId, row.Revision,
                        row.PolicyJson, row.PolicyHash, row.Enabled, row.UpdatedBy, row.UpdatedAtTicks
                    }))
                };
            }
        }

        internal static bool ApplyStrategySyncResponse(string seller, string scope, JObject request, JObject response)
        {
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var epoch = (string)response["epoch"];
                var cursor = response.Value<long?>("cursor");
                var incoming = response["rows"] as JArray;
                var ack = response["ack_ids"] as JArray;
                var uploaded = request["rows"] as JArray;
                var resetRequired = response.Value<bool?>("reset_required") == true;
                if (string.IsNullOrWhiteSpace(epoch) || !cursor.HasValue || cursor.Value < 0
                    || incoming == null || incoming.Count > 20 || ack == null || uploaded == null
                    || !new HashSet<string>(ack.Values<string>(), StringComparer.Ordinal)
                        .SetEquals(uploaded.Select(x => (string)x["Id"])))
                    throw new InvalidDataException("策略同步响应或确认凭证无效");

                var key = StrategySyncCheckpointKey(scope);
                var meta = state.Db.ReadOneRecordStrict<KnowledgeV2MetaRow>(x => x.Key == key);
                var currentCheckpoint = meta == null ? new JObject() : JObject.Parse(meta.Value);
                if (!string.Equals((string)currentCheckpoint["epoch"] ?? "", (string)request["epoch"] ?? "", StringComparison.Ordinal)
                    || (currentCheckpoint.Value<long?>("cursor") ?? 0L) != (request.Value<long?>("cursor") ?? 0L))
                    throw new InvalidDataException("策略同步请求已过期，请重新获取检查点");
                if (resetRequired && ((string)request["epoch"] != epoch
                    || (request.Value<long?>("cursor") ?? 0L) <= 0L))
                    throw new InvalidDataException("策略同步重置凭证无效");
                if (!resetRequired && (string)request["epoch"] == epoch
                    && cursor.Value < (request.Value<long?>("cursor") ?? 0L))
                    throw new InvalidDataException("策略同步游标不能倒退");

                var writes = new List<object>();
                var confirmedIds = new HashSet<string>(ack.Values<string>(), StringComparer.Ordinal);
                var receivedIds = new HashSet<string>(StringComparer.Ordinal);
                var projectedRules = new Dictionary<string, KnowledgeV2StrategyRuleRow>(StringComparer.Ordinal);
                foreach (var token in incoming)
                {
                    var row = token.ToObject<KnowledgeV2StrategyRuleHistoryRow>();
                    if (row == null || string.IsNullOrWhiteSpace(row.Id) || string.IsNullOrWhiteSpace(row.RuleId)
                        || row.Revision <= 0 || row.UpdatedAtTicks <= 0 || row.UpdatedAtTicks > DateTime.MaxValue.Ticks
                        || row.PolicyJson == null || !string.Equals(row.PolicyHash, AtomicHash(row.PolicyJson), StringComparison.Ordinal)
                        || !StrategyPolicySnapshotValid(row.PolicyJson, row.Scope, row.TargetId)
                        || (row.Scope != "shop_default" && row.Scope != "product" && row.Scope != "category")
                        || (row.Scope == "shop_default" ? !string.IsNullOrEmpty(row.TargetId)
                            : string.IsNullOrWhiteSpace(row.TargetId) || row.TargetId.Length > 160)
                        || !string.Equals(row.Id, row.RuleId + ":" + row.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal))
                        throw new InvalidDataException("远端策略历史记录无效");
                    if (!receivedIds.Add(row.Id))
                        throw new InvalidDataException("远端策略历史ID重复");
                    row.ShopId = shop.ShopId;
                    var prior = state.Db.ReadOneRecordStrict<KnowledgeV2StrategyRuleHistoryRow>(x => x.Id == row.Id);
                    if (prior != null && !JToken.DeepEquals(JObject.FromObject(prior), JObject.FromObject(row)))
                        throw new StrategySyncConflictException("同一策略历史ID内容冲突");
                    if (prior == null) writes.Add(row);

                    KnowledgeV2StrategyRuleRow current;
                    if (!projectedRules.TryGetValue(row.RuleId, out current))
                        current = state.Db.ReadOneRecordStrict<KnowledgeV2StrategyRuleRow>(x => x.Id == row.RuleId);
                    if (current != null && !string.Equals(current.ShopId, shop.ShopId, StringComparison.Ordinal))
                        throw new InvalidDataException("远端策略主键与当前店铺不一致");
                    if (current != null && current.Revision == row.Revision
                        && !string.Equals(current.PolicyHash, row.PolicyHash, StringComparison.Ordinal))
                        throw new StrategySyncConflictException("两个设备修改了同一策略版本，需先解决版本冲突");
                    if (current == null || row.Revision > current.Revision)
                    {
                        projectedRules[row.RuleId] = new KnowledgeV2StrategyRuleRow
                        {
                            Id = row.RuleId, ShopId = shop.ShopId, Scope = row.Scope, TargetId = row.TargetId,
                            Revision = row.Revision, PolicyJson = row.PolicyJson, PolicyHash = row.PolicyHash,
                            Enabled = row.Enabled, UpdatedBy = row.UpdatedBy, UpdatedAtTicks = row.UpdatedAtTicks
                        };
                    }
                    confirmedIds.Add(row.Id);
                }
                foreach (var projected in projectedRules.Values) writes.Add(projected);
                foreach (var id in confirmedIds)
                    writes.Add(new KnowledgeV2MetaRow { Key = key + ":ack:" + id, Value = epoch });
                writes.Add(new KnowledgeV2MetaRow
                {
                    Key = key,
                    Value = new JObject { ["epoch"] = epoch, ["cursor"] = cursor.Value }.ToString(Formatting.None)
                });
                if (resetRequired)
                {
                    var prefix = key + ":ack:";
                    state.Db.RunInTransaction(conn =>
                    {
                        conn.Execute("delete from KnowledgeV2MetaRow where substr(Key,1,?) = ?", prefix.Length, prefix);
                        foreach (var item in writes) conn.InsertOrReplace(item);
                    });
                }
                else state.Db.SaveRecordsInTransaction(writes);
                return resetRequired || response.Value<bool?>("has_more") == true || uploaded.Count > 0 || incoming.Count > 0;
            }
        }

        private static void AppendRevisionAtomicProjection(SQLiteHelper db, KnowledgeV2ManualEditRevisionRow revision,
            List<object> writes, HashSet<string> projected)
        {
            if (string.IsNullOrWhiteSpace(revision.MessageRecordId)) return;
            KnowledgeV2Record snapshot;
            try { snapshot = JsonConvert.DeserializeObject<KnowledgeV2Record>(revision.CurrentJson ?? ""); }
            catch (JsonException) { return; }
            if (snapshot == null || snapshot.Id != revision.KnowledgeId
                || !KnowledgeV2AuthorityPolicy.IsProductionApproved(snapshot)) return;
            var parent = FromRow(db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == revision.KnowledgeId));
            if (parent == null || AtomicFactVersion(parent) != AtomicFactVersion(snapshot)) return;
            var version = AtomicFactVersion(parent);
            var existing = db.Select(typeof(KnowledgeV2AtomicFactRow), "where ParentVersion = ?", version)
                .OfType<KnowledgeV2AtomicFactRow>().ToDictionary(x => x.Id, StringComparer.Ordinal);
            foreach (var atom in BuildAtomicFactRows(parent, revision.Id, revision.MessageRecordId))
            {
                if (!projected.Add(atom.Id)) continue;
                KnowledgeV2AtomicFactRow prior;
                // Preserve independently committed provenance. Replace missing
                // projections with the exact deterministic, revision-bound atom.
                if (existing.TryGetValue(atom.Id, out prior)
                    && prior.KnowledgeId == atom.KnowledgeId && prior.ParentVersion == atom.ParentVersion
                    && prior.FactKey == atom.FactKey && prior.FactValue == atom.FactValue
                    && prior.EvidenceClause == atom.EvidenceClause && prior.SourceId == atom.SourceId
                    && !string.IsNullOrWhiteSpace(prior.RevisionId)
                    && !string.IsNullOrWhiteSpace(prior.EvidenceReference)) continue;
                writes.Add(atom);
            }
        }

        internal static Dictionary<string, long> GetCommittedRevisionCandidateReceipts(string seller)
        {
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                const string prefix = "revision-candidate:";
                // This ledger was written in the same SQLite transaction as the
                // actual knowledge revision. It remains proof even after later
                // edits, deletion, or rollback of that knowledge.
                return state.Db.ReadTableStrict<KnowledgeV2ManualEditRevisionRow>()
                    .Where(x => x != null && x.Action == "apply"
                        && (x.MessageRecordId ?? string.Empty).StartsWith(prefix, StringComparison.Ordinal)
                        && !string.IsNullOrWhiteSpace(x.KnowledgeId))
                    .GroupBy(x => x.MessageRecordId.Substring(prefix.Length) + "\n" + x.KnowledgeId, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Min(x => x.CreatedAtTicks), StringComparer.Ordinal);
            }
        }

        internal static List<object> GetRollbackOptions(string seller)
        {
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var records = state.Db.ReadTableStrict<KnowledgeV2RecordRow>().Select(FromRow)
                    .Where(x => x != null).ToDictionary(x => x.Id, StringComparer.Ordinal);
                var result = new List<object>();
                foreach (var latest in state.Db.ReadTableStrict<KnowledgeV2ManualEditRevisionRow>()
                    .Where(x => x != null).GroupBy(x => x.KnowledgeId)
                    .Select(g => g.OrderByDescending(x => x.CreatedAtTicks)
                        .ThenByDescending(x => x.Id, StringComparer.Ordinal).First())
                    .OrderByDescending(x => x.CreatedAtTicks)
                    .ThenByDescending(x => x.Id, StringComparer.Ordinal).Take(200))
                {
                    KnowledgeV2Record current;
                    if (latest.Action != "apply" || !records.TryGetValue(latest.KnowledgeId, out current)
                        || string.Equals(current.Status, "deleted", StringComparison.OrdinalIgnoreCase)) continue;
                    KnowledgeV2Record applied;
                    KnowledgeV2Record previous;
                    try
                    {
                        applied = JsonConvert.DeserializeObject<KnowledgeV2Record>(latest.CurrentJson ?? "");
                        previous = JsonConvert.DeserializeObject<KnowledgeV2Record>(latest.PreviousJson ?? "");
                    }
                    catch (JsonException) { continue; }
                    if (previous == null || !IsBotCorrectionRevision(latest, current, applied)
                        || EditorRecordFingerprint(current) != EditorRecordFingerprint(applied)) continue;
                    result.Add(new { revision_id = latest.Id, knowledge_id = current.Id, title = current.Title,
                        current_answer = current.Answer, previous_answer = previous.Answer,
                        fingerprint = EditorRecordFingerprint(current), created_at = new DateTime(latest.CreatedAtTicks) });
                }
                return result;
            }
        }

        private static KnowledgeV2MetaRow RemoteMutationReceipt(string key, string action)
        {
            if (string.IsNullOrWhiteSpace(key)) return null;
            if (!Regex.IsMatch(key, @"^[0-9a-f]{64}$")) throw new InvalidOperationException("远程操作凭证无效");
            return new KnowledgeV2MetaRow { Key = "remote_mutation:" + key, Value = action };
        }

        internal static bool HasRemoteMutationReceipt(string seller, string key, string action)
        {
            var receipt = RemoteMutationReceipt(key, action);
            if (receipt == null) return false;
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var found = state.Db.ReadOneRecordStrict<KnowledgeV2MetaRow>(x => x.Key == receipt.Key);
                return found != null && found.Value == action;
            }
        }

        private static bool IsBotCorrectionRevision(
            KnowledgeV2ManualEditRevisionRow revision,
            KnowledgeV2Record current,
            KnowledgeV2Record applied)
        {
            if (revision == null || current == null || applied == null
                || !string.Equals(revision.Action, "apply", StringComparison.OrdinalIgnoreCase)
                || !current.Enabled || !applied.Enabled
                || !string.Equals(current.Status, "active", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(applied.Status, "active", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(applied.SourceType, "manual_reviewed_direct", StringComparison.OrdinalIgnoreCase))
                return false;
            var source = (revision.MessageRecordId ?? string.Empty).Trim();
            // These are governance/editor/promotion/atomic revisions, not a
            // reviewed direct-answer correction. Undo must never re-enable a stop.
            if (source.StartsWith("governance-", StringComparison.Ordinal)
                || source.StartsWith("knowledge-center-", StringComparison.Ordinal)
                || source.StartsWith("commerce-scenario-", StringComparison.Ordinal)
                || source.StartsWith("candidate-promotion:", StringComparison.Ordinal)
                || source.StartsWith("revision-candidate:", StringComparison.Ordinal)
                || source.StartsWith("atomic-fact:", StringComparison.Ordinal)
                || source.StartsWith("atomic-merge:", StringComparison.Ordinal))
                return false;
            return true;
        }

        public static bool TryRollbackLastBotCorrection(string seller, string knowledgeId, out string result,
            string expectedRevisionId = null, string expectedFingerprint = null, string operationReceipt = null)
        {
            result = string.Empty;
            knowledgeId = (knowledgeId ?? string.Empty).Trim();
            if (knowledgeId.Length == 0) { result = "请选择要回滚的知识。"; return false; }
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            KnowledgeV2Record restored = null;
            KnowledgeV2Record before = null;
            lock (state.Sync)
            {
                var id = knowledgeId;
                var revisions = state.Db.ReadTableStrict<KnowledgeV2ManualEditRevisionRow>()
                    .Where(x => x != null && x.KnowledgeId == id)
                    .OrderByDescending(x => x.CreatedAtTicks)
                    .ThenByDescending(x => x.Id, StringComparer.Ordinal).ToList();
                var latest = revisions.FirstOrDefault();
                if (latest == null || latest.Action != "apply"
                    || (!string.IsNullOrEmpty(expectedRevisionId) && latest.Id != expectedRevisionId))
                {
                    result = "没有可回滚的最近一次Bot人工纠错。";
                    return false;
                }
                var currentRow = state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == id);
                if (currentRow == null) { result = "目标知识已删除，无法回滚。"; return false; }
                before = FromRow(currentRow);
                var applied = JsonConvert.DeserializeObject<KnowledgeV2Record>(latest.CurrentJson ?? "");
                restored = JsonConvert.DeserializeObject<KnowledgeV2Record>(latest.PreviousJson ?? "");
                if (applied == null || restored == null
                    || !IsBotCorrectionRevision(latest, before, applied)
                    || EditorRecordFingerprint(before) != EditorRecordFingerprint(applied)
                    || (!string.IsNullOrEmpty(expectedFingerprint) && EditorRecordFingerprint(before) != expectedFingerprint))
                {
                    result = "知识在纠错后又发生变化，禁止覆盖新的编辑。请人工处理冲突。";
                    return false;
                }
                if (restored.Enabled && !HasCurrentImageEvidence(state, shop.ShopKey, seller, restored.Id,
                    restored.EvidenceImageKnowledgeIds, restored.EvidenceImageMessageRefs))
                {
                    result = "历史版本引用的图片证据已撤回或失效，拒绝通过回滚重新激活。";
                    return false;
                }
                NormalizeForSave(restored);
                var rollback = new KnowledgeV2ManualEditRevisionRow
                {
                    Id = Guid.NewGuid().ToString("N"),
                    KnowledgeId = knowledgeId,
                    MessageRecordId = latest.MessageRecordId,
                    Action = "rollback",
                    PreviousJson = JsonConvert.SerializeObject(before),
                    CurrentJson = JsonConvert.SerializeObject(restored),
                    CreatedAtTicks = DateTime.Now.Ticks
                };
                var writes = new List<object> { ToRow(restored), rollback };
                var receipt = RemoteMutationReceipt(operationReceipt, "rollback");
                if (receipt != null) writes.Add(receipt);
                AppendAtomicProjectionWrites(writes, restored, rollback);
                MarkCorpusMutation(state, restored.Id);
                state.Db.SaveRecordsInTransaction(writes);
            }
            KnowledgeEngineV2Service.ApplyRecordUpdate(seller, restored);
            string auditError;
            KnowledgeEngineV2GovernanceAuditService.TryAppendAction(
                seller, "rollback_revision", "knowledge", knowledgeId,
                string.Empty, restored.Title,
                KnowledgeEngineV2GovernanceAuditService.DescribeRecord(before),
                KnowledgeEngineV2GovernanceAuditService.DescribeRecord(restored),
                "回滚最后一条已验证Bot人工纠错；新版本发生变化时拒绝回滚。", "success", out auditError);
            result = "已回滚最近的Bot人工纠错并刷新检索索引。";
            return true;
        }

        // All-or-nothing operator bulk deletion with exact displayed row revisions.
        internal static bool TryDeleteEditorRecords(string seller, IDictionary<string, string> expected)
        {
            if (expected == null || expected.Count == 0) return false;
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var writes = new List<object>();
                foreach (var pair in expected)
                {
                    if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)) return false;
                    var row = state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == pair.Key);
                    var record = row == null ? null : FromRow(row);
                    if (record == null || string.Equals(record.Status, "deleted", StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(EditorRecordFingerprint(record), pair.Value, StringComparison.Ordinal))
                        return false;
                    var before = JsonConvert.SerializeObject(record);
                    record.Enabled = false;
                    record.Status = "deleted";
                    record.UpdatedAt = DateTime.Now;
                    writes.Add(ToRow(record));
                    writes.Add(new KnowledgeV2ManualEditRevisionRow
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        KnowledgeId = pair.Key,
                        MessageRecordId = "knowledge-center-bulk-delete",
                        Action = "delete",
                        PreviousJson = before,
                        CurrentJson = JsonConvert.SerializeObject(record),
                        CreatedAtTicks = DateTime.Now.Ticks
                    });
                }
                MarkCorpusMutation(state);
                state.Db.SaveRecordsInTransaction(writes);
            }
            KnowledgeEngineV2Service.ReplaceSnapshot(seller, null);
            return true;
        }

        private static bool HasCurrentImageEvidence(
            RepositoryState state, string shopKey, string seller, string knowledgeId,
            IEnumerable<string> imageKnowledgeIds, IEnumerable<string> imageMessageRefs,
            string expectedImageSha256 = null)
        {
            var ids = NormalizeExactList(imageKnowledgeIds, 32);
            var refs = NormalizeExactList(imageMessageRefs, 32);
            if (ids.Count == 0 && refs.Count == 0) return string.IsNullOrWhiteSpace(expectedImageSha256);
            if (state == null || ids.Count == 0 || refs.Count == 0) return false;

            foreach (var imageRef in refs)
            {
                var expectedSha = (expectedImageSha256 ?? string.Empty).Trim();
                if (expectedSha.Length == 0)
                    expectedSha = ResolveImageEvidenceSha256(state, knowledgeId, imageRef);
                if (!IsSha256Evidence(expectedSha)
                    || !ids.Any(imageId => VisualKnowledgeLearningService.IsCurrentMatchedImageEvidence(
                        shopKey, seller, imageId, imageRef, expectedSha)))
                    return false;
            }
            return ids.All(imageId => refs.Any(imageRef =>
                VisualKnowledgeLearningService.IsCurrentMatchedImageEvidence(
                    shopKey, seller, imageId, imageRef,
                    (expectedImageSha256 ?? string.Empty).Trim().Length > 0
                        ? expectedImageSha256 : ResolveImageEvidenceSha256(state, knowledgeId, imageRef))));
        }

        private static string ResolveImageEvidenceSha256(
            RepositoryState state, string knowledgeId, string imageMessageRef)
        {
            if (state == null || string.IsNullOrWhiteSpace(knowledgeId)
                || string.IsNullOrWhiteSpace(imageMessageRef)) return string.Empty;
            var refMarker = "image-message-ref:" + imageMessageRef.Trim();
            var revisions = state.Db.Select(typeof(KnowledgeV2ManualEditRevisionRow),
                "where KnowledgeId = ? order by CreatedAtTicks desc, Id desc", knowledgeId)
                .OfType<KnowledgeV2ManualEditRevisionRow>();
            foreach (var revision in revisions)
            {
                var source = revision.MessageRecordId ?? string.Empty;
                var refIndex = source.IndexOf(refMarker, StringComparison.Ordinal);
                if (refIndex < 0) continue;
                var shaMarker = "image-sha256:";
                var shaIndex = source.IndexOf(shaMarker, refIndex + refMarker.Length, StringComparison.Ordinal);
                if (shaIndex < 0) continue;
                var start = shaIndex + shaMarker.Length;
                if (start + 64 > source.Length) continue;
                var sha = source.Substring(start, 64);
                if (!IsSha256Evidence(sha)) continue;
                var end = start + 64;
                if (end < source.Length && source[end] != ';' && source[end] != '|'
                    && !char.IsWhiteSpace(source[end])) continue;
                return sha.ToLowerInvariant();
            }
            return string.Empty;
        }

        private static bool IsSha256Evidence(string value)
        {
            value = (value ?? string.Empty).Trim();
            return value.Length == 64 && value.All(Uri.IsHexDigit);
        }

        private static bool IsLatestImageEvidenceWithdrawal(RepositoryState state, string knowledgeId)
        {
            if (state == null || string.IsNullOrWhiteSpace(knowledgeId)) return false;
            lock (state.Sync)
            {
                var latest = state.Db.Select(typeof(KnowledgeV2ManualEditRevisionRow),
                    "where KnowledgeId = ? order by CreatedAtTicks desc, Id desc limit 1",
                    knowledgeId).OfType<KnowledgeV2ManualEditRevisionRow>().FirstOrDefault();
                return latest != null
                    && string.Equals(latest.Action, "image_evidence_withdrawn", StringComparison.OrdinalIgnoreCase);
            }
        }

                                internal static int DisableKnowledgeByDeletedImageKnowledge(
            string seller, string expectedShopKey, string imageKnowledgeId)
        {
            return DisableKnowledgeByDeletedImageKnowledge(seller, expectedShopKey,
                new[] { imageKnowledgeId });
        }

        internal static int DisableKnowledgeByDeletedImageKnowledge(
            string seller, string expectedShopKey, IEnumerable<string> imageKnowledgeIds)
        {
            return DisableKnowledgeByImageEvidenceRevocation(seller, expectedShopKey,
                imageKnowledgeIds, "image_knowledge_deleted", "image-knowledge-deleted:");
        }

        internal static int DisableKnowledgeByDisabledImageKnowledge(
            string seller, string expectedShopKey, string imageKnowledgeId)
        {
            return DisableKnowledgeByDisabledImageKnowledge(seller, expectedShopKey,
                new[] { imageKnowledgeId });
        }

        internal static int DisableKnowledgeByDisabledImageKnowledge(
            string seller, string expectedShopKey, IEnumerable<string> imageKnowledgeIds)
        {
            return DisableKnowledgeByImageEvidenceRevocation(seller, expectedShopKey,
                imageKnowledgeIds, "image_knowledge_disabled", "image-knowledge-disabled:");
        }

        private static int DisableKnowledgeByImageEvidenceRevocation(
            string seller, string expectedShopKey, IEnumerable<string> imageKnowledgeIds,
            string action, string messagePrefix)
        {
            var imageKnowledgeIdSet = new HashSet<string>((imageKnowledgeIds ?? Enumerable.Empty<string>())
                .Select(x => (x ?? string.Empty).Trim())
                .Where(x => x.Length > 0), StringComparer.Ordinal);
            if (imageKnowledgeIdSet.Count == 0) return 0;
            var shop = ResolveShopRequired(seller);
            if (!string.Equals(shop.ShopKey, (expectedShopKey ?? string.Empty).Trim(), StringComparison.Ordinal))
                return 0;
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            var disabled = 0;
            lock (state.Sync)
            {
                var writes = new List<object>();
                var rows = state.Db.ReadTableStrict<KnowledgeV2RecordRow>();
                foreach (var row in rows)
                {
                    var record = row == null ? null : FromRow(row);
                    var revokedImageIds = record == null
                        ? new List<string>()
                        : (record.EvidenceImageKnowledgeIds ?? new List<string>())
                            .Where(imageKnowledgeIdSet.Contains)
                            .Distinct(StringComparer.Ordinal)
                            .OrderBy(x => x, StringComparer.Ordinal).ToList();
                    if (record == null || !record.Enabled || revokedImageIds.Count == 0)
                        continue;
                    var previous = JsonConvert.SerializeObject(record);
                    record.Enabled = false;
                    record.Status = "disabled";
                    record.UpdatedAt = DateTime.Now;
                    writes.Add(ToRow(record));
                    writes.Add(new KnowledgeV2ManualEditRevisionRow
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        KnowledgeId = record.Id,
                        MessageRecordId = messagePrefix + string.Join(",", revokedImageIds),
                        // Deleting, disabling or retiring an image identity explicitly
                        // revokes production facts that depended on that evidence.
                        Action = action,
                        PreviousJson = previous,
                        CurrentJson = JsonConvert.SerializeObject(record),
                        CreatedAtTicks = DateTime.Now.Ticks
                    });
                    disabled++;
                }
                if (writes.Count > 0)
                {
                    MarkCorpusMutation(state);
                    state.Db.SaveRecordsInTransaction(writes);
                }
            }
            // Always refresh, including idempotent retries after a previous
            // database commit succeeded but the in-memory snapshot refresh failed.
            KnowledgeEngineV2Service.ReplaceSnapshot(seller, null);
            return disabled;
        }

internal static int DisableKnowledgeByWithdrawnImageEvidence(
            string seller, string expectedShopKey, string imageMessageRef)
        {
            if (string.IsNullOrWhiteSpace(imageMessageRef))
                throw new ArgumentException("图片撤回缺少来源消息证据引用。", nameof(imageMessageRef));
            var shop = ResolveShopRequired(seller);
            if (!string.Equals(shop.ShopKey, (expectedShopKey ?? string.Empty).Trim(), StringComparison.Ordinal))
                throw new InvalidOperationException("图片撤回的Knowledge V2店铺作用域不匹配。");
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            var disabled = 0;
            lock (state.Sync)
            {
                var writes = new List<object>();
                var now = DateTime.Now;
                var rows = state.Db.ReadTableStrict<KnowledgeV2RecordRow>();
                foreach (var row in rows)
                {
                    var record = row == null ? null : FromRow(row);
                    if (record == null || !record.Enabled
                        || !(record.EvidenceImageMessageRefs ?? new List<string>())
                            .Contains(imageMessageRef, StringComparer.Ordinal))
                        continue;
                    var previous = JsonConvert.SerializeObject(record);
                    record.Enabled = false;
                    record.Status = "disabled";
                    record.UpdatedAt = now;
                    writes.Add(ToRow(record));
                    writes.Add(new KnowledgeV2ManualEditRevisionRow
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        KnowledgeId = record.Id,
                        MessageRecordId = "image-evidence-withdrawn:" + imageMessageRef,
                        // Source withdrawal disables this exact record but is not
                        // an operator revocation: a later, independently verified image
                        // message may establish the same fact again.
                        Action = "image_evidence_withdrawn",
                        PreviousJson = previous,
                        CurrentJson = JsonConvert.SerializeObject(record),
                        CreatedAtTicks = now.Ticks
                    });
                    disabled++;
                }
                if (writes.Count > 0)
                {
                    MarkCorpusMutation(state);
                    state.Db.SaveRecordsInTransaction(writes);
                }
            }
            // Refresh even when no enabled rows matched. A previous attempt may
            // have committed the disable transaction and then failed while refreshing
            // the in-memory snapshot; an idempotent retry must repair that stale cache.
            KnowledgeEngineV2Service.ReplaceSnapshot(seller, null);
            return disabled;
        }

        internal static bool TrySetEditorRecordsEnabled(string seller, IDictionary<string, string> expected, bool enabled)
        {
            if (expected == null || expected.Count == 0) return false;
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var writes = new List<object>();
                foreach (var pair in expected)
                {
                    var row = state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == pair.Key);
                    var record = row == null ? null : FromRow(row);
                    if (record == null || string.Equals(record.Status, "deleted", StringComparison.OrdinalIgnoreCase)
                        || string.IsNullOrEmpty(pair.Value) || EditorRecordFingerprint(record) != pair.Value) return false;
                    if (enabled && !HasCurrentImageEvidence(state, shop.ShopKey, seller, record.Id,
                        record.EvidenceImageKnowledgeIds, record.EvidenceImageMessageRefs)) return false;

                    var before = JsonConvert.SerializeObject(record);
                    if (KnowledgeV2AuthorityPolicy.IsCandidate(record))
                        record.Type = "business_fact";
                    record.Enabled = enabled;
                    record.Status = enabled ? "active" : "disabled";
                    record.UpdatedAt = DateTime.Now;
                    writes.Add(ToRow(record));
                    var revision = new KnowledgeV2ManualEditRevisionRow
                    {
                        Id = Guid.NewGuid().ToString("N"), KnowledgeId = record.Id,
                        MessageRecordId = "knowledge-center-bulk-status", Action = enabled ? "enable" : "disable",
                        PreviousJson = before, CurrentJson = JsonConvert.SerializeObject(record), CreatedAtTicks = DateTime.Now.Ticks
                    };
                    writes.Add(revision);
                    if (enabled) AppendAtomicProjectionWrites(writes, record, revision);
                }
                MarkCorpusMutation(state);
                state.Db.SaveRecordsInTransaction(writes);
            }
            KnowledgeEngineV2Service.ReplaceSnapshot(seller, null);
            return true;
        }

        public static bool Delete(string seller, string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return false;
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var row = state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == id);
                if (row == null) return false;
                var deleted = FromRow(row);
                var tombstone = JsonConvert.DeserializeObject<KnowledgeV2Record>(
                    JsonConvert.SerializeObject(deleted));
                tombstone.Enabled = false;
                tombstone.Status = "deleted";
                tombstone.UpdatedAt = DateTime.Now;
                // The disabled tombstone travels with the normal Knowledge V2
                // snapshot, so a second device can honor the same delete decision.
                // Keep the prior snapshot in the immutable revision ledger for audit.
                var revision = new KnowledgeV2ManualEditRevisionRow
                {
                    Id = Guid.NewGuid().ToString("N"),
                    KnowledgeId = id,
                    MessageRecordId = "knowledge-center-delete",
                    Action = "delete",
                    PreviousJson = JsonConvert.SerializeObject(deleted),
                    CurrentJson = JsonConvert.SerializeObject(tombstone),
                    CreatedAtTicks = DateTime.Now.Ticks
                };
                MarkCorpusMutation(state, tombstone.Id);
                state.Db.SaveRecordsInTransaction(new List<object> { ToRow(tombstone), revision });
            }
            KnowledgeEngineV2Service.ApplyRecordDelete(seller, id);
            return true;
        }

        // V2 cloud sync transports authoritative parent records and immutable
        // revision history. Atoms are deterministic derived data, not a second
        // conflict winner or independent cloud authority. Persist missing versions
        // in the same parent replacement transaction; retain historical versions.
        private static void AppendMissingAtomicProjections(RepositoryState state,
            IEnumerable<KnowledgeV2Record> records, List<object> writes)
        {
            // Query only current version IDs in bounded batches. A full snapshot
            // replacement must not create production atom rows without a durable
            // parent revision; if a newer delete/disable exists, reject resurrection.
            var current = records.Where(KnowledgeV2AuthorityPolicy.IsProductionApproved).ToList();
            var suppressedRecords = LoadSuppressedKnowledgeRecords(state);
            for (var offset = 0; offset < current.Count; offset += 128)
            {
                var page = current.Skip(offset).Take(128).ToList();
                foreach (var record in page)
                    if (HasOverlappingSuppressedKnowledge(suppressedRecords, record))
                        throw new InvalidOperationException("全量知识同步试图重新引入已删除/停用的知识，拒绝覆盖：" + record.Id);
                var versions = page.Select(AtomicFactVersion).Distinct(StringComparer.Ordinal).ToList();
                if (versions.Count == 0) continue;
                var existingRows = state.Db.Select(typeof(KnowledgeV2AtomicFactRow),
                    "where ParentVersion in (" + string.Join(",", versions.Select(x => "?")) + ")",
                    versions.Cast<object>().ToArray()).OfType<KnowledgeV2AtomicFactRow>()
                    .ToDictionary(x => x.Id, StringComparer.Ordinal);
                foreach (var record in page)
                {
                    var latestRevision = state.Db.Select(typeof(KnowledgeV2ManualEditRevisionRow),
                        "where KnowledgeId = ? order by CreatedAtTicks desc, Id desc limit 1", record.Id)
                        .OfType<KnowledgeV2ManualEditRevisionRow>().FirstOrDefault();
                    KnowledgeV2Record latestSnapshot = null;
                    if (latestRevision != null)
                    {
                        try
                        {
                            latestSnapshot = JsonConvert.DeserializeObject<KnowledgeV2Record>(
                                latestRevision.CurrentJson ?? string.Empty);
                        }
                        catch (JsonException)
                        {
                            throw new InvalidDataException("Knowledge V2最新修订快照损坏，拒绝通过全量同步覆盖：" + record.Id);
                        }
                        var action = (latestRevision.Action ?? string.Empty).Trim();
                        var isDelete = string.Equals(action, "delete", StringComparison.OrdinalIgnoreCase)
                            || (string.Equals(action, "buyer_direct_rollback", StringComparison.OrdinalIgnoreCase)
                                && string.IsNullOrWhiteSpace(latestRevision.CurrentJson));
                        var isDisabled = string.Equals(action, "disable", StringComparison.OrdinalIgnoreCase)
                            || latestSnapshot == null || !latestSnapshot.Enabled
                            || string.Equals(latestSnapshot.Status, "disabled", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(latestSnapshot.Status, "deleted", StringComparison.OrdinalIgnoreCase);
                        if (isDelete || isDisabled)
                            throw new InvalidOperationException("全量知识同步包含已删除/停用的旧记录，拒绝复活：" + record.Id);
                    }
                    var pendingRevision = writes.OfType<KnowledgeV2ManualEditRevisionRow>()
                        .Where(x => x != null && string.Equals(x.KnowledgeId, record.Id, StringComparison.Ordinal))
                        .OrderByDescending(x => x.CreatedAtTicks).ThenByDescending(x => x.Id, StringComparer.Ordinal)
                        .FirstOrDefault(x =>
                        {
                            try
                            {
                                var snapshot = JsonConvert.DeserializeObject<KnowledgeV2Record>(x.CurrentJson ?? string.Empty);
                                return snapshot != null && AtomicFactVersion(snapshot) == AtomicFactVersion(record);
                            }
                            catch (JsonException) { return false; }
                        });
                    var revision = pendingRevision ?? (latestRevision != null
                        && latestSnapshot != null
                        && AtomicFactVersion(latestSnapshot) == AtomicFactVersion(record)
                            ? latestRevision : null);
                    if (revision == null)
                    {
                        // A portable snapshot or old installation may contain a
                        // production row without revision history. Record an explicit
                        // snapshot-import event instead of manufacturing orphan atoms.
                        revision = new KnowledgeV2ManualEditRevisionRow
                        {
                            Id = Guid.NewGuid().ToString("N"),
                            KnowledgeId = record.Id,
                            MessageRecordId = "snapshot-import:" + AtomicHash(
                                (record.SourceId ?? record.Id) + "|" + AtomicFactVersion(record)),
                            Action = "apply",
                            PreviousJson = string.Empty,
                            CurrentJson = JsonConvert.SerializeObject(record),
                            CreatedAtTicks = DateTime.Now.Ticks
                        };
                        writes.Add(revision);
                    }

                    var queuedAtomIds = new HashSet<string>(
                        writes.OfType<KnowledgeV2AtomicFactRow>().Where(x => x != null).Select(x => x.Id),
                        StringComparer.Ordinal);
                    foreach (var atom in BuildAtomicFactRows(record, revision.Id, revision.MessageRecordId))
                    {
                        KnowledgeV2AtomicFactRow old;
                        if (!queuedAtomIds.Add(atom.Id)) continue;
                        if (!existingRows.TryGetValue(atom.Id, out old)
                            || !string.Equals(old.RevisionId, atom.RevisionId, StringComparison.Ordinal)
                            || !string.Equals(old.EvidenceReference, atom.EvidenceReference, StringComparison.Ordinal))
                        {
                            writes.Add(atom);
                            existingRows[atom.Id] = atom;
                        }
                    }
                }
            }
        }

        // Only a byte-equivalent, reproducible projection may be discarded.
        // The immutable revision and parent are never deleted by maintenance.
        internal static bool CanCompactAtomicVersion(KnowledgeV2Record historical, KnowledgeV2Record current,
            KnowledgeV2ManualEditRevisionRow revision, List<KnowledgeV2AtomicFactRow> stored)
        {
            if (historical == null || revision == null || historical.Id != revision.KnowledgeId
                || stored == null || stored.Count == 0
                || (current != null && AtomicFactVersion(current) == AtomicFactVersion(historical)))
                return false;
            var expected = BuildAtomicFactRows(historical, revision.Id, revision.MessageRecordId);
            var ordered = stored.OrderBy(x => x.Id, StringComparer.Ordinal).ToList();
            return ordered.Count == expected.Count && ordered.Zip(expected, (a,b) =>
                a.Id == b.Id && a.KnowledgeId == b.KnowledgeId && a.ParentVersion == b.ParentVersion
                && a.FactKey == b.FactKey && a.FactValue == b.FactValue && a.EvidenceClause == b.EvidenceClause
                && a.SourceId == b.SourceId && a.RevisionId == b.RevisionId && a.EvidenceReference == b.EvidenceReference
                && !string.IsNullOrWhiteSpace(a.RevisionId) && !string.IsNullOrWhiteSpace(a.EvidenceReference)).All(x => x);
        }

        internal static int CompactHistoricalAtomicProjections(string seller)
        {
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            const string cursorKey = "atomic_projection_compaction_cursor";
            lock (state.Sync)
            {
                var now = DateTime.UtcNow;
                if (now - state.LastAtomicCompactionUtc < TimeSpan.FromMinutes(5)) return 0;
                state.LastAtomicCompactionUtc = now;
                var marker = state.Db.ReadOneRecordStrict<KnowledgeV2MetaRow>(x => x.Key == cursorKey);
                var cursor = marker == null ? "" : marker.Value ?? "";
                var revisions = state.Db.Select(typeof(KnowledgeV2ManualEditRevisionRow),
                    "where Id > ? order by Id limit 32", cursor).OfType<KnowledgeV2ManualEditRevisionRow>().ToList();
                var versions = new HashSet<string>(StringComparer.Ordinal);
                var removed = 0;
                foreach (var revision in revisions)
                {
                    KnowledgeV2Record historical;
                    try { historical = JsonConvert.DeserializeObject<KnowledgeV2Record>(revision.CurrentJson ?? ""); }
                    catch (JsonException) { continue; }
                    if (historical == null || historical.Id != revision.KnowledgeId) continue;
                    var current = FromRow(state.Db.ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == historical.Id));
                    var version = AtomicFactVersion(historical);
                    var stored = state.Db.Select(typeof(KnowledgeV2AtomicFactRow), "where ParentVersion = ?", version)
                        .OfType<KnowledgeV2AtomicFactRow>().ToList();
                    if (CanCompactAtomicVersion(historical, current, revision, stored) && versions.Add(version))
                        removed += stored.Count;
                }
                // Advance the cursor with deletion in one transaction. When the
                // page ends, wrap to catch later revisions with smaller IDs.
                var next = revisions.Count < 32 ? "" : revisions.Last().Id;
                state.Db.RunInTransaction(conn =>
                {
                    foreach (var version in versions)
                        conn.Execute("delete from KnowledgeV2AtomicFactRow where ParentVersion = ?", version);
                    conn.InsertOrReplace(new KnowledgeV2MetaRow { Key = cursorKey, Value = next });
                });
                return removed;
            }
        }

        public static void ReplaceAll(string seller, IEnumerable<KnowledgeV2Record> records)
        {
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            var normalized = (records ?? Enumerable.Empty<KnowledgeV2Record>())
                .Where(x => x != null)
                .Select(CloneAndNormalize)
                .ToList();
            lock (state.Sync)
            {
                var pending = state.Db.ReadOneRecordStrict<KnowledgeV2MetaRow>(x => x.Key == PendingPortableImportKey);
                if (pending != null && !string.IsNullOrWhiteSpace(pending.Value))
                    throw new InvalidOperationException("有尚未恢复完成的知识包操作，禁止再次覆盖知识。");
                var replacementRows = normalized.Select(x => (object)ToRow(x)).ToList();
                AppendMissingAtomicProjections(state, normalized, replacementRows);
                replacementRows.Add(new KnowledgeV2MetaRow
                {
                    Key = "schema_version",
                    Value = KnowledgeEngineV2Constants.DatabaseSchemaVersion.ToString()
                });
                // Full-package imports are destructive replacements too. Keep the old
                // corpus visible until every imported row and its schema marker commit.
                MarkCorpusMutation(state);
                state.Db.ReplaceRecordsInTransaction(
                    new List<Type> { typeof(KnowledgeV2RecordRow) },
                    replacementRows);
            }
            KnowledgeEngineV2Service.ReplaceSnapshot(seller, normalized);
        }

        internal static string ComputeCloudSyncFingerprint(IEnumerable<KnowledgeV2Record> records)
        {
            var source=(records??Enumerable.Empty<KnowledgeV2Record>()).Where(x=>x!=null).ToList();
            var projection=source
                .Select(x=>new
                {
                    Id=x.Id??string.Empty,
                    Type=x.Type??string.Empty,
                    Title=x.Title??string.Empty,
                    Intent=x.Intent??string.Empty,
                    Subject=x.Subject??string.Empty,
                    Predicate=x.Predicate??string.Empty,
                    Entities=x.Entities??new List<string>(),
                    Aliases=x.Aliases??new List<string>(),
                    Answer=x.Answer??string.Empty,
                    ShortAnswer=x.ShortAnswer??string.Empty,
                    Conditions=x.Conditions??new List<string>(),
                    Exclusions=x.Exclusions??new List<string>(),
                    RequiredContext=x.RequiredContext??new List<string>(),
                    ProductIds=x.ProductIds??new List<string>(),
                    RiskLevel=x.RiskLevel??string.Empty,
                    SourceType=x.SourceType??string.Empty,
                    SourceId=x.SourceId??string.Empty,
                    x.Authority,
                    x.Confidence,
                    x.UseCount,
                    x.AcceptedCount,
                    x.CorrectionCount,
                    x.WithdrawCount,
                    x.Enabled,
                    Status=x.Status??string.Empty,
                    CreatedAtTicks=x.CreatedAt.Ticks,
                    UpdatedAtTicks=x.UpdatedAt.Ticks,
                    LastVerifiedAtTicks=x.LastVerifiedAt.Ticks
                })
                .OrderBy(x=>x.Id,StringComparer.Ordinal);
            // The FAQ content hash intentionally removes punctuation, whitespace and case.
            // CAS must compare lossless persisted data, including IDs, conditions and exact answers.
            var json = JsonConvert.SerializeObject(projection, Formatting.None);
            // Preserve the exact legacy hash for records without a configured
            // policy. Include a deterministic, ID-bound sidecar only when needed.
            var policies = source.Where(x => x.Policy != null)
                .OrderBy(x => x.Id ?? string.Empty, StringComparer.Ordinal)
                .Select(x => new { Id = x.Id ?? string.Empty, Policy = x.Policy }).ToList();
            if (policies.Count != 0)
                json += "\n" + JsonConvert.SerializeObject(policies, Formatting.None);
            using (var sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(json)))
                    .Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        // Compare-and-replace for cloud replay. The expected fingerprint is checked while
        // holding the same repository lock used by Save/ReplaceAll, so a concurrent local
        // learning write cannot be silently erased by a stale cloud response.
        private const string PendingPortableImportKey = "pending_portable_import";
        private static readonly ConcurrentDictionary<string, object> PortableImportLocks =
            new ConcurrentDictionary<string, object>(StringComparer.Ordinal);

        internal sealed class PortableImportRecovery
        {
            public string ShopKey { get; set; }
            public KnowledgeV2Settings BeforeSettings { get; set; }
            public KnowledgeV2Settings TargetSettings { get; set; }
            public List<KnowledgeV2FeedbackEventRow> FeedbackEvents { get; set; }
        }

        internal sealed class AtomicMergeProof
        {
            public KnowledgeV2Record Merged;
            public string LeftRevisionId;
            public string RightRevisionId;
            public List<string> SourceRevisionIds;
        }

        internal static List<KnowledgeV2ManualEditRevisionRow> GetAtomicEditRevisions(string seller, string knowledgeId)
        {
            var state = GetState(ResolveShopRequired(seller));
            EnsureSchemaInitialized(state);
            lock (state.Sync)
                return state.Db.Select(typeof(KnowledgeV2ManualEditRevisionRow),
                    "where KnowledgeId = ? and Action = ? and (substr(MessageRecordId,1,12) = ? or substr(MessageRecordId,1,13) = ?) order by CreatedAtTicks desc, Id asc limit 512",
                    knowledgeId, "apply", "atomic-fact:", "atomic-merge:")
                    .OfType<KnowledgeV2ManualEditRevisionRow>().ToList();
        }

        internal static bool TryReplaceAllIfUnchanged(
            string seller,string expectedFingerprint,IEnumerable<KnowledgeV2Record> records,
            PortableImportRecovery recovery = null, string operationReceipt = null)
        {
            return TryReplaceAllWithAtomicMergeProofs(seller, expectedFingerprint, records, null, recovery, operationReceipt);
        }

        internal static bool TryReplaceAllWithAtomicMergeProofs(
            string seller,string expectedFingerprint,IEnumerable<KnowledgeV2Record> records,
            List<AtomicMergeProof> mergeProofs, PortableImportRecovery recovery = null, string operationReceipt = null)
        {
            var shop=ResolveShopRequired(seller);
            var state=GetState(shop);
            EnsureSchemaInitialized(state);
            var normalized=(records??Enumerable.Empty<KnowledgeV2Record>())
                .Where(x=>x!=null)
                .Select(CloneAndNormalize)
                .ToList();

            lock(state.Sync)
            {
                var current=state.Db.ReadTableStrict<KnowledgeV2RecordRow>()
                    .Select(FromRow).Where(x=>x!=null).ToList();
                var currentFingerprint=ComputeCloudSyncFingerprint(current);
                if(!string.Equals(currentFingerprint,expectedFingerprint??string.Empty,StringComparison.Ordinal))
                    return false;

                var pending = state.Db.ReadOneRecordStrict<KnowledgeV2MetaRow>(x => x.Key == PendingPortableImportKey);
                if (pending != null && !string.IsNullOrWhiteSpace(pending.Value))
                    throw new InvalidOperationException("有尚未恢复完成的知识包操作，禁止再次覆盖知识。");
                var replacementRows = normalized.Select(x => (object)ToRow(x)).ToList();
                foreach (var proof in mergeProofs ?? new List<AtomicMergeProof>())
                {
                    var merged = normalized.SingleOrDefault(x => x.Id == proof.Merged.Id);
                    var before = current.SingleOrDefault(x => x.Id == proof.Merged.Id);
                    if (merged == null || before == null || AtomicFactVersion(merged) != AtomicFactVersion(proof.Merged))
                        throw new InvalidOperationException("原子事实合并版本不一致。");
                    var left = state.Db.ReadOneRecordStrict<KnowledgeV2ManualEditRevisionRow>(x => x.Id == proof.LeftRevisionId);
                    var right = state.Db.ReadOneRecordStrict<KnowledgeV2ManualEditRevisionRow>(x => x.Id == proof.RightRevisionId);
                    if (left == null || right == null || left.KnowledgeId != merged.Id || right.KnowledgeId != merged.Id)
                        throw new InvalidOperationException("原子事实合并缺少已提交的来源修订。");
                    var sources = (proof.SourceRevisionIds ?? new List<string> { left.Id, right.Id })
                        .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
                    if (sources.Count < 2 || sources.Count > 64 || !sources.Contains(left.Id) || !sources.Contains(right.Id)
                        || sources.Any(id =>
                        {
                            var item = state.Db.ReadOneRecordStrict<KnowledgeV2ManualEditRevisionRow>(x => x.Id == id);
                            return item == null || item.KnowledgeId != merged.Id || item.Action != "apply"
                                || !(item.MessageRecordId ?? "").StartsWith("atomic-fact:", StringComparison.Ordinal);
                        }))
                        throw new InvalidOperationException("原子事实连续合并缺少完整修订链。");
                    var revision = new KnowledgeV2ManualEditRevisionRow
                    {
                        Id = Guid.NewGuid().ToString("N"), KnowledgeId = merged.Id, Action = "apply",
                        MessageRecordId = "atomic-merge:" + string.Join("+", sources),
                        PreviousJson = JsonConvert.SerializeObject(before),
                        CurrentJson = JsonConvert.SerializeObject(merged), CreatedAtTicks = DateTime.Now.Ticks
                    };
                    replacementRows.Add(revision);
                    // Later InsertOrReplace in this transaction enriches the
                    // newly materialized rows with the exact merge proof.
                    replacementRows.AddRange(BuildAtomicFactRows(merged, revision.Id, revision.MessageRecordId).Cast<object>());
                }
                AppendMissingAtomicProjections(state, normalized, replacementRows);
                if (recovery != null)
                {
                    if (!string.Equals(recovery.ShopKey, shop.ShopKey, StringComparison.Ordinal))
                        throw new InvalidOperationException("导入恢复记录店铺身份不匹配。");
                    replacementRows.Add(new KnowledgeV2MetaRow
                    {
                        Key = PendingPortableImportKey,
                        Value = JsonConvert.SerializeObject(recovery, Formatting.None)
                    });
                }
                replacementRows.Add(new KnowledgeV2MetaRow
                {
                    Key = "schema_version",
                    Value = KnowledgeEngineV2Constants.DatabaseSchemaVersion.ToString()
                });
                var receipt = RemoteMutationReceipt(operationReceipt, "conflict_resolve");
                if (receipt != null) replacementRows.Add(receipt);
                // The compare-and-swap check and replacement remain under the repository
                // lock; the actual DELETE + INSERT + metadata write are now one SQLite
                // transaction, so a process crash cannot leave a partially cleared corpus.
                MarkCorpusMutation(state);
                state.Db.ReplaceRecordsInTransaction(
                    new List<Type> { typeof(KnowledgeV2RecordRow) },
                    replacementRows);
            }
            KnowledgeEngineV2Service.ReplaceSnapshot(seller,normalized);
            return true;
        }

        // Cross-store restore is a durable saga. The knowledge replacement and intent
        // commit atomically; the remaining operations are idempotent and replayable.
        internal static int ResumePortableImport(string seller)
        {
            var shop = ResolveShopRequired(seller);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            lock (PortableImportLocks.GetOrAdd(shop.ShopKey, _ => new object()))
            {
                string json;
                lock (state.Sync)
                {
                    var row = state.Db.ReadOneRecordStrict<KnowledgeV2MetaRow>(x => x.Key == PendingPortableImportKey);
                    json = row == null ? string.Empty : row.Value;
                }
                if (string.IsNullOrWhiteSpace(json)) return 0;
                var pending = JsonConvert.DeserializeObject<PortableImportRecovery>(json);
                if (pending == null || !string.Equals(pending.ShopKey, shop.ShopKey, StringComparison.Ordinal))
                    throw new InvalidDataException("知识包恢复日志损坏或店铺不匹配。");
                var restored = pending.FeedbackEvents == null || pending.FeedbackEvents.Count == 0 ? 0
                    : KnowledgeEngineV2FeedbackService.MergeBackupEvents(seller, pending.ShopKey, pending.FeedbackEvents);
                var settingsConflict = pending.TargetSettings != null
                    && !KnowledgeEngineV2Service.TryRestorePortableSettings(seller, pending.BeforeSettings, pending.TargetSettings);
                // Do not block the entire corpus forever on an intentional newer
                // operator setting. Record the conflict durably and preserve it.
                var status = settingsConflict ? "completed_settings_conflict_preserved" : "completed";
                if (settingsConflict) Log.Info("知识包恢复期间检索设置另有修改，已保留较新的设置。");
                lock (state.Sync)
                {
                    var current = state.Db.ReadOneRecordStrict<KnowledgeV2MetaRow>(x => x.Key == PendingPortableImportKey);
                    if (current == null || !string.Equals(current.Value, json, StringComparison.Ordinal))
                        throw new InvalidOperationException("知识包恢复日志已变化。");
                    state.Db.SaveRecordsInTransaction(new List<object>
                    {
                        new KnowledgeV2MetaRow { Key = PendingPortableImportKey, Value = string.Empty },
                        new KnowledgeV2MetaRow { Key = "last_portable_import_status", Value = status }
                    });
                }
                return restored;
            }
        }

        internal static string GetLastPortableImportStatus(string seller)
        {
            var state = GetState(ResolveShopRequired(seller));
            lock (state.Sync)
            {
                var row = state.Db.ReadOneRecordStrict<KnowledgeV2MetaRow>(x => x.Key == "last_portable_import_status");
                return row == null ? string.Empty : row.Value ?? string.Empty;
            }
        }

        public static string GetDatabasePath(string seller)
        {
            var shop = ResolveShopRequired(seller);
            return GetState(shop).Path;
        }

        internal static int CloseIdleDatabaseConnectionsForTesting(TimeSpan idle)
        {
            return CloseIdleDatabaseConnections(idle);
        }

        internal static void GetDatabaseConnectionCacheMetrics(out int repositoryStateCount, out int openConnectionCount)
        {
            repositoryStateCount = 0;
            openConnectionCount = 0;
            foreach (var pair in States.ToArray())
            {
                if (pair.Value == null || !pair.Value.IsValueCreated) continue;
                RepositoryState state;
                try { state = pair.Value.Value; }
                catch { continue; }
                repositoryStateCount++;
                if (!Monitor.TryEnter(state.Sync)) continue;
                try
                {
                    if (state.Db != null && state.Db.IsConnectionOpen) openConnectionCount++;
                }
                finally { Monitor.Exit(state.Sync); }
            }
        }

        private static int CloseIdleDatabaseConnections(TimeSpan idle)
        {
            var closed = 0;
            foreach (var pair in States.ToArray())
            {
                if (pair.Value == null || !pair.Value.IsValueCreated) continue;
                RepositoryState state;
                try { state = pair.Value.Value; }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("Knowledge V2 SQLite 连接缓存检查失败: " + ex.GetType().Name, 5);
                    continue;
                }

                // Repository methods hold state.Sync across each complete multi-query
                // operation. Skip busy states rather than closing between related reads
                // and writes; SQLiteHelper's own monitor is the final operation lease.
                if (!Monitor.TryEnter(state.Sync)) continue;
                try
                {
                    if (state.Db != null && state.Db.TryCloseIdleConnection(idle))
                        closed++;
                }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("Knowledge V2 SQLite 空闲连接回收失败: " + ex.GetType().Name, 10);
                }
                finally { Monitor.Exit(state.Sync); }
            }
            if (closed > 0)
                Log.Info("Knowledge V2 SQLite 空闲连接已安全回收: closed=" + closed
                    + ", timeout_seconds=" + Math.Max(0, (long)idle.TotalSeconds));
            return closed;
        }

        private static RepositoryState GetState(ShopContext shop)
        {
            if (shop == null) throw new ArgumentNullException(nameof(shop));
            return States.GetOrAdd(shop.ShopKey, _ => new Lazy<RepositoryState>(() =>
            {
                var root = Paths.GetKnowledgeRoot(shop);
                if (!Directory.Exists(root)) Directory.CreateDirectory(root);
                var path = Path.Combine(root, "knowledge-center-v2.db");
                var state = new RepositoryState { Path = path };
                state.Db = new SQLiteHelper(path, new List<Type>
                {
                    typeof(KnowledgeV2RecordRow),
                    typeof(KnowledgeV2MetaRow),
                    typeof(KnowledgeV2ManualEditRevisionRow),
                    typeof(KnowledgeV2AtomicFactRow),
                    typeof(KnowledgeV2StrategyRuleRow),
                    typeof(KnowledgeV2StrategyRuleHistoryRow)
                })
                {
                    ExternalOperationLock = state.Sync
                };
                return state;
            }, LazyThreadSafetyMode.ExecutionAndPublication)).Value;
        }

        private static void EnsureSchemaInitialized(RepositoryState state)
        {
            if (state == null) throw new ArgumentNullException("state");
            lock (state.Sync)
            {
                EnsureEvidenceColumns(state);
                EnsurePolicyColumn(state);
                state.Db.Execute("create index if not exists IX_KnowledgeV2ManualEditRevision_KnowledgeOrder on KnowledgeV2ManualEditRevisionRow(KnowledgeId,CreatedAtTicks,Id)");
                state.Db.Execute("create index if not exists IX_KnowledgeV2StrategyRule_ShopScope on KnowledgeV2StrategyRuleRow(ShopId,Scope,TargetId,Enabled)");
                state.Db.Execute("create index if not exists IX_KnowledgeV2StrategyRuleHistory_ShopRuleRevision on KnowledgeV2StrategyRuleHistoryRow(ShopId,RuleId,Revision)");
                var schema = state.Db.ReadOneRecordStrict<KnowledgeV2MetaRow>(x => x.Key == "schema_version");
                if (schema != null)
                {
                    int currentVersion;
                    if (!int.TryParse(schema.Value, out currentVersion) || currentVersion < 1)
                        throw new InvalidOperationException("Knowledge V2 schema_version 损坏，已停止写入以避免覆盖未知数据。");
                    if (currentVersion > KnowledgeEngineV2Constants.DatabaseSchemaVersion)
                        throw new InvalidOperationException("当前客户端不支持更高版本的 Knowledge V2 数据库，请先升级客户端。");
                    if (currentVersion == KnowledgeEngineV2Constants.DatabaseSchemaVersion)
                    {
                        EnsureV2CandidateStatesNormalized(state);
                        return;
                    }
                }
                // Knowledge Engine V2 is the only knowledge store. A new or older V2
                // database is initialized/upgraded in place; no external FAQ store,
                // legacy DTO, migration, mirror or fallback is read here.
                state.Db.SaveOneRecord(new KnowledgeV2MetaRow
                {
                    Key = "schema_version",
                    Value = KnowledgeEngineV2Constants.DatabaseSchemaVersion.ToString()
                });
                EnsureV2CandidateStatesNormalized(state);
            }
        }

        private static void EnsureEvidenceColumns(RepositoryState state)
        {
            // Existing V2 databases gain provenance columns in place. A missing
            // column is not interpreted as an empty successful migration until the
            // SQLite error explicitly confirms that the column already exists.
            foreach (var column in new[]
            {
                "EvidenceImageKnowledgeIdsJson",
                "EvidenceImageMessageRefsJson",
                "EvidenceOrderRefsJson"
            })
            {
                try { state.Db.Execute("alter table KnowledgeV2RecordRow add column " + column + " text"); }
                catch (Exception ex)
                {
                    if ((ex.Message ?? string.Empty).IndexOf("duplicate column name", StringComparison.OrdinalIgnoreCase) < 0)
                        throw;
                }
            }
        }


        private static void EnsurePolicyColumn(RepositoryState state)
        {
            try { state.Db.Execute("alter table KnowledgeV2RecordRow add column PolicyJson text"); }
            catch (Exception ex)
            {
                if ((ex.Message ?? string.Empty).IndexOf("duplicate column name", StringComparison.OrdinalIgnoreCase) < 0)
                    throw;
            }
        }

        internal static KnowledgeV2ResolvedStrategy ResolveStrategyForRecord(
            string seller, KnowledgeV2Record record, KnowledgeV2Query query)
        {
            if (record == null) throw new ArgumentNullException("record");
            var shop = ResolveShopRequired(seller);
            if (shop == null || !shop.HasStableSellerId || string.IsNullOrWhiteSpace(shop.ShopId))
                return new KnowledgeV2ResolvedStrategy
                {
                    IsValid = false, RejectionReason = "策略解析缺少稳定 ShopId"
                };

            if (query != null && !string.IsNullOrWhiteSpace(query.StrategyRulesLoadError))
                return new KnowledgeV2ResolvedStrategy
                {
                    IsValid = false, RejectionReason = "店铺策略读取失败，拒绝使用默认策略"
                };
            var productIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var categoryIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in record.ProductIds ?? new List<string>())
                if (!string.IsNullOrWhiteSpace(id)) productIds.Add(id.Trim());
            foreach (var entity in (record.Entities ?? new List<string>())
                .Concat(query == null ? Enumerable.Empty<string>() : (query.Entities ?? new List<string>())))
            {
                if (string.IsNullOrWhiteSpace(entity)) continue;
                if (entity.StartsWith("product:", StringComparison.OrdinalIgnoreCase))
                    productIds.Add(entity.Substring("product:".Length).Trim());
                else if (entity.StartsWith("category:", StringComparison.OrdinalIgnoreCase))
                    categoryIds.Add(entity.Substring("category:".Length).Trim());
            }

            var rules = query == null ? null : query.StrategyRules;
            if (rules == null)
                return new KnowledgeV2ResolvedStrategy
                {
                    IsValid = false, RejectionReason = "当前决策未加载店铺策略快照"
                };

            var resolved = KnowledgeV2StrategyResolver.Resolve(
                shop.ShopId, record.Policy, productIds, categoryIds, rules);
            return resolved;
        }

        // Strategy rules are stored in the same ShopId-scoped database as the
        // corpus, but in their own table so rule edits never rewrite knowledge rows.
        internal static List<KnowledgeV2StrategyRule> LoadStrategyRules(string seller)
        {
            var shop = ResolveShopRequired(seller);
            if (shop == null || !shop.HasStableSellerId || string.IsNullOrWhiteSpace(shop.ShopId))
                throw new InvalidOperationException("策略读取缺少稳定 ShopId，已拒绝跨店访问。");
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                return state.Db.ReadTableStrict<KnowledgeV2StrategyRuleRow>()
                    .Where(x => x != null && x.Enabled
                        && string.Equals(x.ShopId, shop.ShopId, StringComparison.Ordinal))
                    .Select(x =>
                    {
                        var policy = KnowledgeV2PolicyJson.Deserialize(x.PolicyJson);
                        if (string.IsNullOrWhiteSpace(x.PolicyHash)
                            || !string.Equals(x.PolicyHash, AtomicHash(x.PolicyJson ?? string.Empty), StringComparison.Ordinal))
                            policy = new KnowledgeV2RecordPolicy { Version = -1, RequireManualReview = true };
                        return new KnowledgeV2StrategyRule
                        {
                            ShopId = x.ShopId, Scope = x.Scope, TargetId = x.TargetId,
                            Revision = x.Revision, Enabled = true, Policy = policy
                        };
                    }).ToList();
            }
        }


        // Management-only view includes disabled tombstones so operators can
        // inspect and re-enable them. Runtime decisions must use LoadStrategyRules.
        internal static List<KnowledgeV2StrategyRule> LoadStrategyRulesForManagement(string seller)
        {
            var shop = ResolveShopRequired(seller);
            if (shop == null || !shop.HasStableSellerId || string.IsNullOrWhiteSpace(shop.ShopId))
                throw new InvalidOperationException("策略管理读取缺少稳定 ShopId，已拒绝跨店访问。");
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                return state.Db.ReadTableStrict<KnowledgeV2StrategyRuleRow>()
                    .Where(x => x != null && string.Equals(x.ShopId, shop.ShopId, StringComparison.Ordinal))
                    .Select(x =>
                    {
                        var policy = KnowledgeV2PolicyJson.Deserialize(x.PolicyJson);
                        if (string.IsNullOrWhiteSpace(x.PolicyHash)
                            || !string.Equals(x.PolicyHash, AtomicHash(x.PolicyJson ?? string.Empty), StringComparison.Ordinal))
                            policy = new KnowledgeV2RecordPolicy { Version = -1, RequireManualReview = true };
                        return new KnowledgeV2StrategyRule
                        {
                            ShopId = x.ShopId, Scope = x.Scope, TargetId = x.TargetId,
                            Revision = x.Revision, Enabled = x.Enabled, Policy = policy
                        };
                    }).ToList();
            }
        }

        // Immutable, shop-isolated strategy history. Runtime reads never consult this table.
        internal static List<KnowledgeV2StrategyRuleHistoryRow> LoadStrategyRuleHistory(string seller, string scope, string targetId)
        {
            var shop = ResolveShopRequired(seller);
            if (shop == null || !shop.HasStableSellerId || string.IsNullOrWhiteSpace(shop.ShopId))
                throw new InvalidOperationException("策略历史读取缺少稳定 ShopId，已拒绝跨店访问。");
            scope = (scope ?? string.Empty).Trim();
            targetId = (targetId ?? string.Empty).Trim();
            var ruleId = AtomicHash(shop.ShopId + "|" + scope + "|" + targetId);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                return state.Db.ReadTableStrict<KnowledgeV2StrategyRuleHistoryRow>()
                    .Where(x => x != null && string.Equals(x.ShopId, shop.ShopId, StringComparison.Ordinal)
                        && string.Equals(x.RuleId, ruleId, StringComparison.Ordinal))
                    .OrderByDescending(x => x.Revision)
                    .Take(100)
                    .ToList();
            }
        }

        internal static bool TryRestoreStrategyRuleRevision(
            string seller, string scope, string targetId, long sourceRevision, long expectedCurrentRevision,
            string operatorReference, out long newRevision, out string reason)
        {
            newRevision = 0;
            reason = string.Empty;
            var shop = ResolveShopRequired(seller);
            if (shop == null || !shop.HasStableSellerId || string.IsNullOrWhiteSpace(shop.ShopId))
            { reason = "缺少稳定 ShopId"; return false; }
            var ruleId = AtomicHash(shop.ShopId + "|" + (scope ?? string.Empty).Trim() + "|" + (targetId ?? string.Empty).Trim());
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            KnowledgeV2StrategyRuleHistoryRow snapshot;
            lock (state.Sync)
            {
                snapshot = state.Db.ReadTableStrict<KnowledgeV2StrategyRuleHistoryRow>()
                    .FirstOrDefault(x => x != null && string.Equals(x.ShopId, shop.ShopId, StringComparison.Ordinal)
                        && string.Equals(x.RuleId, ruleId, StringComparison.Ordinal) && x.Revision == sourceRevision);
            }
            if (snapshot == null || string.IsNullOrWhiteSpace(snapshot.PolicyJson)
                || string.IsNullOrWhiteSpace(snapshot.PolicyHash)
                || !string.Equals(snapshot.PolicyHash, AtomicHash(snapshot.PolicyJson), StringComparison.Ordinal))
            { reason = "历史策略快照不存在或完整性校验失败"; return false; }
            var policy = KnowledgeV2PolicyJson.Deserialize(snapshot.PolicyJson);
            if (policy == null || !policy.IsValid())
            { reason = "历史策略内容无效，拒绝回滚"; return false; }
            return TrySaveStrategyRule(seller, snapshot.Scope, snapshot.TargetId, policy,
                expectedCurrentRevision, operatorReference, snapshot.Enabled, out newRevision, out reason);
        }

        // Resolve an unsaved editor draft against the current enabled shop rules.
        // This is read-only: it never writes a revision or changes the runtime snapshot.
        internal static KnowledgeV2ResolvedStrategy PreviewStrategyRule(
            string seller, string scope, string targetId, KnowledgeV2RecordPolicy draft, bool enabled)
        {
            var shop = ResolveShopRequired(seller);
            if (shop == null || !shop.HasStableSellerId || string.IsNullOrWhiteSpace(shop.ShopId))
                return new KnowledgeV2ResolvedStrategy { IsValid = false, RejectionReason = "预览缺少稳定 ShopId" };
            scope = (scope ?? string.Empty).Trim();
            targetId = (targetId ?? string.Empty).Trim();
            if (scope != "shop_default" && scope != "product" && scope != "category")
                return new KnowledgeV2ResolvedStrategy { IsValid = false, RejectionReason = "不支持的策略范围" };
            if ((scope == "shop_default" && targetId.Length != 0)
                || (scope != "shop_default" && targetId.Length == 0))
                return new KnowledgeV2ResolvedStrategy { IsValid = false, RejectionReason = "策略目标 ID 无效" };

            var rules = LoadStrategyRules(seller);
            rules.RemoveAll(x => x != null && string.Equals(x.Scope, scope, StringComparison.Ordinal)
                && string.Equals(x.TargetId ?? string.Empty, targetId, StringComparison.Ordinal));
            if (enabled)
            {
                if (draft == null || !draft.IsValid())
                    return new KnowledgeV2ResolvedStrategy { IsValid = false, RejectionReason = "当前编辑的策略内容无效" };
                rules.Add(new KnowledgeV2StrategyRule
                {
                    ShopId = shop.ShopId, Scope = scope, TargetId = targetId,
                    Revision = 1, Enabled = true, Policy = draft
                });
            }
            var productIds = scope == "product" && enabled ? new[] { targetId } : Enumerable.Empty<string>();
            var categoryIds = scope == "category" && enabled ? new[] { targetId } : Enumerable.Empty<string>();
            return KnowledgeV2StrategyResolver.Resolve(shop.ShopId, null, productIds, categoryIds, rules);
        }

        // expectedRevision is the caller's last observed revision (zero for create).
        // A stale editor cannot overwrite a newer policy; disabling is a revisioned
        // tombstone so history and rollback remain possible.
        internal static bool TrySaveStrategyRule(
            string seller, string scope, string targetId, KnowledgeV2RecordPolicy policy,
            long expectedRevision, string operatorReference, bool enabled,
            out long newRevision, out string reason)
        {
            newRevision = 0;
            reason = string.Empty;
            var shop = ResolveShopRequired(seller);
            if (shop == null || !shop.HasStableSellerId || string.IsNullOrWhiteSpace(shop.ShopId))
            { reason = "缺少稳定 ShopId"; return false; }
            scope = (scope ?? string.Empty).Trim();
            targetId = (targetId ?? string.Empty).Trim();
            if (scope != "shop_default" && scope != "product" && scope != "category")
            { reason = "不支持的策略范围"; return false; }
            if ((scope == "shop_default" && targetId.Length != 0)
                || (scope != "shop_default" && (targetId.Length == 0 || targetId.Length > 160)))
            { reason = "策略目标标识无效"; return false; }
            if (expectedRevision < 0 || string.IsNullOrWhiteSpace(operatorReference)
                || operatorReference.Length > 160)
            { reason = "缺少有效的版本号或操作审计标识"; return false; }
            if (policy != null && (!policy.IsValid()
                || !string.Equals(string.IsNullOrEmpty(policy.StrategyScope) ? "shop_default" : policy.StrategyScope,
                    scope, StringComparison.Ordinal)
                || !string.Equals(policy.StrategyTargetId ?? string.Empty, targetId, StringComparison.Ordinal)))
            { reason = "策略内容无效或范围标识不一致"; return false; }
            if (enabled && policy == null)
            { reason = "启用策略必须提供有效策略内容"; return false; }

            var id = AtomicHash(shop.ShopId + "|" + scope + "|" + targetId);
            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var current = state.Db.ReadOneRecordStrict<KnowledgeV2StrategyRuleRow>(x => x.Id == id);
                if (current != null)
                {
                    if (!string.Equals(current.ShopId, shop.ShopId, StringComparison.Ordinal)
                        || !string.Equals(current.Scope, scope, StringComparison.Ordinal)
                        || !string.Equals(current.TargetId ?? string.Empty, targetId, StringComparison.Ordinal))
                    { reason = "策略主键与店铺/范围不一致"; return false; }
                    if (current.Revision <= 0 || string.IsNullOrWhiteSpace(current.PolicyHash)
                        || !string.Equals(current.PolicyHash, AtomicHash(current.PolicyJson ?? string.Empty), StringComparison.Ordinal))
                    { reason = "现有策略版本或完整性校验失败，拒绝覆盖"; return false; }
                }
                var actualRevision = current == null ? 0 : current.Revision;
                if (actualRevision != expectedRevision)
                { reason = "策略版本已变化，请重新加载后再保存"; return false; }

                var json = policy != null ? KnowledgeV2PolicyJson.Serialize(policy) : current == null ? null : current.PolicyJson;
                if (string.IsNullOrWhiteSpace(json))
                { reason = "策略序列化失败或缺少可保留的策略快照"; return false; }
                var next = new KnowledgeV2StrategyRuleRow
                {
                    Id = id, ShopId = shop.ShopId, Scope = scope, TargetId = targetId,
                    Revision = actualRevision + 1, PolicyJson = json,
                    PolicyHash = AtomicHash(json ?? string.Empty), Enabled = enabled,
                    UpdatedBy = operatorReference, UpdatedAtTicks = DateTime.UtcNow.Ticks
                };
                var history = new KnowledgeV2StrategyRuleHistoryRow
                {
                    Id = id + ":" + next.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ShopId = shop.ShopId, RuleId = id, Scope = scope, TargetId = targetId,
                    Revision = next.Revision, PolicyJson = next.PolicyJson,
                    PolicyHash = next.PolicyHash, Enabled = next.Enabled,
                    UpdatedBy = next.UpdatedBy, UpdatedAtTicks = next.UpdatedAtTicks
                };
                // Current state and immutable audit snapshot commit atomically. A
                // history write failure must never leave an unaudited live policy.
                state.Db.SaveRecordsInTransaction(new List<object> { next, history });
                newRevision = next.Revision;
                return true;
            }
        }

        // Batch enable/disable strategy rules as one shop-scoped transaction.
        // Every selected row is checked against the revision observed by the UI;
        // one stale, malformed, or cross-shop item rejects the entire batch.
        internal static bool TrySetStrategyRulesEnabledBatch(
            string seller, IList<KnowledgeV2StrategyRule> selectedRules, bool enabled,
            string operatorReference, out int updatedCount, out string reason)
        {
            updatedCount = 0;
            reason = string.Empty;
            if (selectedRules == null || selectedRules.Count == 0)
            { reason = "请至少选择一条策略"; return false; }
            operatorReference = (operatorReference ?? string.Empty).Trim();
            if (operatorReference.Length == 0 || operatorReference.Length > 160)
            { reason = "缺少有效的操作审计标识"; return false; }

            // Reject malformed caller input before touching shop state. Besides
            // keeping validation deterministic for the UI, this avoids resolving
            // seller identity for requests that can never be accepted.
            var validatedKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rule in selectedRules)
            {
                if (rule == null)
                { reason = "所选策略为空，已拒绝整批操作"; return false; }
                var scope = (rule.Scope ?? string.Empty).Trim();
                var targetId = (rule.TargetId ?? string.Empty).Trim();
                if ((scope != "shop_default" && scope != "product" && scope != "category")
                    || (scope == "shop_default" && targetId.Length != 0)
                    || (scope != "shop_default" && (targetId.Length == 0 || targetId.Length > 160))
                    || rule.Revision <= 0)
                { reason = "所选策略范围、目标或版本无效"; return false; }
                if (!validatedKeys.Add(scope + "\n" + targetId))
                { reason = "所选策略存在重复项，已拒绝整批操作"; return false; }
            }

            var shop = ResolveShopRequired(seller);
            if (shop == null || !shop.HasStableSellerId || string.IsNullOrWhiteSpace(shop.ShopId))
            { reason = "缺少稳定 ShopId"; return false; }

            var selected = new Dictionary<string, KnowledgeV2StrategyRule>(StringComparer.Ordinal);
            foreach (var rule in selectedRules)
            {
                if (rule == null || !string.Equals(rule.ShopId, shop.ShopId, StringComparison.Ordinal))
                { reason = "所选策略不属于当前店铺，已拒绝整批操作"; return false; }
                var scope = (rule.Scope ?? string.Empty).Trim();
                var targetId = (rule.TargetId ?? string.Empty).Trim();
                if ((scope != "shop_default" && scope != "product" && scope != "category")
                    || (scope == "shop_default" && targetId.Length != 0)
                    || (scope != "shop_default" && (targetId.Length == 0 || targetId.Length > 160))
                    || rule.Revision <= 0)
                { reason = "所选策略范围、目标或版本无效"; return false; }
                var id = AtomicHash(shop.ShopId + "|" + scope + "|" + targetId);
                if (selected.ContainsKey(id))
                { reason = "所选策略存在重复项，已拒绝整批操作"; return false; }
                selected.Add(id, rule);
            }

            var state = GetState(shop);
            EnsureSchemaInitialized(state);
            lock (state.Sync)
            {
                var writes = new List<object>();
                foreach (var pair in selected)
                {
                    var rule = pair.Value;
                    var current = state.Db.ReadOneRecordStrict<KnowledgeV2StrategyRuleRow>(x => x.Id == pair.Key);
                    if (current == null
                        || !string.Equals(current.ShopId, shop.ShopId, StringComparison.Ordinal)
                        || !string.Equals(current.Scope, rule.Scope, StringComparison.Ordinal)
                        || !string.Equals(current.TargetId ?? string.Empty, rule.TargetId ?? string.Empty, StringComparison.Ordinal))
                    { reason = "策略记录不存在或归属不一致；整批未修改"; return false; }
                    if (current.Revision != rule.Revision)
                    { reason = "至少一条策略版本已变化，请刷新列表后重试；整批未修改"; return false; }
                    if (current.Revision <= 0 || string.IsNullOrWhiteSpace(current.PolicyJson)
                        || string.IsNullOrWhiteSpace(current.PolicyHash)
                        || !string.Equals(current.PolicyHash, AtomicHash(current.PolicyJson), StringComparison.Ordinal))
                    { reason = "至少一条策略快照完整性校验失败；整批未修改"; return false; }
                    var policy = KnowledgeV2PolicyJson.Deserialize(current.PolicyJson);
                    if (policy == null || !policy.IsValid())
                    { reason = "至少一条策略内容无效；整批未修改"; return false; }
                    if (current.Enabled == enabled) continue;

                    var next = new KnowledgeV2StrategyRuleRow
                    {
                        Id = current.Id, ShopId = current.ShopId, Scope = current.Scope,
                        TargetId = current.TargetId, Revision = current.Revision + 1,
                        PolicyJson = current.PolicyJson, PolicyHash = current.PolicyHash,
                        Enabled = enabled, UpdatedBy = operatorReference, UpdatedAtTicks = DateTime.UtcNow.Ticks
                    };
                    var history = new KnowledgeV2StrategyRuleHistoryRow
                    {
                        Id = next.Id + ":" + next.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ShopId = next.ShopId, RuleId = next.Id, Scope = next.Scope, TargetId = next.TargetId,
                        Revision = next.Revision, PolicyJson = next.PolicyJson, PolicyHash = next.PolicyHash,
                        Enabled = next.Enabled, UpdatedBy = next.UpdatedBy, UpdatedAtTicks = next.UpdatedAtTicks
                    };
                    writes.Add(next);
                    writes.Add(history);
                }

                if (writes.Count > 0)
                {
                    // All selected rules and their immutable history snapshots move
                    // together. A single stale rule can never leave a partial batch.
                    state.Db.SaveRecordsInTransaction(writes);
                    updatedCount = writes.Count / 2;
                }
            }
            return true;
        }

        private static void EnsureV2CandidateStatesNormalized(RepositoryState state)
        {
            const string markerKey = "v2_candidate_state_normalized_version";
            var marker = state.Db.ReadOneRecordStrict<KnowledgeV2MetaRow>(x => x.Key == markerKey);
            if (marker != null && string.Equals(marker.Value, "1", StringComparison.Ordinal)) return;

            var nonProductionRecords = state.Db.ReadTableStrict<KnowledgeV2RecordRow>()
                .Select(FromRow)
                .Where(x => x != null && !KnowledgeV2AuthorityPolicy.IsProductionApproved(x))
                .ToList();
            // Normalize historical V2 rows in-place. No legacy store is read or written.
            var candidatesToNormalize = nonProductionRecords
                .Where(record => KnowledgeV2AuthorityPolicy.IsCandidate(record)
                    && (!string.Equals(record.Type, "learning_candidate", StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(record.Status, "candidate", StringComparison.OrdinalIgnoreCase))
                    && !string.Equals(record.Status, "disabled", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(record.Status, "deleted", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (candidatesToNormalize.Count > 0)
            {
                foreach (var record in candidatesToNormalize)
                {
                    record.Type = "learning_candidate";
                    record.Status = "candidate";
                    record.UpdatedAt = DateTime.Now;
                }
                MarkCorpusMutation(state);
                state.Db.SaveRecordsInTransaction(
                    candidatesToNormalize.Select(record => (object)ToRow(record)).ToList());
            }

            state.Db.SaveOneRecord(new KnowledgeV2MetaRow { Key = markerKey, Value = "1" });
        }

        private static KnowledgeV2Record CloneAndNormalize(KnowledgeV2Record source)
        {
            var clone = JsonConvert.DeserializeObject<KnowledgeV2Record>(JsonConvert.SerializeObject(source)) ?? new KnowledgeV2Record();
            // Replicating an existing cloud record is not a new edit. The normal
            // Save() path updates timestamps, but cloud replay must preserve them
            // or every 10-second poll causes a spurious revision/upload loop.
            var createdAt = clone.CreatedAt;
            var updatedAt = clone.UpdatedAt;
            var verifiedAt = clone.LastVerifiedAt;
            NormalizeForSave(clone);
            // Unknown timestamps are meaningful. Generating "now" on each replay
            // makes otherwise identical records diverge and fabricates verification.
            clone.CreatedAt = createdAt;
            clone.UpdatedAt = updatedAt;
            clone.LastVerifiedAt = verifiedAt;
            return clone;
        }

        private static List<string> AddPreferredAlias(
            IEnumerable<string> existing,
            string preferred,
            int max)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var preferredValue = (preferred ?? string.Empty).Trim();
            var preferredKey = KnowledgeEngineV2Semantics.Compact(preferredValue);
            if (preferredValue.Length > 0 && preferredKey.Length > 0 && seen.Add(preferredKey))
                result.Add(preferredValue);

            foreach (var item in existing ?? Enumerable.Empty<string>())
            {
                var value = (item ?? string.Empty).Trim();
                var key = KnowledgeEngineV2Semantics.Compact(value);
                if (value.Length == 0 || key.Length == 0 || !seen.Add(key)) continue;
                result.Add(value);
                if (result.Count >= Math.Max(1, max)) break;
            }
            return result;
        }

        private static void NormalizeForSave(KnowledgeV2Record record)
        {
            if (record.Policy != null && !record.Policy.IsValid())
                throw new InvalidOperationException("知识策略无效，请在知识中心重新配置。");
            if (string.IsNullOrWhiteSpace(record.Id)) record.Id = Guid.NewGuid().ToString("N");
            record.Type = KnowledgeEngineV2Semantics.NormalizeType(record.Type);
            record.Intent = KnowledgeEngineV2Semantics.NormalizeIntent(record.Intent);
            record.Predicate = KnowledgeEngineV2Semantics.NormalizePredicate(record.Predicate);
            record.RiskLevel = string.IsNullOrWhiteSpace(record.RiskLevel) ? "normal" : record.RiskLevel.Trim().ToLowerInvariant();
            record.Status = string.IsNullOrWhiteSpace(record.Status) ? "active" : record.Status.Trim().ToLowerInvariant();
            if (string.Equals(record.Status, "disabled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(record.Status, "deleted", StringComparison.OrdinalIgnoreCase))
                record.Enabled = false;
            record.Title = (record.Title ?? string.Empty).Trim();
            record.Subject = (record.Subject ?? string.Empty).Trim();
            record.Answer = (record.Answer ?? string.Empty).Trim();
            record.ShortAnswer = (record.ShortAnswer ?? string.Empty).Trim();
            record.Entities = NormalizeList(record.Entities, 24);
            record.Aliases = NormalizeList(record.Aliases, 48);
            record.Conditions = NormalizeList(record.Conditions, int.MaxValue);
            record.Exclusions = NormalizeList(record.Exclusions, int.MaxValue);
            record.RequiredContext = NormalizeList(record.RequiredContext, int.MaxValue);
            record.ProductIds = NormalizeList(record.ProductIds, int.MaxValue);
            record.EvidenceImageKnowledgeIds = NormalizeExactList(record.EvidenceImageKnowledgeIds, 32);
            record.EvidenceImageMessageRefs = NormalizeExactList(record.EvidenceImageMessageRefs, 32);
            record.EvidenceOrderRefs = NormalizeExactList(record.EvidenceOrderRefs, 32);
            record.Authority = Clamp(record.Authority);
            record.Confidence = Clamp(record.Confidence);
            if (record.CreatedAt == DateTime.MinValue) record.CreatedAt = DateTime.Now;
            record.UpdatedAt = DateTime.Now;
            // Only explicit evidence/approval paths may establish verification.
            // Generic save, import and sync must not invent a verified timestamp.
        }

        private static List<string> NormalizeList(IEnumerable<string> values, int max)
        {
            return (values ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(max)
                .ToList();
        }

        private static List<string> NormalizeExactList(IEnumerable<string> values, int max)
        {
            return (values ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.Ordinal)
                .Take(max)
                .ToList();
        }

        private static KnowledgeV2RecordRow ToRow(KnowledgeV2Record record)
        {
            return new KnowledgeV2RecordRow
            {
                Id = record.Id,
                Type = record.Type,
                Title = record.Title,
                Intent = record.Intent,
                Subject = record.Subject,
                Predicate = record.Predicate,
                EntitiesJson = JsonConvert.SerializeObject(record.Entities ?? new List<string>()),
                AliasesJson = JsonConvert.SerializeObject(record.Aliases ?? new List<string>()),
                Answer = record.Answer,
                ShortAnswer = record.ShortAnswer,
                ConditionsJson = JsonConvert.SerializeObject(record.Conditions ?? new List<string>()),
                ExclusionsJson = JsonConvert.SerializeObject(record.Exclusions ?? new List<string>()),
                RequiredContextJson = JsonConvert.SerializeObject(record.RequiredContext ?? new List<string>()),
                ProductIdsJson = JsonConvert.SerializeObject(record.ProductIds ?? new List<string>()),
                EvidenceImageKnowledgeIdsJson = JsonConvert.SerializeObject(record.EvidenceImageKnowledgeIds ?? new List<string>()),
                EvidenceImageMessageRefsJson = JsonConvert.SerializeObject(record.EvidenceImageMessageRefs ?? new List<string>()),
                EvidenceOrderRefsJson = JsonConvert.SerializeObject(record.EvidenceOrderRefs ?? new List<string>()),
                PolicyJson = KnowledgeV2PolicyJson.Serialize(record.Policy),
                RiskLevel = record.RiskLevel,
                SourceType = record.SourceType,
                SourceId = record.SourceId,
                Authority = record.Authority,
                Confidence = record.Confidence,
                UseCount = record.UseCount,
                AcceptedCount = record.AcceptedCount,
                CorrectionCount = record.CorrectionCount,
                WithdrawCount = record.WithdrawCount,
                Enabled = record.Enabled,
                Status = record.Status,
                CreatedAtTicks = record.CreatedAt.Ticks,
                UpdatedAtTicks = record.UpdatedAt.Ticks,
                LastVerifiedAtTicks = record.LastVerifiedAt.Ticks
            };
        }

        // Keep row-to-domain conversion in one compiled loop. This is also the
        // exact conversion path used by cold-start profiling; reflection per row
        // would materially overstate production conversion cost.
        internal static List<KnowledgeV2Record> ConvertSnapshotRows(IEnumerable<KnowledgeV2RecordRow> rows)
        {
            if (rows == null) return new List<KnowledgeV2Record>();
            var collection = rows as ICollection<KnowledgeV2RecordRow>;
            var records = new List<KnowledgeV2Record>(collection == null ? 0 : collection.Count);
            foreach (var row in rows)
            {
                var record = FromRow(row);
                if (record != null) records.Add(record);
            }
            return records;
        }

        private static KnowledgeV2Record FromRow(KnowledgeV2RecordRow row)
        {
            if (row == null) return null;
            return new KnowledgeV2Record
            {
                Id = row.Id,
                Type = row.Type,
                Title = row.Title,
                Intent = row.Intent,
                Subject = row.Subject,
                Predicate = row.Predicate,
                Entities = ParseList(row.EntitiesJson),
                Aliases = ParseList(row.AliasesJson),
                Answer = row.Answer,
                ShortAnswer = row.ShortAnswer,
                Conditions = ParseList(row.ConditionsJson),
                Exclusions = ParseList(row.ExclusionsJson),
                RequiredContext = ParseList(row.RequiredContextJson),
                ProductIds = ParseList(row.ProductIdsJson),
                EvidenceImageKnowledgeIds = ParseList(row.EvidenceImageKnowledgeIdsJson),
                EvidenceImageMessageRefs = ParseList(row.EvidenceImageMessageRefsJson),
                EvidenceOrderRefs = ParseList(row.EvidenceOrderRefsJson),
                Policy = KnowledgeV2PolicyJson.Deserialize(row.PolicyJson),
                RiskLevel = row.RiskLevel,
                SourceType = row.SourceType,
                SourceId = row.SourceId,
                Authority = row.Authority,
                Confidence = row.Confidence,
                UseCount = row.UseCount,
                AcceptedCount = row.AcceptedCount,
                CorrectionCount = row.CorrectionCount,
                WithdrawCount = row.WithdrawCount,
                Enabled = row.Enabled,
                Status = row.Status,
                CreatedAt = SafeDate(row.CreatedAtTicks),
                UpdatedAt = SafeDate(row.UpdatedAtTicks),
                LastVerifiedAt = SafeDate(row.LastVerifiedAtTicks)
            };
        }

        private static DateTime SafeDate(long ticks)
        {
            try { return ticks <= 0 ? DateTime.MinValue : new DateTime(ticks); }
            catch { return DateTime.MinValue; }
        }

        private static List<string> ParseList(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new List<string>();
            // Empty arrays are the normal representation for absent optional
            // metadata. Avoid invoking Json.NET for the majority of empty fields
            // in large corpora while preserving a fresh mutable List per record.
            if (json.Length == 2 && json[0] == '[' && json[1] == ']')
                return new List<string>();

            List<string> values;
            try
            {
                values = JsonConvert.DeserializeObject<List<string>>(json);
            }
            catch (Exception ex)
            {
                // A corrupt metadata field must not silently become an empty list:
                // callers could otherwise re-save a partial record or mark a partial
                // Knowledge V2 corpus as fully reviewed.
                throw new InvalidDataException(
                    "Knowledge V2记录包含无效的列表字段JSON，已中止读取以避免静默丢失知识元数据。",
                    ex);
            }

            if (values == null || values.Any(x => x == null))
                throw new InvalidDataException(
                    "Knowledge V2记录的列表字段为空值或包含null，已中止读取以保护原始数据。");

            return values;
        }


        private static ShopContext ResolveShopRequired(string seller)
        {
            seller = (seller ?? string.Empty).Trim();
            var current = ShopSettingsScope.Current;
            if (current != null)
            {
                // The AsyncLocal ShopKey is authoritative, but a caller must not be able
                // to pass another seller's data label while inheriting this scope. Accept
                // either the platform seller nick or the profile's display name; reject
                // mismatches instead of silently reading/writing the scoped shop's corpus.
                if (seller.Length > 0
                    && !DirectOrderIdentityResolver.IdentityEquals(current.SellerNick, seller)
                    && !DirectOrderIdentityResolver.IdentityEquals(current.DisplayName, seller))
                    throw new InvalidOperationException(
                        "Knowledge Center V2卖家身份与当前ShopKey作用域不匹配，已拒绝跨店访问。");
                return current;
            }
            var shop = ShopContextLocator.ResolveBySellerNick(seller);
            if (shop == null) throw new InvalidOperationException("Knowledge Center V2无法确定当前店铺身份。");
            return shop;
        }

        private static double Clamp(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return 0;
            return Math.Max(0, Math.Min(1, value));
        }
    }
}
