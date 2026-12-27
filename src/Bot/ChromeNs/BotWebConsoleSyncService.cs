using Bot.ShopScope;
using Bot.Knowledge;
using Bot.UpdateNs;
using BotLib;
using BotLib.Db.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Bot
{
    public partial class App
    {
        private readonly object _botWebConsoleBootstrap =
            ChromeNs.BotWebConsoleSyncService.InitializeForApp();
    }
}

namespace Bot.ChromeNs
{
    internal static class BotWebConsoleSyncService
    {
        private const string Scope = "shop-cloud";
        private const string PauseKey = "BotWebRemotePause";
        private const string MessageSyncKey = "BotWebMessageSync";
        private const string ManualReplyKey = "BotWebAllowManualReply";
        private const string IntervalKey = "BotWebSyncIntervalSeconds";
        private const string ProcessedCommandsKey = "BotWebProcessedCommandIds";
        private const int MaxPendingMessagesPerShop = 20000;
        private const long MaxPendingMessageBytesPerShop = 64L * 1024 * 1024;
        // A disconnected shop must not multiply the per-shop outbox limit into
        // unbounded process memory. Rejected messages remain in the desktop mirror
        // and are retried by the next full conversation scan.
        private const int MaxPendingMessagesAcrossShops = 80000;
        private const long MaxPendingMessageBytesAcrossShops = 256L * 1024 * 1024;
        private const int MaxCapturedMessageSignaturesPerShop = 30000;
        private const int MaxCapturedMessageSignaturesAcrossShops = 250000;
        private static readonly object PendingMessageBudgetSync = new object();
        private static readonly object CapturedSignatureBudgetSync = new object();
        private static Queue<CapturedSignatureEntry> CapturedSignatureOrder = new Queue<CapturedSignatureEntry>();
        private static int _capturedMessageSignatureCount;
        private static int _pendingMessageCountAcrossShops;
        private static long _pendingMessageBytesAcrossShops;
        private static long _pendingMessageBackpressureCount;

        private sealed class WebMessage
        {
            public string MessageKey;
            public string Seller;
            public string Buyer;
            public string Role;
            public string Text;
            public string MessageType;
            public bool IsBot;
            public bool Withdrawn;
            public DateTime OccurredAt;
            public byte[] AttachmentBytes;
            public string AttachmentMime;
            public string AttachmentName;
            public string AttachmentSha256;
        }

        private sealed class CapturedSignatureEntry
        {
            public string ShopId;
            public string MessageKey;
            public string Signature;
        }

        private sealed class ShopWebState
        {
            public ShopContext Shop;
            public readonly ConcurrentDictionary<string, WebMessage> PendingMessages =
                new ConcurrentDictionary<string, WebMessage>(StringComparer.Ordinal);
            public readonly object PendingMessagesSync = new object();
            public long PendingMessageBytes;
            public readonly ConcurrentDictionary<string, string> CapturedMessageSignatures =
                new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            public readonly ConcurrentDictionary<long, JObject> PendingCommandResults =
                new ConcurrentDictionary<long, JObject>();
            public readonly object PendingCommandResultsSync = new object();
            public readonly ConcurrentDictionary<long, KnowledgeOperation> KnowledgeOperations =
                new ConcurrentDictionary<long, KnowledgeOperation>();
            public readonly object ProcessedSync = new object();
            public readonly HashSet<long> ProcessedCommands = new HashSet<long>();
            public volatile bool RemotePause;
            public volatile bool MessageSyncEnabled = true;
            public volatile bool AllowManualReply = true;
            public volatile int SyncIntervalSeconds = 3;
            public DateTime NextSyncUtc = DateTime.MinValue;
            public DateTime LastFullConversationMirrorScanUtc = DateTime.MinValue;
            public DateTime ImageKnowledgeForbiddenUntilUtc = DateTime.MinValue;
            public int ImageKnowledgeForbiddenCount;
            // Authorization failures are isolated to this ShopId's state. A shop
            // returning 403 must not throttle another authorized shop's sync loop.
            public DateTime AuthorizationRetryAfterUtc = DateTime.MinValue;
            public int AuthorizationFailureCount;
            public string AuthorizationSyncError = string.Empty;
            public int Syncing;
            public bool Loaded;
        }

        private static readonly Lazy<string> KnowledgeDeviceId = new Lazy<string>(() =>
        {
            try
            {
                var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "qnbot");
                Directory.CreateDirectory(root);
                var path = Path.Combine(root, "knowledge-operation-device-id");
                if (!File.Exists(path))
                {
                    try
                    {
                        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        using (var writer = new StreamWriter(stream))
                            writer.Write(Guid.NewGuid().ToString("N"));
                    }
                    catch (IOException) { if (!File.Exists(path)) throw; }
                }
                var value = File.ReadAllText(path).Trim();
                Guid parsed;
                return Guid.TryParseExact(value, "N", out parsed) && parsed != Guid.Empty ? parsed.ToString("N") : string.Empty;
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("知识操作设备标识无法读取：" + ex.GetType().Name, 5);
                return string.Empty;
            }
        });

        internal static string LocalKnowledgeDeviceId { get { return KnowledgeDeviceId.Value; } }

        private sealed class KnowledgeOperation
        {
            public string Claim;
            public string JournalScope;
            public string JournalPath;
            public readonly CancellationTokenSource Cancellation = new CancellationTokenSource();
            public readonly object Sync = new object();
            public JObject Progress = new JObject();
            public bool Finished;
        }

        // The sync timer runs every second, but the underlying store writes
        // shops.json + the per-shop profile on GetOrCreate. A weak per-QN cache
        // preserves timely seller-identity changes without retaining dead QNs.
        private static readonly TimeSpan ShopSnapshotRefreshInterval = TimeSpan.FromMinutes(1);

        private sealed class CachedShopSnapshot
        {
            public readonly object Sync = new object();
            public string Nick;
            public string TargetId;
            public string Display;
            public ShopContext Shop;
            public DateTime NextRefreshUtc;
        }

        private static readonly ConditionalWeakTable<QN, CachedShopSnapshot> ShopSnapshots =
            new ConditionalWeakTable<QN, CachedShopSnapshot>();
        private static long _shopSnapshotCacheHits;
        private static long _shopSnapshotRefreshes;

        internal static long ShopSnapshotCacheHits
        {
            get { return Interlocked.Read(ref _shopSnapshotCacheHits); }
        }

        internal static long ShopSnapshotRefreshes
        {
            get { return Interlocked.Read(ref _shopSnapshotRefreshes); }
        }

        private static readonly ShopScopedPathProvider Paths = new ShopScopedPathProvider();
        private static readonly ShopProfileStore Profiles = new ShopProfileStore(Paths);
        private static readonly ConcurrentDictionary<string, ShopWebState> States =
            new ConcurrentDictionary<string, ShopWebState>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<int, Func<BuyerMessageBurstLease, Task>> InstalledWrappers =
            new ConcurrentDictionary<int, Func<BuyerMessageBurstLease, Task>>();
        private static readonly ConcurrentDictionary<int, byte> HandlerReplacementWarnings =
            new ConcurrentDictionary<int, byte>();
        private static readonly DateTime ProcessStartedAt = SafeProcessStart();

        private static Timer _syncTimer;
        private static Timer _patchTimer;
        private static int _initialized;

        public static object InitializeForApp()
        {
            if (Interlocked.Exchange(ref _initialized, 1) != 0) return new object();
            PatchExisting();
            _patchTimer = new Timer(_ => PatchExisting(), null, 350, 900);
            _syncTimer = new Timer(_ => QueueDueSyncs(), null, 1500, 1000);
            Log.Info("Bot Web端同步已启动：每个 ShopId 使用独立令牌、消息队列、命令状态和远程开关。" );
            return new object();
        }

        internal static bool IsRemotePaused
        {
            get
            {
                var shop = ShopSettingsScope.Current;
                return shop != null && GetState(shop).RemotePause;
            }
        }

        private static ShopWebState GetState(ShopContext shop)
        {
            if (shop == null) throw new ArgumentNullException(nameof(shop));
            var state = States.GetOrAdd(shop.ShopId, _ => new ShopWebState { Shop = shop });
            state.Shop = shop;
            if (!state.Loaded) LoadSettings(state);
            return state;
        }

