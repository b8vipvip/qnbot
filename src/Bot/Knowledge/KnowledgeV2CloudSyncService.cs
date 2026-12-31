using Bot.ChromeNs;
using Bot.ShopScope;
using BotLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Bot
{
    public partial class App
    {
        private readonly object _knowledgeV2CloudSyncBootstrap =
            Knowledge.KnowledgeV2CloudSyncService.InitializeForApp();
    }
}

namespace Bot.Knowledge
{
    internal static class KnowledgeV2CloudSyncService
    {
        private const string SyncPreferenceScope = "shop-cloud";
        private const string SyncPreferenceEnabledKey = "KnowledgeCloudSyncEnabled";

        internal static bool IsEnabledForShop(ShopContext shop)
        {
            if (shop == null) return false;
            using (ShopSettingsScope.Enter(shop))
            {
                return string.Equals(
                    BotLib.Db.Sqlite.PersistentParams.GetParam2Key(
                        SyncPreferenceEnabledKey, SyncPreferenceScope, "false"),
                    "true",
                    StringComparison.OrdinalIgnoreCase);
            }
        }

        // Read-only, process-local last attempt status for the explicitly selected shop.
        internal static string GetStrategySyncStatus(ShopContext shop)
        {
            if (shop == null || !IsEnabledForShop(shop)) return "disabled";
            State state;
            if (!States.TryGetValue(shop.ShopKey, out state)) return "not_started";
            lock (state.SyncRoot)
            {
                State current;
                if (Volatile.Read(ref state.EvictWhenIdle) != 0
                    || !States.TryGetValue(shop.ShopKey, out current) || !ReferenceEquals(current, state))
                    return "not_started";
                return state.StrategySyncStatus;
            }
        }

        internal static void SetEnabledForShop(ShopContext shop, bool enabled, bool queueSync)
        {
            if (shop == null) return;
            using (ShopSettingsScope.Enter(shop))
            {
                BotLib.Db.Sqlite.PersistentParams.TrySaveParam2Key(
                    SyncPreferenceEnabledKey, SyncPreferenceScope, enabled ? "true" : "false");
            }
            if (enabled)
            {
                if (queueSync) QueueSync(shop);
            }
            else
            {
                EvictStateForShop(shop.ShopKey);
            }
        }

        private const string SettingsScope = "knowledge-v2-cloud";
        private const string RevisionKey = "KnowledgeV2CloudRevision";
        private const string FingerprintKey = "KnowledgeV2CloudFingerprint";
        private const string BaselineKey = "KnowledgeV2CloudRecordBaseline";
        private const int MaxCachedCloudSyncStates = 32;
        private const int MaxCachedBaselineRecords = 100000;
        private const long MaxCachedBaselineBytes = 64L * 1024 * 1024;
        private const int MaxCachedBaselineRecordsPerShop = 40000;
        private const long MaxCachedBaselineBytesPerShop = 16L * 1024 * 1024;
        private const int MaxBaselineJsonCharactersToLoad = 12 * 1024 * 1024;

        internal struct BaselineEntry
        {
            // Store both 128-bit hashes in one string and keep the value inline in
            // Dictionary buckets. This avoids a second string object and one heap
            // object per record across every active shop.
            public string CombinedHash;
            public bool HasContentHash { get { return !string.IsNullOrEmpty(CombinedHash) && CombinedHash.Length >= 32; } }
            public bool HasTransportHash { get { return CombinedHash != null && CombinedHash.Length == 64; } }
            public string ContentHash { get { return HasContentHash ? CombinedHash.Substring(0, 32) : string.Empty; } }
            public bool ContentHashEquals(string value)
            {
                return HasContentHash && value != null && value.Length == 32
                    && string.CompareOrdinal(CombinedHash, 0, value, 0, 32) == 0;
            }
            public bool TransportHashEquals(string value)
            {
                return HasTransportHash && value != null && value.Length == 32
                    && string.CompareOrdinal(CombinedHash, 32, value, 0, 32) == 0;
            }
        }

        private sealed class State
        {
            public readonly object SyncRoot = new object();
            public int Syncing;
            public int EvictWhenIdle;
            public int Revision;
            public string Fingerprint = string.Empty;
            // One dictionary shares the ID keys for semantic three-way merge and
            // transport delta detection. Two full dictionaries doubled key/object
            // overhead for every record in every active shop.
            public Dictionary<string,BaselineEntry> Baseline = new Dictionary<string,BaselineEntry>(StringComparer.Ordinal);
            public bool BaselinePersisted;
            // Oversized baselines remain represented by the durable revision/fingerprint
            // checkpoint, but are intentionally not retained in RAM. Such shops use a
            // verified full snapshot instead of transport-delta optimization.
            public bool BaselineCacheSkipped;
            public long LastAccessUtcTicks = DateTime.UtcNow.Ticks;
            public string TransportDigest = "";
            public string ShopRef = string.Empty;
            public DateTime? LastAttemptUtc;
            public DateTime? LastSuccessUtc;
            public string LastStatus = "not_started";
            public int ConsecutiveFailures;
            public DateTime RetryAfterUtc;
            public int LastLocalRecordCount;
            public int LastCloudRecordCount;
            public string LastLocalFingerprintPrefix = string.Empty;
            public string LastCloudFingerprintPrefix = string.Empty;
            public bool LastConverged;
            public string FeedbackStatus = "not_started";
            public string StrategySyncStatus = "not_started";
        }
        private static readonly ShopScopedPathProvider Paths = new ShopScopedPathProvider();
        private static readonly ShopProfileStore Profiles = new ShopProfileStore(Paths);
        private const int MaxConcurrentCloudSyncs = 2;
        private static readonly SemaphoreSlim CloudSyncSlots =
            new SemaphoreSlim(MaxConcurrentCloudSyncs, MaxConcurrentCloudSyncs);
        private static readonly ConcurrentDictionary<string, State> States = new ConcurrentDictionary<string, State>(StringComparer.Ordinal);
        private static Timer _timer;
        private static Timer _cacheTrimTimer;
        private static int _queueRotation;
        private static int _initialized;

        public static object InitializeForApp()
        {
            if (Interlocked.Exchange(ref _initialized,1)==0)
            {
                _timer=new Timer(_=>QueueAll(),null,9000,10000);
                _cacheTrimTimer = new Timer(_ => TrimStateCache(null), null,
                    TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));
                Log.Info("Knowledge V2 云同步服务已启动：按 ShopId/客户端令牌隔离，并启用全局基线 LRU 内存预算。");
            }
            return new object();
        }

        private static void QueueAll()
        {
            IList<ShopProfile> profiles;
            try { profiles = Profiles.GetAll(); }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Knowledge V2 云同步读取店铺列表失败：" + ex.Message, 10);
                return;
            }