        private static void LoadSettings(ShopWebState state)
        {
            lock (state.ProcessedSync)
            {
                if (state.Loaded) return;
                using (ShopSettingsScope.Enter(state.Shop))
                {
                    state.RemotePause = ReadBool(PauseKey, false);
                    state.MessageSyncEnabled = ReadBool(MessageSyncKey, true);
                    state.AllowManualReply = ReadBool(ManualReplyKey, true);
                    int parsed;
                    var interval = PersistentParams.GetParam2Key(IntervalKey, Scope, "3");
                    state.SyncIntervalSeconds = int.TryParse(interval, out parsed)
                        ? Math.Max(2, Math.Min(60, parsed))
                        : 3;
                    state.ProcessedCommands.Clear();
                    var raw = PersistentParams.GetParam2Key(ProcessedCommandsKey, Scope, string.Empty);
                    foreach (var part in (raw ?? string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        long id;
                        if (long.TryParse(part, out id) && id > 0) state.ProcessedCommands.Add(id);
                    }
                }
                state.NextSyncUtc = DateTime.UtcNow;
                state.Loaded = true;
            }
        }

        private static bool ReadBool(string key, bool defaultValue)
        {
            return string.Equals(
                PersistentParams.GetParam2Key(key, Scope, defaultValue ? "true" : "false"),
                "true",
                StringComparison.OrdinalIgnoreCase);
        }

        private static void SaveBool(string key, bool value)
        {
            PersistentParams.TrySaveParam2Key(key, Scope, value ? "true" : "false");
        }

        private static void PatchExisting()
        {
            try
            {
                QN[] qns;
                try { qns = QN.QNSet == null ? new QN[0] : QN.QNSet.ToArray(); }
                catch { return; }

                var coordinatorField = typeof(QN).GetField(
                    "_buyerMessageBurstCoordinator",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                var handlerField = typeof(BuyerMessageBurstCoordinator).GetField(
                    "_handler",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (coordinatorField == null || handlerField == null) return;

                foreach (var qn in qns)
                {
                    if (qn == null) continue;
                    var coordinator = coordinatorField.GetValue(qn) as BuyerMessageBurstCoordinator;
                    if (coordinator == null) continue;
                    var key = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(coordinator);
                    var current = handlerField.GetValue(coordinator) as Func<BuyerMessageBurstLease, Task>;
                    if (current == null) continue;

                    Func<BuyerMessageBurstLease, Task> installed;
                    if (InstalledWrappers.TryGetValue(key, out installed))
                    {
                        if (!ReferenceEquals(current, installed) && HandlerReplacementWarnings.TryAdd(key, 0))
                            Log.Info("Bot Web端消息处理器已被其他模块继续包装；保持单次安装，避免闭包链增长。" );
                        continue;
                    }

                    var capturedQn = qn;
                    var next = current;
                    Func<BuyerMessageBurstLease, Task> wrapped =
                        lease => HandleBurstAsync(capturedQn, next, lease);
                    handlerField.SetValue(coordinator, wrapped);
                    InstalledWrappers[key] = wrapped;
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("安装 Bot Web端店铺消息观察器失败：" + Safe(ex.Message, 260), 10);
            }
        }

        private static async Task HandleBurstAsync(
            QN qn,
            Func<BuyerMessageBurstLease, Task> next,
            BuyerMessageBurstLease lease)
        {
            if (next == null) return;
            var shop = ResolveShop(qn, lease == null ? null : lease.Burst);
            if (shop == null)
            {
                await next(lease);
                return;
            }

            using (ShopSettingsScope.Enter(shop))
            {
                var state = GetState(shop);
                var burst = lease == null ? null : lease.Burst;
                if (burst != null)
                {
                    CaptureConversation(state, burst);
                    if (state.RemotePause && burst.HasReplyableItem)
                    {
                        Log.Info("Bot Web端已暂停本店智能自动回复: shop=" + shop.ShopId
                            + ", seller=" + Safe(burst.SellerNick, 80)
                            + ", buyer=" + Safe(burst.BuyerNick, 80));
                        return;
                    }
                }
                await next(lease);
            }
        }

        private static ShopContext ResolveShop(QN qn, BuyerMessageBurst burst)
        {
            try
            {
                if (qn != null && qn.Seller != null)
                    return Profiles.GetOrCreate(ShopIdentityResolver.Resolve(qn.Seller)).ToContext();
                if (burst != null && !string.IsNullOrWhiteSpace(burst.SellerNick))
                    return ShopContextLocator.ResolveRuntimeBySellerNick(burst.SellerNick);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Bot Web端无法解析消息所属店铺：" + Safe(ex.Message, 220), 20);
            }
            return null;
        }

        private static void CaptureConversation(ShopWebState state, BuyerMessageBurst burst)
        {
            if (state == null || !state.MessageSyncEnabled || burst == null) return;
            var seller = (burst.SellerNick ?? string.Empty).Trim();
            var buyer = (burst.BuyerNick ?? string.Empty).Trim();
            if (seller.Length == 0 || buyer.Length == 0) return;
            try
            {
                var turns = ConversationContextStore.GetMirrorTurns(seller, buyer, 100);
                foreach (var turn in turns)
                    CaptureTurn(state, seller, buyer, turn);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("收集本店 Bot Web 会话消息失败：" + Safe(ex.Message, 260), 10);
            }
        }

        private static void CaptureRecentConversations(ShopWebState state)
        {
            if (state == null || !state.MessageSyncEnabled || state.Shop == null) return;
            try
            {
                // Keep the hot path bounded, but periodically replay the complete
                // seven-day mirror so messages/images older than the latest 100 turns are
                // eventually delivered after startup, cache recovery, or backpressure.
                var nowUtc = DateTime.UtcNow;
                var fullMirrorScan = state.LastFullConversationMirrorScanUtc == DateTime.MinValue
                    || nowUtc - state.LastFullConversationMirrorScanUtc >= TimeSpan.FromMinutes(1);
                // Stream one buyer timeline at a time to avoid cloning every shop
                // conversation and every retained turn into one large temporary List.
                var signaturesToPrune = state.CapturedMessageSignatures.Count > MaxCapturedMessageSignaturesPerShop
                    ? new HashSet<string>(state.CapturedMessageSignatures.Keys, StringComparer.Ordinal)
                    : null;
                foreach (var snapshot in ConversationContextStore.EnumerateMirrorConversationSnapshots(
                    state.Shop.ShopId, fullMirrorScan ? 0 : 100))
                {
                    if (snapshot == null || snapshot.Turns == null) continue;
                    foreach (var turn in snapshot.Turns)
                    {
                        var key = CaptureTurn(state, snapshot.Seller, snapshot.Buyer, turn);
                        if (signaturesToPrune != null && !string.IsNullOrWhiteSpace(key))
                            signaturesToPrune.Remove(key);
                    }
                }
                if (signaturesToPrune != null)
                {
                    foreach (var key in signaturesToPrune)
                    {
                        if (!state.PendingMessages.ContainsKey(key))
                            RemoveCapturedMessageSignature(state, key);
                    }
                }
                if (fullMirrorScan)
                    state.LastFullConversationMirrorScanUtc = nowUtc;
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("收集本店 Bot Web 买家会话快照失败：" + Safe(ex.Message, 260), 10);
            }
        }

        private static string CaptureTurn(
            ShopWebState state,
            string seller,
            string buyer,
            ConversationContextTurn turn)
        {
            if (state == null || turn == null) return string.Empty;
            var role = string.Equals(turn.Role, "assistant", StringComparison.Ordinal)
                ? "assistant"
                : (string.Equals(turn.Role, "user", StringComparison.Ordinal) ? "user" : string.Empty);
            if (role.Length == 0) return string.Empty;

            var text = (turn.Text ?? string.Empty).Replace("\0", string.Empty).Trim();
            var isBot = false;
            const string botEchoMarker = "[A]";
            if (!turn.Withdrawn && role == "assistant"
                && text.EndsWith(botEchoMarker, StringComparison.OrdinalIgnoreCase))
            {
                text = text.Substring(0, text.Length - botEchoMarker.Length).TrimEnd();
                isBot = text.Length > 0;
            }
            var normalizedPlaceholder = (text ?? string.Empty).Trim();
            var isImage = turn.HasImage
                || string.Equals(normalizedPlaceholder, "[图片]", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalizedPlaceholder, "图片消息", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalizedPlaceholder, "[image]", StringComparison.OrdinalIgnoreCase);
            if (turn.Withdrawn && string.IsNullOrWhiteSpace(text))
                text = "已撤回一条消息";
            if (text.Length == 0 && isImage) text = "[图片]";
            if (text.Length == 0) return string.Empty;

            var occurredAt = turn.Timestamp == DateTime.MinValue ? DateTime.Now : turn.Timestamp;
            var messageKey = (turn.MessageKey ?? string.Empty).Trim();
            if (messageKey.Length == 0)
                messageKey = Hash(state.Shop.ShopId + "|" + seller + "|" + buyer + "|"
                    + role + "|" + occurredAt.ToUniversalTime().Ticks + "|" + text);
            else if (messageKey.Length > 200)
                messageKey = Hash(messageKey);

            byte[] attachmentBytes = null;
            var attachmentMime = string.Empty;
            var attachmentName = string.Empty;
            var attachmentSha = string.Empty;
            if (isImage && !turn.Withdrawn)
            {
                try
                {
                    var imagePath = VisionImageCacheService.TryGetCompletedCachedImagePath(
                        state.Shop.ShopId, seller, buyer, turn.MessageKey ?? messageKey);
                    if (!string.IsNullOrWhiteSpace(imagePath) && System.IO.File.Exists(imagePath))
                    {
                        var candidate = System.IO.File.ReadAllBytes(imagePath);
                        if (candidate.Length > 0 && candidate.Length <= VisualImageKnowledgeService.MaxImageBytes)
                        {
                            var mime = VisionImageResolver.DetectMime(candidate);
                            if (mime == "image/jpeg" || mime == "image/png"
                                || mime == "image/webp" || mime == "image/gif")
                            {
                                using (var sha = SHA256.Create())
                                    attachmentSha = BitConverter.ToString(sha.ComputeHash(candidate)).Replace("-", "").ToLowerInvariant();
                                attachmentBytes = candidate;
                                attachmentMime = mime;
                                attachmentName = "买家图片-" + occurredAt.ToString("yyyyMMdd-HHmmss")
                                    + System.IO.Path.GetExtension(imagePath);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Info("Bot Web镜像图片附件暂不可用，后续同步周期会重试: " + Safe(ex.Message, 180));
                }
            }

            var signature = Hash(role + "|" + text + "|" + occurredAt.ToUniversalTime().Ticks
                + "|" + turn.Withdrawn + "|" + isBot + "|" + isImage + "|" + attachmentSha);
            lock (state.PendingMessagesSync)
            {
                // Serialize capture/signature updates with the remote disable transition.
                // An image first arrives as a text-only placeholder while the browser cache
                // finishes; once its bytes are ready the attachment hash changes the signature
                // and the same message key is upserted with the original image.
                if (!state.MessageSyncEnabled) return string.Empty;

                string previous;
                if (state.CapturedMessageSignatures.TryGetValue(messageKey, out previous)
                    && string.Equals(previous, signature, StringComparison.Ordinal))
                    return messageKey;

                if (EnqueueMessage(state, seller, buyer, role, text, isImage ? "image" : "text",
                    occurredAt, messageKey, turn.Withdrawn, isBot,
                    attachmentBytes, attachmentMime, attachmentName, attachmentSha))
                    RecordCapturedMessageSignature(state, state.Shop.ShopId, messageKey, signature);
            }
            return messageKey;
        }

        private static void RecordCapturedMessageSignature(
            ShopWebState state, string shopKey, string messageKey, string signature)
        {
            if (state == null || string.IsNullOrWhiteSpace(shopKey)
                || string.IsNullOrWhiteSpace(messageKey) || string.IsNullOrWhiteSpace(signature)) return;
            while (true)
            {
                string previous;
                if (state.CapturedMessageSignatures.TryGetValue(messageKey, out previous))
                {
                    if (string.Equals(previous, signature, StringComparison.Ordinal)
                        || state.CapturedMessageSignatures.TryUpdate(messageKey, signature, previous)) break;
                }
                else if (state.CapturedMessageSignatures.TryAdd(messageKey, signature))
                {
                    Interlocked.Increment(ref _capturedMessageSignatureCount);
                    break;
                }
            }
            lock (CapturedSignatureBudgetSync)
            {
                CapturedSignatureOrder.Enqueue(new CapturedSignatureEntry
                { ShopId = shopKey, MessageKey = messageKey, Signature = signature });
                TrimCapturedMessageSignaturesLocked(MaxCapturedMessageSignaturesAcrossShops);
                if (CapturedSignatureOrder.Count > MaxCapturedMessageSignaturesAcrossShops * 2)
                    CompactCapturedSignatureOrderLocked();
            }
        }

        private static bool RemoveCapturedMessageSignature(ShopWebState state, string messageKey)
        {
            if (state == null || string.IsNullOrWhiteSpace(messageKey)) return false;
            string ignored;
            if (!state.CapturedMessageSignatures.TryRemove(messageKey, out ignored)) return false;
            if (Interlocked.Decrement(ref _capturedMessageSignatureCount) < 0)
                Interlocked.Exchange(ref _capturedMessageSignatureCount, 0);
            return true;
        }

        private static int TrimCapturedMessageSignatures(int maxCount)
        {
            lock (CapturedSignatureBudgetSync)
            {
                TrimCapturedMessageSignaturesLocked(maxCount);
                return Math.Max(0, Volatile.Read(ref _capturedMessageSignatureCount));
            }
        }

        internal static int TrimCapturedMessageSignaturesForTesting(int maxCount)
        {
            return TrimCapturedMessageSignatures(maxCount);
        }

        internal static int GetCapturedMessageSignatureCount()
        {
            return Math.Max(0, Volatile.Read(ref _capturedMessageSignatureCount));
        }

        private static void TrimCapturedMessageSignaturesLocked(int maxCount)
        {
            maxCount = Math.Max(0, maxCount);
            var scanLimit = CapturedSignatureOrder.Count;
            while (Volatile.Read(ref _capturedMessageSignatureCount) > maxCount
                && scanLimit-- > 0 && CapturedSignatureOrder.Count > 0)
            {
                var entry = CapturedSignatureOrder.Dequeue();
                if (entry == null || string.IsNullOrWhiteSpace(entry.ShopId)
                    || string.IsNullOrWhiteSpace(entry.MessageKey)) continue;
                ShopWebState state;
                if (!States.TryGetValue(entry.ShopId, out state) || state == null) continue;
                if (state.PendingMessages.ContainsKey(entry.MessageKey))
                {
                    CapturedSignatureOrder.Enqueue(entry);
                    continue;
                }
                string current;
                if (state.CapturedMessageSignatures.TryGetValue(entry.MessageKey, out current)
                    && string.Equals(current, entry.Signature, StringComparison.Ordinal))
                    RemoveCapturedMessageSignature(state, entry.MessageKey);
            }
        }

        private static void CompactCapturedSignatureOrderLocked()
        {
            var compact = new Queue<CapturedSignatureEntry>();
            foreach (var pair in States.ToArray())
            {
                var state = pair.Value;
                if (state == null) continue;
                foreach (var signature in state.CapturedMessageSignatures)
                    compact.Enqueue(new CapturedSignatureEntry
                    { ShopId = pair.Key, MessageKey = signature.Key, Signature = signature.Value });
            }
            CapturedSignatureOrder = compact;
        }

        private static long PendingMessageSizeBytes(WebMessage item)
        {
            if (item == null) return 0;
            return 256L
                + Encoding.UTF8.GetByteCount(item.MessageKey ?? string.Empty)
                + Encoding.UTF8.GetByteCount(item.Seller ?? string.Empty)
                + Encoding.UTF8.GetByteCount(item.Buyer ?? string.Empty)
                + Encoding.UTF8.GetByteCount(item.Role ?? string.Empty)
                + Encoding.UTF8.GetByteCount(item.Text ?? string.Empty)
                + Encoding.UTF8.GetByteCount(item.MessageType ?? string.Empty)
                + (item.AttachmentBytes == null ? 0 : item.AttachmentBytes.Length);
        }

        private static long GetPendingMessageBytes(ShopWebState state)
        {
            if (state == null) return 0;
            lock (state.PendingMessagesSync) return state.PendingMessageBytes;
        }

        private static bool EnqueueMessage(
            ShopWebState state,
            string seller,
            string buyer,
            string role,
            string text,
            string messageType,
            DateTime occurredAt,
            string messageKey,
            bool withdrawn = false,
            bool isBot = false,
            byte[] attachmentBytes = null,
            string attachmentMime = null,
            string attachmentName = null,
            string attachmentSha256 = null)
        {
            if (state == null || !state.MessageSyncEnabled) return false;
            seller = Safe(seller, 120);
            buyer = Safe(buyer, 120);
            role = string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase)
                ? "assistant"
                : (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase) ? "user" : "system");
            text = (text ?? string.Empty).Replace("\0", string.Empty).Trim();
            if (text.Length == 0) return false;
            if (text.Length > 6000) text = text.Substring(0, 6000);
            if (occurredAt == DateTime.MinValue) occurredAt = DateTime.Now;
            if (string.IsNullOrWhiteSpace(messageKey))
                messageKey = Hash(state.Shop.ShopId + "|" + seller + "|" + buyer + "|" + role + "|"
                    + occurredAt.ToUniversalTime().Ticks + "|" + text);
            var item = new WebMessage
            {
                MessageKey = Safe(messageKey, 200),
                Seller = seller,
                Buyer = buyer,
                Role = role,
                Text = text,
                MessageType = Safe(messageType, 50),
                IsBot = isBot,
                Withdrawn = withdrawn,
                OccurredAt = occurredAt,
                AttachmentBytes = withdrawn ? null : attachmentBytes,
                AttachmentMime = withdrawn ? string.Empty : Safe(attachmentMime, 40),
                AttachmentName = withdrawn ? string.Empty : Safe(attachmentName, 180),
                AttachmentSha256 = withdrawn ? string.Empty : Safe(attachmentSha256, 64)
            };
            // Apply count and byte backpressure instead of evicting unsent messages.
            // A rejected item is deliberately not marked in CapturedMessageSignatures,
            // so the next sync cycle retries it after the current 500-message batch drains.
            lock (state.PendingMessagesSync)
            {
                // Re-check after taking the lock: the sync switch may have changed
                // after the fast-path check above.
                if (!state.MessageSyncEnabled) return false;

                WebMessage previous;
                var exists = state.PendingMessages.TryGetValue(item.MessageKey, out previous);
                var nextCount = state.PendingMessages.Count + (exists ? 0 : 1);
                var previousBytes = exists ? PendingMessageSizeBytes(previous) : 0;
                var nextBytes = Math.Max(0, state.PendingMessageBytes - previousBytes)
                    + PendingMessageSizeBytes(item);
                if (nextCount > MaxPendingMessagesPerShop || nextBytes > MaxPendingMessageBytesPerShop)
                {
                    var total = Interlocked.Increment(ref _pendingMessageBackpressureCount);
                    if (total <= 3 || total % 100 == 0)
                    {
                        Log.Info("Bot Web消息同步队列达到容量上限，未入队消息保留在桌面镜像中等待后续同步: "
                            + "backpressureEvents=" + total
                            + ", pending=" + state.PendingMessages.Count
                            + ", pendingBytes=" + state.PendingMessageBytes
                            + ", countLimit=" + MaxPendingMessagesPerShop
                            + ", byteLimit=" + MaxPendingMessageBytesPerShop);
                    }
                    return false;
                }
                if (!TryEnqueueWithinGlobalBudget(state, item, previous, nextCount, nextBytes))
                {
                    var total = Interlocked.Increment(ref _pendingMessageBackpressureCount);
                    if (total <= 3 || total % 100 == 0)
                    {
                        Log.Info("Bot Web跨店铺消息同步队列达到全局容量上限，未入队消息保留在桌面镜像中等待后续同步: "
                            + "backpressureEvents=" + total
                            + ", pendingTotal=" + GetPendingMessageCountAcrossShops()
                            + ", pendingBytesTotal=" + GetPendingMessageBytesAcrossShops()
                            + ", countLimit=" + MaxPendingMessagesAcrossShops
                            + ", byteLimit=" + MaxPendingMessageBytesAcrossShops);
                    }
                    return false;
                }
            }
            return true;
        }

        private static bool TryEnqueueWithinGlobalBudget(
            ShopWebState state, WebMessage item, WebMessage previous, int nextCount, long nextBytes)
        {
            if (state == null || item == null) return false;
            var countDelta = previous == null ? 1 : 0;
            var byteDelta = PendingMessageSizeBytes(item)
                - (previous == null ? 0 : PendingMessageSizeBytes(previous));
            lock (PendingMessageBudgetSync)
            {
                var nextTotalCount = _pendingMessageCountAcrossShops + countDelta;
                var nextTotalBytes = _pendingMessageBytesAcrossShops + byteDelta;
                if (nextTotalCount < 0 || nextTotalBytes < 0
                    || nextTotalCount > MaxPendingMessagesAcrossShops
                    || nextTotalBytes > MaxPendingMessageBytesAcrossShops)
                    return false;

                // Caller holds this shop's PendingMessagesSync. Mutate the shop queue
                // before publishing the global counters, so failed insertion cannot
                // reserve budget without an actual queued message.
                state.PendingMessages[item.MessageKey] = item;
                state.PendingMessageBytes = nextBytes;
                _pendingMessageCountAcrossShops = nextTotalCount;
                _pendingMessageBytesAcrossShops = nextTotalBytes;
                return true;
            }
        }

        private static void RemoveAcknowledgedMessages(ShopWebState state, IEnumerable<WebMessage> snapshot)
        {
            if (state == null || snapshot == null) return;
            lock (state.PendingMessagesSync)
            {
                lock (PendingMessageBudgetSync)
                {
                    var removedCount = 0;
                    long removedBytes = 0;
                    foreach (var item in snapshot)
                    {
                        if (item == null) continue;
                        if (!((ICollection<KeyValuePair<string, WebMessage>>)state.PendingMessages).Remove(
                            new KeyValuePair<string, WebMessage>(item.MessageKey, item)))
                            continue;
                        removedCount++;
                        var itemBytes = PendingMessageSizeBytes(item);
                        removedBytes += itemBytes;
                        state.PendingMessageBytes = Math.Max(0, state.PendingMessageBytes - itemBytes);
                    }
                    _pendingMessageCountAcrossShops = Math.Max(0, _pendingMessageCountAcrossShops - removedCount);
                    _pendingMessageBytesAcrossShops = Math.Max(0, _pendingMessageBytesAcrossShops - removedBytes);
                }
            }
        }

        private static void ClearPendingMessages(ShopWebState state)
        {
            if (state == null) return;
            lock (state.PendingMessagesSync)
            {
                lock (PendingMessageBudgetSync)
                {
                    var removedCount = state.PendingMessages.Count;
                    var removedBytes = state.PendingMessageBytes;
                    state.PendingMessages.Clear();
                    state.PendingMessageBytes = 0;
                    _pendingMessageCountAcrossShops = Math.Max(0, _pendingMessageCountAcrossShops - removedCount);
                    _pendingMessageBytesAcrossShops = Math.Max(0, _pendingMessageBytesAcrossShops - removedBytes);
                }
            }
        }

        private static int GetPendingMessageCountAcrossShops()
        {
            lock (PendingMessageBudgetSync) return _pendingMessageCountAcrossShops;
        }

        private static long GetPendingMessageBytesAcrossShops()
        {
            lock (PendingMessageBudgetSync) return _pendingMessageBytesAcrossShops;
        }

        private static void QueueDueSyncs()
        {
            foreach (var shop in SnapshotActiveShops())
            {
                var state = GetState(shop);
                if (DateTime.UtcNow < state.NextSyncUtc) continue;
                if (DateTime.UtcNow < state.AuthorizationRetryAfterUtc) continue;
                state.NextSyncUtc = DateTime.UtcNow.AddSeconds(Math.Max(2, state.SyncIntervalSeconds));
                QueueSync(state);
            }
        }

        private static IList<ShopContext> SnapshotActiveShops()
        {
            var result = new Dictionary<string, ShopContext>(StringComparer.Ordinal);
            try
            {
                var qns = QN.QNSet == null ? new QN[0] : QN.QNSet.ToArray();
                foreach (var qn in qns)
                {
                    if (qn == null || qn.Seller == null) continue;
                    try
                    {
                        var shop = ResolveShopSnapshot(qn);
                        if (shop != null) result[shop.ShopId] = shop;
                    }
                    catch { }
                }
            }
            catch { }
            return result.Values.ToList();
        }

        private static ShopContext ResolveShopSnapshot(QN qn)
        {
            var seller = qn == null ? null : qn.Seller;
            if (seller == null) return null;

            var nick = seller.Nick ?? string.Empty;
            var targetId = seller.TargetId ?? string.Empty;
            var display = seller.Display ?? string.Empty;
            var cache = ShopSnapshots.GetValue(qn, _ => new CachedShopSnapshot());
            lock (cache.Sync)
            {
                var now = DateTime.UtcNow;
                if (cache.Shop != null
                    && now < cache.NextRefreshUtc
                    && string.Equals(cache.Nick, nick, StringComparison.Ordinal)
                    && string.Equals(cache.TargetId, targetId, StringComparison.Ordinal)
                    && string.Equals(cache.Display, display, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _shopSnapshotCacheHits);
                    return cache.Shop;
                }

                // A new seller, TargetId, display name, or elapsed presence
                // interval refreshes immediately through the validated store.
                // A failed/corrupt registry still fails closed as before.
                var shop = Profiles.GetOrCreate(ShopIdentityResolver.Resolve(seller)).ToContext();
                cache.Nick = nick;
                cache.TargetId = targetId;
                cache.Display = display;
                cache.Shop = shop;
                cache.NextRefreshUtc = now.Add(ShopSnapshotRefreshInterval);
                Interlocked.Increment(ref _shopSnapshotRefreshes);
                return shop;
            }
        }

        private static void QueueSync(ShopWebState state)
        {
            if (state == null || !ShopTokenBindingService.ShouldAttemptSync(state.Shop)
                || Interlocked.Exchange(ref state.Syncing, 1) != 0) return;
            Task.Run(async () =>
            {
                try { await SyncOnceAsync(state); }
                catch (Exception ex)
                {
                    using (ShopSettingsScope.Enter(state.Shop))
                        Log.ErrorWithMaxCount("本店 Bot Web端同步失败：" + Safe(ex.Message, 300), 20);
                }
                finally { Interlocked.Exchange(ref state.Syncing, 0); }
            });
        }

        private static async Task SyncOnceAsync(ShopWebState state)
        {
            using (ShopSettingsScope.Enter(state.Shop))
            {
                var connection = new ShopControlPlaneConnectionStore(state.Shop, Paths);
                var serverUrl = connection.GetServerUrl();
                string token;
                string tokenError;
                if (!connection.TryGetToken(out token, out tokenError)
                    || string.IsNullOrWhiteSpace(serverUrl)
                    || string.IsNullOrWhiteSpace(token)) return;

                // Message mirroring and image-knowledge replication share credentials and
                // scheduling, but neither data plane may starve the other. A rejected or
                // oversized message attachment must not stop knowledge synchronization.
                try
                {
                    CaptureRecentConversations(state);
                    List<WebMessage> messageSnapshot;
                    lock (state.PendingMessagesSync)
                    {
                        messageSnapshot = state.MessageSyncEnabled
                            ? SelectPendingMessageBatch(state)
                            : new List<WebMessage>();
                    }
                    // Load the exact server/device/shop outbox before sending.
                    // A process restart cannot lose a committed terminal result.
                    var journalScope = KnowledgeJournalScope(state.Shop, serverUrl);
                    RestoreKnowledgeOperationResults(state, journalScope);
                    foreach (var job in state.KnowledgeOperations.Where(x => x.Value.JournalScope == journalScope))
                        PublishKnowledgeOperationProgress(state, job.Key, job.Value);
                    KeyValuePair<long, JObject>[] resultSnapshot;
                    lock (state.PendingCommandResultsSync)
                        resultSnapshot = state.PendingCommandResults
                            .Where(x => x.Value["journal_scope"] == null || ((string)x.Value["journal_scope"] == journalScope
                                && EnsureKnowledgeResultDurable(x.Value, journalScope)))
                            .OrderByDescending(x => x.Value["journal_scope"] != null)
                            .ThenBy(x => x.Key).Take(100).ToArray();
                    var payload = new JObject
                    {
                        ["shop_id"] = state.Shop.ShopId,
                        ["shop_key"] = state.Shop.ShopId,
                        ["knowledge_device_id"] = KnowledgeDeviceId.Value,
                        ["status"] = BuildStatus(state),
                        ["current_settings"] = new JObject
                        {
                            ["auto_reply_enabled"] = !state.RemotePause,
                            ["message_sync_enabled"] = state.MessageSyncEnabled,
                            ["allow_web_manual_reply"] = state.AllowManualReply,
                            ["sync_interval_seconds"] = state.SyncIntervalSeconds
                        },
                        ["messages"] = new JArray(messageSnapshot.Select(ToJson)),
                        ["command_results"] = new JArray(resultSnapshot.Select(x => x.Value))
                    };

                    JArray knowledgeReceipts = null;
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    using (var handler = new HttpClientHandler { UseProxy = true, Proxy = WebRequest.DefaultWebProxy })
                    using (var http = new HttpClient(handler))
                    {
                        // A single original image attachment may add up to 8 MB to this request.
                        http.Timeout = TimeSpan.FromSeconds(120);
                        using (var response = await ShopRuntimeCredentialAuthority.SendWithUnauthorizedRecoveryAsync(
                            state.Shop,
                            token,
                            async requestToken =>
                            {
                                using (var request = new HttpRequestMessage(
                                    HttpMethod.Post,
                                    serverUrl.TrimEnd('/') + "/api/runtime/v1/bot-web/sync"))
                                {
                                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", requestToken);
                                    request.Headers.TryAddWithoutValidation("Accept", "application/json");
                                    request.Headers.TryAddWithoutValidation("User-Agent", "qianniu-bot-web-sync/2.0");
                                    request.Headers.TryAddWithoutValidation("X-Shop-Id", state.Shop.ShopId);
                                    request.Headers.TryAddWithoutValidation("X-Shop-Key", state.Shop.ShopId);
                                    request.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
                                    return await http.SendAsync(request).ConfigureAwait(false);
                                }
                            }))
                        {
                            var body = await response.Content.ReadAsStringAsync();
                            if (!response.IsSuccessStatusCode)
                                throw new Exception("HTTP " + (int)response.StatusCode + " " + Safe(body, 300));
                            // A successful authenticated sync clears only this shop's
                            // authorization backoff; it never changes another ShopWebState.
                            state.AuthorizationFailureCount = 0;
                            state.AuthorizationRetryAfterUtc = DateTime.MinValue;
                            state.AuthorizationSyncError = string.Empty;
                            var root = JObject.Parse(body);
                            // A successful response acknowledges only this exact snapshot.
                            RemoveAcknowledgedMessages(state, messageSnapshot);
                            knowledgeReceipts = root["knowledge_result_receipts"] as JArray;
                            ApplyDesiredSettings(state, root["desired_settings"] as JObject);
                            await ApplyCommandsAsync(state, root["commands"] as JArray, journalScope);
                        }
                    }

                    AcknowledgeCommandResults(state, resultSnapshot, knowledgeReceipts);
                }
                catch (Exception ex)
                {
                    var syncError = Safe(ex.Message, 300);
                    if (IsShopAuthorizationFailure(syncError))
                    {
                        state.AuthorizationFailureCount = Math.Min(12, state.AuthorizationFailureCount + 1);
                        var delaySeconds = Math.Min(1800, 30 * Math.Pow(2, state.AuthorizationFailureCount - 1));
                        state.AuthorizationRetryAfterUtc = DateTime.UtcNow.AddSeconds(delaySeconds);
                        state.AuthorizationSyncError = syncError;
                        Log.ErrorWithMaxCount("本店 ShopAccessKey 授权失败，已仅暂停当前 ShopId 的云同步重试 "
                            + ((int)delaySeconds) + " 秒；其他已授权店铺继续独立运行。shopRef="
                            + Hash(state.Shop.ShopId).Substring(0, 12) + ", error=" + syncError, 20);
                        // The image-knowledge endpoint uses the same credential. Do not
                        // issue a second guaranteed-403 request for this shop in this cycle.
                        return;
                    }
                    Log.ErrorWithMaxCount("本店 Bot Web消息镜像同步失败；图片知识同步仍将独立执行：" + syncError, 20);
                }

                try
                {
                    await SyncImageKnowledgeAsync(state, serverUrl, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("本店图片知识云同步失败，下一周期会重试：" + Safe(ex.Message, 260), 10);
                }
            }
        }

        private const int ImageKnowledgeChunkBytes = 1024 * 1024;

        private static string ComputeImageChunkSha256(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes ?? new byte[0])).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static async Task<HttpResponseMessage> SendImageTransferRequestAsync(
            ShopWebState state, string token, HttpClient http, HttpMethod method, string url,
            string shopKey, byte[] body, string contentType, string chunkSha256)
        {
            if (state == null || state.Shop == null
                || !string.Equals((shopKey ?? string.Empty).Trim(), state.Shop.ShopId, StringComparison.Ordinal))
                throw new InvalidOperationException("图片知识分块传输的 ShopId 与当前店铺上下文不一致，已拒绝请求。");
            var response = await ShopRuntimeCredentialAuthority.SendWithUnauthorizedRecoveryAsync(
                state.Shop, token, async requestToken =>
                {
                    using (var request = new HttpRequestMessage(method, url))
                    {
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", requestToken);
                        request.Headers.TryAddWithoutValidation("Accept", "application/json");
                        request.Headers.TryAddWithoutValidation("User-Agent", "qianniu-bot-image-knowledge-sync/2.0");
                        request.Headers.TryAddWithoutValidation("X-Shop-Id", state.Shop.ShopId);
                        request.Headers.TryAddWithoutValidation("X-Shop-Key", state.Shop.ShopId);
                        if (!string.IsNullOrWhiteSpace(chunkSha256))
                            request.Headers.TryAddWithoutValidation("X-Chunk-SHA256", chunkSha256);
                        if (body != null)
                            request.Content = new ByteArrayContent(body);
                        if (request.Content != null && !string.IsNullOrWhiteSpace(contentType))
                            request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
                        return await http.SendAsync(request).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                state.ImageKnowledgeForbiddenCount = Math.Min(12, state.ImageKnowledgeForbiddenCount + 1);
                var delaySeconds = Math.Min(1800, 30 * Math.Pow(2, state.ImageKnowledgeForbiddenCount - 1));
                state.ImageKnowledgeForbiddenUntilUtc = DateTime.UtcNow.AddSeconds(delaySeconds);
                Log.ErrorWithMaxCount("图片知识分块传输收到HTTP 403，已暂停本店自动重试 "
                    + ((int)delaySeconds) + " 秒；请检查当前客户端令牌与ShopId授权。shopRef="
                    + Hash(state.Shop.ShopId).Substring(0, 12), 5);
            }
            return response;
        }

        private static async Task UploadImageKnowledgeChunkedAsync(
            ShopWebState state, string serverUrl, string token, HttpClient http,
            JObject item, long sinceRevision)
        {
            var imageBase64 = (string)item["image_base64"] ?? string.Empty;
            if (imageBase64.Length == 0) return;
            byte[] imageBytes;
            try { imageBytes = Convert.FromBase64String(imageBase64); }
            catch { throw new InvalidOperationException("图片知识本地图片编码无效，已停止同步。"); }
            if (imageBytes.Length <= 0 || imageBytes.Length > 8 * 1024 * 1024)
                throw new InvalidOperationException("图片知识原图大小超出分块同步限制。");
            var imageSha = ((string)item["image_sha256"] ?? string.Empty).Trim().ToLowerInvariant();
            if (imageSha.Length != 64 || !string.Equals(ComputeImageChunkSha256(imageBytes), imageSha, StringComparison.Ordinal))
                throw new InvalidOperationException("图片知识原图 SHA-256 校验失败，拒绝上传。");

            var shopKey = state.Shop.ShopId;
            var seller = state.Shop.SellerNick;
            var entityId = (string)item["id"] ?? string.Empty;
            var baseRevision = item.Value<long?>("base_revision") ?? 0L;
            var session = VisualImageKnowledgeService.GetUploadSession(shopKey, seller, entityId);
            if (session != null && (!string.Equals(session.ImageSha256, imageSha, StringComparison.OrdinalIgnoreCase)
                || session.TotalBytes != imageBytes.Length || session.BaseRevision != baseRevision))
            {
                VisualImageKnowledgeService.ClearUploadSession(shopKey, seller, entityId);
                session = null;
            }

            var root = serverUrl.TrimEnd('/') + "/api/runtime/v1/bot-web/image-knowledge/uploads";
            if (session != null)
            {
                using (var status = await SendImageTransferRequestAsync(
                    state, token, http, HttpMethod.Get, root + "/" + Uri.EscapeDataString(session.UploadId),
                    shopKey, null, null, null).ConfigureAwait(false))
                {
                    if (status.StatusCode == HttpStatusCode.NotFound || (int)status.StatusCode == 410)
                    {
                        VisualImageKnowledgeService.ClearUploadSession(shopKey, seller, entityId);
                        session = null;
                    }
                    else
                    {
                        var statusBody = await status.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!status.IsSuccessStatusCode)
                            throw new Exception("图片分块续传状态查询失败 HTTP " + (int)status.StatusCode + " " + Safe(statusBody, 240));
                        var statusJson = JObject.Parse(statusBody);
                        if (string.Equals((string)statusJson["state"], "completed", StringComparison.OrdinalIgnoreCase))
                        {
                            using (var complete = await SendImageTransferRequestAsync(
                                state, token, http, HttpMethod.Post, root + "/" + Uri.EscapeDataString(session.UploadId) + "/complete",
                                shopKey, new byte[0], "application/json", null).ConfigureAwait(false))
                            {
                                var completedBody = await complete.Content.ReadAsStringAsync().ConfigureAwait(false);
                                if (!complete.IsSuccessStatusCode)
                                    throw new Exception("图片分块完成确认失败 HTTP " + (int)complete.StatusCode + " " + Safe(completedBody, 240));
                                VisualImageKnowledgeService.ApplyCloudSyncResponse(shopKey, seller, JObject.Parse(completedBody));
                            }
                            VisualImageKnowledgeService.ClearUploadSession(shopKey, seller, entityId);
                            return;
                        }
                    }
                }
            }

            if (session == null)
            {
                var create = new JObject
                {
                    ["shop_id"] = shopKey,
                    ["shop_key"] = shopKey,
                    ["seller"] = seller,
                    ["image_id"] = entityId,
                    ["image_sha256"] = imageSha,
                    ["total_bytes"] = imageBytes.Length,
                    ["mime_type"] = (string)item["mime_type"] ?? "application/octet-stream",
                    ["image_name"] = (string)item["image_name"] ?? string.Empty,
                    ["base_revision"] = baseRevision,
                    ["since_revision"] = sinceRevision,
                    ["ocr_text"] = (string)item["ocr_text"] ?? string.Empty,
                    ["hit_info"] = (string)item["hit_info"] ?? string.Empty,
                    ["description"] = (string)item["description"] ?? string.Empty,
                    ["enabled"] = item.Value<bool?>("enabled") ?? true
                };
                using (var response = await SendImageTransferRequestAsync(
                    state, token, http, HttpMethod.Post, root, shopKey,
                    Encoding.UTF8.GetBytes(create.ToString(Formatting.None)), "application/json", null).ConfigureAwait(false))
                {
                    var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        throw new Exception("创建图片分块上传会话失败 HTTP " + (int)response.StatusCode + " " + Safe(body, 240));
                    var result = JObject.Parse(body);
                    session = new VisualImageKnowledgeUploadSession
                    {
                        EntityId = entityId,
                        ShopKey = shopKey,
                        Seller = seller,
                        UploadId = (string)result["upload_id"],
                        ImageSha256 = imageSha,
                        TotalBytes = imageBytes.Length,
                        BaseRevision = baseRevision,
                        SinceRevision = sinceRevision,
                        CreatedAtTicks = DateTime.UtcNow.Ticks
                    };
                    VisualImageKnowledgeService.SaveUploadSession(shopKey, seller, session);
                }
            }

            long nextOffset = 0;
            using (var status = await SendImageTransferRequestAsync(
                state, token, http, HttpMethod.Get, root + "/" + Uri.EscapeDataString(session.UploadId),
                shopKey, null, null, null).ConfigureAwait(false))
            {
                var body = await status.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!status.IsSuccessStatusCode)
                    throw new Exception("读取图片分块续传位置失败 HTTP " + (int)status.StatusCode + " " + Safe(body, 240));
                nextOffset = JObject.Parse(body).Value<long?>("next_offset") ?? 0L;
            }
            if (nextOffset < 0 || nextOffset > imageBytes.Length || (nextOffset != imageBytes.Length && nextOffset % ImageKnowledgeChunkBytes != 0))
                throw new InvalidOperationException("服务端返回的图片续传 offset 无效。");

            while (nextOffset < imageBytes.Length)
            {
                var count = (int)Math.Min(ImageKnowledgeChunkBytes, imageBytes.Length - nextOffset);
                var chunk = new byte[count];
                Buffer.BlockCopy(imageBytes, (int)nextOffset, chunk, 0, count);
                var chunkSha = ComputeImageChunkSha256(chunk);
                using (var response = await SendImageTransferRequestAsync(
                    state, token, http, HttpMethod.Put,
                    root + "/" + Uri.EscapeDataString(session.UploadId) + "/chunk?offset=" + nextOffset,
                    shopKey, chunk, "application/octet-stream", chunkSha).ConfigureAwait(false))
                {
                    var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        throw new Exception("上传图片分块失败 HTTP " + (int)response.StatusCode + " " + Safe(body, 240));
                    var result = JObject.Parse(body);
                    nextOffset = result.Value<long?>("next_offset") ?? (nextOffset + count);
                }
            }

            using (var response = await SendImageTransferRequestAsync(
                state, token, http, HttpMethod.Post,
                root + "/" + Uri.EscapeDataString(session.UploadId) + "/complete",
                shopKey, new byte[0], "application/json", null).ConfigureAwait(false))
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new Exception("提交图片分块上传失败 HTTP " + (int)response.StatusCode + " " + Safe(body, 240));
                VisualImageKnowledgeService.ApplyCloudSyncResponse(shopKey, seller, JObject.Parse(body));
            }
            VisualImageKnowledgeService.ClearUploadSession(shopKey, seller, entityId);
        }

        private static async Task<string> DownloadImageKnowledgeBlobRangeAsync(
            ShopWebState state, string serverUrl, string token, HttpClient http, JObject item,
            string reusableLocalEntityId = null)
        {
            var entityId = (string)item["id"] ?? string.Empty;
            var imageSha = ((string)item["image_sha256"] ?? string.Empty).Trim().ToLowerInvariant();
            if (VisualImageKnowledgeService.HasVerifiedLocalImage(
                    state.Shop.ShopId, state.Shop.SellerNick, entityId, imageSha)
                || (!string.IsNullOrWhiteSpace(reusableLocalEntityId)
                    && VisualImageKnowledgeService.HasVerifiedLocalImage(
                        state.Shop.ShopId, state.Shop.SellerNick, reusableLocalEntityId, imageSha)))
                return string.Empty;

            var tempPath = VisualImageKnowledgeService.GetRangeDownloadTempPath(
                state.Shop.ShopId, state.Shop.SellerNick, entityId, imageSha);
            if (File.Exists(tempPath))
            {
                var existingBytes = File.ReadAllBytes(tempPath);
                if (existingBytes.Length > 0 && existingBytes.Length <= VisualImageKnowledgeService.MaxImageBytes
                    && string.Equals(ComputeImageChunkSha256(existingBytes), imageSha, StringComparison.OrdinalIgnoreCase))
                {
                    item["image_base64"] = Convert.ToBase64String(existingBytes);
                    return tempPath;
                }
            }
            var root = serverUrl.TrimEnd('/') + "/api/runtime/v1/bot-web/image-knowledge/"
                + Uri.EscapeDataString(entityId) + "/blob?seller="
                + Uri.EscapeDataString(state.Shop.SellerNick);
            long totalBytes = -1;
            long offset = File.Exists(tempPath) ? new FileInfo(tempPath).Length : 0L;
            var restartedAfterInvalidOffset = false;
            if (offset > VisualImageKnowledgeService.MaxImageBytes)
            {
                File.Delete(tempPath);
                offset = 0;
            }

            while (totalBytes < 0 || offset < totalBytes)
            {
                var end = offset + ImageKnowledgeChunkBytes - 1;
                using (var response = await ShopRuntimeCredentialAuthority.SendWithUnauthorizedRecoveryAsync(
                    state.Shop, token, async requestToken =>
                    {
                        using (var request = new HttpRequestMessage(HttpMethod.Get, root))
                        {
                            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", requestToken);
                            request.Headers.TryAddWithoutValidation("Accept", "application/octet-stream");
                            request.Headers.TryAddWithoutValidation("User-Agent", "qianniu-bot-image-knowledge-sync/2.0");
                            request.Headers.TryAddWithoutValidation("X-Shop-Id", state.Shop.ShopId);
                            request.Headers.TryAddWithoutValidation("X-Shop-Key", state.Shop.ShopId);
                            request.Headers.Range = new RangeHeaderValue(offset, end);
                            return await http.SendAsync(request).ConfigureAwait(false);
                        }
                    }).ConfigureAwait(false))
                {
                    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                        && offset > 0 && !restartedAfterInvalidOffset)
                    {
                        try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                        offset = 0;
                        totalBytes = -1;
                        restartedAfterInvalidOffset = true;
                        continue;
                    }
                    if (response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        state.ImageKnowledgeForbiddenCount = Math.Min(12, state.ImageKnowledgeForbiddenCount + 1);
                        var delaySeconds = Math.Min(1800, 30 * Math.Pow(2, state.ImageKnowledgeForbiddenCount - 1));
                        state.ImageKnowledgeForbiddenUntilUtc = DateTime.UtcNow.AddSeconds(delaySeconds);
                        throw new Exception("图片知识 Range 下载收到 HTTP 403，已暂停本店重试 " + (int)delaySeconds + " 秒。");
                    }
                    if (response.StatusCode != HttpStatusCode.PartialContent)
                        throw new Exception("图片知识 Range 下载要求 HTTP 206，实际 HTTP " + (int)response.StatusCode);
                    var contentRange = response.Content.Headers.ContentRange;
                    if (contentRange == null || !string.Equals(contentRange.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
                        || contentRange.From != offset || !contentRange.Length.HasValue || !contentRange.To.HasValue
                        || contentRange.To.Value < offset)
                        throw new InvalidOperationException("图片知识 Range 响应 Content-Range 与请求 offset 不一致。");
                    var responseTotalBytes = contentRange.Length.Value;
                    if (totalBytes >= 0 && totalBytes != responseTotalBytes)
                        throw new InvalidOperationException("图片知识 Range 下载期间服务端图片长度发生变化。");
                    totalBytes = responseTotalBytes;
                    if (totalBytes <= 0 || totalBytes > VisualImageKnowledgeService.MaxImageBytes
                        || contentRange.To.Value >= totalBytes)
                        throw new InvalidOperationException("图片知识 Range 响应总长度无效。");
                    var responseSha = response.Headers.Contains("X-Image-SHA256")
                        ? response.Headers.GetValues("X-Image-SHA256").FirstOrDefault()
                        : null;
                    if (!string.IsNullOrWhiteSpace(responseSha)
                        && !string.Equals(responseSha, imageSha, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("图片知识 Range 响应声明的整图 SHA-256 不匹配。");
                    var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    if (bytes.Length == 0 || bytes.Length != contentRange.To.Value - offset + 1
                        || bytes.Length > ImageKnowledgeChunkBytes)
                        throw new InvalidOperationException("图片知识 Range 分块长度无效。");
                    var expectedChunkSha = response.Headers.Contains("X-Chunk-SHA256")
                        ? response.Headers.GetValues("X-Chunk-SHA256").FirstOrDefault()
                        : null;
                    if (!string.IsNullOrWhiteSpace(expectedChunkSha)
                        && !string.Equals(ComputeImageChunkSha256(bytes), expectedChunkSha, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("图片知识 Range 分块 SHA-256 校验失败。");
                    using (var stream = new FileStream(tempPath, FileMode.Append, FileAccess.Write, FileShare.None))
                        await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    offset += bytes.Length;
                }
            }

            if (offset != totalBytes || !string.Equals(ComputeImageChunkSha256(File.ReadAllBytes(tempPath)), imageSha, StringComparison.OrdinalIgnoreCase))
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw new InvalidOperationException("图片知识 Range 下载完成后长度或整图 SHA-256 校验失败；临时文件已清理，下轮从零重新下载。");
            }
            item["image_base64"] = Convert.ToBase64String(File.ReadAllBytes(tempPath));
            return tempPath;
        }

        private static async Task PrepareRangeDownloadedImagesAsync(
            ShopWebState state, string serverUrl, string token, HttpClient http, JObject syncResponse,
            IList<string> stagedFiles)
        {
            var upserts = syncResponse["upserts"] as JArray ?? new JArray();
            foreach (var item in upserts.OfType<JObject>())
            {
                if (!string.IsNullOrEmpty((string)item["image_base64"])) continue;
                var temp = await DownloadImageKnowledgeBlobRangeAsync(
                    state, serverUrl, token, http, item).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(temp)) stagedFiles.Add(temp);
            }

            var conflicts = syncResponse["conflicts"] as JArray ?? new JArray();
            foreach (var conflict in conflicts.OfType<JObject>())
            {
                if (!string.Equals((string)conflict["kind"], "upsert", StringComparison.OrdinalIgnoreCase)) continue;
                var item = conflict["item"] as JObject;
                if (item == null || !string.IsNullOrEmpty((string)item["image_base64"])) continue;
                var temp = await DownloadImageKnowledgeBlobRangeAsync(
                    state, serverUrl, token, http, item, (string)conflict["local_id"]).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(temp)) stagedFiles.Add(temp);
            }
        }

        private static async Task SyncImageKnowledgeAsync(
            ShopWebState state, string serverUrl, string token)
        {
            if (state == null || state.Shop == null) return;
            if (state.ImageKnowledgeForbiddenUntilUtc > DateTime.UtcNow)
                return;
            try
            {
                var staleDownloads = VisualImageKnowledgeService.CleanupStaleRangeDownloadTemps(
                    state.Shop.ShopId, state.Shop.SellerNick);
                if (staleDownloads > 0)
                    Log.Info("图片知识同步已清理本店过期 Range 临时文件：" + staleDownloads);
            }
            catch (Exception cleanupError)
            {
                Log.ErrorWithMaxCount("图片知识 Range 临时文件清理异常：" + cleanupError.Message, 3);
            }
            var payload = VisualImageKnowledgeService.BuildCloudSyncRequest(
                state.Shop.ShopId, state.Shop.SellerNick);
            var requestSinceRevision = payload.Value<long?>("since_revision") ?? 0L;
            var requestUpserts = payload["upserts"] as JArray ?? new JArray();
            var requestImageBase64Chars = requestUpserts.OfType<JObject>()
                .Sum(x => ((string)x["image_base64"] ?? string.Empty).Length);
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var handler = new HttpClientHandler { UseProxy = true, Proxy = WebRequest.DefaultWebProxy })
            using (var http = new HttpClient(handler))
            {
                http.Timeout = TimeSpan.FromSeconds(45);
                var metadataUpserts = new JArray();
                foreach (var item in requestUpserts.OfType<JObject>())
                {
                    if (!string.IsNullOrEmpty((string)item["image_base64"]))
                    {
                        await UploadImageKnowledgeChunkedAsync(
                            state, serverUrl, token, http, item, requestSinceRevision).ConfigureAwait(false);
                    }
                    else
                    {
                        metadataUpserts.Add(item);
                    }
                }
                payload["upserts"] = metadataUpserts;
                payload["prefer_range_download"] = true;
                using (var response = await ShopRuntimeCredentialAuthority.SendWithUnauthorizedRecoveryAsync(
                    state.Shop,
                    token,
                    async requestToken =>
                    {
                        using (var request = new HttpRequestMessage(
                            HttpMethod.Post,
                            serverUrl.TrimEnd('/') + "/api/runtime/v1/bot-web/image-knowledge/sync"))
                        {
                            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", requestToken);
                            request.Headers.TryAddWithoutValidation("Accept", "application/json");
                            request.Headers.TryAddWithoutValidation("User-Agent", "qianniu-bot-image-knowledge-sync/2.0");
                            request.Headers.TryAddWithoutValidation("X-Shop-Id", state.Shop.ShopId);
                            request.Headers.TryAddWithoutValidation("X-Shop-Key", state.Shop.ShopId);
                            request.Headers.TryAddWithoutValidation("X-Shop-Seller", state.Shop.SellerNick);
                            request.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
                            return await http.SendAsync(request).ConfigureAwait(false);
                        }
                    }).ConfigureAwait(false))
                {
                    var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        state.ImageKnowledgeForbiddenCount = Math.Min(12, state.ImageKnowledgeForbiddenCount + 1);
                        var delaySeconds = Math.Min(1800, 30 * Math.Pow(2, state.ImageKnowledgeForbiddenCount - 1));
                        state.ImageKnowledgeForbiddenUntilUtc = DateTime.UtcNow.AddSeconds(delaySeconds);
                        Log.ErrorWithMaxCount("图片知识同步收到HTTP 403，已暂停本店自动重试 "
                            + ((int)delaySeconds) + " 秒；请检查当前客户端令牌与ShopId授权。shopRef="
                            + Hash(state.Shop.ShopId).Substring(0, 12), 5);
                        return;
                    }
                    if (!response.IsSuccessStatusCode)
                        throw new Exception("HTTP " + (int)response.StatusCode + " " + Safe(body, 300));
                    state.ImageKnowledgeForbiddenCount = 0;
                    state.ImageKnowledgeForbiddenUntilUtc = DateTime.MinValue;
                    var syncResponse = JObject.Parse(body);
                    var stagedDownloadFiles = new List<string>();
                    await PrepareRangeDownloadedImagesAsync(
                        state, serverUrl, token, http, syncResponse, stagedDownloadFiles).ConfigureAwait(false);
                    VisualImageKnowledgeService.ApplyCloudSyncResponse(
                        state.Shop.ShopId, state.Shop.SellerNick, syncResponse);
                    foreach (var stagedFile in stagedDownloadFiles)
                    {
                        try { if (File.Exists(stagedFile)) File.Delete(stagedFile); }
                        catch (Exception cleanupError) { Log.ErrorWithMaxCount("图片知识 Range 临时文件清理失败：" + cleanupError.Message, 3); }
                    }
                    var responseUpserts = syncResponse["upserts"] as JArray ?? new JArray();
                    var responseConflicts = syncResponse["conflicts"] as JArray ?? new JArray();
                    var responseImageBase64Chars = responseUpserts.OfType<JObject>()
                        .Sum(x => ((string)x["image_base64"] ?? string.Empty).Length)
                        + responseConflicts.OfType<JObject>()
                            .Sum(x => ((string)(x["item"] as JObject)?["image_base64"] ?? string.Empty).Length);
                    var appliedRevision = VisualImageKnowledgeService.GetLastCloudRevision(
                        state.Shop.ShopId, state.Shop.SellerNick);
                    if (requestUpserts.Count > 0 || responseUpserts.Count > 0 || responseConflicts.Count > 0
                        || syncResponse.Value<bool?>("reset_cursor") == true || responseImageBase64Chars > 0)
                    {
                        Log.Info("图片知识云同步流量诊断: shopRef=" + Hash(state.Shop.ShopId).Substring(0, 12)
                            + ", requestSinceRevision=" + requestSinceRevision
                            + ", requestUpserts=" + requestUpserts.Count
                            + ", chunkedUploads=" + requestUpserts.OfType<JObject>().Count(x => !string.IsNullOrEmpty((string)x["image_base64"]))
                            + ", requestImageBytesApprox=" + (requestImageBase64Chars * 3L / 4L)
                            + ", responseRevision=" + (syncResponse.Value<long?>("revision") ?? 0L)
                            + ", responseCurrentRevision=" + (syncResponse.Value<long?>("current_revision") ?? 0L)
                            + ", responseUpserts=" + responseUpserts.Count
                            + ", responseDeletes=" + ((syncResponse["deletes"] as JArray) ?? new JArray()).Count
                            + ", responseConflicts=" + responseConflicts.Count
                            + ", responseImageBytesApprox=" + (responseImageBase64Chars * 3L / 4L)
                            + ", resetCursor=" + (syncResponse.Value<bool?>("reset_cursor") == true)
                            + ", hasMore=" + (syncResponse.Value<bool?>("has_more") == true)
                            + ", appliedRevision=" + appliedRevision);
                    }
                }
            }
        }

        private static JObject BuildStatus(ShopWebState state)
        {
            var qns = FindQns(state.Shop);
            var sellers = qns.Where(x => x.Seller != null)
                .Select(x => (x.Seller.Nick ?? string.Empty).Trim())
                .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(30).ToList();
            var windowsAuto = Params.Robot.GetIsAutoReply();
            var connection = new ShopControlPlaneConnectionStore(state.Shop, Paths);
            var authorization = new JObject
            {
                ["shop_id"] = state.Shop.ShopId,
                ["shop_key"] = state.Shop.ShopId,
                ["control_scope"] = "current_shop_only",
                ["seller_accounts"] = new JArray(sellers),
                ["seller_count"] = sellers.Count,
                ["control_plane_configured"] = connection.HasShopServerUrl,
                ["client_token_bound"] = connection.HasToken,
                ["credentials_location"] = "windows_local_only",
                ["sensitive_credentials_exposed"] = false,
                ["capabilities"] = new JArray(
                    "status",
                    "messages",
                    state.AllowManualReply ? "manual_reply" : "manual_reply_disabled",
                    "safe_settings",
                    "knowledge",
                    "notifications")
            };
            return new JObject
            {
                ["shop_id"] = state.Shop.ShopId,
                ["shop_key"] = state.Shop.ShopId,
                ["app_version"] = GetVersion(),
                ["seller_nicks"] = new JArray(sellers),
                ["seller_count"] = sellers.Count,
                ["current_seller"] = sellers.FirstOrDefault() ?? string.Empty,
                ["windows_auto_reply_enabled"] = windowsAuto,
                ["remote_pause"] = state.RemotePause,
                ["effective_auto_reply_enabled"] = windowsAuto && !state.RemotePause,
                ["message_sync_enabled"] = state.MessageSyncEnabled,
                ["allow_web_manual_reply"] = state.AllowManualReply,
                ["pending_message_count"] = state.PendingMessages.Count,
                ["pending_message_bytes"] = GetPendingMessageBytes(state),
                ["authorization"] = authorization,
                ["diagnostics"] = new JObject
                {
                    ["shop_id"] = state.Shop.ShopId,
                    ["shop_key"] = state.Shop.ShopId,
                    ["online_seller_count"] = sellers.Count,
                    ["pending_message_count"] = state.PendingMessages.Count,
                    ["pending_message_bytes"] = GetPendingMessageBytes(state),
                    ["pending_message_total_count"] = GetPendingMessageCountAcrossShops(),
                    ["pending_message_total_bytes"] = GetPendingMessageBytesAcrossShops(),
                    ["captured_message_signature_count"] = GetCapturedMessageSignatureCount(),
                    ["captured_message_signature_limit"] = MaxCapturedMessageSignaturesAcrossShops,
                    ["pending_command_result_count"] = state.PendingCommandResults.Count,
                    ["sync_in_progress"] = state.Syncing != 0,
                    ["message_sync_enabled"] = state.MessageSyncEnabled,
                    ["manual_reply_enabled"] = state.AllowManualReply,
                    ["remote_pause"] = state.RemotePause,
                    ["process_id"] = Process.GetCurrentProcess().Id,
                    ["uptime_seconds"] = Math.Max(0, (long)(DateTime.Now - ProcessStartedAt).TotalSeconds),
                    ["sensitive_data_exposed"] = false
                },
                ["update"] = new JObject
                {
                    ["current_version"] = BotUpdateService.CurrentVersion,
                    ["latest_version"] = BotUpdateService.LatestRelease == null ? string.Empty : BotUpdateService.LatestRelease.Version,
                    ["update_available"] = BotUpdateService.LastResult != null && BotUpdateService.LastResult.UpdateAvailable,
                    ["last_success"] = BotUpdateService.LastResult == null ? (bool?)null : BotUpdateService.LastResult.Success,
                    ["last_message"] = BotUpdateService.LastResult == null ? string.Empty : Safe(BotUpdateService.LastResult.Message, 260),
                    ["install_started"] = BotUpdateService.LastResult != null && BotUpdateService.LastResult.InstallStarted
                },
                ["uptime_seconds"] = Math.Max(0, (long)(DateTime.Now - ProcessStartedAt).TotalSeconds),
                ["process_id"] = Process.GetCurrentProcess().Id,
                ["synced_at"] = DateTime.UtcNow.ToString("o")
            };
        }

        private static IList<QN> FindQns(ShopContext shop)
        {
            var result = new List<QN>();
            try
            {
                var qns = QN.QNSet == null ? new QN[0] : QN.QNSet.ToArray();
                foreach (var qn in qns)
                {
                    if (qn == null || qn.Seller == null) continue;
                    try
                    {
                        var current = ShopIdentityResolver.Resolve(qn.Seller);
                        if (string.Equals(current.ShopId, shop.ShopId, StringComparison.Ordinal)) result.Add(qn);
                    }
                    catch { }
                }
            }
            catch { }
            return result;
        }

        private static List<WebMessage> SelectPendingMessageBatch(ShopWebState state)
        {
            const long maxPayloadBytes = 9L * 1024 * 1024;
            var result = new List<WebMessage>();
            long bytes = 0;
            var imageIncluded = false;
            foreach (var item in state.PendingMessages.Values.OrderBy(x => x.OccurredAt).Take(500))
            {
                var isImage = item.AttachmentBytes != null && item.AttachmentBytes.Length > 0;
                if (isImage && imageIncluded) continue;
                var size = PendingMessageSizeBytes(item);
                if (result.Count > 0 && bytes + size > maxPayloadBytes) continue;
                if (size > maxPayloadBytes && result.Count > 0) continue;
                result.Add(item);
                bytes += size;
                if (isImage) imageIncluded = true;
                if (bytes >= maxPayloadBytes) break;
            }
            return result;
        }

        private static JObject ToJson(WebMessage item)
        {
            return new JObject
            {
                ["message_key"] = item.MessageKey,
                ["seller"] = item.Seller,
                ["buyer"] = item.Buyer,
                ["role"] = item.Role,
                ["text"] = item.Text,
                ["message_type"] = item.MessageType,
                ["is_bot"] = item.IsBot,
                ["withdrawn"] = item.Withdrawn,
                ["occurred_at"] = item.OccurredAt.ToUniversalTime().ToString("o"),
                ["attachment"] = item.AttachmentBytes == null || item.AttachmentBytes.Length == 0
                    ? null
                    : new JObject
                    {
                        ["mime_type"] = item.AttachmentMime,
                        ["file_name"] = item.AttachmentName,
                        ["sha256"] = item.AttachmentSha256,
                        ["data_base64"] = Convert.ToBase64String(item.AttachmentBytes)
                    }
            };
        }

        private static void ApplyDesiredSettings(ShopWebState state, JObject desired)
        {
            if (desired == null) return;
            var pause = desired["auto_reply_enabled"] != null && desired["auto_reply_enabled"].Type != JTokenType.Null
                ? !desired.Value<bool>("auto_reply_enabled") : state.RemotePause;
            var messageSync = desired["message_sync_enabled"] == null
                ? state.MessageSyncEnabled : desired.Value<bool>("message_sync_enabled");
            var manual = desired["allow_web_manual_reply"] == null
                ? state.AllowManualReply : desired.Value<bool>("allow_web_manual_reply");
            var interval = desired["sync_interval_seconds"] == null
                ? state.SyncIntervalSeconds
                : Math.Max(2, Math.Min(60, desired.Value<int>("sync_interval_seconds")));

            if (state.RemotePause != pause)
            {
                state.RemotePause = pause;
                SaveBool(PauseKey, pause);
                Params.Robot.SetIsAutoReply(!pause);
                Log.Info("本店 Web端远程智能回复开关已应用: shop=" + state.Shop.ShopId + ", enabled=" + (!pause));
            }
            if (state.MessageSyncEnabled != messageSync)
            {
                lock (state.PendingMessagesSync)
                {
                    if (state.MessageSyncEnabled != messageSync)
                    {
                        state.MessageSyncEnabled = messageSync;
                        SaveBool(MessageSyncKey, messageSync);
                        if (!messageSync)
                        {
                            // Only discard signatures for messages that were not acknowledged.
                            // Retained signatures for already-sent messages prevent duplicates;
                            // removed signatures let pending messages be recaptured after re-enable.
                            foreach (var key in state.PendingMessages.Keys)
                            {
                                string ignored;
                                RemoveCapturedMessageSignature(state, key);
                            }
                            ClearPendingMessages(state);
                        }
                    }
                }
            }
            if (state.AllowManualReply != manual)
            {
                state.AllowManualReply = manual;
                SaveBool(ManualReplyKey, manual);
            }
            if (state.SyncIntervalSeconds != interval)
            {
                state.SyncIntervalSeconds = interval;
                PersistentParams.TrySaveParam2Key(IntervalKey, Scope, interval.ToString());
            }
        }

        private static async Task ApplyCommandsAsync(ShopWebState state, JArray commands, string journalScope)
        {
            if (commands == null) return;
            foreach (var token in commands.Take(30))
            {
                var command = token as JObject;
                if (command == null) continue;
                var id = command.Value<long?>("id") ?? 0;
                if (id < 1) continue;
                var type = Convert.ToString(command["type"]);
                if (type == "knowledge_v2_operation_cancel")
                {
                    KnowledgeOperation running;
                    if (state.KnowledgeOperations.TryGetValue(id, out running)
                        && running.Claim == (string)command["payload"]?["claim"] && running.JournalScope == journalScope)
                        lock (running.Sync) { if (!running.Finished) running.Cancellation.Cancel(); }
                    continue;
                }
                if (type == "knowledge_v2_operation")
                {
                    StartKnowledgeOperation(state, id, command["payload"] as JObject, journalScope);
                    continue;
                }
                if (WasProcessed(state, id))
                {
                    SetPendingCommandResult(state, id, Result(id, true, string.Empty, new JObject { ["duplicate"] = true }));
                    continue;
                }
                try
                {
                    JObject result;
                    if (string.Equals(type, "send_text", StringComparison.OrdinalIgnoreCase))
                        result = await ExecuteSendTextAsync(state, id, command["payload"] as JObject);
                    else if (string.Equals(type, "knowledge_v2_smart_import", StringComparison.OrdinalIgnoreCase))
                        result = await ExecuteKnowledgeV2SmartImportAsync(state, id, command["payload"] as JObject);
                    else if (string.Equals(type, "knowledge_v2_settings_get", StringComparison.OrdinalIgnoreCase))
                        result = ExecuteKnowledgeV2SettingsGet(state);
                    else if (string.Equals(type, "knowledge_v2_settings_set", StringComparison.OrdinalIgnoreCase))
                        result = ExecuteKnowledgeV2SettingsSet(state, command["payload"] as JObject);
                    else if (string.Equals(type, "diagnostics_snapshot", StringComparison.OrdinalIgnoreCase))
                        result = BuildSafeDiagnostics(state);
                    else if (string.Equals(type, "update_check", StringComparison.OrdinalIgnoreCase))
                        result = await ExecuteUpdateCheckAsync();
                    else if (string.Equals(type, "update_install", StringComparison.OrdinalIgnoreCase))
                        result = await ExecuteUpdateInstallAsync(command["payload"] as JObject);
                    else
                        throw new Exception("不支持的远程命令：" + Safe(type, 80));
                    MarkProcessed(state, id);
                    SetPendingCommandResult(state, id, Result(id, true, string.Empty, result));
                }
                catch (Exception ex)
                {
                    MarkProcessed(state, id);
                    SetPendingCommandResult(state, id, Result(id, false, Safe(ex.Message, 600), new JObject()));
                }
            }
        }

        private static void PublishKnowledgeOperationProgress(ShopWebState state, long id, KnowledgeOperation job)
        {
            lock (job.Sync)
            {
                if (job.Finished) return;
                var result = Result(id, true, string.Empty, (JObject)job.Progress.DeepClone());
                result["claim"] = job.Claim;
                result["phase"] = "running";
                result["journal_scope"] = job.JournalScope;
                SetPendingCommandResult(state, id, result);
            }
        }

        private static string KnowledgeJournalScope(ShopContext shop, string serverUrl)
        {
            return Hash(shop.ShopId + "\n" + KnowledgeDeviceId.Value + "\n" + (serverUrl ?? string.Empty).TrimEnd('/'));
        }

        private static string KnowledgeJournalDirectory(string scope)
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "qnbot", "knowledge-operation-outbox", scope);
        }

        private static string KnowledgeJournalPath(string scope, long id, string claim)
        {
            if (string.IsNullOrWhiteSpace(scope) || scope.Length != 64 || id < 1 || string.IsNullOrWhiteSpace(claim)
                || claim.Length != 48 || claim.Any(c => !"0123456789abcdef".Contains(c)))
                throw new InvalidOperationException("知识操作领取凭证无效。");
            return Path.Combine(KnowledgeJournalDirectory(scope), id + "-" + claim + ".result");
        }

        private static void WriteKnowledgeJournal(string path, string scope, JObject result)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var plain = Encoding.UTF8.GetBytes(result.ToString(Formatting.None));
            byte[] encrypted = null;
            try
            {
                encrypted = ProtectedData.Protect(plain, Encoding.UTF8.GetBytes(scope), DataProtectionScope.CurrentUser);
                string error;
                if (!CrossProcessAtomicStateFile.WriteAllTextAtomic(path, Convert.ToBase64String(encrypted), 3, 50, out error, path + ".bak"))
                    throw new IOException("知识任务结果持久化失败：" + error);
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
                if (encrypted != null) Array.Clear(encrypted, 0, encrypted.Length);
            }
        }

        private static JObject ReadKnowledgeJournal(string path, string scope)
        {
            var encrypted = Convert.FromBase64String(File.ReadAllText(path, Encoding.UTF8));
            var plain = ProtectedData.Unprotect(encrypted, Encoding.UTF8.GetBytes(scope), DataProtectionScope.CurrentUser);
            try { return JObject.Parse(Encoding.UTF8.GetString(plain)); }
            finally { Array.Clear(plain, 0, plain.Length); Array.Clear(encrypted, 0, encrypted.Length); }
        }

        private static bool EnsureKnowledgeResultDurable(JObject result, string scope)
        {
            if ((string)result["phase"] == "running") return true;
            try
            {
                var path = KnowledgeJournalPath(scope, result.Value<long>("id"), (string)result["claim"]);
                var saved = File.Exists(path) ? ReadKnowledgeJournal(path, scope) : null;
                if (!JToken.DeepEquals(saved, result)) WriteKnowledgeJournal(path, scope, result);
                return true;
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("知识操作终态暂不可持久化：" + ex.GetType().Name, 10);
                return false;
            }
        }

        private static void RestoreKnowledgeOperationResults(ShopWebState state, string scope)
        {
            var directory = KnowledgeJournalDirectory(scope);
            if (!Directory.Exists(directory)) return;
            foreach (var path in Directory.EnumerateFiles(directory, "*.result"))
            {
                try
                {
                    var result = ReadKnowledgeJournal(path, scope);
                    var id = result.Value<long?>("id") ?? 0;
                    var claim = (string)result["claim"];
                    if ((string)result["journal_scope"] != scope || path != KnowledgeJournalPath(scope, id, claim)) continue;
                    KnowledgeOperation running;
                    if (state.KnowledgeOperations.TryGetValue(id, out running) && running.Claim == claim && running.JournalScope == scope)
                        continue;
                    lock (state.PendingCommandResultsSync)
                    {
                        JObject pending;
                        if (state.PendingCommandResults.TryGetValue(id, out pending) && (string)pending["claim"] == claim
                            && (string)pending["journal_scope"] == scope && (string)pending["phase"] != "running")
                        {
                            // Terminal result was computed but its first disk write
                            // failed. Retry the durable write before publishing it.
                            if (!JToken.DeepEquals(result, pending)) WriteKnowledgeJournal(path, scope, pending);
                            continue;
                        }
                        if ((string)result["phase"] == "started")
                        {
                            // We have proof of dispatch but not of its outcome.
                            // Never re-execute a possibly committed mutation.
                            result = RecoverInterruptedKnowledgeOperation(state, id, result, scope, claim);
                            WriteKnowledgeJournal(path, scope, result);
                        }
                        state.PendingCommandResults[id] = result;
                    }
                }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("知识操作结果恢复失败：" + ex.GetType().Name, 10);
                }
            }
        }

        private static JObject RecoverInterruptedKnowledgeOperation(
            ShopWebState state, long id, JObject receipt, string scope, string claim)
        {
            var recovered = new JObject();
            var completed = false;
            var action = (string)receipt["action"];
            var checkpointId = (string)receipt["checkpoint_id"];
            var runId = (string)receipt["run_id"];
            if ((action == "history_scan" || action == "history_resume")
                && !string.IsNullOrWhiteSpace(checkpointId) && !string.IsNullOrWhiteSpace(runId))
            {
                try
                {
                    var shop = state.Shop;
                    if (shop != null && shop.HasStableSellerId)
                    {
                        using (ShopSettingsScope.Enter(shop))
                        {
                            var checkpoint = BuyerHistoryScanCheckpointStore.ReadBoundRun(
                                shop.SellerNick, checkpointId, runId);
                            if (checkpoint != null)
                            {
                                // The checkpoint is encrypted, shop-bound and owned by
                                // this exact run. Never use a different "latest" scan.
                                completed = checkpoint.State == "completed"
                                    && checkpoint.Contacts.Count > 0
                                    && checkpoint.Completed.Count == checkpoint.Contacts.Count;
                                recovered = new JObject
                                {
                                    ["checkpoint_id"] = checkpoint.Id,
                                    ["run_id"] = checkpoint.LastRunId,
                                    ["checkpoint_state"] = checkpoint.State,
                                    ["contacts"] = checkpoint.Completed.Count,
                                    ["total_contacts"] = checkpoint.Contacts.Count,
                                    ["archived_messages"] = checkpoint.ArchivedMessages,
                                    ["observed_turns"] = checkpoint.ObservedTurns,
                                    ["analyzed_pairs"] = checkpoint.AnalyzedHumanPairs,
                                    ["model_referenced_pairs"] = checkpoint.ModelReferencedPairs,
                                    ["supplemented_pairs"] = checkpoint.SupplementedPairs,
                                    ["non_reusable_pairs"] = checkpoint.NonReusablePairs,
                                    ["published"] = checkpoint.PublishedKnowledge,
                                    ["candidates"] = checkpoint.CandidateKnowledge,
                                    ["duplicate_skipped"] = checkpoint.DuplicateKnowledge,
                                    ["learn_knowledge"] = checkpoint.LearnKnowledge,
                                    ["recovered_from_checkpoint"] = true,
                                    ["coverage_verified"] = false,
                                    ["coverage_warning"] = "恢复已发现联系人断点，不代表已证明全店历史消息覆盖。"
                                };
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("知识操作断点证据复核失败：" + ex.GetType().Name, 10);
                }
            }
            if (!completed && (action == "rollback" || action == "conflict_resolve"
                || action == "revision_apply" || action == "revision_reject"
                || action == "atomic_revise" || action == "atomic_rollback" || action == "atomic_conflict_batch"))
            {
                try
                {
                    var shop = state.Shop;
                    if (shop != null && shop.HasStableSellerId)
                    using (ShopSettingsScope.Enter(shop))
                    {
                        completed = action == "rollback" || action == "conflict_resolve"
                            || action == "atomic_revise" || action == "atomic_rollback" || action == "atomic_conflict_batch"
                            ? KnowledgeEngineV2Repository.HasRemoteMutationReceipt(
                                shop.SellerNick, RemoteMutationKey(scope, id, claim, action), action)
                            : KnowledgeEngineV2RevisionService.HasCommittedCandidateOutcome(
                                shop.SellerNick, (string)receipt["candidate_id"], action, (string)receipt["reason"],
                                RemoteMutationKey(scope, id, claim, action));
                        if (completed)
                            recovered = new JObject { ["applied"] = true, ["recovered_from_committed_receipt"] = true };
                    }
                }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("知识操作事务凭证复核失败：" + ex.GetType().Name, 10);
                }
            }
            var result = Result(id, completed, completed ? string.Empty
                : "客户端重启中断任务；仅恢复已核实的原任务断点，不自动重复执行知识修订或回滚。", recovered);
            result["claim"] = claim;
            result["journal_scope"] = scope;
            result["phase"] = completed ? "completed" : "interrupted";
            return result;
        }

        private static string RemoteMutationKey(string scope, long id, string claim, string action)
        {
            return Hash(scope + "\n" + id + "\n" + claim + "\n" + action);
        }

        private static void StartKnowledgeOperation(ShopWebState state, long id, JObject payload, string journalScope)
        {
            var claim = (string)payload?["claim"];
            if (string.IsNullOrWhiteSpace(claim)) return;
            var shop = state.Shop;
            if (shop == null || !shop.HasStableSellerId || (string)payload["shop_key"] != shop.ShopId
                || string.IsNullOrEmpty(KnowledgeDeviceId.Value) || (string)payload["device_id"] != KnowledgeDeviceId.Value) return;
            var path = KnowledgeJournalPath(journalScope, id, claim);
            if (File.Exists(path))
            {
                RestoreKnowledgeOperationResults(state, journalScope);
                return;
            }
            var job = new KnowledgeOperation { Claim = claim, JournalScope = journalScope, JournalPath = path };
            if (!state.KnowledgeOperations.TryAdd(id, job)) { job.Cancellation.Dispose(); return; }
            try
            {
                var receipt = Result(id, false, string.Empty, new JObject());
                receipt["phase"] = "started";
                receipt["claim"] = claim;
                receipt["journal_scope"] = journalScope;
                receipt["action"] = (string)payload["action"];
                receipt["candidate_id"] = (string)payload["candidate_id"];
                receipt["reason"] = (string)payload["reason"];
                WriteKnowledgeJournal(path, journalScope, receipt);
            }
            catch
            {
                KnowledgeOperation ignored;
                state.KnowledgeOperations.TryRemove(id, out ignored);
                job.Cancellation.Dispose();
                throw; // fail closed before any mutation
            }
            Task.Run(async () =>
            {
                JObject result;
                try
                {
                    if (state.Shop == null || !state.Shop.HasStableSellerId
                        || (string)payload["shop_key"] != state.Shop.ShopId
                        || string.IsNullOrEmpty(KnowledgeDeviceId.Value) || (string)payload["device_id"] != KnowledgeDeviceId.Value)
                        throw new InvalidOperationException("远程知识操作店铺身份不匹配。");
                    using (ShopSettingsScope.Enter(state.Shop))
                        result = Result(id, true, string.Empty, await ExecuteKnowledgeOperationAsync(state, payload, job, id));
                    result["phase"] = "completed";
                }
                catch (OperationCanceledException)
                {
                    result = Result(id, false, "任务已取消；已保存历史扫描断点。", new JObject());
                    result["phase"] = "cancelled";
                }
                catch (Exception ex)
                {
                    result = Result(id, false, Safe(ex.Message, 600), new JObject());
                    result["phase"] = "failed";
                }
                lock (job.Sync)
                {
                    job.Finished = true;
                    result["claim"] = job.Claim;
                    result["journal_scope"] = job.JournalScope;
                    try
                    {
                        WriteKnowledgeJournal(job.JournalPath, job.JournalScope, result);
                    }
                    catch (Exception ex)
                    {
                        Log.ErrorWithMaxCount("知识操作终态写盘失败，将重试：" + ex.GetType().Name, 10);
                    }
                    SetPendingCommandResult(state, id, result);
                }
                KnowledgeOperation ignored;
                state.KnowledgeOperations.TryRemove(id, out ignored);
                job.Cancellation.Dispose();
            });
        }

        private static async Task<JObject> ExecuteKnowledgeOperationAsync(ShopWebState state, JObject payload, KnowledgeOperation job, long commandId)
        {
            var seller = state.Shop.DisplayName;
            var action = (string)payload["action"];
            var token = job.Cancellation.Token;
            if (string.IsNullOrWhiteSpace(seller)) throw new InvalidOperationException("本店身份未识别。");
            if (new[] { "history_scan", "history_resume", "revision_generate", "revision_apply", "revision_reject", "conflict_resolve", "rollback", "atomic_revise", "atomic_rollback", "atomic_conflict_batch" }.Contains(action)
                && payload.Value<bool?>("confirmed") != true)
                throw new InvalidOperationException("知识操作未经确认。");
            switch (action)
            {
                case "reception_test":
                    var question = (payload.Value<string>("question") ?? string.Empty).Trim();
                    var eventScene = (payload.Value<string>("event_scene") ?? string.Empty).Trim();
                    var orderId = (payload.Value<string>("order_id") ?? string.Empty).Trim();
                    var amount = (payload.Value<string>("amount") ?? string.Empty).Trim();
                    var product = (payload.Value<string>("product") ?? string.Empty).Trim();
                    if ((eventScene.Length == 0 && question.Length == 0) || question.Length > 3000)
                        throw new InvalidOperationException("普通模拟问题不能为空且不能超过3000字。");
                    if (eventScene.Length > 0 && !new[] { "模拟下单", "模拟付款", "模拟发货" }.Contains(eventScene))
                        throw new InvalidOperationException("不支持的模拟订单事件。");
                    token.ThrowIfCancellationRequested();
                    var history = new List<KeyValuePair<string, string>>();
                    var historyArray = payload["history"] as JArray;
                    if (historyArray != null)
                    {
                        foreach (var turn in historyArray.OfType<JObject>().Take(12))
                        {
                            var role = turn.Value<string>("role");
                            var content = turn.Value<string>("content") ?? string.Empty;
                            if ((role != "user" && role != "assistant") || content.Length > 3000)
                                throw new InvalidOperationException("模拟对话历史格式无效。");
                            history.Add(new KeyValuePair<string, string>(
                                role == "assistant" ? "assistant" : "buyer", content));
                        }
                    }
                    var useAi = payload.Value<bool?>("use_ai") != false;
                    var firstInquiryUsed = payload.Value<bool?>("first_inquiry_used") == true;
                    var orderDedupKeys = (payload["order_dedup_keys"] as JArray ?? new JArray())
                        .Values<string>().Where(x => !string.IsNullOrWhiteSpace(x) && x.Length <= 400)
                        .Take(50).ToList();
                    return await KnowledgeV2SandboxConversation.RunWebSandboxAsync(
                        seller, state.Shop.ShopId, question, eventScene, orderId, amount, product,
                        useAi, firstInquiryUsed, orderDedupKeys, history, token);
                case "history_status":
                    var latest = BuyerHistoryScanCheckpointStore.Latest(seller, payload.Value<bool?>("learn_knowledge"));
                    return new JObject { ["checkpoint"] = latest == null ? JValue.CreateNull() : JToken.FromObject(latest),
                        ["active"] = ChatHistoryScanService.IsBuyerScanActive(seller) };
                case "history_scan":
                case "history_resume":
                    var scanOptions = new ChatHistoryScanOptions { ScanAll = true, MaxContacts = payload.Value<int?>("max_contacts") ?? 5000,
                        LearnKnowledge = payload.Value<bool?>("learn_knowledge") == true };
                    if (action == "history_resume")
                    {
                        var checkpoint = BuyerHistoryScanCheckpointStore.Latest(seller, payload.Value<bool?>("learn_knowledge"));
                        if (checkpoint == null || checkpoint.Id != (string)payload["checkpoint_id"])
                            throw new InvalidOperationException("所选设备没有此最新断点，请重新读取断点。");
                        scanOptions.LearnKnowledge = checkpoint.LearnKnowledge;
                        scanOptions.ScanAll = checkpoint.ScanAll;
                        scanOptions.MaxContacts = checkpoint.MaxContacts;
                        scanOptions.StartTime = checkpoint.StartTime;
                        scanOptions.EndTime = checkpoint.EndTime;
                        scanOptions.ResumeCheckpointId = checkpoint.Id;
                    }
                    scanOptions.OnCheckpointBound = (checkpointId, runId) =>
                    {
                        // Persist the association before business mutations. A
                        // failed binding must abort instead of losing recovery proof.
                        var receipt = ReadKnowledgeJournal(job.JournalPath, job.JournalScope);
                        receipt["checkpoint_id"] = checkpointId;
                        receipt["run_id"] = runId;
                        WriteKnowledgeJournal(job.JournalPath, job.JournalScope, receipt);
                    };
                    var scan = await new ChatHistoryScanService().ScanBuyerMessagesAsync(seller, scanOptions,
                        p =>
                        {
                            lock (job.Sync)
                                job.Progress = new JObject { ["phase"] = p.Phase, ["contacts"] = p.ContactIndex,
                                    ["total_contacts"] = p.ContactCount, ["messages"] = p.MessageCount, ["pairs"] = p.PairCount,
                                    ["failed"] = p.FailedCount, ["run_id"] = p.RunId };
                        }, token);
                    return new JObject { ["checkpoint_id"] = scan.ResumeCheckpointId, ["run_id"] = scan.RunId,
                        ["contacts"] = scan.ScannedContacts, ["total_contacts"] = scan.ContactCount, ["messages"] = scan.MessageCount,
                        ["failed"] = scan.FailedContacts, ["observed_turns"] = scan.ObservedTurns,
                        ["previously_completed_contacts"] = scan.PreviouslyCompletedContacts,
                        ["learn_knowledge"] = scanOptions.LearnKnowledge, ["analyzed_pairs"] = scan.AnalyzedHumanPairs,
                        ["model_referenced_pairs"] = scan.ModelReferencedPairs, ["supplemented_pairs"] = scan.SupplementedPairs,
                        ["non_reusable_pairs"] = scan.NonReusablePairs, ["published"] = scan.PublishedKnowledge,
                        ["candidates"] = scan.CandidateKnowledge, ["duplicate_skipped"] = scan.DuplicateKnowledge,
                        ["coverage_verified"] = scan.ContactCoverageVerified,
                        ["coverage_warning"] = scan.CoverageWarning };
                case "revision_generate":
                    return JObject.FromObject(KnowledgeEngineV2RevisionService.GenerateCandidates(seller, token));
                case "revision_list":
                    return new JObject { ["items"] = JArray.FromObject(KnowledgeEngineV2RevisionService.GetCandidates(seller, "all", 100)
                        .Select(x => new { x.Id, x.KnowledgeId, x.KnowledgeTitle, x.OriginalAnswer, x.ProposedAnswer,
                            x.EvidenceCount, x.DistinctBuyerCount, x.ClusterScore, x.Status, x.ResolutionNote })) };
                case "revision_apply":
                case "revision_reject":
                    string revisionError;
                    var revisionReceipt = RemoteMutationKey(job.JournalScope, commandId, job.Claim, action);
                    bool ok = action == "revision_apply"
                        ? KnowledgeEngineV2RevisionService.ApplyCandidate(seller, (string)payload["candidate_id"], out revisionError, revisionReceipt)
                        : KnowledgeEngineV2RevisionService.RejectCandidate(seller, (string)payload["candidate_id"], (string)payload["reason"], out revisionError, revisionReceipt);
                    if (!ok) throw new InvalidOperationException(revisionError);
                    return new JObject { ["applied"] = true };
                case "conflict_list":
                    var records = KnowledgeEngineV2Repository.LoadAll(seller);
                    var conflicts = KnowledgeEngineV2Service.GetConflictsForRecords(records);
                    // Always include incomplete review markers before ordinary
                    // groups, otherwise the 100-group transport limit hides them.
                    return new JObject { ["fingerprint"] = KnowledgeEngineV2Repository.ComputeCloudSyncFingerprint(records),
                        ["total_groups"] = conflicts.Count, ["preview_truncated"] = conflicts.Count > 100 || conflicts.Any(x => x.Records.Count > 20),
                        ["review_incomplete"] = conflicts.Any(x => x.ReviewIncomplete),
                        ["items"] = JArray.FromObject(conflicts.OrderByDescending(x => x.ReviewIncomplete).Take(100)
                            .Select(x => new { x.FactKey, x.Subject, x.Predicate, RequiresScopeReview = x.RequiresScopeReview || x.Records.Count > 20,
                                x.ReviewIncomplete, x.ResolutionMode, x.AtomicIndexKey, TotalRecords = x.Records.Count, PreviewTruncated = x.Records.Count > 20,
                                Records = x.Records.Take(20).Select(y => new { y.Id, y.Title, y.Answer, y.ProductIds, y.Conditions, y.RequiredContext, y.Exclusions }) })) };
                case "conflict_resolve":
                    if (!KnowledgeEngineV2Service.TryResolveConflict(seller, (string)payload["fingerprint"],
                        (string)payload["fact_key"], (string)payload["knowledge_id"], (string)payload["reason"] == "candidate",
                        RemoteMutationKey(job.JournalScope, commandId, job.Claim, action)))
                        throw new InvalidOperationException("知识或冲突已变化，请刷新后重试。");
                    return new JObject { ["applied"] = true };
                case "atomic_conflict_preview":
                    return JObject.FromObject(KnowledgeEngineV2Repository.GetAtomicConflictPreview(
                        seller, (string)payload["fact_key"]));
                case "atomic_conflict_batch":
                    string batchError;
                    var batchReceipt = RemoteMutationKey(job.JournalScope, commandId, job.Claim, action);
                    if (!KnowledgeEngineV2Repository.TryResolveAtomicConflictBatch(seller,
                        (string)payload["fact_key"], (string)payload["fingerprint"], (string)payload["atom_id"],
                        "web:" + batchReceipt, out batchError, batchReceipt))
                        throw new InvalidOperationException(batchError);
                    return new JObject { ["message"] = batchError, ["applied"] = true };
                case "atomic_list":
                case "atomic_history":
                    var atomicKnowledgeId = (string)payload["knowledge_id"];
                    if (string.IsNullOrWhiteSpace(atomicKnowledgeId))
                        throw new InvalidOperationException("缺少知识ID。");
                    var atomRows = action == "atomic_list"
                        ? KnowledgeEngineV2Repository.GetCurrentAtomicFacts(seller, atomicKnowledgeId)
                        : KnowledgeEngineV2Repository.GetAtomicFactHistory(seller, atomicKnowledgeId);
                    var atomicParent = KnowledgeEngineV2Repository.LoadCommittedRecord(seller, atomicKnowledgeId);
                    if (atomicParent == null) throw new InvalidOperationException("目标知识不存在。");
                    return new JObject { ["knowledge_id"] = atomicKnowledgeId,
                        ["title"] = atomicParent.Title,
                        ["current_parent_version"] = KnowledgeEngineV2Repository.AtomicFactVersion(atomicParent),
                        ["total"] = atomRows.Count,
                        ["truncated"] = atomRows.Count > 100,
                        ["items"] = JArray.FromObject(atomRows.Take(100).Select(x => new {
                            x.Id, x.ParentVersion, x.FactValue, x.EvidenceClause, x.SourceId,
                            x.RevisionId, x.EvidenceReference })) };
                case "atomic_revise":
                case "atomic_rollback":
                    string atomicError;
                    var atomicReceipt = RemoteMutationKey(job.JournalScope, commandId, job.Claim, action);
                    var evidenceRef = "web-operation:" + atomicReceipt;
                    var atomicOk = action == "atomic_revise"
                        ? KnowledgeEngineV2Repository.TryReviseAtomicFact(seller,
                            (string)payload["knowledge_id"], (string)payload["fingerprint"],
                            (string)payload["atom_id"], (string)payload["replacement_value"], evidenceRef, out atomicError, atomicReceipt)
                        : !string.IsNullOrWhiteSpace((string)payload["revision_id"])
                            ? KnowledgeEngineV2Repository.TryRestoreHistoricalAtomicFact(seller,
                                (string)payload["knowledge_id"], (string)payload["fingerprint"],
                                (string)payload["revision_id"], (string)payload["atom_id"], evidenceRef, out atomicError, atomicReceipt)
                            : KnowledgeEngineV2Repository.TryRollbackAtomicFact(seller,
                                (string)payload["knowledge_id"], (string)payload["fingerprint"],
                                (string)payload["atom_id"], evidenceRef, out atomicError, atomicReceipt);
                    if (!atomicOk) throw new InvalidOperationException(atomicError);
                    return new JObject { ["message"] = atomicError, ["applied"] = true,
                        ["knowledge_id"] = (string)payload["knowledge_id"] };
                case "rollback_list":
                    return new JObject { ["items"] = JArray.FromObject(KnowledgeEngineV2Repository.GetRollbackOptions(seller)) };
                case "rollback":
                    string rollbackError;
                    if (!KnowledgeEngineV2Repository.TryRollbackLastBotCorrection(seller, (string)payload["knowledge_id"], out rollbackError,
                        (string)payload["revision_id"], (string)payload["fingerprint"],
                        RemoteMutationKey(job.JournalScope, commandId, job.Claim, action)))
                        throw new InvalidOperationException(rollbackError);
                    return new JObject { ["message"] = rollbackError };
                default: throw new InvalidOperationException("不支持的知识操作。");
            }
        }

        private static JObject BuildSafeDiagnostics(ShopWebState state)
        {
            var qns = FindQns(state.Shop);
            return new JObject
            {
                ["shop_key"] = state.Shop.ShopId,
                ["captured_at"] = DateTime.UtcNow.ToString("o"),
                ["online_seller_count"] = qns.Count,
                ["pending_message_count"] = state.PendingMessages.Count,
                ["pending_message_bytes"] = GetPendingMessageBytes(state),
                ["pending_command_result_count"] = state.PendingCommandResults.Count,
                ["sync_in_progress"] = state.Syncing != 0,
                ["authorization_retry_after_utc"] = state.AuthorizationRetryAfterUtc == DateTime.MinValue
                    ? string.Empty : state.AuthorizationRetryAfterUtc.ToUniversalTime().ToString("o"),
                ["authorization_sync_error"] = Safe(state.AuthorizationSyncError, 240),
                ["message_sync_enabled"] = state.MessageSyncEnabled,
                ["manual_reply_enabled"] = state.AllowManualReply,
                ["effective_auto_reply_enabled"] = Params.Robot.GetIsAutoReply() && !state.RemotePause,
                ["process_id"] = Process.GetCurrentProcess().Id,
                ["uptime_seconds"] = Math.Max(0, (long)(DateTime.Now - ProcessStartedAt).TotalSeconds),
                ["sensitive_data_exposed"] = false
            };
        }

        private static async Task<JObject> ExecuteUpdateCheckAsync()
        {
            var check = await BotUpdateService.CheckNowAsync(false);
            return new JObject
            {
                ["success"] = check != null && check.Success,
                ["current_version"] = BotUpdateService.CurrentVersion,
                ["latest_version"] = check == null || check.Release == null ? string.Empty : check.Release.Version,
                ["update_available"] = check != null && check.UpdateAvailable,
                ["message"] = check == null ? "未返回检查结果" : Safe(check.Message, 260)
            };
        }

        private static async Task<JObject> ExecuteUpdateInstallAsync(JObject payload)
        {
            if (payload == null || !payload.Value<bool?>("confirmed").GetValueOrDefault())
                throw new Exception("远程更新缺少明确二次确认");
            return await BotUpdateService.RemoteInstallLatestAsync();
        }

        private static async Task<JObject> ExecuteSendTextAsync(ShopWebState state, long commandId, JObject payload)
        {
            if (!state.AllowManualReply) throw new Exception("本店 Web端人工回复已关闭");
            if (payload == null) throw new Exception("远程回复参数为空");
            var seller = Safe(Convert.ToString(payload["seller"]), 120);
            var buyer = Safe(Convert.ToString(payload["buyer"]), 120);
            var text = Convert.ToString(payload["text"] ?? string.Empty).Trim();
            if (seller.Length == 0 || buyer.Length == 0 || text.Length == 0)
                throw new Exception("客服账号、买家或回复内容为空");
            if (text.Length > 2000) throw new Exception("回复内容超过 2000 字");

            var qn = FindQns(state.Shop).FirstOrDefault(x => x.Seller != null
                && string.Equals((x.Seller.Nick ?? string.Empty).Trim(), seller, StringComparison.OrdinalIgnoreCase));
            if (qn == null) throw new Exception("本店未找到对应的在线客服账号");
            var resolvedBuyer = BuyerIdentityAliasService.ResolveInternalNick(seller, buyer);
            bool ok;
            using (MessageProcessingTraceService.BeginOutboundSource(
                state.Shop.ShopId, seller, resolvedBuyer, string.Empty, "Web控制台人工回复"))
                ok = await qn.SendTextWithRetryAsync(resolvedBuyer, text, 1);
            if (!ok)
            {
                var reason = qn.Rpa == null ? "未知发送失败" : qn.Rpa.GetSendFailureReason();
                throw new Exception(reason);
            }
            EnqueueMessage(state, seller, resolvedBuyer, "assistant", text, "web_sent", DateTime.Now, "command:" + commandId);
            return new JObject { ["sent"] = true, ["shop_key"] = state.Shop.ShopId };
        }

        private static JObject ExecuteKnowledgeV2SettingsGet(ShopWebState state)
        {
            var seller = (state.Shop.DisplayName ?? string.Empty).Trim();
            if (seller.Length == 0) throw new Exception("本店客服账号未识别，不能读取 V2 运行设置");
            var settings = Bot.Knowledge.KnowledgeEngineV2Service.GetSettingsView(seller);
            return new JObject
            {
                ["enabled"] = settings.Enabled,
                ["mode"] = settings.Mode,
                ["direct_threshold"] = settings.DirectThreshold,
                ["min_confidence"] = settings.MinConfidence,
                ["shop_key"] = state.Shop.ShopId
            };
        }

        private static JObject ExecuteKnowledgeV2SettingsSet(ShopWebState state, JObject payload)
        {
            if (payload == null) throw new Exception("V2 运行设置参数为空");
            var seller = (state.Shop.DisplayName ?? string.Empty).Trim();
            if (seller.Length == 0) throw new Exception("本店客服账号未识别，不能保存 V2 运行设置");
            // Reject a stale queued command rather than falsely reporting that a
            // disabled/shadow configuration was applied to the sole V2 engine.
            if (payload.Value<bool?>("enabled") != true
                || !string.Equals(payload.Value<string>("mode"), "production", StringComparison.OrdinalIgnoreCase))
                throw new Exception("Knowledge V2 始终启用且仅支持 production 模式");
            var enabled = true;
            var mode = "production";
            var threshold = payload.Value<double?>("direct_threshold") ?? double.NaN;
            var confidence = payload.Value<double?>("min_confidence") ?? double.NaN;
            if (double.IsNaN(threshold) || double.IsInfinity(threshold)
                || double.IsNaN(confidence) || double.IsInfinity(confidence))
                throw new Exception("V2 运行阈值必须是有限数值");
            if (threshold < 0.70 || threshold > 0.96) throw new Exception("V2 本地直答匹配阈值必须在 0.70~0.96");
            if (confidence < 0.50 || confidence > 0.95) throw new Exception("V2 最低知识可信度必须在 0.50~0.95");
            Bot.Knowledge.KnowledgeEngineV2Service.SetSettings(seller, enabled, mode, threshold, confidence);
            Log.Info("Bot Web 已更新 Knowledge V2 运行设置: shop=" + state.Shop.ShopId
                + ", enabled=" + enabled + ", mode=" + mode
                + ", threshold=" + threshold.ToString("0.000")
                + ", minConfidence=" + confidence.ToString("0.000"));
            return ExecuteKnowledgeV2SettingsGet(state);
        }

        private static async Task<JObject> ExecuteKnowledgeV2SmartImportAsync(ShopWebState state, long commandId, JObject payload)
        {
            if (payload == null) throw new Exception("V2 智能导入参数为空");
            var text = Convert.ToString(payload["text"] ?? string.Empty).Trim();
            if (text.Length == 0) throw new Exception("V2 智能导入资料为空");
            if (text.Length > 20000) throw new Exception("V2 智能导入文字超过 20000 字");
            var timeout = payload.Value<int?>("timeout_seconds") ?? 90;
            timeout = Math.Max(15, Math.Min(180, timeout));
            var seller = (state.Shop.DisplayName ?? string.Empty).Trim();
            if (seller.Length == 0) throw new Exception("本店客服账号未识别，不能执行 V2 智能导入");
            var data = new Bot.Knowledge.ClipboardKnowledgeData { Text = text };
            var service = new Bot.Knowledge.KnowledgeV2SmartImportService();
            var imported = await service.ImportAsync(
                seller, state.Shop.ShopId, data, timeout, CancellationToken.None, null,
                progress => Log.Info("Bot Web V2智能导入: command=" + commandId + ", shop=" + state.Shop.ShopId + ", " + Safe(progress, 260)));
            return new JObject
            {
                ["import_id"] = imported.ImportId,
                ["ai_generated"] = imported.AiGenerated,
                ["added"] = imported.Added,
                ["duplicate_skipped"] = imported.DuplicateSkipped,
                ["text_chars"] = imported.TextChars,
                ["shop_key"] = state.Shop.ShopId
            };
        }

        private static JObject Result(long id, bool success, string error, JObject result)
        {
            return new JObject
            {
                ["id"] = id,
                ["success"] = success,
                ["error"] = error ?? string.Empty,
                ["result"] = result ?? new JObject()
            };
        }

        private static void SetPendingCommandResult(ShopWebState state, long id, JObject result)
        {
            if (state == null || id < 1 || result == null) return;
            lock (state.PendingCommandResultsSync)
                state.PendingCommandResults[id] = result;
        }

        private static void AcknowledgeCommandResults(
            ShopWebState state, IEnumerable<KeyValuePair<long, JObject>> acknowledged, JArray knowledgeReceipts)
        {
            if (state == null || acknowledged == null) return;
            lock (state.PendingCommandResultsSync)
            {
                foreach (var pair in acknowledged)
                {
                    JObject current;
                    // A command with the same ID may have produced a newer result while
                    // this HTTP round-trip was in flight. Only acknowledge the exact
                    // immutable result object that was included in the successful request.
                    if (state.PendingCommandResults.TryGetValue(pair.Key, out current)
                        && ReferenceEquals(current, pair.Value))
                    {
                        var scope = (string)current["journal_scope"];
                        if (!string.IsNullOrWhiteSpace(scope) && (string)current["phase"] != "running")
                        {
                            var claim = (string)current["claim"];
                            if (knowledgeReceipts == null || !knowledgeReceipts.OfType<JObject>().Any(x =>
                                x.Value<long?>("id") == pair.Key && (string)x["claim"] == claim))
                                continue;
                            var path = KnowledgeJournalPath(scope, pair.Key, claim);
                            // Server already committed this exact terminal receipt.
                            // Delete the encrypted local copy only after HTTP acknowledgement.
                            if (File.Exists(path + ".bak")) File.Delete(path + ".bak");
                            if (File.Exists(path)) File.Delete(path);
                        }
                        JObject ignored;
                        state.PendingCommandResults.TryRemove(pair.Key, out ignored);
                    }
                }
            }
        }

        private static bool WasProcessed(ShopWebState state, long id)
        {
            lock (state.ProcessedSync) return state.ProcessedCommands.Contains(id);
        }

        private static void MarkProcessed(ShopWebState state, long id)
        {
            lock (state.ProcessedSync)
            {
                state.ProcessedCommands.Add(id);
                while (state.ProcessedCommands.Count > 200)
                    state.ProcessedCommands.Remove(state.ProcessedCommands.OrderBy(x => x).First());
                PersistentParams.TrySaveParam2Key(
                    ProcessedCommandsKey,
                    Scope,
                    string.Join(",", state.ProcessedCommands.OrderBy(x => x)));
            }
        }

        private static bool IsShopAuthorizationFailure(string error)
        {
            if (string.IsNullOrWhiteSpace(error)) return false;
            return error.IndexOf("HTTP 403", StringComparison.OrdinalIgnoreCase) >= 0
                || error.IndexOf("ShopAccessKey 不存在或未授权", StringComparison.OrdinalIgnoreCase) >= 0
                || error.IndexOf("当前店铺尚未完成 ShopAccessKey 授权", StringComparison.OrdinalIgnoreCase) >= 0
                || error.IndexOf("授权已停用或撤销", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GetVersion()
        {
            try
            {
                return Bot.UpdateNs.BotUpdateService.CurrentVersion;
            }
            catch { return string.Empty; }
        }

        private static DateTime SafeProcessStart()
        {
            try { return Process.GetCurrentProcess().StartTime; }
            catch { return DateTime.Now; }
        }

        private static string Hash(string value)
        {
            using (var sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? string.Empty)))
                    .Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        private static string Safe(string value, int max)
        {
            value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            while (value.Contains("  ")) value = value.Replace("  ", " ");
            return value.Length <= max ? value : value.Substring(0, max) + "...";
        }
    }
}