            // A damaged/removed profile or one shop's bad local settings must not abort
            // the timer pass and starve every later ShopKey in the same process.
            var retainedShopKeys = new HashSet<string>(StringComparer.Ordinal);
            var profileList = (profiles ?? new List<ShopProfile>()).Where(x => x != null).ToList();
            // Rotate the first profile on every pass. With a global sync-slot limit,
            // a stable profile order would otherwise let the first two shops starve
            // every later shop whenever their syncs remain continuously due.
            var startIndex = profileList.Count == 0 ? 0
                : (int)((uint)Interlocked.Increment(ref _queueRotation) % (uint)profileList.Count);
            for (var profileOffset = 0; profileOffset < profileList.Count; profileOffset++)
            {
                var profile = profileList[(startIndex + profileOffset) % profileList.Count];
                try
                {
                    var shop = profile.ToContext();
                    if (shop != null && shop.HasStableSellerId)
                    {
                        var shopKey = (shop.ShopKey ?? string.Empty).Trim();
                        if (shopKey.Length > 0) retainedShopKeys.Add(shopKey);
                        using (ShopSettingsScope.Enter(shop))
                            KnowledgeEngineV2Repository.ResumePortableImport(shop.DisplayName);
                    }
                    Queue(shop);
                }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("Knowledge V2 云同步跳过异常店铺并继续处理其他店铺："
                        + ex.Message, 10);
                }
            }
            foreach (var stateKey in States.Keys.ToArray())
                if (!retainedShopKeys.Contains(stateKey))
                    EvictStateForShop(stateKey);
        }
        private static void Queue(ShopContext shop)
        {
            if (shop == null) return;
            if (!shop.HasStableSellerId)
            {
                // Nickname fallback ShopKeys are compatibility identities, not durable
                // cloud ownership. Never sync a corpus that can be reassigned by a nick change.
                EvictStateForShop(shop.ShopKey);
                Log.ErrorWithMaxCount("Knowledge V2 云同步拒绝缺少稳定卖家身份的店铺，等待千牛 TargetId 确认: shop="
                    + shop.ShopKey, 10);
                return;
            }
            if (!IsEnabledForShop(shop) || !ShopTokenBindingService.ShouldAttemptSync(shop))
            {
                EvictStateForShop(shop.ShopKey);
                return;
            }
            var state=States.GetOrAdd(shop.ShopKey,_=>LoadState(shop));
            lock (state.SyncRoot)
                if (state.RetryAfterUtc > DateTime.UtcNow) return;
            TrimStateCache(shop.ShopKey);
            if(!TryAcquireState(shop.ShopKey,state)) return;
            TrimStateCache(shop.ShopKey);
            lock(state.SyncRoot)
            {
                state.LastAttemptUtc=DateTime.UtcNow;
                state.LastStatus="running";
                state.LastConverged=false;
            }
            WriteDiagnosticsSnapshot();
            Task.Run(async()=>
            {
                try
                {
                    await SyncOnce(shop,state);
                    lock(state.SyncRoot)
                    {
                        state.ConsecutiveFailures = 0;
                        state.RetryAfterUtc = DateTime.MinValue;
                    }
                }
                catch(Exception ex)
                {
                    int delaySeconds;
                    lock(state.SyncRoot)
                    {
                        state.LastStatus="failed";
                        state.ConsecutiveFailures = Math.Min(6, state.ConsecutiveFailures + 1);
                        delaySeconds = Math.Min(300, 10 * (1 << state.ConsecutiveFailures));
                        state.RetryAfterUtc = DateTime.UtcNow.AddSeconds(delaySeconds);
                    }
                    Log.ErrorWithMaxCount("Knowledge V2 云同步失败："+Safe(ex.Message,260)
                        + ", shopRef=" + MyWebSocketServer.DiagnosticRef("shop", shop.ShopKey)
                        + ", retryAfterSeconds=" + delaySeconds,20);
                }
                finally
                {
                    ReleaseStateAfterSync(shop.ShopKey,state);
                    WriteDiagnosticsSnapshot();
                }
            });
        }
        internal static void QueueSync(ShopContext shop)
        {
            Queue(shop);
        }

        internal static async Task<bool> SyncNowAsync(ShopContext shop)
        {
            if (shop == null) throw new ArgumentNullException(nameof(shop));
            if (!shop.HasStableSellerId)
                throw new InvalidOperationException("当前店铺缺少稳定卖家身份，已阻止 Knowledge V2 云同步；请先确认千牛 TargetId。");
            SetEnabledForShop(shop, true, false);
            var state = States.GetOrAdd(shop.ShopKey, _ => LoadState(shop));
            TrimStateCache(shop.ShopKey);
            var acquired = false;
            for (var i = 0; i < 80; i++)
            {
                if (TryAcquireState(shop.ShopKey,state))
                {
                    acquired = true;
                    break;
                }
                if (Volatile.Read(ref state.Syncing) == -1
                    || Volatile.Read(ref state.EvictWhenIdle) != 0)
                {
                    State current;
                    if (!States.TryGetValue(shop.ShopKey,out current) || !ReferenceEquals(current,state))
                        state = States.GetOrAdd(shop.ShopKey, _ => LoadState(shop));
                }
                await Task.Delay(125).ConfigureAwait(false);
            }
            if (!acquired)
                throw new InvalidOperationException("本店 Knowledge V2 正在同步，请稍后重试。");

            TrimStateCache(shop.ShopKey);
            lock (state.SyncRoot)
            {
                state.LastAttemptUtc = DateTime.UtcNow;
                state.LastStatus = "running";
                state.LastConverged = false;
            }
            WriteDiagnosticsSnapshot();
            try
            {
                await SyncOnce(shop, state).ConfigureAwait(false);
                lock (state.SyncRoot)
                {
                    if (state.LastStatus == "credentials_missing")
                        throw new InvalidOperationException("本店云同步缺少有效服务端地址或令牌。");
                    return state.LastStatus == "synced" && state.LastConverged;
                }
            }
            catch (Exception ex)
            {
                lock (state.SyncRoot) state.LastStatus = "failed";
                Log.ErrorWithMaxCount("Knowledge V2 手动云同步失败: " + Safe(ex.Message, 260), 10);
                throw;
            }
            finally
            {
                ReleaseStateAfterSync(shop.ShopKey,state);
                WriteDiagnosticsSnapshot();
            }
        }

        private static bool TryAcquireState(string shopKey, State state)
        {
            if (state == null || Volatile.Read(ref state.EvictWhenIdle) != 0) return false;
            // Bound concurrent full-snapshot materialization. Oversized shops can fall
            // back to full reads, so limiting active syncs also bounds transient memory.
            if (!CloudSyncSlots.Wait(0)) return false;
            if (Volatile.Read(ref state.EvictWhenIdle) != 0
                || Interlocked.CompareExchange(ref state.Syncing, 1, 0) != 0)
            {
                CloudSyncSlots.Release();
                return false;
            }
            if (Volatile.Read(ref state.EvictWhenIdle) != 0)
            {
                Interlocked.Exchange(ref state.Syncing, 0);
                CloudSyncSlots.Release();
                TryRemoveEvictedState(shopKey,state);
                return false;
            }
            State current;
            if (!States.TryGetValue(shopKey, out current) || !ReferenceEquals(current, state))
            {
                Interlocked.Exchange(ref state.Syncing, 0);
                CloudSyncSlots.Release();
                return false;
            }
            TouchState(state);
            return true;
        }

        private static void EvictStateForShop(string shopKey)
        {
            shopKey = (shopKey ?? string.Empty).Trim();
            if (shopKey.Length == 0) return;
            State state;
            if (!States.TryGetValue(shopKey,out state) || state == null) return;
            EvictStateIfCurrent(shopKey, state);
        }

        private static void EvictStateIfCurrent(string shopKey, State state)
        {
            State current;
            if (!States.TryGetValue(shopKey, out current) || !ReferenceEquals(current, state)) return;
            if (Interlocked.CompareExchange(ref state.Syncing, -1, 0) == 0)
            {
                RemoveStateIfCurrent(shopKey,state);
                return;
            }
            Interlocked.Exchange(ref state.EvictWhenIdle, 1);
            TryRemoveEvictedState(shopKey,state);
        }

        private static void ReleaseStateAfterSync(string shopKey, State state)
        {
            if (state == null) return;
            Interlocked.Exchange(ref state.Syncing, 0);
            CloudSyncSlots.Release();
            TouchState(state);
            TryRemoveEvictedState(shopKey,state);
            TrimStateCache(null);
        }

        private static void TryRemoveEvictedState(string shopKey, State state)
        {
            if (state == null || Volatile.Read(ref state.EvictWhenIdle) == 0) return;
            if (Interlocked.CompareExchange(ref state.Syncing, -1, 0) != 0) return;
            // Keep the eviction marker set for any stale references to this state.
            RemoveStateIfCurrent(shopKey,state);
        }

        private static void RemoveStateIfCurrent(string shopKey, State state)
        {
            ((ICollection<KeyValuePair<string,State>>)States).Remove(
                new KeyValuePair<string,State>(shopKey,state));
        }

        private static bool KeepCurrentCorpusSyncState(string shopKey, State state)
        {
            State current;
            if (Volatile.Read(ref state.EvictWhenIdle) == 0
                && Volatile.Read(ref state.Syncing) == 1
                && States.TryGetValue(shopKey, out current) && ReferenceEquals(current, state)
                && Volatile.Read(ref state.EvictWhenIdle) == 0)
                return true;

            lock (state.SyncRoot)
            {
                state.LastConverged = false;
                state.LastStatus = "sync_state_retired";
            }
            return false;
        }

        private static async Task SyncOnce(ShopContext shop,State state)
        {
            using(ShopSettingsScope.Enter(shop))
            {
                KnowledgeEngineV2Repository.ResumePortableImport(shop.DisplayName);
                var connection=new ShopControlPlaneConnectionStore(shop,Paths);
                string token,error;
                var url=connection.GetServerUrl();
                if(!connection.TryGetToken(out token,out error)||string.IsNullOrWhiteSpace(url)||string.IsNullOrWhiteSpace(token))
                {
                    lock(state.SyncRoot)
                    {
                        state.LastStatus="credentials_missing";
                        state.StrategySyncStatus="credentials_missing";
                    }
                    return;
                }

                // Statistics sync is independent of knowledge revision conflicts. A failed
                // feedback request does not prevent the knowledge snapshot from syncing.
                try
                {
                    await SyncFeedbackOnce(shop, url, token, state).ConfigureAwait(false);
                    if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                    lock (state.SyncRoot) state.FeedbackStatus = "synced";
                }
                catch (Exception ex)
                {
                    lock (state.SyncRoot) state.FeedbackStatus = "failed";
                    Log.ErrorWithMaxCount("Knowledge V2 反馈同步失败：" + Safe(ex.Message, 180), 10);
                }

                // Immutable revision/rollback history sync has its own durable
                // cursor. A history outage cannot prevent the active corpus sync.
                try { await SyncRevisionHistoryOnce(shop, url, token, state).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("Knowledge V2修订历史同步失败：" + Safe(ex.Message, 180), 10);
                }

                // Shop policy snapshots are append-only and synced independently
                // from record edits. A stale/equal-revision conflict is rejected by
                // the repository instead of silently replacing a local policy.
                if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                lock (state.SyncRoot) state.StrategySyncStatus = "syncing";
                try
                {
                    var strategyStatus = await SyncStrategyHistoryOnce(shop, url, token, state).ConfigureAwait(false);
                    if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                    lock (state.SyncRoot) state.StrategySyncStatus = strategyStatus;
                }
                catch (KnowledgeEngineV2Repository.StrategySyncConflictException)
                {
                    if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                    lock (state.SyncRoot) state.StrategySyncStatus = "conflict";
                    Log.ErrorWithMaxCount("Knowledge V2策略历史同步冲突，保留本地版本待处理", 10);
                }
                catch (Exception)
                {
                    if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                    lock (state.SyncRoot) state.StrategySyncStatus = "failed";
                    // Exception messages can contain policy text or a remote response body.
                    Log.ErrorWithMaxCount("Knowledge V2策略历史同步失败", 10);
                }

                if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;

                // Maintenance is bounded and independent of corpus authority.
                // A failure must not prevent the active snapshot from syncing.
                try { KnowledgeEngineV2Repository.CompactHistoricalAtomicProjections(shop.DisplayName); }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("Knowledge V2历史原子投影清理失败：" + ex.GetType().Name, 10);
                }

                var local=KnowledgeEngineV2Repository.LoadAll(shop.DisplayName);
                var localFingerprint=Fingerprint(local);
                // Upgrade an older aggregate-only checkpoint only when the local
                // snapshot is provably identical to the acknowledged server state.
                if (state.Baseline.Count == 0 && !state.BaselineCacheSkipped
                    && localFingerprint == state.Fingerprint)
                    state.Baseline = BuildRecordBaseline(local, ValidTransportDigest(state.TransportDigest));
                // An acknowledged local snapshot can already contain independently
                // generated duplicate evidence IDs. Repair those deletes before uploading.
                var normalizedLocal = NormalizeEvidenceDeletes(local, DeletedEvidenceKeys(local));
                if (!string.Equals(Fingerprint(normalizedLocal), localFingerprint, StringComparison.Ordinal))
                {
                    Backup(shop, local, state.Revision);
                    if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                    if (!KnowledgeEngineV2Repository.TryReplaceAllIfUnchanged(
                        shop.DisplayName, localFingerprint, normalizedLocal))
                    {
                        lock(state.SyncRoot) state.LastStatus = "local_changed_during_delete_reconciliation";
                        return;
                    }
                    local = KnowledgeEngineV2Repository.LoadAll(shop.DisplayName);
                    localFingerprint = Fingerprint(local);
                }
                lock(state.SyncRoot)
                {
                    state.LastLocalRecordCount=local.Count;
                    state.LastLocalFingerprintPrefix=FingerprintPrefix(localFingerprint);
                    state.LastCloudFingerprintPrefix=FingerprintPrefix(state.Fingerprint);
                    state.LastCloudRecordCount=0;
                    state.LastConverged=false;
                }
                var payload=new JObject { ["revision"]=state.Revision };
                if(state.Revision==0 || !string.Equals(localFingerprint,state.Fingerprint,StringComparison.Ordinal))
                    payload["records"]=JArray.FromObject(local);

                ServicePointManager.SecurityProtocol|=SecurityProtocolType.Tls12;
                using(var handler=new HttpClientHandler{UseProxy=true,Proxy=WebRequest.DefaultWebProxy})
                using(var http=new HttpClient(handler))
                {
                    http.Timeout=TimeSpan.FromSeconds(45);
                    var root=await TryPagedSync(shop,url,token,http,state,local,localFingerprint).ConfigureAwait(false);
                    // A disable/removal during the request retires the local owner.
                    // Do not apply a late response or fall back to a second request.
                    if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                    if(root==null)
                    {
                        try
                        {
                            using(var response=await ShopRuntimeCredentialAuthority.SendWithUnauthorizedRecoveryAsync(
                                shop,
                                token,
                                async requestToken =>
                                {
                                    using(var request=new HttpRequestMessage(HttpMethod.Post,url.TrimEnd('/')+"/api/runtime/v1/bot-web/knowledge-v2-sync"))
                                    {
                                        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",requestToken);
                                        request.Headers.TryAddWithoutValidation("X-Shop-Id",shop.ShopId);
                                        request.Headers.TryAddWithoutValidation("X-Shop-Key",shop.ShopId);
                                        request.Headers.TryAddWithoutValidation("User-Agent","qianniu-knowledge-v2-cloud/1.0");
                                        request.Content=new StringContent(payload.ToString(Formatting.None),Encoding.UTF8,"application/json");
                                        // Also runs for a retry that follows a credential refresh.
                                        if (!KeepCurrentCorpusSyncState(shop.ShopKey, state))
                                            throw new OperationCanceledException("Knowledge V2 旧版同步已停用。");
                                        return await http.SendAsync(request).ConfigureAwait(false);
                                    }
                                }))
                            {
                                var body=await response.Content.ReadAsStringAsync();
                                if(!response.IsSuccessStatusCode) throw new Exception("HTTP "+(int)response.StatusCode+" "+Safe(body,200));
                                root=JObject.Parse(body);
                            }
                        }
                        catch (OperationCanceledException) when (!KeepCurrentCorpusSyncState(shop.ShopKey, state))
                        {
                            return;
                        }
                    }
                    {
                        if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                        var revisionToken=root["revision"];
                        var recordsToken=root["records"] as JArray;
                        if(revisionToken==null || revisionToken.Type!=JTokenType.Integer || recordsToken==null)
                            throw new InvalidOperationException("Knowledge V2 云端响应缺少有效 revision/records，已保留同步检查点。");
                        var cloudRevision=revisionToken.Value<int>();
                        if(cloudRevision<0)
                            throw new InvalidOperationException("Knowledge V2 云端 revision 无效。");
                        var records=recordsToken.ToObject<List<KnowledgeV2Record>>();
                        if(records==null || records.Any(x=>x==null))
                            throw new InvalidOperationException("Knowledge V2 云端 records 无效。");
                        var cloudFingerprint=Fingerprint(records);
                        var snapshotAcknowledged=string.Equals(cloudFingerprint,localFingerprint,StringComparison.Ordinal);
                        var syncWarning = root["sync_warning"] as JObject;
                        var missingTombstones = syncWarning != null
                            && (string.Equals((string)syncWarning["code"], "missing_tombstones", StringComparison.Ordinal)
                                || string.Equals((string)syncWarning["code"], "cloud_delete_wins", StringComparison.Ordinal));

                        if(missingTombstones && cloudRevision == state.Revision)
                        {
                            // The server refused a Windows full-snapshot replacement because
                            // the snapshot omitted cloud IDs without tombstones or attempted to
                            // resurrect a cloud-deleted record. Reconcile from the authoritative
                            // cloud snapshot and preserve local-only/stale facts as disabled
                            // conflict candidates. Never retry the unsafe snapshot as an overwrite.
                            var latestLocal = KnowledgeEngineV2Repository.LoadAll(shop.DisplayName);
                            var latestFingerprint = Fingerprint(latestLocal);
                            var merged = MergeCloudAndLocal(records, latestLocal, preserveLocalOnly: true, baseline: state.Baseline);
                            var mergedFingerprint = Fingerprint(merged);
                            if(!string.Equals(mergedFingerprint, latestFingerprint, StringComparison.Ordinal))
                            {
                                var backup = Backup(shop, latestLocal, cloudRevision);
                                if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                                if(!KnowledgeEngineV2Repository.TryReplaceAllIfUnchanged(
                                    shop.DisplayName, latestFingerprint, merged))
                                {
                                    lock(state.SyncRoot) state.LastStatus = "local_changed_during_tombstone_recovery";
                                    Log.Info("Knowledge V2检测到本地快照缺少云端记录且本地同时变化，本轮不覆盖并等待重试: shopRef="
                                        + MyWebSocketServer.DiagnosticRef("shop", shop.ShopKey));
                                    return;
                                }
                                var conflictCountToken = syncWarning["missing_count"] ?? syncWarning["conflict_count"];
                                var conflictCount = conflictCountToken == null ? 0 : (int)conflictCountToken;
                                Log.Info("Knowledge V2已应用云端删除墓碑优先规则并从权威快照恢复本地记录: shopRef="
                                    + MyWebSocketServer.DiagnosticRef("shop", shop.ShopKey)
                                    + ", tombstone_conflicts=" + conflictCount
                                    + ", cloud_records=" + records.Count
                                    + ", merged_records=" + merged.Count
                                    + ", backup=" + Path.GetFileName(backup));
                            }

                            if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                            PersistState(shop, state, cloudRevision, cloudFingerprint, records, (string)root["transport_digest"]);
                            var recoveredLocal = KnowledgeEngineV2Repository.LoadAll(shop.DisplayName);
                            var recoveredFingerprint = Fingerprint(recoveredLocal);
                            lock(state.SyncRoot)
                            {
                                state.LastLocalRecordCount = recoveredLocal.Count;
                                state.LastCloudRecordCount = records.Count;
                                state.LastLocalFingerprintPrefix = FingerprintPrefix(recoveredFingerprint);
                                state.LastCloudFingerprintPrefix = FingerprintPrefix(cloudFingerprint);
                                state.LastConverged = string.Equals(recoveredFingerprint, cloudFingerprint, StringComparison.Ordinal);
                                state.LastSuccessUtc = DateTime.UtcNow;
                                state.LastStatus = state.LastConverged ? "synced" : "merge_pending_push";
                            }
                            return;
                        }

                        if(cloudRevision<state.Revision)
                        {
                            // A confirmed token rebind or server-side state reset can
                            // legitimately create a fresh cloud revision namespace while
                            // this shop's local corpus remains intact. Back up the full local
                            // corpus, reset only the local sync checkpoint, then let the next
                            // poll re-negotiate from revision 0. If the server still has data,
                            // runtime_sync returns it and the normal merge path preserves both
                            // local-only facts and cloud facts as disabled conflict candidates.
                            var previousRevision=state.Revision;
                            var rollbackBackup=Backup(shop,local,cloudRevision);
                            if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                            PersistState(shop,state,0,string.Empty);
                            lock(state.SyncRoot)
                            {
                                state.LastCloudRecordCount=records==null?0:records.Count;
                                state.LastConverged=false;
                                state.LastStatus="cloud_revision_reset_reconcile";
                            }
                            Log.Info("Knowledge V2 检测到云端 revision 命名空间重置，已备份本地语料并重置同步检查点；下一轮将重新协商而非覆盖: shopRef="
                                +MyWebSocketServer.DiagnosticRef("shop",shop.ShopKey)
                                +", local_revision="+previousRevision+", cloud_revision="+cloudRevision
                                +", backup="+Path.GetFileName(rollbackBackup));
                            return;
                        }
                        // A higher revision can be the acknowledgement of our own upload, not
                        // a competing cloud edit. Do not merge the acknowledged old snapshot
                        // over edits/deletes made locally while the HTTP request was in flight.
                        if(cloudRevision>state.Revision && !snapshotAcknowledged)
                        {
                            lock(state.SyncRoot)
                            {
                                state.LastCloudRecordCount=records.Count;
                                state.LastCloudFingerprintPrefix=FingerprintPrefix(cloudFingerprint);
                            }

                            // Re-read after the network round-trip. A user or learning task may
                            // have edited V2 while the HTTP request was in flight.
                            var latestLocal=KnowledgeEngineV2Repository.LoadAll(shop.DisplayName);
                            var latestFingerprint=Fingerprint(latestLocal);
                            var hasBaseline=!string.IsNullOrWhiteSpace(state.Fingerprint);
                            var localDirty=hasBaseline
                                ? !string.Equals(latestFingerprint,state.Fingerprint,StringComparison.Ordinal)
                                : latestLocal.Count>0;
                            var atomicMerges = new List<KnowledgeEngineV2Repository.AtomicMergeProof>();
                            var merged=localDirty
                                ? MergeCloudAndLocalWithProof(records,latestLocal,true,state.Baseline,shop.DisplayName,atomicMerges)
                                : MergeCloudAndLocal(records, Enumerable.Empty<KnowledgeV2Record>(), preserveLocalOnly:true);
                            var mergedFingerprint=Fingerprint(merged);

                            if(!string.Equals(mergedFingerprint,latestFingerprint,StringComparison.Ordinal))
                            {
                                // A complete local snapshot is written before the conditional
                                // replacement. If backup creation fails, no cloud data is applied.
                                var backup=Backup(shop,latestLocal,cloudRevision);
                                if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                                if(!KnowledgeEngineV2Repository.TryReplaceAllWithAtomicMergeProofs(
                                    shop.DisplayName,latestFingerprint,merged,atomicMerges))
                                {
                                    lock(state.SyncRoot) state.LastStatus="local_changed_during_sync";
                                    Log.Info("Knowledge V2 云端版本到达时本地知识同时发生变化，本轮未覆盖；将于下一轮重新合并: shopRef="
                                        + MyWebSocketServer.DiagnosticRef("shop",shop.ShopKey));
                                    return;
                                }
                                Log.Info("Knowledge V2 云端版本已安全合并: shopRef="
                                    + MyWebSocketServer.DiagnosticRef("shop",shop.ShopKey)
                                    + ", revision="+cloudRevision+", cloud_records="+records.Count
                                    + ", merged_records="+merged.Count+", backup="+Path.GetFileName(backup));
                            }

                            // Persist the cloud snapshot as the next comparison baseline.
                            // If local-only/conflicting records were retained, the next poll
                            // sends the merged set at this revision instead of discarding it.
                            if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                            PersistState(shop,state,cloudRevision,cloudFingerprint,records,(string)root["transport_digest"]);
                            var finalLocal=KnowledgeEngineV2Repository.LoadAll(shop.DisplayName);
                            var finalLocalFingerprint=Fingerprint(finalLocal);
                            lock(state.SyncRoot)
                            {
                                state.LastLocalRecordCount=finalLocal.Count;
                                state.LastCloudRecordCount=records.Count;
                                state.LastLocalFingerprintPrefix=FingerprintPrefix(finalLocalFingerprint);
                                state.LastCloudFingerprintPrefix=FingerprintPrefix(cloudFingerprint);
                                state.LastConverged=string.Equals(finalLocalFingerprint,cloudFingerprint,StringComparison.Ordinal);
                                state.LastSuccessUtc=DateTime.UtcNow;
                                state.LastStatus=state.LastConverged?"synced":"merge_pending_push";
                            }
                            return;
                        }

                        // Same-revision responses must not silently acknowledge data the
                        // server did not return. Preserve the old checkpoint on mismatch.
                        if(!snapshotAcknowledged)
                            throw new InvalidOperationException("Knowledge V2 同版本云端内容与请求快照不一致，已保留检查点等待重试。");
                        if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                        PersistState(shop,state,cloudRevision,localFingerprint,local,(string)root["transport_digest"]);
                        var afterRequestLocal=KnowledgeEngineV2Repository.LoadAll(shop.DisplayName);
                        var afterRequestFingerprint=Fingerprint(afterRequestLocal);
                        lock(state.SyncRoot)
                        {
                            state.LastLocalRecordCount=afterRequestLocal.Count;
                            state.LastCloudRecordCount=local.Count;
                            state.LastLocalFingerprintPrefix=FingerprintPrefix(afterRequestFingerprint);
                            state.LastCloudFingerprintPrefix=FingerprintPrefix(localFingerprint);
                            state.LastConverged=string.Equals(afterRequestFingerprint,localFingerprint,StringComparison.Ordinal);
                            state.LastSuccessUtc=DateTime.UtcNow;
                            state.LastStatus=state.LastConverged?"synced":"local_changed_during_sync";
                        }
                    }
                }
            }
        }

        private static bool ValidTransportDigest(string value)
        {
            return value != null && Regex.IsMatch(value, @"^[0-9a-f]{64}$");
        }

        // Per-record baseline values use the first 128 bits of SHA-256. This
        // remains collision-resistant for the bounded 100k-record corpus while
        // reducing persisted and resident hash payloads by half.
        private static bool ValidTransportRecordFingerprint(string value)
        {
            return value != null && Regex.IsMatch(value, @"^[0-9a-f]{32}$");
        }

        private static string TransportRecordFingerprint(KnowledgeV2Record record)
        {
            return record == null ? string.Empty : Fingerprint(new[] { record }).Substring(0, 32);
        }

        private static bool HasCompleteTransportBaseline(IDictionary<string,BaselineEntry> baseline, int expectedCount)
        {
            return baseline != null && baseline.Count == expectedCount
                && baseline.Values.All(x => x.HasTransportHash);
        }

        private static async Task<JObject> SendPagedSync(ShopContext shop, string url, string token,
            HttpClient http, JObject payload, bool probe = false, Func<bool> mayPublish = null)
        {
            using (var response = await ShopRuntimeCredentialAuthority.SendWithUnauthorizedRecoveryAsync(shop, token,
                async requestToken =>
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Post,
                        url.TrimEnd('/') + "/api/runtime/v1/bot-web/knowledge-v2-paged-sync"))
                    {
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", requestToken);
                        request.Headers.TryAddWithoutValidation("X-Shop-Id",shop.ShopId);
                        request.Headers.TryAddWithoutValidation("X-Shop-Key",shop.ShopId);
                        request.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
                        // Run at actual request issue, including retries after a token refresh.
                        if (mayPublish != null && !mayPublish())
                            throw new OperationCanceledException("Knowledge V2 分批上传已停用。");
                        return await http.SendAsync(request).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false))
            {
                if (probe && ((int)response.StatusCode == 404 || (int)response.StatusCode == 405)) return null;
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException("Knowledge V2 分批同步 HTTP " + (int)response.StatusCode
                        + " operation=" + Safe((string)payload["operation"], 32)
                        + " revision=" + Safe((string)payload["revision"], 24)
                        + " offset=" + Safe((string)payload["offset"], 24)
                        + " " + Safe(body, 200));
                return JObject.Parse(body);
            }
        }

        private static async Task<JObject> ReadPagedSnapshot(ShopContext shop, string url, string token,
            HttpClient http, int revision, string digest, int count)
        {
            var records = new JArray();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var offset = 0;
            while (offset < count)
            {
                var page = await SendPagedSync(shop,url,token,http,new JObject {
                    ["operation"]="page", ["revision"]=revision, ["digest"]=digest, ["offset"]=offset
                }).ConfigureAwait(false);
                var rows = page["records"] as JArray;
                var next = (int?)page["next_offset"];
                if ((int?)page["revision"] != revision || (string)page["digest"] != digest
                    || (int?)page["record_count"] != count || (int?)page["offset"] != offset
                    || rows == null || rows.Count == 0 || rows.Count > 128
                    || next != offset + rows.Count || next > count)
                    throw new InvalidOperationException("Knowledge V2 分页快照版本或位置不一致");
                foreach (var row in rows)
                {
                    var id = (string)row["Id"];
                    if (string.IsNullOrWhiteSpace(id) || !ids.Add(id))
                        throw new InvalidOperationException("Knowledge V2 分页快照ID无效或重复");
                    records.Add(row.DeepClone());
                }
                offset = next.Value;
            }
            return new JObject { ["revision"]=revision, ["transport_digest"]=digest, ["records"]=records };
        }

        // A delta is usable only from a fully acknowledged, unchanged local
        // baseline. Dirty clients need the authoritative full cloud snapshot
        // for three-way reconciliation; never use their edits as cloud data.
        private static async Task<JObject> ReadPagedDelta(ShopContext shop,string url,string token,HttpClient http,
            State state,List<KnowledgeV2Record> local,int revision,string digest,int count)
        {
            Func<string,int,JObject> envelope = (op,pageOffset) => new JObject {
                ["operation"]=op, ["revision"]=revision, ["digest"]=digest, ["offset"]=pageOffset,
                ["base_revision"]=state.Revision, ["base_digest"]=state.TransportDigest
            };
            var manifest=await SendPagedSync(shop,url,token,http,envelope("delta_manifest",0)).ConfigureAwait(false);
            if ((bool?)manifest["available"]!=true) return null;
            var deltaCount=(int?)manifest["delta_count"];
            Func<JObject,bool> matches = root => (bool?)root["available"]==true
                && (int?)root["revision"]==revision && (string)root["digest"]==digest
                && (int?)root["record_count"]==count && (int?)root["delta_count"]==deltaCount
                && (int?)root["base_revision"]==state.Revision
                && (string)root["base_digest"]==state.TransportDigest;
            if (!deltaCount.HasValue || deltaCount<0 || deltaCount>4096 || !matches(manifest)) return null;
            var merged=local.ToDictionary(x=>x.Id,x=>x,StringComparer.Ordinal);
            var seen=new HashSet<string>(StringComparer.Ordinal);
            var offset=0;
            while(offset<deltaCount.Value)
            {
                var page=await SendPagedSync(shop,url,token,http,envelope("delta_page",offset)).ConfigureAwait(false);
                var rows=page["records"] as JArray;
                var next=(int?)page["next_offset"];
                if (!matches(page) || (int?)page["offset"]!=offset || rows==null
                    || rows.Count==0 || rows.Count>128 || next!=offset+rows.Count || next>deltaCount.Value)
                    return null;
                foreach(var tokenRow in rows)
                {
                    var row=tokenRow.ToObject<KnowledgeV2Record>();
                    if(row==null || string.IsNullOrWhiteSpace(row.Id) || !seen.Add(row.Id)) return null;
                    KnowledgeV2Record prior;
                    if(merged.TryGetValue(row.Id,out prior) && IsDeleteTombstone(prior) && !IsDeleteTombstone(row)) return null;
                    merged[row.Id]=row;
                }
                offset=next.Value;
            }
            if(merged.Count!=count) return null;
            return new JObject { ["revision"]=revision, ["transport_digest"]=digest,
                ["records"]=JArray.FromObject(merged.Values) };
        }

        // The old snapshot reconciliation remains the single authority for
        // concurrent cloud edits. This transport only replaces full-body I/O:
        // pin a manifest, send changed records, and atomically commit all pages.
        private static async Task<JObject> TryPagedSync(ShopContext shop, string url, string token, HttpClient http,
            State state, List<KnowledgeV2Record> local, string localFingerprint)
        {
            var manifest = await SendPagedSync(shop,url,token,http,new JObject { ["operation"]="manifest" },true)
                .ConfigureAwait(false);
            if (manifest == null) return null;
            var revision = (int?)manifest["revision"];
            var count = (int?)manifest["record_count"];
            var digest = (string)manifest["digest"];
            if (!revision.HasValue || revision < 0 || !count.HasValue || count < 0 || count > 100000
                || !ValidTransportDigest(digest))
                throw new InvalidOperationException("Knowledge V2 分批同步清单无效");
            if (revision != state.Revision)
            {
                if (revision==state.Revision+1 && (bool?)manifest["delta_download"]==true
                    && state.BaselinePersisted && ValidTransportDigest(state.TransportDigest)
                    && localFingerprint==state.Fingerprint && HasCompleteTransportBaseline(state.Baseline, local.Count))
                {
                    var delta=await ReadPagedDelta(shop,url,token,http,state,local,revision.Value,digest,count.Value).ConfigureAwait(false);
                    if(delta!=null) return delta;
                }
                return await ReadPagedSnapshot(shop,url,token,http,revision.Value,digest,count.Value).ConfigureAwait(false);
            }

            var baseline = state.Baseline;
            JObject snapshot = null;
            if (state.TransportDigest != digest || !HasCompleteTransportBaseline(baseline, count.Value))
            {
                snapshot = await ReadPagedSnapshot(shop,url,token,http,revision.Value,digest,count.Value).ConfigureAwait(false);
                var cloud = snapshot["records"].ToObject<List<KnowledgeV2Record>>();
                if (!(revision == 0 && count == 0) && Fingerprint(cloud) != state.Fingerprint)
                {
                    // Same revision with changed content can be a restored
                    // backup. Reconcile rather than overwriting its records.
                    snapshot["sync_warning"] = new JObject { ["code"]="missing_tombstones" };
                    return snapshot;
                }
                baseline = BuildRecordBaseline(cloud, true);
            }

            var localIds = new HashSet<string>(local.Select(x => x.Id), StringComparer.Ordinal);
            if (baseline.Keys.Any(id => !localIds.Contains(id)))
            {
                snapshot = snapshot ?? await ReadPagedSnapshot(shop,url,token,http,revision.Value,digest,count.Value).ConfigureAwait(false);
                snapshot["sync_warning"] = new JObject { ["code"]="missing_tombstones" };
                return snapshot;
            }
            var changed = local.Where(row =>
            {
                BaselineEntry old;
                return !baseline.TryGetValue(row.Id, out old)
                    || !old.TransportHashEquals(TransportRecordFingerprint(row));
            }).ToList();
            if (changed.Count == 0)
                return new JObject { ["revision"]=revision.Value, ["transport_digest"]=digest, ["records"]=JArray.FromObject(local) };

            var batches = new List<JArray>();
            var batch = new JArray();
            var bytes = 0;
            foreach (var row in changed)
            {
                var json = JToken.FromObject(row);
                var weight = Encoding.UTF8.GetByteCount(json.ToString(Formatting.None)) + 1;
                if (batch.Count > 0 && (batch.Count >= 128 || bytes + weight > 1800000))
                {
                    batches.Add(batch); batch = new JArray(); bytes = 0;
                }
                batch.Add(json); bytes += weight;
            }
            if (batch.Count > 0) batches.Add(batch);
            var uploadId = Guid.NewGuid().ToString("N");
            Func<string,JObject> envelope = op => new JObject {
                ["operation"]=op, ["revision"]=revision.Value, ["digest"]=digest, ["upload_id"]=uploadId
            };
            var begin = envelope("begin");
            begin["batch_count"]=batches.Count;
            begin["delta_count"]=changed.Count;
            begin["record_count"]=local.Count;
            Func<bool> mayPublish = () => KeepCurrentCorpusSyncState(shop.ShopKey, state);
            if (!mayPublish()) return null;
            try
            {
            await SendPagedSync(shop,url,token,http,begin,mayPublish:mayPublish).ConfigureAwait(false);
            for (var i=0;i<batches.Count;i++)
            {
                var append = envelope("append");
                append["batch_index"]=i; append["records"]=batches[i];
                var ack = await SendPagedSync(shop,url,token,http,append,mayPublish:mayPublish).ConfigureAwait(false);
                if ((string)ack["upload_id"]!=uploadId || (int?)ack["batch_index"]!=i)
                    throw new InvalidOperationException("Knowledge V2 分批上传确认无效");
            }
            var committed = await SendPagedSync(shop,url,token,http,envelope("commit"),mayPublish:mayPublish).ConfigureAwait(false);
            if ((bool?)committed["committed"]==false && (string)committed["upload_id"]==uploadId
                && (string)committed["sync_warning"]?["code"]=="cloud_delete_wins")
            {
                snapshot = await ReadPagedSnapshot(shop,url,token,http,revision.Value,digest,count.Value).ConfigureAwait(false);
                snapshot["sync_warning"]=committed["sync_warning"].DeepClone();
                return snapshot;
            }
            if ((bool?)committed["committed"]!=true || (string)committed["upload_id"]!=uploadId
                || (int?)committed["revision"]!=revision.Value+1 || (int?)committed["record_count"]!=local.Count
                || !ValidTransportDigest((string)committed["digest"]))
                throw new InvalidOperationException("Knowledge V2 分批提交确认无效");
            return new JObject { ["revision"]=(int)committed["revision"], ["transport_digest"]=(string)committed["digest"],
                ["records"]=JArray.FromObject(local) };
            }
            catch
            {
                // Best-effort abort; if the network is unavailable the server
                // expires the scoped staging session without publishing rows.
                try { await SendPagedSync(shop,url,token,http,envelope("abort")).ConfigureAwait(false); }
                catch (Exception) { }
                // SyncOnce also rechecks owner before treating null as legacy fallback.
                if (!mayPublish()) return null;
                throw;
            }
        }

        private static async Task SyncRevisionHistoryOnce(ShopContext shop, string url, string token, State state)
        {
            var scope = url.TrimEnd('/') + "|" + shop.ShopKey;
            using (var handler = new HttpClientHandler { UseProxy = true, Proxy = WebRequest.DefaultWebProxy })
            using (var http = new HttpClient(handler))
            {
                http.Timeout = TimeSpan.FromSeconds(15);
                for (var i = 0; i < 4; i++)
                {
                    if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                    var payload = KnowledgeEngineV2Repository.BuildRevisionSyncRequest(shop.DisplayName, scope);
                    payload["device_id"] = BotWebConsoleSyncService.LocalKnowledgeDeviceId;
                    using (var response = await ShopRuntimeCredentialAuthority.SendWithUnauthorizedRecoveryAsync(
                        shop, token, async requestToken =>
                        {
                            using (var request = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + "/api/runtime/v1/bot-web/knowledge-v2-revision-sync"))
                            {
                                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", requestToken);
                                request.Headers.TryAddWithoutValidation("X-Shop-Id", shop.ShopId);
                                request.Headers.TryAddWithoutValidation("X-Shop-Key", shop.ShopId);
                                request.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
                                return await http.SendAsync(request).ConfigureAwait(false);
                            }
                        }))
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            var errorBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            throw new InvalidOperationException("修订同步 HTTP " + (int)response.StatusCode
                                + " " + Safe(errorBody, 240));
                        }
                        var contents = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                        var body = JObject.Parse(contents);
                        if (!KnowledgeEngineV2Repository.ApplyRevisionSyncResponse(shop.DisplayName, scope, payload, body)) break;
                    }
                }
            }
        }

        private static async Task<string> SyncStrategyHistoryOnce(ShopContext shop, string url, string token, State state)
        {
            var scope = url.TrimEnd('/').ToLowerInvariant() + "|" + shop.ShopKey;
            using (var handler = new HttpClientHandler { UseProxy = true, Proxy = WebRequest.DefaultWebProxy })
            using (var http = new HttpClient(handler))
            {
                http.Timeout = TimeSpan.FromSeconds(15);
                for (var i = 0; i < 4; i++)
                {
                    if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return "retired";
                    var payload = KnowledgeEngineV2Repository.BuildStrategySyncRequest(shop.DisplayName, scope);
                    payload["device_id"] = BotWebConsoleSyncService.LocalKnowledgeDeviceId;
                    using (var response = await ShopRuntimeCredentialAuthority.SendWithUnauthorizedRecoveryAsync(
                        shop, token, async requestToken =>
                        {
                            using (var request = new HttpRequestMessage(HttpMethod.Post,
                                url.TrimEnd('/') + "/api/runtime/v1/bot-web/knowledge-v2-strategy-sync"))
                            {
                                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", requestToken);
                                request.Headers.TryAddWithoutValidation("X-Shop-Id", shop.ShopId);
                                request.Headers.TryAddWithoutValidation("X-Shop-Key", shop.ShopId);
                                request.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
                                if (!KeepCurrentCorpusSyncState(shop.ShopKey, state))
                                    throw new OperationCanceledException("Strategy sync state retired");
                                return await http.SendAsync(request).ConfigureAwait(false);
                            }
                        }))
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            if (response.StatusCode == HttpStatusCode.Conflict)
                            {
                                Log.ErrorWithMaxCount("Knowledge V2策略历史同步冲突，保留本地版本待处理", 10);
                                return "conflict";
                            }
                            Log.ErrorWithMaxCount("Knowledge V2策略历史同步 HTTP " + (int)response.StatusCode, 10);
                            return "failed";
                        }
                        var contents = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return "retired";
                        var body = JObject.Parse(contents);
                        if (!KnowledgeEngineV2Repository.ApplyStrategySyncResponse(shop.DisplayName, scope, payload, body)) return "synced";
                    }
                }
            }
            // The page budget is exhausted, but more work may remain.
            return "pending";
        }

        private static async Task SyncFeedbackOnce(ShopContext shop, string url, string token, State state)
        {
            var scope = url.TrimEnd('/').ToLowerInvariant() + "|" + shop.ShopKey;
            using (var handler = new HttpClientHandler { UseProxy = true, Proxy = WebRequest.DefaultWebProxy })
            using (var http = new HttpClient(handler))
            {
                http.Timeout = TimeSpan.FromSeconds(15);
                // Bound each timer pass; durable cursor/acks resume subsequent pages.
                for (var i = 0; i < 4; i++)
                {
                    if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                    var payload = KnowledgeEngineV2FeedbackService.BuildCloudFeedbackRequest(shop.DisplayName, scope);
                    payload["device_id"] = BotWebConsoleSyncService.LocalKnowledgeDeviceId;
                    using (var response = await ShopRuntimeCredentialAuthority.SendWithUnauthorizedRecoveryAsync(
                        shop, token, async requestToken =>
                        {
                            using (var request = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + "/api/runtime/v1/bot-web/knowledge-v2-feedback-sync"))
                            {
                                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", requestToken);
                                request.Headers.TryAddWithoutValidation("X-Shop-Id", shop.ShopId);
                                request.Headers.TryAddWithoutValidation("X-Shop-Key", shop.ShopId);
                                request.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
                                return await http.SendAsync(request).ConfigureAwait(false);
                            }
                        }))
                    {
                        if (!response.IsSuccessStatusCode)
                            throw new InvalidOperationException("反馈同步 HTTP " + (int)response.StatusCode);
                        var contents = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!KeepCurrentCorpusSyncState(shop.ShopKey, state)) return;
                        var body = JObject.Parse(contents);
                        if (!KnowledgeEngineV2FeedbackService.ApplyCloudFeedbackResponse(shop.DisplayName, scope, payload, body)) break;
                    }
                }
            }
        }

        private static void TouchState(State state)
        {
            if (state != null) Interlocked.Exchange(ref state.LastAccessUtcTicks, DateTime.UtcNow.Ticks);
        }

        private static long EstimateBaselineBytes(IDictionary<string,BaselineEntry> baseline, out int recordCount)
        {
            recordCount = 0;
            long bytes = 512;
            if (baseline == null) return bytes;
            foreach (var item in baseline)
            {
                recordCount++;
                bytes += 144L + 8L * (item.Key ?? string.Empty).Length
                    + 8L * (item.Value.CombinedHash ?? string.Empty).Length;
            }
            return bytes;
        }

        private static long EstimateBaselineBytes(IEnumerable<KnowledgeV2Record> records, bool includeTransport, out int recordCount)
        {
            recordCount = 0;
            long bytes = 512;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var record in records ?? Enumerable.Empty<KnowledgeV2Record>())
            {
                if (record == null || string.IsNullOrWhiteSpace(record.Id) || !seen.Add(record.Id)) continue;
                recordCount++;
                bytes += 144L + 8L * (record.Id ?? string.Empty).Length + 8L * (includeTransport ? 64 : 32);
            }
            return bytes;
        }

        private static long EstimateBaselineJsonBytes(JObject records, out int recordCount)
        {
            recordCount = 0;
            long bytes = 512;
            if (records == null) return bytes;
            foreach (var item in records.Properties())
            {
                recordCount++;
                var hash = item.Value.Type == JTokenType.String
                    ? ((string)item.Value ?? string.Empty) : string.Empty;
                bytes += 144L + 8L * (item.Name ?? string.Empty).Length + 8L * hash.Length;
            }
            return bytes;
        }

        private static bool ShouldCacheBaseline(int recordCount, long estimatedBytes)
        {
            return recordCount <= MaxCachedBaselineRecordsPerShop
                && estimatedBytes <= MaxCachedBaselineBytesPerShop;
        }

        private static int TrimStateCache(string protectedShopKey)
        {
            return TrimStateCacheCore(protectedShopKey, MaxCachedCloudSyncStates,
                MaxCachedBaselineRecords, MaxCachedBaselineBytes);
        }

        // Memory-pressure shedding is limited to this reconstructible in-memory
        // cloud-sync baseline cache. Durable revisions/fingerprints/baselines remain
        // on disk; active sync leases are marked for eviction only after release.
        internal static int TrimStateCacheForMemoryPressure(int pressureLevel)
        {
            if (pressureLevel < 1) return States.Count;
            var before = States.Count;
            var maxStates = pressureLevel >= 2 ? 4 : 8;
            var maxRecords = pressureLevel >= 2 ? 10000 : 25000;
            var maxBytes = pressureLevel >= 2 ? 8L * 1024 * 1024 : 16L * 1024 * 1024;
            var remaining = TrimStateCacheCore(null, maxStates, maxRecords, maxBytes);
            Log.Info("Knowledge V2内存压力缓存降级: level=" + pressureLevel
                + ", beforeStates=" + before + ", afterStates=" + remaining
                + ", requestedMaxStates=" + maxStates
                + ", requestedMaxRecords=" + maxRecords
                + ", requestedMaxMiB=" + (maxBytes / 1048576)
                + ", durableData=preserved, activeSync=evict_when_idle");
            return remaining;
        }

        // Exposed internally for deterministic Windows pressure tests with small budgets.
        internal static int TrimStateCacheForTesting(string protectedShopKey, int maxStates, int maxRecords, long maxBytes)
        {
            return TrimStateCacheCore(protectedShopKey, maxStates, maxRecords, maxBytes);
        }

        private static int TrimStateCacheCore(string protectedShopKey, int maxStates, int maxRecords, long maxBytes)
        {
            var snapshot = States.ToArray();
            var stateCount = snapshot.Length;
            var recordCount = 0;
            long estimatedBytes = snapshot.Length * 512L;
            var candidates = new List<Tuple<string,State,int,long,long>>();
            foreach (var pair in snapshot)
            {
                var state = pair.Value;
                if (state == null) continue;
                int records;
                long bytes;
                lock (state.SyncRoot)
                    bytes = EstimateBaselineBytes(state.Baseline, out records);
                recordCount += records;
                estimatedBytes += Math.Max(0, bytes - 512L);
                candidates.Add(Tuple.Create(pair.Key, state, records, bytes,
                    Interlocked.Read(ref state.LastAccessUtcTicks)));
            }

            if (stateCount <= maxStates && recordCount <= maxRecords && estimatedBytes <= maxBytes)
                return stateCount;

            foreach (var candidate in candidates
                .Where(x => !string.Equals(x.Item1, protectedShopKey, StringComparison.Ordinal))
                .OrderBy(x => x.Item5))
            {
                if (stateCount <= maxStates && recordCount <= maxRecords && estimatedBytes <= maxBytes)
                    break;

                // The usage estimate belongs to the snapshot state, not a replacement
                // loaded under the same ShopKey while this sweep was ranking candidates.
                EvictStateIfCurrent(candidate.Item1, candidate.Item2);
                State current;
                if (!States.TryGetValue(candidate.Item1, out current))
                {
                    stateCount--;
                    recordCount = Math.Max(0, recordCount - candidate.Item3);
                    estimatedBytes = Math.Max(0, estimatedBytes - candidate.Item4);
                }
            }
            return States.Count;
        }

        private static State LoadState(ShopContext shop)
        {
            using (ShopSettingsScope.Enter(shop))
            {
                var store = new ShopScopedSettingsStore(shop, Paths);
                string revisionText;
                int revision;
                if (!store.TryGetString(RevisionKey, out revisionText)
                    || !int.TryParse(revisionText, out revision))
                    revision = 0;
                string fingerprint;
                store.TryGetString(FingerprintKey, out fingerprint);
                string baselineJson;
                store.TryGetString(BaselineKey, out baselineJson);

                var baseline = new Dictionary<string,BaselineEntry>(StringComparer.Ordinal);
                var baselinePersisted = false;
                var baselineCacheSkipped = false;
                var transportDigest = string.Empty;
                if (!string.IsNullOrWhiteSpace(baselineJson))
                {
                    // Avoid parsing a very large JSON object into a second full in-memory
                    // tree. The revision/fingerprint remain usable; the next sync performs
                    // a verified full snapshot instead of relying on an omitted baseline.
                    if (baselineJson.Length > MaxBaselineJsonCharactersToLoad)
                    {
                        baselineCacheSkipped = true;
                    }
                    else
                    {
                        try
                        {
                            var stored = JObject.Parse(baselineJson);
                            if ((string)stored["fingerprint"] == fingerprint
                                && (int?)stored["revision"] == revision
                                && stored["records"] is JObject)
                            {
                                var storedRecords = stored["records"] as JObject;
                                var version = (int?)stored["baseline_version"] ?? 1;
                                var explicitlySkipped = (bool?)stored["baseline_cache_skipped"] == true;
                                int storedRecordCount;
                                var storedBytes = EstimateBaselineJsonBytes(storedRecords, out storedRecordCount);
                                if (explicitlySkipped || !ShouldCacheBaseline(storedRecordCount, storedBytes))
                                {
                                    baselineCacheSkipped = true;
                                    baselinePersisted = explicitlySkipped;
                                    transportDigest = string.Empty;
                                }
                                else
                                {
                                    var valid = storedRecords != null && storedRecords.Properties().All(item =>
                                        !string.IsNullOrWhiteSpace(item.Name)
                                        && item.Value.Type == JTokenType.String
                                        && Regex.IsMatch((string)item.Value ?? string.Empty,
                                            @"^(?:[0-9a-f]{32}|[0-9a-f]{64})$"));
                                    if (valid && version >= 2)
                                    {
                                        foreach (var item in storedRecords.Properties())
                                            baseline[item.Name] = new BaselineEntry { CombinedHash = (string)item.Value };
                                        var candidateDigest = (string)stored["transport_digest"];
                                        if (ValidTransportDigest(candidateDigest)
                                            && HasCompleteTransportBaseline(baseline, baseline.Count))
                                            transportDigest = candidateDigest;
                                        baselinePersisted = !ValidTransportDigest(candidateDigest)
                                            || transportDigest.Length > 0;
                                    }
                                    else if (valid)
                                    {
                                        // Migrate the previous two-map format without materializing
                                        // a second full Dictionary<string,string> beside the baseline.
                                        var candidateDigest = (string)stored["transport_digest"];
                                        var transportRecords = stored["transport_records"] as JObject;
                                        var transportValid = ValidTransportDigest(candidateDigest)
                                            && transportRecords != null
                                            && transportRecords.Properties().Count() == storedRecords.Properties().Count()
                                            && storedRecords.Properties().All(item =>
                                            {
                                                var transport = transportRecords.Property(item.Name);
                                                return transport != null && transport.Value.Type == JTokenType.String
                                                    && ValidTransportRecordFingerprint((string)transport.Value);
                                            });
                                        foreach (var item in storedRecords.Properties())
                                        {
                                            var contentHash = ((string)item.Value).Length == 64
                                                ? ((string)item.Value).Substring(0, 32) : (string)item.Value;
                                            var transport = transportValid ? (string)transportRecords.Property(item.Name).Value : string.Empty;
                                            baseline[item.Name] = new BaselineEntry { CombinedHash = contentHash + (transport ?? string.Empty) };
                                        }
                                        if (transportValid) transportDigest = candidateDigest;
                                        baselinePersisted = false;
                                    }
                                }
                            }
                        }
                        catch (JsonException)
                        {
                            // Missing/invalid baseline must never authorize an overwrite.
                            baseline.Clear();
                            transportDigest = string.Empty;
                        }
                    }
                }

                return new State
                {
                    Revision = Math.Max(0, revision),
                    Fingerprint = fingerprint ?? string.Empty,
                    Baseline = baseline,
                    BaselinePersisted = baselinePersisted,
                    BaselineCacheSkipped = baselineCacheSkipped,
                    TransportDigest = transportDigest,
                    LastAccessUtcTicks = DateTime.UtcNow.Ticks,
                    ShopRef = MyWebSocketServer.RuntimeAcceptanceDiagnosticRef("shop", shop.ShopKey),
                    LastCloudFingerprintPrefix = FingerprintPrefix(fingerprint ?? string.Empty),
                    LastStatus = "loaded"
                };
            }
        }

                private static void PersistState(ShopContext shop, State state, int targetRevision, string targetFingerprint,
            IEnumerable<KnowledgeV2Record> baselineRecords = null, string transportDigest = null)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            var revision = Math.Max(0, targetRevision).ToString();
            var fingerprint = targetFingerprint ?? string.Empty;
            // Steady-state polling should not serialize thousands of record hashes
            // or rewrite shop settings every ten seconds.
            lock (state.SyncRoot)
                if (state.BaselinePersisted && state.Revision == Math.Max(0, targetRevision)
                    && string.Equals(state.Fingerprint, fingerprint, StringComparison.Ordinal)
                    && string.Equals(state.TransportDigest, transportDigest ?? string.Empty, StringComparison.Ordinal))
                    return;

            var includeTransport = ValidTransportDigest(transportDigest);
            var records = (baselineRecords ?? Enumerable.Empty<KnowledgeV2Record>())
                .Where(x => x != null && !string.IsNullOrWhiteSpace(x.Id)).ToList();
            int estimatedRecordCount;
            var estimatedBaselineBytes = EstimateBaselineBytes(records, includeTransport, out estimatedRecordCount);
            var baselineCacheSkipped = estimatedRecordCount > 0
                && !ShouldCacheBaseline(estimatedRecordCount, estimatedBaselineBytes);
            var baseline = baselineCacheSkipped
                ? new Dictionary<string,BaselineEntry>(StringComparer.Ordinal)
                : BuildRecordBaseline(records, includeTransport);
            var serializedRecords = new JObject();
            foreach (var item in baseline)
                serializedRecords[item.Key] = item.Value.CombinedHash ?? string.Empty;
            var baselineJson = new JObject
            {
                ["baseline_version"] = 2,
                ["revision"] = Math.Max(0, targetRevision),
                ["fingerprint"] = fingerprint,
                ["records"] = serializedRecords,
                ["baseline_cache_skipped"] = baselineCacheSkipped,
                ["transport_digest"] = includeTransport ? transportDigest : string.Empty
            }.ToString(Formatting.None);

            using (ShopSettingsScope.Enter(shop))
            {
                var store = new ShopScopedSettingsStore(shop, Paths);
                store.MergeValues(new Dictionary<string,string>(StringComparer.Ordinal)
                {
                    { RevisionKey, revision },
                    { FingerprintKey, fingerprint },
                    { BaselineKey, baselineJson }
                }, true);
                string storedRevision, storedFingerprint, storedBaseline;
                if (!store.TryGetString(RevisionKey, out storedRevision)
                    || !store.TryGetString(FingerprintKey, out storedFingerprint)
                    || !string.Equals(storedRevision, revision, StringComparison.Ordinal)
                    || !string.Equals(storedFingerprint, fingerprint, StringComparison.Ordinal)
                    || !store.TryGetString(BaselineKey, out storedBaseline)
                    || !string.Equals(storedBaseline, baselineJson, StringComparison.Ordinal))
                    throw new InvalidOperationException("Knowledge V2 云同步 revision/hash 持久化失败；已保留上次成功检查点。");
            }

            // Do not advance the in-memory checkpoint until both persisted values have
            // been read back successfully. A transient disk/DPAPI error must cause the
            // next poll to retry from the previous revision instead of skipping changes.
            lock (state.SyncRoot)
            {
                state.Revision = Math.Max(0, targetRevision);
                state.Fingerprint = targetFingerprint ?? string.Empty;
                state.Baseline = baseline;
                state.BaselineCacheSkipped = baselineCacheSkipped;
                state.TransportDigest = includeTransport ? transportDigest : string.Empty;
                state.BaselinePersisted = true;
                TouchState(state);
            }
        }

                private static string RecordContentFingerprint(KnowledgeV2Record source)
        {
            var identity=CloneRecord(source);
            identity.UseCount=identity.AcceptedCount=identity.CorrectionCount=identity.WithdrawCount=0;
            identity.CreatedAt=identity.UpdatedAt=identity.LastVerifiedAt=DateTime.MinValue;
            return Fingerprint(new[]{identity}).Substring(0,32);
        }

        private static Dictionary<string,BaselineEntry> BuildRecordBaseline(
            IEnumerable<KnowledgeV2Record> records, bool includeTransport)
        {
            var baseline = new Dictionary<string,BaselineEntry>(StringComparer.Ordinal);
            foreach (var record in records ?? Enumerable.Empty<KnowledgeV2Record>())
            {
                if (record == null || string.IsNullOrWhiteSpace(record.Id)
                    || baseline.ContainsKey(record.Id)) continue;
                baseline.Add(record.Id, new BaselineEntry
                {
                    CombinedHash = RecordContentFingerprint(record)
                        + (includeTransport ? TransportRecordFingerprint(record) : string.Empty)
                });
            }
            return baseline;
        }

        internal static int GetKnowledgeV2CloudSyncCacheStateCount()
        {
            return States.Count;
        }

        internal static void GetKnowledgeV2CloudSyncCacheMetrics(
            out int stateCount, out int baselineRecordCount, out long estimatedBaselineBytes)
        {
            var states = States.ToArray();
            stateCount = states.Length;
            baselineRecordCount = 0;
            estimatedBaselineBytes = states.Length * 512L;
            foreach (var pair in states)
            {
                var state = pair.Value;
                if (state == null) continue;
                lock (state.SyncRoot)
                {
                    foreach (var item in state.Baseline)
                    {
                        baselineRecordCount++;
                        var hashChars = (item.Value.CombinedHash ?? string.Empty).Length;
                        estimatedBaselineBytes += 144L + 8L * (item.Key ?? string.Empty).Length + 8L * hashChars;
                    }
                }
            }
        }

                // Verify that each branch is exactly one independent typed edit of
        // the same baseline and that applying them in either order commutes.
        internal static KnowledgeV2Record TryBuildIndependentAtomicMerge(KnowledgeV2Record baseline,
            KnowledgeV2Record left, KnowledgeV2Record right, string leftAtomId, string rightAtomId)
        {
            if (baseline == null || left == null || right == null || leftAtomId == rightAtomId
                || !KnowledgeV2AuthorityPolicy.IsProductionApproved(baseline)
                || !KnowledgeV2AuthorityPolicy.IsProductionApproved(left)
                || !KnowledgeV2AuthorityPolicy.IsProductionApproved(right)
                || left.SourceType != "manual_reviewed_direct" || right.SourceType != "manual_reviewed_direct"
                || left.ShortAnswer != left.Answer || right.ShortAnswer != right.Answer
                || KnowledgeEngineV2Repository.AtomicApplicabilitySignature(baseline)
                    != KnowledgeEngineV2Repository.AtomicApplicabilitySignature(left)
                || KnowledgeEngineV2Repository.AtomicApplicabilitySignature(baseline)
                    != KnowledgeEngineV2Repository.AtomicApplicabilitySignature(right)) return null;
            var atoms = KnowledgeEngineV2Repository.BuildAtomicFactRows(baseline, null, null);
            var a = atoms.SingleOrDefault(x => x.Id == leftAtomId);
            var b = atoms.SingleOrDefault(x => x.Id == rightAtomId);
            if (a == null || b == null || a.FactKey == b.FactKey || a.EvidenceClause == b.EvidenceClause) return null;
            Func<KnowledgeV2Record, KnowledgeV2AtomicFactRow, string> changedValue = (branch, atom) =>
            {
                var changes = KnowledgeEngineV2Repository.BuildAtomicFactRows(branch, null, null)
                    .Where(x => x.FactKey == atom.FactKey).ToList();
                if (changes.Count != 1 || changes[0].FactValue == atom.FactValue) return null;
                string rewritten;
                return KnowledgeEngineV2Repository.TryBuildAtomicFactCorrection(baseline, atom.Id, changes[0].FactValue, out rewritten)
                    && rewritten == branch.Answer ? changes[0].FactValue : null;
            };
            var av = changedValue(left, a);
            var bv = changedValue(right, b);
            if (av == null || bv == null) return null;
            Func<KnowledgeV2Record, KnowledgeV2AtomicFactRow, string, string> apply = (branch, atom, value) =>
            {
                var match = KnowledgeEngineV2Repository.BuildAtomicFactRows(branch, null, null)
                    .Where(x => x.FactKey == atom.FactKey && x.FactValue == atom.FactValue).ToList();
                string rewritten;
                return match.Count == 1 && KnowledgeEngineV2Repository.TryBuildAtomicFactCorrection(
                    branch, match[0].Id, value, out rewritten) ? rewritten : null;
            };
            var combined = apply(left, b, bv);
            if (combined == null || combined != apply(right, a, av)) return null;
            var result = CloneRecord(left);
            result.Answer = result.ShortAnswer = combined;
            MergeRecordMetadata(result, right);
            return result;
        }

        private sealed class AtomicEditStep
        {
            public string RevisionId;
            public KnowledgeV2Record Before;
            public KnowledgeV2Record After;
            public string AtomId;
            public List<string> SourceRevisionIds = new List<string>();
        }

        private static List<Tuple<string,string,string>> TryDescribeAtomicEditStep(
            AtomicEditStep step, string expectedScope)
        {
            if (step == null || step.Before == null || step.After == null
                || !KnowledgeV2AuthorityPolicy.IsProductionApproved(step.Before)
                || !KnowledgeV2AuthorityPolicy.IsProductionApproved(step.After)
                || step.After.SourceType != "manual_reviewed_direct"
                || step.After.ShortAnswer != step.After.Answer
                || KnowledgeEngineV2Repository.AtomicApplicabilitySignature(step.Before) != expectedScope
                || KnowledgeEngineV2Repository.AtomicApplicabilitySignature(step.After) != expectedScope)
                return null;
            var beforeRows = KnowledgeEngineV2Repository.BuildAtomicFactRows(step.Before, null, null);
            var afterRows = KnowledgeEngineV2Repository.BuildAtomicFactRows(step.After, null, null);
            if (beforeRows.Count == 0 || beforeRows.Count != afterRows.Count) return null;
            var before = beforeRows.GroupBy(x => x.FactKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            var after = afterRows.GroupBy(x => x.FactKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            if (before.Any(x => x.Value.Count != 1) || after.Any(x => x.Value.Count != 1)
                || !new HashSet<string>(before.Keys, StringComparer.OrdinalIgnoreCase).SetEquals(after.Keys)) return null;
            var changes = new List<Tuple<string,string,string>>();
            foreach (var key in before.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var oldValue = before[key][0].FactValue;
                var newValue = after[key][0].FactValue;
                if (!string.Equals(oldValue, newValue, StringComparison.Ordinal))
                    changes.Add(Tuple.Create(key, oldValue, newValue));
            }
            if (changes.Count == 0) return null;
            if (!string.IsNullOrWhiteSpace(step.AtomId))
            {
                var atom = beforeRows.SingleOrDefault(x => x.Id == step.AtomId);
                if (changes.Count != 1 || atom == null
                    || !string.Equals(atom.FactKey, changes[0].Item1, StringComparison.OrdinalIgnoreCase)) return null;
            }
            else if (step.SourceRevisionIds == null || step.SourceRevisionIds.Count < 2
                || step.SourceRevisionIds.Count > 64
                || step.SourceRevisionIds.Any(x => !Regex.IsMatch(x ?? "", @"^[0-9a-f]{32}$"))
                || step.SourceRevisionIds.Distinct(StringComparer.Ordinal).Count() != step.SourceRevisionIds.Count)
                return null;
            var replay = CloneRecord(step.Before);
            foreach (var change in changes)
            {
                var matches = KnowledgeEngineV2Repository.BuildAtomicFactRows(replay, null, null)
                    .Where(x => string.Equals(x.FactKey, change.Item1, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(x.FactValue, change.Item2, StringComparison.Ordinal)).ToList();
                string rewritten;
                if (matches.Count != 1 || !KnowledgeEngineV2Repository.TryBuildAtomicFactCorrection(
                    replay, matches[0].Id, change.Item3, out rewritten)) return null;
                replay.Answer = replay.ShortAnswer = rewritten;
            }
            if (!string.Equals(replay.Answer, step.After.Answer, StringComparison.Ordinal)) return null;
            return changes;
        }

        // A previous atomic-merge is expanded into its fact-level diff and
        // flattened source IDs, so the merged result can participate in a later
        // three-way merge without replaying historical snapshots onto the corpus.
        private static KnowledgeV2Record TryBuildAtomicChainMerge(KnowledgeV2Record baseline,
            List<AtomicEditStep> left, List<AtomicEditStep> right)
        {
            if (baseline == null || left == null || right == null || left.Count == 0 || right.Count == 0
                || left.Count + right.Count > 64 || !KnowledgeV2AuthorityPolicy.IsProductionApproved(baseline)) return null;
            var scope = KnowledgeEngineV2Repository.AtomicApplicabilitySignature(baseline);
            Func<List<AtomicEditStep>, List<Tuple<string,string,string>>> verify = chain =>
            {
                var previous = baseline;
                var changes = new List<Tuple<string,string,string>>();
                foreach (var step in chain)
                {
                    if (step == null || step.Before == null || step.After == null
                        || KnowledgeEngineV2Repository.AtomicFactVersion(previous)
                            != KnowledgeEngineV2Repository.AtomicFactVersion(step.Before)) return null;
                    var stepChanges = TryDescribeAtomicEditStep(step, scope);
                    if (stepChanges == null) return null;
                    changes.AddRange(stepChanges);
                    previous = step.After;
                }
                return changes;
            };
            var a = verify(left); var b = verify(right);
            if (a == null || b == null) return null;
            var finalA = a.GroupBy(x => x.Item1, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last().Item3, StringComparer.OrdinalIgnoreCase);
            var finalB = b.GroupBy(x => x.Item1, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last().Item3, StringComparer.OrdinalIgnoreCase);
            var shared = new HashSet<string>(finalA.Keys.Intersect(finalB.Keys, StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);
            if (shared.Any(key => !string.Equals(finalA[key], finalB[key], StringComparison.Ordinal))) return null;
            var onlyA = a.Where(x => !shared.Contains(x.Item1)).ToList();
            var onlyB = b.Where(x => !shared.Contains(x.Item1)).ToList();
            Func<KnowledgeV2Record,List<Tuple<string,string,string>>,string> apply = (parent, changes) =>
            {
                var copy = CloneRecord(parent);
                foreach (var change in changes)
                {
                    var matches = KnowledgeEngineV2Repository.BuildAtomicFactRows(copy, null, null)
                        .Where(x => string.Equals(x.FactKey, change.Item1, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(x.FactValue, change.Item2, StringComparison.Ordinal)).ToList();
                    string rewritten;
                    if (matches.Count != 1 || !KnowledgeEngineV2Repository.TryBuildAtomicFactCorrection(
                        copy, matches[0].Id, change.Item3, out rewritten)) return null;
                    copy.Answer = copy.ShortAnswer = rewritten;
                }
                return copy.Answer;
            };
            var leftEnd = left.Last().After; var rightEnd = right.Last().After;
            var combined = apply(leftEnd, onlyB);
            if (combined == null || combined != apply(rightEnd, onlyA)) return null;
            var merged = CloneRecord(leftEnd);
            merged.Answer = merged.ShortAnswer = combined;
            MergeRecordMetadata(merged, rightEnd);
            return merged;
        }

        private static AtomicEditStep ChooseEquivalentAtomicStep(List<AtomicEditStep> matches)
        {
            if (matches == null || matches.Count == 0 || matches.Count > 64
                || matches.Any(x => x == null || x.Before == null || x.After == null
                    || string.IsNullOrWhiteSpace(x.RevisionId))) return null;
            var chosen = matches.OrderBy(x => x.RevisionId, StringComparer.Ordinal).First();
            var before = KnowledgeEngineV2Repository.AtomicFactVersion(chosen.Before);
            var after = KnowledgeEngineV2Repository.AtomicFactVersion(chosen.After);
            if (matches.Any(x => KnowledgeEngineV2Repository.AtomicFactVersion(x.Before) != before
                || KnowledgeEngineV2Repository.AtomicFactVersion(x.After) != after
                || !string.Equals(x.AtomId ?? "", chosen.AtomId ?? "", StringComparison.Ordinal))) return null;
            var sources = matches.SelectMany(x => x.SourceRevisionIds ?? new List<string>())
                .Concat(matches.Where(x => x.SourceRevisionIds == null || x.SourceRevisionIds.Count == 0)
                    .Select(x => x.RevisionId))
                .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            if (sources.Count == 0 || sources.Count > 64
                || sources.Any(x => !Regex.IsMatch(x ?? "", @"^[0-9a-f]{32}$"))) return null;
            chosen.SourceRevisionIds = sources;
            return chosen;
        }

        // A merge proof must name one persisted leaf unique to each branch.
        // Picking merely different IDs from overlapping source sets can label a
        // shared ancestor as an independent edit and weaken provenance auditing.
        private static Tuple<string,string> ChooseDistinctMergeWitnesses(
            IEnumerable<string> left, IEnumerable<string> right)
        {
            Func<IEnumerable<string>,List<string>> clean = values => (values ?? Enumerable.Empty<string>())
                .Where(x => Regex.IsMatch(x ?? "", @"^[0-9a-f]{32}$"))
                .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var leftIds = clean(left);
            var rightIds = clean(right);
            var rightSet = new HashSet<string>(rightIds, StringComparer.Ordinal);
            var leftSet = new HashSet<string>(leftIds, StringComparer.Ordinal);
            var leftOnly = leftIds.Where(x => !rightSet.Contains(x)).ToList();
            var rightOnly = rightIds.Where(x => !leftSet.Contains(x)).ToList();
            if (leftOnly.Count == 0 || rightOnly.Count == 0) return null;
            return Tuple.Create(leftOnly[0], rightOnly[0]);
        }

        private static KnowledgeEngineV2Repository.AtomicMergeProof FindIndependentAtomicMerge(
            string seller, KnowledgeV2Record cloud, KnowledgeV2Record local, string baselineFingerprint)
        {
            if (cloud == null || local == null || !cloud.Enabled || !local.Enabled) return null;
            try
            {
                var revisions = KnowledgeEngineV2Repository.GetAtomicEditRevisions(seller, local.Id);
                return TryBuildIndependentAtomicMergeFromHistory(
                    cloud, local, baselineFingerprint, revisions);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Knowledge V2独立事实合并证据不可用：" + ex.GetType().Name, 10);
                return null;
            }
        }

        // The production merge and the Windows SQLite recovery test share this exact
        // history reconstruction path. Callers supply committed immutable revision rows;
        // no synthetic in-memory edit chain can bypass the persisted-history parser.
        internal static KnowledgeEngineV2Repository.AtomicMergeProof TryBuildIndependentAtomicMergeFromHistory(
            KnowledgeV2Record cloud, KnowledgeV2Record local, string baselineFingerprint,
            IEnumerable<KnowledgeV2ManualEditRevisionRow> revisionRows)
        {
            if (cloud == null || local == null || !cloud.Enabled || !local.Enabled
                || string.IsNullOrWhiteSpace(baselineFingerprint)) return null;
            try
            {
                var revisions = (revisionRows ?? Enumerable.Empty<KnowledgeV2ManualEditRevisionRow>())
                    .Where(x => x != null && x.KnowledgeId == local.Id && x.Action == "apply")
                    .ToList();
                var proofs = revisions.Select(x =>
                {
                    try
                    {
                        var message = x.MessageRecordId ?? "";
                        var atom = Regex.Match(message, @"^atomic-fact:([0-9a-f]{64});operator:");
                        if (atom.Success)
                            return new AtomicEditStep { RevisionId = x.Id,
                                Before = JsonConvert.DeserializeObject<KnowledgeV2Record>(x.PreviousJson),
                                After = JsonConvert.DeserializeObject<KnowledgeV2Record>(x.CurrentJson),
                                AtomId = atom.Groups[1].Value, SourceRevisionIds = new List<string> { x.Id } };
                        var merge = Regex.Match(message, @"^atomic-merge:((?:[0-9a-f]{32})(?:\+[0-9a-f]{32})*)$");
                        if (merge.Success)
                            return new AtomicEditStep { RevisionId = x.Id,
                                Before = JsonConvert.DeserializeObject<KnowledgeV2Record>(x.PreviousJson),
                                After = JsonConvert.DeserializeObject<KnowledgeV2Record>(x.CurrentJson),
                                SourceRevisionIds = merge.Groups[1].Value.Split('+').Distinct(StringComparer.Ordinal).ToList() };
                        return null;
                    }
                    catch (JsonException) { return null; }
                }).Where(x => x != null && x.Before != null && x.After != null
                    && ((!string.IsNullOrWhiteSpace(x.AtomId) && x.AtomId.Length == 64)
                        || (x.SourceRevisionIds != null && x.SourceRevisionIds.Count >= 2
                            && x.SourceRevisionIds.Count <= 64))).ToList();
                var atomicLeafIds = new HashSet<string>(proofs.Where(x => !string.IsNullOrWhiteSpace(x.AtomId))
                    .Select(x => x.RevisionId), StringComparer.Ordinal);
                proofs = proofs.Where(x => !string.IsNullOrWhiteSpace(x.AtomId)
                    || x.SourceRevisionIds.All(atomicLeafIds.Contains)).ToList();
                var byVersion = proofs.GroupBy(x => KnowledgeEngineV2Repository.AtomicFactVersion(x.After))
                    .ToDictionary(x => x.Key, x => x.ToList(), StringComparer.Ordinal);
                Func<KnowledgeV2Record,List<AtomicEditStep>> trace = endpoint =>
                {
                    var chain = new List<AtomicEditStep>();
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    var current = endpoint;
                    while (RecordContentFingerprint(current) != baselineFingerprint)
                    {
                        var version = KnowledgeEngineV2Repository.AtomicFactVersion(current);
                        List<AtomicEditStep> matches;
                        if (chain.Count >= 32 || !seen.Add(version) || !byVersion.TryGetValue(version, out matches))
                            return null;
                        var step = ChooseEquivalentAtomicStep(matches);
                        if (step == null) return null;
                        chain.Add(step);
                        current = step.Before;
                    }
                    chain.Reverse();
                    return chain;
                };
                var l = trace(cloud); var r = trace(local);
                if (l == null || r == null || l.Count == 0 || r.Count == 0
                    || KnowledgeEngineV2Repository.AtomicFactVersion(l[0].Before)
                        != KnowledgeEngineV2Repository.AtomicFactVersion(r[0].Before)) return null;
                var merged = TryBuildAtomicChainMerge(l[0].Before, l, r);
                if (merged == null) return null;
                // An empty source list is not evidence: fall back to the persisted
                // revision ID for that step, then compare the complete branch histories.
                var leftBranchSources = l.SelectMany(x => x.SourceRevisionIds != null && x.SourceRevisionIds.Count > 0
                    ? x.SourceRevisionIds : new List<string> { x.RevisionId }).ToList();
                var rightBranchSources = r.SelectMany(x => x.SourceRevisionIds != null && x.SourceRevisionIds.Count > 0
                    ? x.SourceRevisionIds : new List<string> { x.RevisionId }).ToList();
                var sourceIds = leftBranchSources.Concat(rightBranchSources)
                    .Where(x => Regex.IsMatch(x ?? "", @"^[0-9a-f]{32}$"))
                    .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
                if (sourceIds.Count < 2 || sourceIds.Count > 64) return null;
                var witnesses = ChooseDistinctMergeWitnesses(leftBranchSources, rightBranchSources);
                if (witnesses == null) return null;
                return new KnowledgeEngineV2Repository.AtomicMergeProof
                {
                    Merged = merged, LeftRevisionId = witnesses.Item1, RightRevisionId = witnesses.Item2,
                    SourceRevisionIds = sourceIds
                };
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Knowledge V2独立事实合并证据不可用：" + ex.GetType().Name, 10);
                return null;
            }
        }

        internal static List<KnowledgeV2Record> MergeCloudAndLocal(
            IEnumerable<KnowledgeV2Record> cloudRecords,
            IEnumerable<KnowledgeV2Record> localRecords,
            bool preserveLocalOnly,
            IDictionary<string,BaselineEntry> baseline = null)
        {
            return MergeCloudAndLocalWithProof(cloudRecords, localRecords, preserveLocalOnly, baseline, null, null);
        }

        private static List<KnowledgeV2Record> MergeCloudAndLocalWithProof(
            IEnumerable<KnowledgeV2Record> cloudRecords, IEnumerable<KnowledgeV2Record> localRecords,
            bool preserveLocalOnly, IDictionary<string,BaselineEntry> baseline, string seller,
            List<KnowledgeEngineV2Repository.AtomicMergeProof> mergeProofs)
        {
            // Determine the delete set across both snapshots before iterating either.
            // Keep a tombstone for every affected record ID: the server rejects snapshots
            // that silently omit an existing cloud ID, even when another ID has the same evidence.
            var cloudInput = (cloudRecords ?? Enumerable.Empty<KnowledgeV2Record>()).Where(x => x != null).ToList();
            var localInput = (localRecords ?? Enumerable.Empty<KnowledgeV2Record>()).Where(x => x != null).ToList();
            var deletedEvidence = DeletedEvidenceKeys(cloudInput.Concat(localInput));
            cloudRecords = NormalizeEvidenceDeletes(cloudInput, deletedEvidence);
            localRecords = NormalizeEvidenceDeletes(localInput, deletedEvidence);

            var merged = new List<KnowledgeV2Record>();
            var cloudById = new Dictionary<string, KnowledgeV2Record>(StringComparer.Ordinal);
            var recordsByHumanEvidence = new Dictionary<string, KnowledgeV2Record>(StringComparer.Ordinal);
            var mergedIds = new HashSet<string>(StringComparer.Ordinal);

            // A verified FAQ source ID is a deterministic hash of shop + session +
            // original buyer message ID + original human reply ID. Two devices can
            // independently synthesize the same evidence into different random record
            // IDs. Keep one production record for that evidence; conflicting AI outputs
            // are preserved as disabled review candidates, never active duplicates.
            foreach (var raw in cloudRecords ?? Enumerable.Empty<KnowledgeV2Record>())
            {
                if (raw == null) continue;
                var record = CloneRecord(raw);
                // Never collapse tombstones with different IDs.
                var evidenceId = IsDeleteTombstone(record) ? string.Empty : AutoPublishedEvidenceKey(record);
                KnowledgeV2Record existingEvidence;
                if (evidenceId.Length > 0 && recordsByHumanEvidence.TryGetValue(evidenceId, out existingEvidence))
                {
                    if (SameRecordContent(existingEvidence, record))
                        MergeRecordMetadata(existingEvidence, record);
                    // The server requires every previously committed ID to remain present.
                    // Do not tombstone this duplicate: an evidence-key tombstone would delete
                    // the canonical active record too. Retain a disabled candidate at its ID.
                    var duplicate = CloneRecord(record);
                    duplicate.SourceType = "cloud_sync_conflict_candidate";
                    duplicate.SourceId = record.Id;
                    duplicate.Enabled = false;
                    duplicate.Status = "candidate";
                    AddUnique(merged, mergedIds, duplicate);
                    cloudById[duplicate.Id] = duplicate;
                    continue;
                }

                AddUnique(merged, mergedIds, record);
                var id = (record.Id ?? string.Empty).Trim();
                if (id.Length > 0 && !cloudById.ContainsKey(id)) cloudById[id] = record;
                if (evidenceId.Length > 0) recordsByHumanEvidence[evidenceId] = record;
            }

            foreach (var local in localRecords ?? Enumerable.Empty<KnowledgeV2Record>())
            {
                if (local == null) continue;
                var evidenceId = IsDeleteTombstone(local) ? string.Empty : AutoPublishedEvidenceKey(local);
                var id = (local.Id ?? string.Empty).Trim();
                KnowledgeV2Record cloud;
                if (id.Length > 0 && cloudById.TryGetValue(id, out cloud))
                {
                    var localDeleted = IsDeleteTombstone(local);
                    var cloudDeleted = IsDeleteTombstone(cloud);
                    if (localDeleted && !cloudDeleted)
                    {
                        // Explicit user deletion is a delete-wins tombstone. Preserve a
                        // concurrent remote edit as a disabled review candidate, but never
                        // leave it active or resurrect it on the deleting device.
                        // An unchanged remote snapshot is not a competing answer.
                        // Keep a disabled review candidate only when the remote branch
                        // actually changed business/source content after the deletion baseline.
                        if (!SameRecordContentIgnoringLifecycle(cloud, local))
                            AddCandidate(merged, mergedIds, cloud, id);
                        var tombstone = CloneRecord(local);
                        var index = merged.IndexOf(cloud);
                        if (index >= 0) merged[index] = tombstone;
                        cloudById[id] = tombstone;
                        var cloudEvidenceId = AutoPublishedEvidenceKey(cloud);
                        if (cloudEvidenceId.Length > 0) recordsByHumanEvidence[cloudEvidenceId] = tombstone;
                        if (evidenceId.Length > 0) recordsByHumanEvidence[evidenceId] = tombstone;
                        continue;
                    }
                    if (cloudDeleted && !localDeleted)
                    {
                        // A cloud delete is also authoritative. Keep the stale local
                        // version only as a disabled candidate, never as a live answer.
                        if (!SameRecordContentIgnoringLifecycle(cloud, local))
                            AddCandidate(merged, mergedIds, local, id);
                        continue;
                    }
                    if (SameRecordContent(cloud, local))
                    {
                        MergeRecordMetadata(cloud, local);
                        continue;
                    }
                    BaselineEntry prior;
                    if (baseline != null && baseline.TryGetValue(id, out prior) && prior.HasContentHash)
                    {
                        var localUnchanged = prior.ContentHashEquals(RecordContentFingerprint(local));
                        var cloudUnchanged = prior.ContentHashEquals(RecordContentFingerprint(cloud));
                        if (localUnchanged && !cloudUnchanged)
                        {
                            // Independent cloud edit: retain the cloud record, no false
                            // conflict candidate for the old local revision.
                            continue;
                        }
                        if (cloudUnchanged && !localUnchanged)
                        {
                            // Independent local edit: preserve its original stable ID,
                            // even when other records changed remotely at the same time.
                            var replacement=CloneRecord(local);
                            var index=merged.IndexOf(cloud);
                            if (index>=0) merged[index]=replacement;
                            cloudById[id]=replacement;
                            var oldEvidence=AutoPublishedEvidenceKey(cloud);
                            KnowledgeV2Record mapped;
                            if (oldEvidence.Length>0 && recordsByHumanEvidence.TryGetValue(oldEvidence,out mapped)
                                && ReferenceEquals(mapped,cloud)) recordsByHumanEvidence.Remove(oldEvidence);
                            var newEvidence=AutoPublishedEvidenceKey(replacement);
                            if (newEvidence.Length>0) recordsByHumanEvidence[newEvidence]=replacement;
                            continue;
                        }
                    }
                    // Only proven independent edits may bypass conflict isolation.
                    if (mergeProofs != null && baseline != null && baseline.ContainsKey(id))
                    {
                        var proof = FindIndependentAtomicMerge(seller, cloud, local, baseline[id].ContentHash);
                        if (proof != null)
                        {
                            var replacement = proof.Merged;
                            var index = merged.IndexOf(cloud);
                            if (index >= 0) merged[index] = replacement;
                            cloudById[id] = replacement;
                            mergeProofs.Add(proof);
                            continue;
                        }
                    }
                    // Both devices changed the same stable ID relative to a known
                    // baseline. Do not silently make the cloud arrival winner an
                    // authoritative fact when the actual answers/scopes disagree.
                    if (baseline != null && baseline.ContainsKey(id) && cloud.Enabled && local.Enabled
                        && !SameBusinessClaims(cloud, local))
                    {
                        AddCandidate(merged, mergedIds, local, id);
                        cloud.Enabled = false;
                        cloud.Status = "candidate";
                        cloud.Type = "learning_candidate";
                        // Preserve the stable cloud record ID and original evidence
                        // provenance. Both variants remain available for resolution.
                        continue;
                    }
                    // Concurrent demotion and edit must never leave the edited
                    // answer active against an explicit stop on another device.
                    if (!local.Enabled && cloud.Enabled)
                    {
                        AddCandidate(merged, mergedIds, cloud, id);
                        var inactive=CloneRecord(local);
                        var index=merged.IndexOf(cloud);
                        if (index>=0) merged[index]=inactive;
                        cloudById[id]=inactive;
                        var oldEvidence=AutoPublishedEvidenceKey(cloud);
                        if (oldEvidence.Length>0) recordsByHumanEvidence[oldEvidence]=inactive;
                        continue;
                    }
                    AddCandidate(merged, mergedIds, local, id);
                    continue;
                }

                KnowledgeV2Record evidenceRecord;
                if (evidenceId.Length > 0 && recordsByHumanEvidence.TryGetValue(evidenceId, out evidenceRecord))
                {
                    if (IsDeleteTombstone(local) && !IsDeleteTombstone(evidenceRecord))
                    {
                        // Devices can independently create different random IDs for the
                        // same verified human evidence. A delete on one device must also
                        // win that evidence-key conflict; otherwise the other device's
                        // active ID survives and resurrects the deleted answer.
                        AddCandidate(merged, mergedIds, evidenceRecord, evidenceRecord.Id);
                        var tombstone = CloneRecord(local);
                        var evidenceIndex = merged.IndexOf(evidenceRecord);
                        if (evidenceIndex >= 0)
                        {
                            mergedIds.Remove((evidenceRecord.Id ?? string.Empty).Trim());
                            var tombstoneId = (tombstone.Id ?? string.Empty).Trim();
                            if (tombstoneId.Length > 0) mergedIds.Add(tombstoneId);
                            merged[evidenceIndex] = tombstone;
                        }
                        else
                        {
                            AddUnique(merged, mergedIds, tombstone);
                        }
                        cloudById.Remove((evidenceRecord.Id ?? string.Empty).Trim());
                        var deletedId = (tombstone.Id ?? string.Empty).Trim();
                        if (deletedId.Length > 0) cloudById[deletedId] = tombstone;
                        recordsByHumanEvidence[evidenceId] = tombstone;
                    }
                    else if (IsDeleteTombstone(evidenceRecord) && !IsDeleteTombstone(local))
                    {
                        // The cloud tombstone wins across independently generated IDs too.
                        AddCandidate(merged, mergedIds, local, local.Id);
                    }
                    else
                    {
                        if (SameRecordContent(evidenceRecord, local))
                            MergeRecordMetadata(evidenceRecord, local);
                        // This independently generated ID may already be referenced
                        // by feedback, revisions or another device. Retain it as an
                        // explicitly disabled candidate rather than dropping its identity.
                        var duplicate=CloneRecord(local);
                        duplicate.SourceType="cloud_sync_conflict_candidate";
                        duplicate.SourceId=local.Id;
                        duplicate.Enabled=false;
                        duplicate.Status="candidate";
                        duplicate.Type="learning_candidate";
                        AddUnique(merged,mergedIds,duplicate);
                    }
                    continue;
                }

                if (preserveLocalOnly || IsDeleteTombstone(local))
                {
                    var copy = CloneRecord(local);
                    AddUnique(merged, mergedIds, copy);
                    if (evidenceId.Length > 0) recordsByHumanEvidence[evidenceId] = copy;
                }
                else
                {
                    AddCandidate(merged, mergedIds, local, id);
                }
            }
            return merged;
        }

        private static HashSet<string> DeletedEvidenceKeys(IEnumerable<KnowledgeV2Record> records)
        {
            return new HashSet<string>((records ?? Enumerable.Empty<KnowledgeV2Record>())
                .Where(IsDeleteTombstone).Select(AutoPublishedEvidenceKey)
                .Where(x => x.Length > 0), StringComparer.Ordinal);
        }

        private static List<KnowledgeV2Record> NormalizeEvidenceDeletes(
            IEnumerable<KnowledgeV2Record> records, HashSet<string> deletedEvidence)
        {
            return (records ?? Enumerable.Empty<KnowledgeV2Record>())
                .Where(x => x != null).Select(record =>
                {
                    if (IsDeleteTombstone(record)
                        || !deletedEvidence.Contains(AutoPublishedEvidenceKey(record)))
                        return record;
                    var tombstone = CloneRecord(record);
                    tombstone.Enabled = false;
                    tombstone.Status = "deleted";
                    // Do not invent a timestamp or change the original ID/evidence key.
                    return tombstone;
                }).ToList();
        }

        private static bool IsDeleteTombstone(KnowledgeV2Record record)
        {
            return record != null && !record.Enabled
                && string.Equals(record.Status ?? string.Empty, "deleted", StringComparison.OrdinalIgnoreCase);
        }

        private static string AutoPublishedEvidenceKey(KnowledgeV2Record record)
        {
            if (record == null
                || !KnowledgeV2AuthorityPolicy.IsAutoPublishedHumanEvidenceSource(record.SourceType))
                return string.Empty;
            return (record.SourceId ?? string.Empty).Trim();
        }

        private static void AddCandidate(List<KnowledgeV2Record> merged,HashSet<string> ids,
            KnowledgeV2Record source,string originalId)
        {
            var candidate=CloneRecord(source);
            if(string.Equals(candidate.SourceType,"cloud_sync_conflict_candidate",StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.Status,"candidate",StringComparison.OrdinalIgnoreCase)
                && !candidate.Enabled)
            {
                AddUnique(merged,ids,candidate);
                return;
            }

            // Retry metadata and usage counters are not a different business answer.
            // Stabilize the candidate identity across repeated syncs of the same content.
            var identity = CloneRecord(source);
            identity.UseCount = identity.AcceptedCount = identity.CorrectionCount = identity.WithdrawCount = 0;
            identity.CreatedAt = identity.UpdatedAt = identity.LastVerifiedAt = DateTime.MinValue;
            var sourceFingerprint=Fingerprint(new[]{identity});
            candidate.Id="cloud-conflict-"+sourceFingerprint.Substring(0,24);
            candidate.Title="云同步冲突待审核："+Safe(source.Title,180);
            candidate.SourceType="cloud_sync_conflict_candidate";
            candidate.SourceId=originalId??string.Empty;
            candidate.Enabled=false;
            candidate.Status="candidate";
            candidate.Authority=Math.Min(candidate.Authority,0.85);
            candidate.Confidence=Math.Min(candidate.Confidence,0.85);
            var existing = merged.FirstOrDefault(x => string.Equals(x.Id, candidate.Id, StringComparison.Ordinal));
            if (existing != null)
            {
                // A deleted conflict candidate must never reappear on another retry.
                if (!IsDeleteTombstone(existing) && SameRecordContent(existing, candidate))
                    MergeRecordMetadata(existing, candidate);
                return;
            }
            AddUnique(merged,ids,candidate);
        }

        private static void AddUnique(List<KnowledgeV2Record> records,HashSet<string> ids,KnowledgeV2Record item)
        {
            if(item==null) return;
            var id=(item.Id??string.Empty).Trim();
            if(id.Length>0 && !ids.Add(id)) return;
            records.Add(item);
        }

        private static bool SameList(IEnumerable<string> left,IEnumerable<string> right)
        {
            return (left??Enumerable.Empty<string>()).SequenceEqual(
                right??Enumerable.Empty<string>(),StringComparer.Ordinal);
        }

        private static bool SameBusinessClaims(KnowledgeV2Record left, KnowledgeV2Record right)
        {
            return string.Equals(KnowledgeV2PolicyJson.Serialize(left.Policy), KnowledgeV2PolicyJson.Serialize(right.Policy), StringComparison.Ordinal)
                && string.Equals(left.Title, right.Title, StringComparison.Ordinal)
                && string.Equals(left.Answer, right.Answer, StringComparison.Ordinal)
                && string.Equals(left.ShortAnswer, right.ShortAnswer, StringComparison.Ordinal)
                && string.Equals(left.Subject, right.Subject, StringComparison.Ordinal)
                && string.Equals(left.Predicate, right.Predicate, StringComparison.Ordinal)
                && string.Equals(left.Intent, right.Intent, StringComparison.Ordinal)
                && string.Equals(left.RiskLevel, right.RiskLevel, StringComparison.OrdinalIgnoreCase)
                && SameList(left.ProductIds, right.ProductIds)
                && SameList(left.Entities, right.Entities)
                && SameList(left.Aliases, right.Aliases)
                && SameList(left.Conditions, right.Conditions)
                && SameList(left.RequiredContext, right.RequiredContext)
                && SameList(left.Exclusions, right.Exclusions);
        }

        private static bool SameRecordContentIgnoringLifecycle(
            KnowledgeV2Record left, KnowledgeV2Record right)
        {
            if (left == null || right == null) return false;
            var normalizedLeft = CloneRecord(left);
            normalizedLeft.Enabled = right.Enabled;
            normalizedLeft.Status = right.Status;
            return SameRecordContent(normalizedLeft, right);
        }

        private static bool SameRecordContent(KnowledgeV2Record left,KnowledgeV2Record right)
        {
            if(left==null||right==null) return false;
            return string.Equals(KnowledgeV2PolicyJson.Serialize(left.Policy), KnowledgeV2PolicyJson.Serialize(right.Policy), StringComparison.Ordinal)
                && string.Equals(left.Title??string.Empty,right.Title??string.Empty,StringComparison.Ordinal)
                && string.Equals(left.Answer??string.Empty,right.Answer??string.Empty,StringComparison.Ordinal)
                && string.Equals(left.ShortAnswer??string.Empty,right.ShortAnswer??string.Empty,StringComparison.Ordinal)
                && string.Equals(left.Subject??string.Empty,right.Subject??string.Empty,StringComparison.Ordinal)
                && string.Equals(left.Predicate??string.Empty,right.Predicate??string.Empty,StringComparison.Ordinal)
                && SameList(left.Entities,right.Entities)
                && SameList(left.Aliases,right.Aliases)
                && SameList(left.Conditions,right.Conditions)
                && SameList(left.Exclusions,right.Exclusions)
                && SameList(left.RequiredContext,right.RequiredContext)
                && SameList(left.ProductIds,right.ProductIds)
                && string.Equals(left.RiskLevel??string.Empty,right.RiskLevel??string.Empty,StringComparison.OrdinalIgnoreCase)
                && string.Equals(left.SourceType??string.Empty,right.SourceType??string.Empty,StringComparison.OrdinalIgnoreCase)
                && string.Equals(left.SourceId??string.Empty,right.SourceId??string.Empty,StringComparison.Ordinal)
                && left.Authority.Equals(right.Authority)
                && left.Confidence.Equals(right.Confidence)
                && left.Enabled==right.Enabled
                && string.Equals(left.Status??string.Empty,right.Status??string.Empty,StringComparison.OrdinalIgnoreCase)
                && string.Equals(left.Type??string.Empty,right.Type??string.Empty,StringComparison.OrdinalIgnoreCase)
                && string.Equals(left.Intent??string.Empty,right.Intent??string.Empty,StringComparison.OrdinalIgnoreCase);
        }

        private static List<string> MergeEvidenceReferences(
            IEnumerable<string> targetValues, IEnumerable<string> sourceValues, bool sourceIsNewer)
        {
            var target = (targetValues ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())
                .Distinct(StringComparer.Ordinal).ToList();
            var source = (sourceValues ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())
                .Distinct(StringComparer.Ordinal).ToList();
            var combined = target.Concat(source).Distinct(StringComparer.Ordinal).ToList();
            if (combined.Count <= 32) return combined;

            // Keep the newest tail from both devices instead of allowing the first
            // device's 32 historical references to starve every reference from the
            // other branch. Each branch's insertion order is chronological.
            var first = (sourceIsNewer ? source : target).AsEnumerable().Reverse().ToList();
            var second = (sourceIsNewer ? target : source).AsEnumerable().Reverse().ToList();
            var selected = new List<string>(32);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var firstIndex = 0;
            var secondIndex = 0;
            while (selected.Count < 32 && (firstIndex < first.Count || secondIndex < second.Count))
            {
                if (firstIndex < first.Count)
                {
                    var value = first[firstIndex++];
                    if (seen.Add(value)) selected.Add(value);
                }
                if (selected.Count < 32 && secondIndex < second.Count)
                {
                    var value = second[secondIndex++];
                    if (seen.Add(value)) selected.Add(value);
                }
            }
            selected.Reverse();
            return selected;
        }

        private static void MergeRecordMetadata(KnowledgeV2Record target,KnowledgeV2Record source)
        {
            if(target==null||source==null) return;
            target.UseCount=Math.Max(Math.Max(0,target.UseCount),Math.Max(0,source.UseCount));
            target.AcceptedCount=Math.Max(Math.Max(0,target.AcceptedCount),Math.Max(0,source.AcceptedCount));
            var sourceIsNewer = source.UpdatedAt >= target.UpdatedAt;
            target.EvidenceImageKnowledgeIds=MergeEvidenceReferences(
                target.EvidenceImageKnowledgeIds, source.EvidenceImageKnowledgeIds, sourceIsNewer);
            target.EvidenceImageMessageRefs=MergeEvidenceReferences(
                target.EvidenceImageMessageRefs, source.EvidenceImageMessageRefs, sourceIsNewer);
            target.EvidenceOrderRefs=MergeEvidenceReferences(
                target.EvidenceOrderRefs, source.EvidenceOrderRefs, sourceIsNewer);
            target.CorrectionCount=Math.Max(Math.Max(0,target.CorrectionCount),Math.Max(0,source.CorrectionCount));
            target.WithdrawCount=Math.Max(Math.Max(0,target.WithdrawCount),Math.Max(0,source.WithdrawCount));
            if(target.CreatedAt==DateTime.MinValue
                || (source.CreatedAt!=DateTime.MinValue && source.CreatedAt<target.CreatedAt))
                target.CreatedAt=source.CreatedAt;
            if(source.UpdatedAt>target.UpdatedAt) target.UpdatedAt=source.UpdatedAt;
            if(source.LastVerifiedAt>target.LastVerifiedAt) target.LastVerifiedAt=source.LastVerifiedAt;
        }

        private static KnowledgeV2Record CloneRecord(KnowledgeV2Record record)
        {
            return JsonConvert.DeserializeObject<KnowledgeV2Record>(
                JsonConvert.SerializeObject(record))??new KnowledgeV2Record();
        }

        private static string Backup(ShopContext shop,IEnumerable<KnowledgeV2Record> records,int cloudRevision)
        {
            var directory=Paths.GetBackupRoot(shop);
            Directory.CreateDirectory(directory);
            var path=Path.Combine(directory,"knowledge-v2-cloud-before-apply-"
                +DateTime.Now.ToString("yyyyMMdd-HHmmssfff")+"-"+Guid.NewGuid().ToString("N").Substring(0,6)+".json");
            var snapshot=new JObject
            {
                ["shop_ref"]=MyWebSocketServer.DiagnosticRef("shop",shop.ShopKey),
                ["cloud_revision"]=cloudRevision,
                ["created_at_utc"]=DateTime.UtcNow.ToString("o"),
                ["records"]=JArray.FromObject((records??Enumerable.Empty<KnowledgeV2Record>()).ToList())
            };
            File.WriteAllText(path,snapshot.ToString(Formatting.Indented),new UTF8Encoding(false));
            return path;
        }

        private static string FingerprintPrefix(string fingerprint)
        {
            fingerprint=fingerprint??string.Empty;
            return fingerprint.Length<=16?fingerprint:fingerprint.Substring(0,16);
        }

        private static readonly object DiagnosticsSync=new object();
        private static void WriteDiagnosticsSnapshot()
        {
            try
            {
                lock(DiagnosticsSync)
                {
                    var shops=new JArray();
                    foreach(var state in States.Values)
                    {
                        if(state==null) continue;
                        lock(state.SyncRoot)
                        {
                            int baselineRecordCount;
                            var baselineEstimatedBytes = EstimateBaselineBytes(state.Baseline, out baselineRecordCount);
                            shops.Add(new JObject
                            {
                                ["shopRef"]=state.ShopRef??string.Empty,
                                ["baselineRecordCount"]=baselineRecordCount,
                                ["baselineEstimatedBytes"]=baselineEstimatedBytes,
                                ["baselineCacheSkipped"]=state.BaselineCacheSkipped,
                                ["cloudRevision"]=state.Revision,
                                 ["feedbackStatus"]=state.FeedbackStatus,
                                ["strategySyncStatus"]=state.StrategySyncStatus,
                                ["localRecordCount"]=state.LastLocalRecordCount,
                                ["cloudRecordCount"]=state.LastCloudRecordCount,
                                ["localFingerprintPrefix"]=state.LastLocalFingerprintPrefix??string.Empty,
                                ["cloudFingerprintPrefix"]=state.LastCloudFingerprintPrefix??string.Empty,
                                ["converged"]=state.LastConverged,
                                ["syncing"]=Volatile.Read(ref state.Syncing)!=0,
                                ["lastAttemptUtc"]=state.LastAttemptUtc.HasValue?state.LastAttemptUtc.Value.ToString("o"):null,
                                ["lastSuccessUtc"]=state.LastSuccessUtc.HasValue?state.LastSuccessUtc.Value.ToString("o"):null,
                                ["lastStatus"]=state.LastStatus??string.Empty
                            });
                        }
                    }

                    int processId;
                    long processStartTicks;
                    using(var process=Process.GetCurrentProcess())
                    {
                        processId=process.Id;
                        processStartTicks=process.StartTime.ToUniversalTime().Ticks;
                    }
                    var snapshot=new JObject
                    {
                        ["schemaVersion"]=1,
                        ["collectedAtUtc"]=DateTime.UtcNow.ToString("o"),
                        ["processId"]=processId,
                        ["processStartTimeUtcTicks"]=processStartTicks,
                        ["cacheBudget"]=new JObject
                        {
                            ["maxCachedStates"]=MaxCachedCloudSyncStates,
                            ["maxCachedBaselineRecords"]=MaxCachedBaselineRecords,
                            ["maxCachedBaselineBytes"]=MaxCachedBaselineBytes,
                            ["maxCachedBaselineRecordsPerShop"]=MaxCachedBaselineRecordsPerShop,
                            ["maxCachedBaselineBytesPerShop"]=MaxCachedBaselineBytesPerShop,
                            ["maxConcurrentCloudSyncs"]=MaxConcurrentCloudSyncs,
                            ["activeCloudSyncs"]=MaxConcurrentCloudSyncs-CloudSyncSlots.CurrentCount
                        },
                        ["shops"]=shops
                    };
                    var directory=Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "QianniuAiBot","diagnostics");
                    Directory.CreateDirectory(directory);
                    var path=Path.Combine(directory,"knowledge-v2-sync-snapshot.json");
                    var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
                    try
                    {
                        File.WriteAllText(temp,snapshot.ToString(Formatting.None),new UTF8Encoding(false));
                        if(File.Exists(path)) File.Replace(temp,path,null);
                        else File.Move(temp,path);
                    }
                    finally
                    {
                        if(File.Exists(temp)) File.Delete(temp);
                    }
                }
            }
            catch(Exception ex)
            {
                Log.ErrorWithMaxCount("Knowledge V2 只读同步诊断快照写入失败："+Safe(ex.Message,180),5);
            }
        }

        private static string Fingerprint(IEnumerable<KnowledgeV2Record> records)
        {
            return KnowledgeEngineV2Repository.ComputeCloudSyncFingerprint(records);
        }
        private static string Safe(string value,int max){value=(value??string.Empty).Replace("\r"," ").Replace("\n"," ").Trim();return value.Length<=max?value:value.Substring(0,max)+"...";}
    }
}
