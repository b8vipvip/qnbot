using BotLib.Extensions;
using BotLib.Wpf.Extensions;
using BotLib;
using Bot.ShopScope;
using Bot.Knowledge;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Bot.Automation.ChatDeskNs;
using System.Windows;
using Bot.Automation;
using BotLib.Db.Sqlite;
using System.Security.Cryptography;
using System.Text;
using System.Linq;
using System.Runtime.InteropServices;

namespace Bot.ChromeNs
{
    internal sealed class BotDraftOwnershipRow
    {
        [PrimaryKey] public string Id { get; set; }
        public string ShopKey { get; set; }
        public string Seller { get; set; }
        public string SellerRef { get; set; }
        public string Buyer { get; set; }
        public long Generation { get; set; }
        public string ContentHash { get; set; }
        public string InputIdentity { get; set; }
        public string Content { get; set; }
        public long UpdatedAtTicks { get; set; }
    }

    internal sealed class BotDraftRecoveryRow
    {
        [PrimaryKey] public string Id { get; set; }
        public string OwnerId { get; set; }
        public string ShopKey { get; set; }
        public string Seller { get; set; }
        public string SellerRef { get; set; }
        public string Buyer { get; set; }
        public long Generation { get; set; }
        public string ContentHash { get; set; }
        public string InputIdentity { get; set; }
        public long OwnerUpdatedAtTicks { get; set; }
        public long CleanupVerifiedAtTicks { get; set; }
        public string State { get; set; }
        public string LastError { get; set; }
        public int CleanupAttempts { get; set; }
        public int RecoveryAttempts { get; set; }
        public long NextAttemptAtTicks { get; set; }
        public long UpdatedAtTicks { get; set; }
    }

    public partial class QNRpa
    {
        private const int CdpQuickProbeTimeoutMs = 900;
        private const int CdpActionTimeoutMs = 4500;
        private const int UiActionTimeoutMs = 1800;
        private const int UiMutationTimeoutMs = 4500;

        private sealed class CdpInputboxProbe
        {
            public bool Completed;
            public bool IsEmpty;
        }

        private DateTime _preUpdateChatBrowserRectTime;
        private DateTime _preSendPlainTextAndImageTime;
        private BitmapImage _preSendPlainTextAndImageImage;
        public DateTime LatestSetTextTime;

        private AutomationElement _sendMessageButton;
        private System.Drawing.Rectangle _sendMessageButtonRect;
        private bool _lastSendButtonCoordinateClickRejected;
        private AutomationElement _closeContactButton;
        private TextBox _messageInputTextArea;

        private FlaUI.Core.Application automationApplication;
        private UIA3Automation uia3Automation;

        private static readonly ConcurrentDictionary<string, DateTime> AnswerAttemptStartedAt =
            new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, Task<bool>> ActivePhysicalSendActions =
            new ConcurrentDictionary<string, Task<bool>>(StringComparer.Ordinal);
        private static readonly object ActivePhysicalSendActionsSync = new object();
        private static readonly TimeSpan OwnedDraftRetention = TimeSpan.FromMinutes(30);
        private static readonly object DraftOwnershipStoreSync = new object();
        private static int _draftOwnershipStoreReady;
        private static Timer _draftRecoveryTimer;
        private static int _draftSweepRunning;
        private BotDraftOwnershipRow _ownedDraftCheckpoint;
        // Only an owner written by this live RPA instance may be reused for sending.
        // Persisted generation counters can repeat after a client restart.
        private BotDraftOwnershipRow _reusableDraftCheckpoint;

        // All read/write UIA work shares one exclusive lease. A timeout requests COM call
        // cancellation; the lease is released only after the worker has actually exited.
        private readonly object _uiMutationLock = new object();
        private Task<bool> _activeUiMutationTask;
        private UiWorkerExecution _activeUiMutationExecution;
        private string _activeUiMutationStage = string.Empty;
        private DateTime _activeUiMutationStartedUtc = DateTime.MinValue;
        private bool _cdpComposerWriteInProgress; // guarded by _uiMutationLock
        private const int UiWorkerCancelGraceMs = 1200;
        private const int UiWorkerCancelWaitMs = 1600;

        private sealed class UiWorkerExecution
        {
            public Task<bool> Task;
            public int ThreadId;
            public int CoEnableResult;
        }

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("ole32.dll")]
        private static extern int CoEnableCallCancellation(IntPtr reserved);

        [DllImport("ole32.dll")]
        private static extern int CoDisableCallCancellation(IntPtr reserved);

        [DllImport("ole32.dll")]
        private static extern int CoCancelCall(uint threadId, uint timeout);

        private string _lastOwnedDraftShopKey = string.Empty;
        private string _lastOwnedDraftBuyer = string.Empty;
        private string _lastOwnedDraftText = string.Empty;
        private DateTime _lastOwnedDraftAt = DateTime.MinValue;

        public string LastSetPlainText { get; private set; }

        private readonly QN _qn;

        public QNRpa(QN qn)
        {
            _qn = qn ?? throw new ArgumentNullException("qn");
            uia3Automation = new UIA3Automation();
            if (!EnsureSellerDeskBinding(false))
            {
                Log.Info("RPA初始化时卖家窗口尚未就绪，延后绑定: seller=" + SellerNick);
            }
            UpdateChatBrowserRect(true);
        }

        private bool IsSendButtonName(string name)
        {
            name = (name ?? string.Empty).Trim();
            return name == "发送" || name == "發送" || name.Equals("Send", StringComparison.OrdinalIgnoreCase);
        }

        public async void UpdateChatBrowserRect(bool force = false)
        {
            await RefreshChatControlsAsync(force).ConfigureAwait(false);
        }

        private static void PressCtrlA()
        {
            WinApi.Api.keybd_event(0x11, 0, 0, 0);
            Thread.Sleep(30);
            WinApi.Api.keybd_event(0x41, 0, 0, 0);
            Thread.Sleep(30);
            WinApi.Api.keybd_event(0x41, 0, 2, 0);
            Thread.Sleep(30);
            WinApi.Api.keybd_event(0x11, 0, 2, 0);
        }

        private static void PressBackspace()
        {
            WinApi.Api.keybd_event(0x08, 0, 0, 0);
            Thread.Sleep(50);
            WinApi.Api.keybd_event(0x08, 0, 2, 0);
        }

        private string GetEditorTextSafe()
        {
            string text;
            return TryGetEditorText(out text) ? text : string.Empty;
        }

        private bool IsEditorEmptySafe()
        {
            string text;
            return TryGetEditorText(out text) && string.IsNullOrWhiteSpace(text);
        }


        private static string ComputeDraftContentHash(string content)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(content ?? string.Empty));
                return BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        private string ResolveDraftInputIdentity()
        {
            try
            {
                // AutomationId is a stable contract constant. Avoid a blocking COM property
                // read while creating durable ownership immediately before CDP dispatch.
                var desk = ResolveSellerDesk();
                var hwnd = desk == null || desk.Hwnd == null ? 0 : desk.Hwnd.Handle;
                if (hwnd == 0) return string.Empty;
                return hwnd.ToString("X") + "|" + ChatInputAutomationId;
            }
            catch { return string.Empty; }
        }

        private static void EnsureDraftOwnershipStore()
        {
            if (System.Threading.Volatile.Read(ref _draftOwnershipStoreReady) != 0) return;
            lock (DraftOwnershipStoreSync)
            {
                if (_draftOwnershipStoreReady != 0) return;
                DbHelper.Db.Execute("create table if not exists BotDraftOwnershipRow (Id text primary key not null,ShopKey text,Seller text,SellerRef text,Buyer text,Generation integer not null default 0,ContentHash text,InputIdentity text,Content text,UpdatedAtTicks integer not null default 0)");
                DbHelper.Db.Execute("create index if not exists IX_BotDraftOwnership_Scope on BotDraftOwnershipRow(ShopKey,Seller,Buyer,UpdatedAtTicks)");
                DbHelper.Db.Execute("create table if not exists BotDraftRecoveryRow (Id text primary key not null,OwnerId text,ShopKey text,Seller text,SellerRef text,Buyer text,Generation integer not null default 0,ContentHash text,InputIdentity text,OwnerUpdatedAtTicks integer not null default 0,CleanupVerifiedAtTicks integer not null default 0,State text,LastError text,CleanupAttempts integer not null default 0,RecoveryAttempts integer not null default 0,NextAttemptAtTicks integer not null default 0,UpdatedAtTicks integer not null default 0)");
                DbHelper.Db.Execute("create index if not exists IX_BotDraftRecoveryPending on BotDraftRecoveryRow(State,NextAttemptAtTicks)");
                _draftOwnershipStoreReady = 1;
            }
        }

        private static string RecoveryId(BotDraftOwnershipRow owner)
        {
            return ComputeDraftContentHash(owner.Id + "|" + owner.Generation + "|"
                + owner.ContentHash + "|" + owner.UpdatedAtTicks);
        }

        private static BotDraftRecoveryRow ReadDraftRecovery(string id)
        {
            return (DbHelper.Db.Select(typeof(BotDraftRecoveryRow), "where Id=? limit 1", id)
                ?? new System.Collections.Generic.List<object>()).OfType<BotDraftRecoveryRow>().FirstOrDefault();
        }

        private static BotDraftOwnershipRow ReadDraftOwner(string id)
        {
            return (DbHelper.Db.Select(typeof(BotDraftOwnershipRow), "where Id=? limit 1", id)
                ?? new System.Collections.Generic.List<object>()).OfType<BotDraftOwnershipRow>().FirstOrDefault();
        }

        private static bool SameDraftOwner(BotDraftOwnershipRow owner, BotDraftRecoveryRow row)
        {
            return owner != null && row != null && owner.Id == row.OwnerId
                && owner.Generation == row.Generation && owner.UpdatedAtTicks == row.OwnerUpdatedAtTicks
                && string.Equals(owner.ShopKey, row.ShopKey, StringComparison.Ordinal)
                && string.Equals(owner.Seller, row.Seller, StringComparison.Ordinal)
                && string.Equals(owner.SellerRef ?? string.Empty, row.SellerRef ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(owner.Buyer, row.Buyer, StringComparison.Ordinal)
                && string.Equals(owner.InputIdentity, row.InputIdentity, StringComparison.Ordinal)
                && string.Equals(owner.ContentHash, row.ContentHash, StringComparison.Ordinal);
        }

        private static BotDraftRecoveryRow BuildDraftRecovery(BotDraftOwnershipRow owner)
        {
            return new BotDraftRecoveryRow
            {
                Id = RecoveryId(owner), OwnerId = owner.Id, ShopKey = owner.ShopKey,
                Seller = owner.Seller, SellerRef = owner.SellerRef, Buyer = owner.Buyer,
                Generation = owner.Generation, ContentHash = owner.ContentHash, InputIdentity = owner.InputIdentity,
                OwnerUpdatedAtTicks = owner.UpdatedAtTicks, State = "draft_written",
                NextAttemptAtTicks = DateTime.Now.AddSeconds(20).Ticks, UpdatedAtTicks = DateTime.Now.Ticks
            };
        }

        private static bool PersistDraftRecovery(BotDraftRecoveryRow row, string state, string error,
            int retrySeconds, bool cleanupAttempt = false, bool recoveryAttempt = false, bool requireSnapshot = false)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.Id)) return false;
            lock (DraftOwnershipStoreSync)
            {
                var current = ReadDraftRecovery(row.Id);
                if (current == null) return false;
                // A sweep can carry a stale snapshot while the authoritative sender finishes.
                // Never reopen a terminal obligation; only confirmed delivery may supersede it.
                if (current.NextAttemptAtTicks <= 0 && state != "delivered") return false;
                if (requireSnapshot && (current.UpdatedAtTicks != row.UpdatedAtTicks
                    || current.NextAttemptAtTicks != row.NextAttemptAtTicks
                    || !string.Equals(current.State, row.State, StringComparison.Ordinal))) return false;
                current.State = state;
                if (state == "cleanup_verified" && current.CleanupVerifiedAtTicks <= 0)
                    current.CleanupVerifiedAtTicks = DateTime.Now.Ticks;
                current.LastError = error ?? string.Empty;
                if (cleanupAttempt) current.CleanupAttempts++;
                if (recoveryAttempt) current.RecoveryAttempts++;
                current.UpdatedAtTicks = DateTime.Now.Ticks;
                current.NextAttemptAtTicks = retrySeconds > 0 ? DateTime.Now.AddSeconds(retrySeconds).Ticks : 0;
                DbHelper.Db.SaveRecordsInTransaction(new System.Collections.Generic.List<object> { current });
                // A verified empty composer is not enough to release ownership: the recovery
                // checkpoint must also be visible after the durable write, otherwise a restart
                // could lose the obligation to resume the latest buyer generation.
                var persisted = ReadDraftRecovery(current.Id);
                return persisted != null
                    && string.Equals(persisted.State, state, StringComparison.Ordinal)
                    && persisted.UpdatedAtTicks == current.UpdatedAtTicks
                    && persisted.NextAttemptAtTicks == current.NextAttemptAtTicks
                    && (state != "cleanup_verified" || persisted.CleanupVerifiedAtTicks > 0);
            }
        }

        internal static void InitializeDraftRecoveryMonitor()
        {
            lock (DraftOwnershipStoreSync)
            {
                if (_draftRecoveryTimer == null)
                    _draftRecoveryTimer = new Timer(_ => SweepPersistedDrafts(), null, 10000, 10000);
            }
        }

        private static async void SweepPersistedDrafts()
        {
            if (Interlocked.CompareExchange(ref _draftSweepRunning, 1, 0) != 0) return;
            try
            {
                EnsureDraftOwnershipStore();
                System.Collections.Generic.List<BotDraftRecoveryRow> rows;
                lock (DraftOwnershipStoreSync)
                {
                    // Migrate outstanding ownership rows from the previous client. Keep
                    // immutable generation/content/timestamp identity; never adopt unknown text.
                    var legacyOwners = (DbHelper.Db.Select(typeof(BotDraftOwnershipRow),
                        "where not exists (select 1 from BotDraftRecoveryRow r where r.OwnerId=BotDraftOwnershipRow.Id and r.OwnerUpdatedAtTicks=BotDraftOwnershipRow.UpdatedAtTicks and r.Generation=BotDraftOwnershipRow.Generation and r.ContentHash=BotDraftOwnershipRow.ContentHash) limit 32")
                        ?? new System.Collections.Generic.List<object>()).OfType<BotDraftOwnershipRow>().ToList();
                    foreach (var owner in legacyOwners)
                    {
                        var legacy = BuildDraftRecovery(owner);
                        DbHelper.Db.SaveRecordsInTransaction(new System.Collections.Generic.List<object> { legacy });
                    }
                    rows = (DbHelper.Db.Select(typeof(BotDraftRecoveryRow),
                        "where NextAttemptAtTicks>0 and NextAttemptAtTicks<=? order by NextAttemptAtTicks limit 32",
                        DateTime.Now.Ticks) ?? new System.Collections.Generic.List<object>())
                        .OfType<BotDraftRecoveryRow>().ToList();
                }
                var processedRows = 0;
                foreach (var row in rows)
                {
                    if (processedRows++ >= 1) break;
                    try
                    {
                        if (DateTime.Now.Ticks - row.OwnerUpdatedAtTicks > OwnedDraftRetention.Ticks)
                        {
                            PersistDraftRecovery(row, row.State == "cleanup_verified" || row.State == "recovery_waiting"
                                ? "recovery_expired" : "cleanup_expired", "草稿恢复超过30分钟安全期限", 0, requireSnapshot: true);
                            continue;
                        }
                        var qn = ShopContextLocator.FindConnectedQnByShopKey(row.ShopKey);
                        if (qn == null)
                        {
                            PersistDraftRecovery(row, row.State, "等待本店权威会话上线", 15, requireSnapshot: true);
                            continue;
                        }
                        await qn.SweepPersistedDraftAsync(row).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        PersistDraftRecovery(row, row.State, ex.GetType().Name, 15, requireSnapshot: true);
                    }
                }
            }
            catch (Exception ex) { Log.ErrorWithMaxCount("草稿持久化恢复监控异常：" + ex.GetType().Name, 20); }
            finally { Interlocked.Exchange(ref _draftSweepRunning, 0); }
        }

        internal async Task ResumePersistedDraftAsync(BotDraftRecoveryRow row, BuyerMessageBurstCoordinator coordinator)
        {
            // QN holds the authoritative shop send gate here. Reload the pending row
            // after acquiring it, rather than operating on the timer\'s stale snapshot.
            lock (DraftOwnershipStoreSync)
            {
                row = ReadDraftRecovery(row.Id);
                if (row == null || row.NextAttemptAtTicks <= 0
                    || row.NextAttemptAtTicks > DateTime.Now.Ticks) return;
            }
            var sellerRef = _qn.Seller == null ? string.Empty : (_qn.Seller.TargetId ?? string.Empty);
            if (!string.Equals(ResolveShopKey(), row.ShopKey, StringComparison.Ordinal)
                || !string.Equals(SellerNick, row.Seller, StringComparison.Ordinal)
                || !string.Equals(sellerRef, row.SellerRef, StringComparison.Ordinal)) return;
            if (row.State == "cleanup_verified" || row.State == "recovery_waiting")
            {
                lock (DraftOwnershipStoreSync)
                {
                    var oldOwner = ReadDraftOwner(row.OwnerId);
                    if (SameDraftOwner(oldOwner, row))
                        DbHelper.Db.Execute("delete from BotDraftOwnershipRow where Id=? and ContentHash=? and Generation=? and UpdatedAtTicks=?",
                            row.OwnerId, row.ContentHash, row.Generation, row.OwnerUpdatedAtTicks);
                }
                var result = coordinator.RecoverLatestAfterVerifiedDraftCleanup(row.ShopKey, row.Seller, row.Buyer,
                    row.Generation, row.OwnerUpdatedAtTicks, row.CleanupVerifiedAtTicks);
                if (result == "generation_active" || result == "recovery_store_unavailable" || result == "recovery_dispatched")
                    PersistDraftRecovery(row, "recovery_waiting", result, 15, false, result == "recovery_dispatched");
                else
                {
                    var terminalPersisted = PersistDraftRecovery(row, result, result, 0);
                    if (!terminalPersisted)
                    {
                        BotDraftRecoveryRow latest = null;
                        try
                        {
                            lock (DraftOwnershipStoreSync) latest = ReadDraftRecovery(row.Id);
                        }
                        catch (Exception ex)
                        {
                            Log.ErrorWithMaxCount("草稿恢复终态回读失败：" + ex.GetType().Name, 10);
                        }

                        if (latest != null && latest.NextAttemptAtTicks <= 0)
                        {
                            Log.Info("草稿恢复监控终态已由并发任务持久化: buyer=" + row.Buyer
                                + ", generation=" + row.Generation + ", state=" + latest.State);
                        }
                        else
                        {
                            var retryScheduled = PersistDraftRecovery(row, "recovery_waiting",
                                "恢复结果=" + result + "；终态持久化未确认，等待重试", 15,
                                false, false, true);
                            Log.ErrorWithMaxCount("草稿恢复终态写入/回读未确认，保留恢复监控: buyer="
                                + row.Buyer + ", generation=" + row.Generation
                                + ", result=" + result + ", retryScheduled=" + retryScheduled, 20);
                        }
                    }
                    else
                    {
                        Log.Info("草稿恢复监控终态: buyer=" + row.Buyer
                            + ", generation=" + row.Generation + ", state=" + result);
                    }
                }
                return;
            }

            BotDraftOwnershipRow owner;
            lock (DraftOwnershipStoreSync) owner = ReadDraftOwner(row.OwnerId);
            if (!SameDraftOwner(owner, row))
            {
                PersistDraftRecovery(row, "owner_replaced", "旧草稿所有权已被后续任务替换或释放", 0);
                return;
            }
            var previousBuyer = await ReadCurrentBuyerForDraftCleanupAsync("恢复草稿当前会话确认").ConfigureAwait(false);
            var switchedConversation = false;
            if (!IsExpectedBuyer(row.Buyer, previousBuyer))
            {
                // Cross-buyer recovery is allowed only while the current composer is empty.
                // Never navigate away from unsent human text or an unknown composer state.
                var currentComposer = await ProbeInputboxEmptyAsync(
                    "跨买家草稿恢复前当前输入框检查", CdpQuickProbeTimeoutMs).ConfigureAwait(false);
                if (!currentComposer.Completed || !currentComposer.IsEmpty)
                {
                    PersistDraftRecovery(row, "cleanup_pending",
                        "当前会话输入框非空或状态未知，等待空闲后清理历史买家草稿", 15);
                    return;
                }
                if (!await VerifyShopIdentityBeforeSendAsync(row.ShopKey).ConfigureAwait(false))
                {
                    PersistDraftRecovery(row, "cleanup_pending", "跨买家恢复前店铺身份复核未通过", 15);
                    return;
                }
                // Identity validation awaits CDP and may take long enough for the
                // operator to type. Recheck immediately before leaving the conversation.
                var beforeOpen = await ProbeInputboxEmptyAsync(
                    "打开历史草稿前二次输入框检查", CdpQuickProbeTimeoutMs).ConfigureAwait(false);
                if (!beforeOpen.Completed || !beforeOpen.IsEmpty)
                {
                    PersistDraftRecovery(row, "cleanup_pending",
                        "保护未发送内容：打开历史草稿前输入框非空或状态未知", 15);
                    return;
                }
                // Treat a timed-out open as a possible late navigation too; always restore
                // the previously visible buyer before leaving this recovery attempt.
                switchedConversation = true;
                if (!await RunCdpActionAsync(
                    () => _qn.OpenChat(row.Buyer), "打开历史草稿所属买家", CdpActionTimeoutMs).ConfigureAwait(false))
                {
                    await RestoreBuyerConversationAsync(previousBuyer, "历史草稿打开失败后恢复原会话").ConfigureAwait(false);
                    switchedConversation = false;
                    PersistDraftRecovery(row, "cleanup_pending", "无法打开历史草稿所属买家", 15);
                    return;
                }
                var openedBuyer = await ReadCurrentBuyerForDraftCleanupAsync("历史草稿目标会话确认", 1800).ConfigureAwait(false);
                if (!IsExpectedBuyer(row.Buyer, openedBuyer))
                {
                    await RestoreBuyerConversationAsync(previousBuyer, "历史草稿目标确认失败后恢复原会话").ConfigureAwait(false);
                    switchedConversation = false;
                    PersistDraftRecovery(row, "cleanup_pending", "打开历史草稿后无法确认目标买家", 15);
                    return;
                }
                Log.Info("草稿恢复监控已在当前输入框为空时切换到历史草稿所属买家: buyer="
                    + row.Buyer + ", previousBuyer=" + previousBuyer);
            }

            try
            {
                if (!await VerifyShopIdentityBeforeSendAsync(row.ShopKey).ConfigureAwait(false))
                {
                    PersistDraftRecovery(row, "cleanup_pending", "草稿恢复店铺身份复核未通过", 15);
                    return;
                }
                if (_messageInputTextArea == null) await RefreshChatControlsAsync(true).ConfigureAwait(false);
                _ownedDraftCheckpoint = owner;
                _lastOwnedDraftShopKey = owner.ShopKey;
                _lastOwnedDraftBuyer = owner.Buyer;
                _lastOwnedDraftText = owner.Content;
                _lastOwnedDraftAt = new DateTime(owner.UpdatedAtTicks);
                LastSetPlainText = owner.Content;
                LatestSetTextTime = _lastOwnedDraftAt;
                await ClearExpectedDraftIfSafeAsync(owner.Buyer, owner.Content, "持久化草稿恢复监控").ConfigureAwait(false);
                BotDraftRecoveryRow latest;
                lock (DraftOwnershipStoreSync) latest = ReadDraftRecovery(RecoveryId(owner));
                if (latest == null || latest.State != "cleanup_verified")
                    PersistDraftRecovery(row, "cleanup_pending", "历史买家草稿尚未取得清理完成回读", 15);
            }
            finally
            {
                if (switchedConversation)
                    await RestoreBuyerConversationAsync(previousBuyer, "历史Bot草稿清理后恢复原会话").ConfigureAwait(false);
            }
        }

        private static string BuildDraftOwnershipId(string shopKey, string seller, string buyer, string inputIdentity)
        {
            return ComputeDraftContentHash((shopKey ?? string.Empty) + "|" + (seller ?? string.Empty)
                + "|" + (buyer ?? string.Empty) + "|" + (inputIdentity ?? string.Empty));
        }

        private long GetCurrentDraftGeneration(string shopKey, string buyer)
        {
            try { return BuyerSessionAgentRuntimeBridge.GetCurrentGeneration(shopKey, SellerNick, buyer); }
            catch { return 0; }
        }

        private bool PersistOwnedDraft()
        {
            var shopKey = ResolveShopKey();
            var seller = SellerNick;
            var buyer = BuyerIdentityAliasService.ResolveInternalNick(seller, _lastOwnedDraftBuyer);
            var content = (_lastOwnedDraftText ?? string.Empty).Trim();
            var inputIdentity = ResolveDraftInputIdentity();
            if (shopKey.Length == 0 || seller.Length == 0 || buyer.Length == 0
                || content.Length == 0 || inputIdentity.Length == 0) return false;
            try
            {
                EnsureDraftOwnershipStore();
                var row = new BotDraftOwnershipRow
                {
                    Id = BuildDraftOwnershipId(shopKey, seller, buyer, inputIdentity),
                    ShopKey = shopKey,
                    Seller = seller,
                    SellerRef = _qn == null || _qn.Seller == null ? string.Empty : (_qn.Seller.TargetId ?? string.Empty),
                    Buyer = buyer,
                    Generation = BuyerMessageBurstCoordinator.CurrentDispatchGeneration(shopKey, seller, buyer),
                    ContentHash = ComputeDraftContentHash(content),
                    InputIdentity = inputIdentity,
                    Content = content,
                    UpdatedAtTicks = DateTime.Now.Ticks
                };
                lock (DraftOwnershipStoreSync)
                {
                    var recovery = BuildDraftRecovery(row);
                    DbHelper.Db.SaveRecordsInTransaction(new System.Collections.Generic.List<object> { row, recovery });
                    _ownedDraftCheckpoint = row;
                    _reusableDraftCheckpoint = row;
                }
                Log.Info("Bot草稿所有权已持久化: shop=" + shopKey + ", seller=" + seller
                    + ", buyer=" + buyer + ", generation=" + row.Generation);
                return true;
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("Bot草稿所有权持久化失败，禁止发送未持久化所有权的草稿: " + ex.Message, 10);
                return false;
            }
        }

        private bool TryRestoreOwnedDraft(string buyer)
        {
            try
            {
                var shopKey = ResolveShopKey();
                var seller = SellerNick;
                var canonicalBuyer = BuyerIdentityAliasService.ResolveInternalNick(seller, buyer);
                var inputIdentity = ResolveDraftInputIdentity();
                if (shopKey.Length == 0 || seller.Length == 0 || canonicalBuyer.Length == 0
                    || inputIdentity.Length == 0) return false;
                EnsureDraftOwnershipStore();
                var id = BuildDraftOwnershipId(shopKey, seller, canonicalBuyer, inputIdentity);
                BotDraftOwnershipRow row;
                BotDraftRecoveryRow recovery;
                lock (DraftOwnershipStoreSync)
                {
                    var rows = DbHelper.Db.Select(typeof(BotDraftOwnershipRow),
                        "where Id = ? and ShopKey = ? and Seller = ? and Buyer = ? limit 1",
                        id, shopKey, seller, canonicalBuyer) as System.Collections.Generic.List<object>;
                    row = rows == null ? null : rows.OfType<BotDraftOwnershipRow>().FirstOrDefault();
                    recovery = row == null ? null : ReadDraftRecovery(RecoveryId(row));
                }
                if (row == null || string.IsNullOrWhiteSpace(row.Content)
                    || !string.Equals(row.InputIdentity, inputIdentity, StringComparison.Ordinal)
                    || !string.Equals(row.ContentHash, ComputeDraftContentHash(row.Content), StringComparison.Ordinal)
                    || DateTime.Now.Ticks - row.UpdatedAtTicks > OwnedDraftRetention.Ticks
                    || !SameDraftOwner(row, recovery)
                    || recovery.NextAttemptAtTicks <= 0
                    || (recovery.State != "draft_written" && recovery.State != "cleanup_pending"
                        && recovery.State != "cleanup_failed"))
                    return false;
                bool physicalEvidence;
                if (!SendDeliveryWatchdog.TryGetPhysicalEvidenceSince(
                    shopKey, seller, canonicalBuyer, row.UpdatedAtTicks, out physicalEvidence)
                    || physicalEvidence)
                {
                    Log.Info("草稿所有权恢复发现已有物理发送证据或无法读取证据，拒绝重新认领: buyer=" + canonicalBuyer);
                    return false;
                }
                var sellerRef = _qn == null || _qn.Seller == null ? string.Empty : (_qn.Seller.TargetId ?? string.Empty);
                if (!string.Equals(row.SellerRef ?? string.Empty, sellerRef, StringComparison.Ordinal)) return false;
                _ownedDraftCheckpoint = row;
                _lastOwnedDraftShopKey = row.ShopKey;
                _lastOwnedDraftBuyer = row.Buyer;
                _lastOwnedDraftText = row.Content;
                _lastOwnedDraftAt = new DateTime(row.UpdatedAtTicks);
                LastSetPlainText = row.Content;
                LatestSetTextTime = _lastOwnedDraftAt;
                Log.Info("已从持久化记录恢复Bot草稿所有权: shop=" + shopKey + ", buyer=" + canonicalBuyer
                    + ", generation=" + row.Generation);
                return true;
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("恢复Bot草稿所有权失败: " + ex.Message, 10);
                return false;
            }
        }

        private void DeletePersistedOwnedDraft()
        {
            try
            {
                var shopKey = ResolveShopKey();
                var seller = SellerNick;
                var buyer = BuyerIdentityAliasService.ResolveInternalNick(seller, _lastOwnedDraftBuyer);
                var inputIdentity = ResolveDraftInputIdentity();
                if (shopKey.Length == 0 || seller.Length == 0 || buyer.Length == 0 || inputIdentity.Length == 0) return;
                EnsureDraftOwnershipStore();
                var id = BuildDraftOwnershipId(shopKey, seller, buyer, inputIdentity);
                lock (DraftOwnershipStoreSync)
                    if (_ownedDraftCheckpoint != null)
                        DbHelper.Db.Execute("delete from BotDraftOwnershipRow where Id = ? and ContentHash = ? and Generation=? and UpdatedAtTicks=?",
                            _ownedDraftCheckpoint.Id, _ownedDraftCheckpoint.ContentHash,
                            _ownedDraftCheckpoint.Generation, _ownedDraftCheckpoint.UpdatedAtTicks);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("注销Bot草稿持久化所有权失败: " + ex.Message, 10);
            }
        }

        private bool HasOwnedRecentDraft(string text)
        {
            text = (text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(_lastOwnedDraftText)) TryRestoreOwnedDraft(_qn == null || _qn.Buyer == null ? _lastOwnedDraftBuyer : _qn.Buyer.Nick);
            var currentShopKey = ResolveShopKey();
            return currentShopKey.Length > 0
                && string.Equals(_lastOwnedDraftShopKey, currentShopKey, StringComparison.Ordinal)
                && text.Length > 0
                && string.Equals((LastSetPlainText ?? string.Empty).Trim(), text, StringComparison.Ordinal)
                && LatestSetTextTime != DateTime.MinValue
                && (DateTime.Now - LatestSetTextTime).TotalSeconds <= 20;
        }

        private bool CanReuseOwnedDraft(string buyer, string text)
        {
            if (!HasOwnedRecentDraft(text) || !IsOwnedDraftForBuyer(buyer, text)) return false;
            var owner = _ownedDraftCheckpoint;
            var generation = BuyerMessageBurstCoordinator.CurrentDispatchGeneration(ResolveShopKey(), SellerNick, buyer);
            // Without an authoritative generation, never adopt a nonempty composer.
            return generation > 0 && owner != null && ReferenceEquals(owner, _reusableDraftCheckpoint)
                && owner.Generation == generation;
        }

        private bool RememberOwnedDraft(string buyer, string text)
        {
            buyer = BuyerIdentityAliasService.ResolveInternalNick(SellerNick, buyer);
            text = (text ?? string.Empty).Trim();
            _lastOwnedDraftShopKey = ResolveShopKey();
            _lastOwnedDraftBuyer = buyer ?? string.Empty;
            _lastOwnedDraftText = text;
            _lastOwnedDraftAt = text.Length == 0 ? DateTime.MinValue : DateTime.Now;
            LastSetPlainText = text;
            LatestSetTextTime = _lastOwnedDraftAt;
            if (text.Length > 0 && !PersistOwnedDraft())
            {
                SetSendCancellation("草稿所有权检查点", "Bot草稿所有权无法持久化，已阻止发送以避免重启后留下无法识别的输入");
                return false;
            }
            return true;
        }

        private void ForgetOwnedDraft()
        {
            DeletePersistedOwnedDraft();
            _ownedDraftCheckpoint = null;
            _reusableDraftCheckpoint = null;
            _lastOwnedDraftShopKey = string.Empty;
            _lastOwnedDraftBuyer = string.Empty;
            _lastOwnedDraftText = string.Empty;
            _lastOwnedDraftAt = DateTime.MinValue;
            LastSetPlainText = string.Empty;
            LatestSetTextTime = DateTime.MinValue;
        }

        private bool IsOwnedDraftForBuyer(string buyer, string currentText)
        {
            buyer = BuyerIdentityAliasService.ResolveInternalNick(SellerNick, buyer);
            var currentShopKey = ResolveShopKey();
            if (string.IsNullOrWhiteSpace(_lastOwnedDraftText)) TryRestoreOwnedDraft(buyer);
            var ownedBuyer = BuyerIdentityAliasService.ResolveInternalNick(SellerNick, _lastOwnedDraftBuyer);
            var ownedText = (_lastOwnedDraftText ?? string.Empty).Trim();
            if (currentShopKey.Length == 0
                || !string.Equals(_lastOwnedDraftShopKey, currentShopKey, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(buyer)
                || string.IsNullOrWhiteSpace(ownedBuyer)
                || ownedText.Length == 0
                || _lastOwnedDraftAt == DateTime.MinValue
                || DateTime.Now - _lastOwnedDraftAt > OwnedDraftRetention)
            {
                return false;
            }
            if (!BuyerIdentityAliasService.AreEquivalent(SellerNick, ownedBuyer, buyer)) return false;
            var owner = _ownedDraftCheckpoint;
            if (owner == null || !string.Equals(owner.InputIdentity, ResolveDraftInputIdentity(), StringComparison.Ordinal)
                || !string.Equals(owner.ContentHash, ComputeDraftContentHash(ownedText), StringComparison.Ordinal)
                || !string.Equals(owner.SellerRef, _qn.Seller == null ? string.Empty : (_qn.Seller.TargetId ?? string.Empty), StringComparison.Ordinal))
                return false;
            try
            {
                BotDraftOwnershipRow persisted;
                BotDraftRecoveryRow recovery;
                lock (DraftOwnershipStoreSync)
                {
                    persisted = ReadDraftOwner(owner.Id);
                    if (persisted == null || RecoveryId(persisted) != RecoveryId(owner)) return false;
                    recovery = ReadDraftRecovery(RecoveryId(persisted));
                    if (!SameDraftOwner(persisted, recovery)
                        || recovery.NextAttemptAtTicks <= 0
                        || (recovery.State != "draft_written" && recovery.State != "cleanup_pending"
                            && recovery.State != "cleanup_failed"))
                        return false;
                }
                bool physicalEvidence;
                if (!SendDeliveryWatchdog.TryGetPhysicalEvidenceSince(
                    persisted.ShopKey, persisted.Seller, persisted.Buyer,
                    persisted.UpdatedAtTicks, out physicalEvidence) || physicalEvidence)
                    return false;
            }
            catch { return false; }
            return EditorMatchesExpectedText(currentText, ownedText);
        }

        internal bool IsKnownBotOwnedDraftText(string currentText)
        {
            var expected = (LastSetPlainText ?? string.Empty).Trim();
            var currentShopKey = ResolveShopKey();
            return expected.Length > 0
                && currentShopKey.Length > 0
                && string.Equals(_lastOwnedDraftShopKey, currentShopKey, StringComparison.Ordinal)
                && _lastOwnedDraftAt != DateTime.MinValue
                && DateTime.Now - _lastOwnedDraftAt <= OwnedDraftRetention
                && !string.IsNullOrWhiteSpace(LastSendFailureReason)
                && !LastSendWasCancelled
                && EditorMatchesExpectedText(currentText, expected);
        }

        internal async Task<bool> IsKnownBotOwnedDraftAsync()
        {
            if (string.IsNullOrWhiteSpace(LastSetPlainText)) return false;
            if (_messageInputTextArea == null)
            {
                await RefreshChatControlsAsync(false).ConfigureAwait(false);
            }
            string current = string.Empty;
            var owned = await RunUiActionAsync(
                () => TryGetEditorText(out current) && IsKnownBotOwnedDraftText(current),
                "已知Bot草稿读取", UiActionTimeoutMs).ConfigureAwait(false);
            if (!owned) return false;
            string buyer;
            try { buyer = await ReadCurrentBuyerNickAsync().ConfigureAwait(false); }
            catch { return false; }
            // A stale Bot draft belongs to exactly one buyer and one input box. Never let
            // text left by buyer A be treated as Bot-owned while buyer B is selected.
            return !string.IsNullOrWhiteSpace(buyer) && IsOwnedDraftForBuyer(buyer, current);
        }

        private async Task<CdpInputboxProbe> ProbeInputboxEmptyAsync(string stage, int timeoutMs)
        {
            var result = new CdpInputboxProbe();
            if (_qn == null || _qn.CDP == null) return result;

            Task<bool> probeTask;
            try
            {
                probeTask = _qn.IsInputboxEmpty();
            }
            catch (Exception ex)
            {
                Log.Info("CDP检查输入框启动失败: stage=" + stage + ", " + ex.Message);
                return result;
            }

            var winner = await Task.WhenAny(probeTask, Task.Delay(Math.Max(250, timeoutMs))).ConfigureAwait(false);
            if (winner != probeTask)
            {
                Log.Info("CDP检查输入框超时，已放弃等待且不会阻塞UI线程: stage=" + stage
                    + ", timeoutMs=" + timeoutMs + ", seller=" + SellerNick);
                return result;
            }

            try
            {
                result.IsEmpty = await probeTask.ConfigureAwait(false);
                result.Completed = true;
            }
            catch (Exception ex)
            {
                Log.Info("CDP检查输入框失败: stage=" + stage + ", " + ex.Message);
            }
            return result;
        }

        private async Task<bool> RunCdpActionAsync(Action action, string stage, int timeoutMs)
        {
            if (action == null) return false;
            Task worker;
            try
            {
                worker = Task.Run(action);
            }
            catch (Exception ex)
            {
                SetSendFailure(stage, ex.Message);
                return false;
            }

            var winner = await Task.WhenAny(worker, Task.Delay(Math.Max(500, timeoutMs))).ConfigureAwait(false);
            if (winner != worker)
            {
                SetSendFailure(stage, "千牛CDP调用超时，已停止等待以保护Bot界面");
                Log.Info(stage + "超时，后台调用后续由CDP自身超时/重连机制回收。seller=" + SellerNick);
                return false;
            }

            try
            {
                await worker.ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                SetSendFailure(stage, ex.Message);
                Log.Exception(ex);
                return false;
            }
        }

        private string ResolvePhysicalSendShopKey()
        {
            var scope = ShopSettingsScope.Current;
            if (scope != null && !string.IsNullOrWhiteSpace(scope.ShopKey))
                return scope.ShopKey.Trim();
            var client = _qn == null ? null : _qn.CDP;
            return client == null ? string.Empty : (client.ShopKey ?? string.Empty).Trim();
        }

        private static bool IsPhysicalSendUiAction(string stage)
        {
            stage = stage ?? string.Empty;
            return stage.IndexOf("发送按钮HWND安全消息", StringComparison.Ordinal) >= 0
                || stage.IndexOf("发送按钮左侧UIA安全调用", StringComparison.Ordinal) >= 0
                || stage.IndexOf("发送主按钮坐标点击", StringComparison.Ordinal) >= 0
                || stage.IndexOf("图片发送主按钮坐标点击", StringComparison.Ordinal) >= 0;
        }

        private static void ReleasePhysicalSendAction(string shopKey, Task<bool> worker)
        {
            if (string.IsNullOrWhiteSpace(shopKey) || worker == null) return;
            lock (ActivePhysicalSendActionsSync)
            {
                Task<bool> current;
                if (ActivePhysicalSendActions.TryGetValue(shopKey, out current)
                    && ReferenceEquals(current, worker))
                {
                    Task<bool> ignored;
                    ActivePhysicalSendActions.TryRemove(shopKey, out ignored);
                    Log.Info("本店物理发送动作租约已释放: shopRef="
                        + MyWebSocketServer.DiagnosticRef("shop", shopKey));
                }
            }
        }

        private async Task<bool> RunUiActionAsync(Func<bool> action, string stage, int timeoutMs)
        {
            if (action == null) return false;
            var physicalSendAction = IsPhysicalSendUiAction(stage);
            var shopKey = ResolvePhysicalSendShopKey();
            UiWorkerExecution execution;
            try
            {
                lock (_uiMutationLock)
                {
                    if (_cdpComposerWriteInProgress)
                    {
                        SetSendDeferred(stage, "CDP草稿写入尚未结束，禁止并发UIA操作");
                        return false;
                    }
                    if (_activeUiMutationTask != null && !_activeUiMutationTask.IsCompleted)
                    {
                        SetSendDeferred(stage, "上一条UIA读写操作仍在后台退出，禁止并发执行；" + DescribeActiveUiMutationLeaseLocked());
                        return false;
                    }
                    if (HasActivePhysicalSendAction(shopKey))
                    {
                        if (physicalSendAction)
                            SetSendIndeterminate(stage, "本店上一条物理发送动作仍在后台执行，禁止并发点击");
                        else
                            SetSendDeferred(stage, "本店物理发送动作仍在后台执行，暂停新的UIA读取");
                        return false;
                    }

                    if (physicalSendAction && string.IsNullOrWhiteSpace(shopKey))
                    {
                        SetSendIndeterminate(stage, "缺少精确ShopKey，拒绝启动物理发送按钮动作");
                        return false;
                    }

                    if (physicalSendAction)
                    {
                        lock (ActivePhysicalSendActionsSync)
                        {
                            Task<bool> active;
                            if (ActivePhysicalSendActions.TryGetValue(shopKey, out active) && !active.IsCompleted)
                            {
                                SetSendIndeterminate(stage,
                                    "本店上一次物理发送按钮动作仍在后台执行，禁止并发点击或重试");
                                Log.ErrorWithMaxCount("本店物理发送动作租约仍被占用，已阻止第二次物理点击: shopRef="
                                    + MyWebSocketServer.DiagnosticRef("shop", shopKey)
                                    + ", stage=" + (stage ?? string.Empty), 20);
                                return false;
                            }
                            Task<bool> ignored;
                            ActivePhysicalSendActions.TryRemove(shopKey, out ignored);
                            execution = StartUiWorker(action);
                            ActivePhysicalSendActions[shopKey] = execution.Task;
                        }
                    }
                    else
                    {
                        execution = StartUiWorker(action);
                        RegisterUiMutationLease(execution, stage);
                    }
                }
            }
            catch (Exception ex)
            {
                if (physicalSendAction)
                    SetSendIndeterminate(stage, "物理发送按钮动作启动异常，结果无法确定：" + ex.Message);
                else
                    SetSendFailure(stage, ex.Message);
                return false;
            }

            var safeTimeout = Math.Max(250, timeoutMs);
            if (await Task.WhenAny(execution.Task, Task.Delay(safeTimeout)).ConfigureAwait(false) != execution.Task)
            {
                var cancellationHr = RequestUiWorkerCancellation(execution, stage);
                var recovered = await Task.WhenAny(
                    execution.Task, Task.Delay(UiWorkerCancelWaitMs)).ConfigureAwait(false) == execution.Task;
                if (physicalSendAction)
                {
                    SetSendIndeterminate(stage,
                        "物理发送按钮动作超时；已请求CoCancelCall，物理提交结果仍按不确定处理并禁止重试");
                    Log.ErrorWithMaxCount("物理发送动作超时恢复: shopRef="
                        + MyWebSocketServer.DiagnosticRef("shop", shopKey)
                        + ", recovered=" + recovered + ", coCancelHr=0x" + cancellationHr.ToString("X8"), 20);
                    if (recovered) ReleasePhysicalSendAction(shopKey, execution.Task);
                    else execution.Task.ContinueWith(
                        completed => ReleasePhysicalSendAction(shopKey, execution.Task),
                        TaskScheduler.Default);
                }
                else
                {
                    SetSendDeferred(stage,
                        "UIA只读操作超过" + safeTimeout + "ms；已请求CoCancelCall并等待退出"
                        + (recovered ? "，旧操作已回收" : "，旧操作继续隔离，禁止并发UIA调用")
                        + ", coCancelHr=0x" + cancellationHr.ToString("X8"));
                    if (recovered) ReleaseUiMutationLease(execution.Task, stage, true);
                    else execution.Task.ContinueWith(completed =>
                    {
                        var ignored = completed.Exception;
                        ReleaseUiMutationLease(execution.Task, stage, true);
                    }, TaskScheduler.Default);
                }
                return false;
            }

            try { return await execution.Task.ConfigureAwait(false); }
            catch (Exception ex)
            {
                if (physicalSendAction)
                    SetSendIndeterminate(stage, "物理发送按钮动作执行异常，结果无法确定：" + ex.Message);
                else
                    SetSendFailure(stage, ex.Message);
                Log.Info(stage + "失败: " + ex.Message);
                return false;
            }
            finally
            {
                if (physicalSendAction) ReleasePhysicalSendAction(shopKey, execution.Task);
                else ReleaseUiMutationLease(execution.Task, stage, false);
            }
        }

        private UiWorkerExecution StartUiWorker(Func<bool> action)
        {
            var execution = new UiWorkerExecution();
            execution.Task = Task.Run(() =>
            {
                var threadId = unchecked((int)GetCurrentThreadId());
                Volatile.Write(ref execution.ThreadId, threadId);
                var enableResult = CoEnableCallCancellation(IntPtr.Zero);
                Volatile.Write(ref execution.CoEnableResult, enableResult);
                try { return action(); }
                finally
                {
                    if (enableResult >= 0)
                    {
                        try { CoDisableCallCancellation(IntPtr.Zero); }
                        catch (Exception ex) { Log.Info("关闭UIA COM调用取消支持失败: " + ex.GetType().Name); }
                    }
                }
            });
            return execution;
        }

        private int RequestUiWorkerCancellation(UiWorkerExecution execution, string stage)
        {
            var threadId = execution == null ? 0 : Volatile.Read(ref execution.ThreadId);
            if (threadId <= 0) return unchecked((int)0x80004005);
            try
            {
                var hr = CoCancelCall(unchecked((uint)threadId), UiWorkerCancelGraceMs);
                Log.Info(stage + "已请求取消阻塞COM调用: threadId=" + threadId
                    + ", coEnableHr=0x" + Volatile.Read(ref execution.CoEnableResult).ToString("X8")
                    + ", coCancelHr=0x" + hr.ToString("X8"));
                return hr;
            }
            catch (Exception ex)
            {
                Log.Info(stage + "请求取消COM调用失败: " + ex.GetType().Name);
                return ex.HResult;
            }
        }

        private void RegisterUiMutationLease(UiWorkerExecution execution, string stage)
        {
            _activeUiMutationTask = execution == null ? null : execution.Task;
            _activeUiMutationExecution = execution;
            _activeUiMutationStage = (stage ?? string.Empty).Trim();
            _activeUiMutationStartedUtc = DateTime.UtcNow;
        }

        // Must be called while _uiMutationLock is held.
        private string DescribeActiveUiMutationLeaseLocked()
        {
            var ageMs = _activeUiMutationStartedUtc == DateTime.MinValue
                ? 0
                : Math.Max(0, (long)(DateTime.UtcNow - _activeUiMutationStartedUtc).TotalMilliseconds);
            var threadId = _activeUiMutationExecution == null
                ? 0
                : Volatile.Read(ref _activeUiMutationExecution.ThreadId);
            return "activeStage=" + (string.IsNullOrWhiteSpace(_activeUiMutationStage) ? "none" : _activeUiMutationStage)
                + ", activeMs=" + ageMs
                + ", threadId=" + threadId
                + ", cdpComposerWriteInProgress=" + _cdpComposerWriteInProgress;
        }

        internal async Task<bool> WaitForUiMutationIdleAsync(CancellationToken cancellationToken, TimeSpan timeout)
        {
            var safeTimeout = timeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : timeout;
            var deadline = DateTime.UtcNow.Add(safeTimeout);
            var nextLogAt = DateTime.UtcNow.AddSeconds(30);
            var lastSnapshot = string.Empty;

            while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
            {
                bool idle;
                lock (_uiMutationLock)
                {
                    idle = _activeUiMutationTask == null && !_cdpComposerWriteInProgress;
                    lastSnapshot = DescribeActiveUiMutationLeaseLocked();
                }

                if (idle)
                {
                    try { await Task.Delay(150, cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return false; }

                    lock (_uiMutationLock)
                    {
                        if (_activeUiMutationTask == null && !_cdpComposerWriteInProgress)
                        {
                            Log.Info("UIA操作租约与CDP草稿写入均已空闲，允许可靠发送重新进入并复核Generation: seller="
                                + SellerNick + ", waitedMs=" + (long)(safeTimeout.TotalMilliseconds
                                    - Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds)));
                            return true;
                        }
                        lastSnapshot = DescribeActiveUiMutationLeaseLocked();
                    }
                }

                if (DateTime.UtcNow >= nextLogAt)
                {
                    Log.Info("可靠发送正在等待UIA操作租约释放；发送锁已释放，不阻塞其他买家: seller="
                        + SellerNick + ", " + lastSnapshot);
                    nextLogAt = DateTime.UtcNow.AddSeconds(30);
                }

                try { await Task.Delay(100, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                Log.Info("等待UIA操作租约释放期间Generation已取消: seller=" + SellerNick);
                return false;
            }

            lock (_uiMutationLock) lastSnapshot = DescribeActiveUiMutationLeaseLocked();
            Log.ErrorWithMaxCount("等待UIA操作租约释放超时: seller=" + SellerNick
                + ", timeoutMs=" + (long)safeTimeout.TotalMilliseconds + ", " + lastSnapshot, 20);
            return false;
        }

        private void ReleaseUiMutationLease(Task<bool> worker, string stage, bool invalidateControls)
        {
            var released = false;
            long elapsedMs = 0;
            lock (_uiMutationLock)
            {
                // A timed-out worker may finish after a newer worker has acquired the lease.
                // Its continuation must never clear or invalidate the newer worker's controls.
                if (ReferenceEquals(_activeUiMutationTask, worker))
                {
                    elapsedMs = _activeUiMutationStartedUtc == DateTime.MinValue
                        ? 0
                        : Math.Max(0, (long)(DateTime.UtcNow - _activeUiMutationStartedUtc).TotalMilliseconds);
                    _activeUiMutationTask = null;
                    _activeUiMutationExecution = null;
                    _activeUiMutationStage = string.Empty;
                    _activeUiMutationStartedUtc = DateTime.MinValue;
                    if (invalidateControls) InvalidateChatControls();
                    released = true;
                }
            }

            if (released)
                Log.Info(stage + "UIA操作租约已释放: seller=" + SellerNick
                    + ", elapsedMs=" + elapsedMs + ", invalidatedControls=" + invalidateControls);
            else
                Log.Info(stage + "UIA旧操作已结束，但租约已转交给新操作；未清理新租约: seller=" + SellerNick);
        }

        private bool HasActivePhysicalSendAction(string shopKey)
        {
            if (string.IsNullOrWhiteSpace(shopKey)) return false;
            lock (ActivePhysicalSendActionsSync)
            {
                Task<bool> active;
                return ActivePhysicalSendActions.TryGetValue(shopKey, out active)
                    && active != null && !active.IsCompleted;
            }
        }

        private bool CanStartComposerMutation(string stage)
        {
            lock (_uiMutationLock)
            {
                if (_cdpComposerWriteInProgress)
                {
                    SetSendDeferred(stage, "CDP草稿写入尚未结束，禁止并发修改千牛输入框");
                    return false;
                }
                if (_activeUiMutationTask != null && !_activeUiMutationTask.IsCompleted)
                {
                    SetSendDeferred(stage, "上一条UIA读写操作仍在退出，禁止并发修改千牛输入框；" + DescribeActiveUiMutationLeaseLocked());
                    return false;
                }
            }
            if (HasActivePhysicalSendAction(ResolvePhysicalSendShopKey()))
            {
                SetSendDeferred(stage, "本店上一条物理发送动作尚未退出，禁止覆盖/清理输入框");
                return false;
            }
            return true;
        }

        private async Task<bool> RunUiMutationAsync(Func<bool> action, string stage, bool updateSendFailure = true,
            CancellationToken cancellationToken = default(CancellationToken), int timeoutMs = UiMutationTimeoutMs)
        {
            if (action == null || cancellationToken.IsCancellationRequested) return false;
            UiWorkerExecution execution;
            lock (_uiMutationLock)
            {
                if (_cdpComposerWriteInProgress)
                {
                    if (updateSendFailure) SetSendDeferred(stage, "CDP草稿写入尚未结束，禁止清理输入框");
                    return false;
                }
                if (_activeUiMutationTask != null && !_activeUiMutationTask.IsCompleted)
                {
                    if (updateSendFailure) SetSendDeferred(stage,
                        "上一条UIA草稿修改仍在安全退出，已停止本轮发送重试；" + DescribeActiveUiMutationLeaseLocked());
                    Log.Info(stage + "已快速失败：上一条UIA操作租约仍在后台退出，禁止并发启动。seller="
                        + SellerNick + ", " + DescribeActiveUiMutationLeaseLocked());
                    return false;
                }
                if (HasActivePhysicalSendAction(ResolvePhysicalSendShopKey()))
                {
                    if (updateSendFailure) SetSendDeferred(stage,
                        "本店物理发送动作仍在后台执行，禁止清理或覆盖输入框");
                    return false;
                }
                try
                {
                    execution = StartUiWorker(action);
                    RegisterUiMutationLease(execution, stage);
                }
                catch (Exception ex)
                {
                    if (updateSendFailure) SetSendFailure(stage, ex.Message);
                    return false;
                }
            }

            var safeTimeout = Math.Max(250, timeoutMs);
            var timeout = Task.Delay(safeTimeout, cancellationToken);
            if (await Task.WhenAny(execution.Task, timeout).ConfigureAwait(false) != execution.Task)
            {
                var cancellationHr = RequestUiWorkerCancellation(execution, stage);
                var recovered = await Task.WhenAny(
                    execution.Task, Task.Delay(UiWorkerCancelWaitMs)).ConfigureAwait(false) == execution.Task;
                if (recovered)
                {
                    try { await execution.Task.ConfigureAwait(false); }
                    catch (Exception ex) { Log.Info(stage + "取消后退出异常: " + ex.GetType().Name); }
                    ReleaseUiMutationLease(execution.Task, stage, true);
                }
                else
                {
                    execution.Task.ContinueWith(completed =>
                    {
                        var ignored = completed.Exception;
                        ReleaseUiMutationLease(execution.Task, stage, true);
                    }, TaskScheduler.Default);
                }

                if (updateSendFailure)
                {
                    if (cancellationToken.IsCancellationRequested)
                        SetSendCancellation(stage,
                            "Generation/发送取消已传递到UIA租约；已请求CoCancelCall，未退出旧任务继续隔离");
                    else
                        SetSendDeferred(stage, "UIA操作超过" + safeTimeout + "ms；已请求CoCancelCall并等待退出"
                            + (recovered ? "，旧任务已回收" : "，旧任务仍隔离且禁止并发输入框操作")
                            + ", coCancelHr=0x" + cancellationHr.ToString("X8"));
                }
                Log.ErrorWithMaxCount(stage + "UIA操作超时恢复: timeoutMs=" + safeTimeout
                    + ", recovered=" + recovered + ", threadId=" + Volatile.Read(ref execution.ThreadId)
                    + ", seller=" + SellerNick, 20);
                return false;
            }

            try { return await execution.Task.ConfigureAwait(false); }
            catch (Exception ex)
            {
                if (updateSendFailure) SetSendFailure(stage, ex.Message);
                Log.Info(stage + "失败: " + ex.Message);
                return false;
            }
            finally { ReleaseUiMutationLease(execution.Task, stage, false); }
        }

        private async Task<bool> HasExpectedDraftFastAsync(string text, int probeTimeoutMs)
        {
            text = (text ?? string.Empty).Trim();
            if (text.Length == 0) return false;
            // Neither a nonempty composer nor an owner checkpoint proves the exact text.
            // A timed-out read must fail closed, including on physical-send fallback.
            return await RunUiActionAsync(() => HasExpectedDraft(text), "UIA草稿完整确认",
                Math.Min(UiActionTimeoutMs, Math.Max(250, probeTimeoutMs))).ConfigureAwait(false);
        }

        private async Task<bool> WaitForTextSendConfirmedAsync(string buyer, string text, DateTime sendStart, string method, int timeoutMs)
        {
            var end = DateTime.Now.AddMilliseconds(timeoutMs);
            var cdpAvailable = true;
            var draftClearedObserved = false;
            while (DateTime.Now < end)
            {
                try
                {
                    if (_qn != null && _qn.HasRecentBotEcho(buyer, text, sendStart))
                    {
                        BotConnectionDiagnostics.RecordSendAttempt(true, method + "，卖家消息已回显");
                        Log.Info(method + "发送确认成功：已收到卖家消息回显。buyer=" + buyer);
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    Log.Info("检查卖家消息回显失败: " + ex.Message);
                }

                if (cdpAvailable)
                {
                    var remaining = Math.Max(250, (int)(end - DateTime.Now).TotalMilliseconds);
                    var probe = await ProbeInputboxEmptyAsync(method + "发送确认", Math.Min(1000, remaining)).ConfigureAwait(false);
                    if (probe.Completed)
                    {
                        if (probe.IsEmpty && !draftClearedObserved)
                        {
                            draftClearedObserved = true;
                            var extendedEnd = DateTime.Now.AddMilliseconds(4500);
                            if (extendedEnd > end) end = extendedEnd;
                            Log.Info(method + "发送动作已触发：输入框已清空，继续等待同买家同文本卖家回显。buyer=" + buyer);
                        }
                    }
                    else
                    {
                        cdpAvailable = false;
                    }
                }

                await Task.Delay(150).ConfigureAwait(false);
            }

            SetSendFailure(
                "发送确认",
                method + "后未检测到卖家消息回显；draftClearedObserved=" + draftClearedObserved
                    + "；cdpAvailable=" + cdpAvailable);
            Log.Info(method + "发送未获真实回显确认，buyer=" + buyer
                + ", draftClearedObserved=" + draftClearedObserved);
            return false;
        }

        private bool TryClickCachedSendButtonNow(Func<bool> preSendGuard = null,
            Func<string, bool> captureAttempt = null, CancellationToken cancellationToken = default(CancellationToken),
            Func<SendDeliveryWatchdog.CapturedPhysicalSend> getPhysicalAttempt = null)
        {
            _lastSendButtonCoordinateClickRejected = false;
            if (_sendMessageButton == null && _sendMessageButtonRect.IsEmpty) return false;
            try
            {
                if (!EnsureSellerDeskBinding(false))
                {
                    Log.Info("发送主按钮点击失败：当前卖家千牛窗口尚未取得可验证绑定。seller=" + SellerNick);
                    return false;
                }
                var sellerDesk = ResolveSellerDesk();
                if (sellerDesk == null)
                {
                    Log.Info("发送主按钮点击失败：当前卖家千牛窗口未绑定。seller=" + SellerNick);
                    return false;
                }

                sellerDesk.BringTop();
                Thread.Sleep(120);

                var rect = _sendMessageButtonRect;
                if ((rect.Width <= 0 || rect.Height <= 0) && _sendMessageButton != null)
                {
                    rect = _sendMessageButton.BoundingRectangle;
                }
                if (rect.Width <= 0 || rect.Height <= 0) return false;

                var arrowGuard = Math.Max(18, Math.Min(30, rect.Width / 3));
                var mainWidth = rect.Width - arrowGuard;
                if (mainWidth < 16)
                {
                    Log.Info("发送按钮区域过窄，已阻止可能误点下拉箭头: rect="
                        + rect.Left + "," + rect.Top + "," + rect.Width + "x" + rect.Height);
                    return false;
                }
                var x = rect.Left + Math.Max(8, Math.Min(mainWidth / 2, mainWidth - 8));
                var y = rect.Top + rect.Height / 2;
                Log.Info("发送主按钮左侧区域坐标点击: seller=" + SellerNick
                    + ", rect=" + rect.Left + "," + rect.Top + "," + rect.Width + "x" + rect.Height
                    + ", click=" + x + "," + y + ", arrowGuard=" + arrowGuard);
                return DispatchPhysicalSend(preSendGuard, "UIA坐标发送",
                    () => FlaUI.Core.Input.Mouse.Click(new System.Drawing.Point { X = x, Y = y }),
                    captureAttempt, cancellationToken, getPhysicalAttempt);
            }
            catch (Exception ex)
            {
                _lastSendButtonCoordinateClickRejected = true;
                Log.Info("发送主按钮坐标点击异常: " + ex.Message
                    + ", type=" + ex.GetType().FullName
                    + ", hresult=0x" + ex.HResult.ToString("X8"));
                return false;
            }
        }

        private bool TryInvokeCachedSendButtonNow(
            Func<bool> preSendGuard, Func<string, bool> captureAttempt, CancellationToken cancellationToken,
            Func<SendDeliveryWatchdog.CapturedPhysicalSend> getPhysicalAttempt)
        {
            if (ShouldStopUiSendFallback() || _sendMessageButton == null || uia3Automation == null) return false;
            try
            {
                var splitRect = _sendMessageButtonRect;
                if ((splitRect.Width <= 0 || splitRect.Height <= 0) && _sendMessageButton != null)
                {
                    splitRect = _sendMessageButton.BoundingRectangle;
                }
                if (splitRect.Width <= 0 || splitRect.Height <= 0) return false;

                var arrowGuard = Math.Max(18, Math.Min(30, splitRect.Width / 3));
                var mainWidth = splitRect.Width - arrowGuard;
                if (mainWidth < 16) return false;
                var x = splitRect.Left + Math.Max(8, Math.Min(mainWidth / 2, mainWidth - 8));
                var y = splitRect.Top + splitRect.Height / 2;

                AutomationElement candidate = null;
                try
                {
                    candidate = uia3Automation.FromPoint(new System.Drawing.Point(x, y));
                }
                catch (Exception ex)
                {
                    Log.Info("发送主按钮左侧UIA命中测试失败: " + ex.Message);
                }

                for (var depth = 0; candidate != null && depth < 7; depth++)
                {
                    if (TryInvokeSafeMainSendCandidate(candidate, splitRect, x, y, arrowGuard, preSendGuard, captureAttempt, cancellationToken, getPhysicalAttempt))
                    {
                        return true;
                    }
                    if (ShouldStopUiSendFallback()) return false;
                    try { candidate = candidate.Parent; }
                    catch { candidate = null; }
                }

                if (ShouldStopUiSendFallback()) return false;
                try
                {
                    foreach (var child in _sendMessageButton.FindAllDescendants())
                    {
                        if (TryInvokeSafeMainSendCandidate(child, splitRect, x, y, arrowGuard, preSendGuard, captureAttempt, cancellationToken, getPhysicalAttempt))
                        {
                            return true;
                        }
                        if (ShouldStopUiSendFallback()) return false;
                    }
                }
                catch (Exception ex)
                {
                    Log.Info("发送主按钮左侧UIA子控件扫描失败: " + ex.Message);
                }

                Log.Info("未找到可证明属于左侧主发送区域的UIA子控件，禁止Invoke整块分裂按钮: seller="
                    + SellerNick + ", rect=" + splitRect.Left + "," + splitRect.Top + ","
                    + splitRect.Width + "x" + splitRect.Height + ", safePoint=" + x + "," + y);
                return false;
            }
            catch (Exception ex)
            {
                Log.Info("发送按钮左侧UIA安全调用失败: " + ex.Message
                    + ", type=" + ex.GetType().FullName
                    + ", hresult=0x" + ex.HResult.ToString("X8"));
                return false;
            }
        }

        private bool ShouldStopUiSendFallback()
        {
            // Deferred means this attempt has been stopped, not that another candidate
            // may try again if the composer lease clears during the same traversal.
            return LastSendWasCancelled || LastSendWasIndeterminate || LastSendWasDeferred;
        }

        private bool TryInvokeSafeMainSendCandidate(
            AutomationElement candidate,
            System.Drawing.Rectangle splitRect,
            int safeX,
            int safeY,
            int arrowGuard, Func<bool> preSendGuard, Func<string, bool> captureAttempt, CancellationToken cancellationToken,
            Func<SendDeliveryWatchdog.CapturedPhysicalSend> getPhysicalAttempt)
        {
            if (!IsSafeMainSendInvokeCandidate(candidate, splitRect, safeX, safeY, arrowGuard))
            {
                return false;
            }

            try
            {
                var rect = candidate.BoundingRectangle;
                var name = candidate.Name ?? string.Empty;
                var automationId = candidate.AutomationId ?? string.Empty;
                if (ShouldStopUiSendFallback()) return false;
                if (!DispatchPhysicalSend(preSendGuard, "UIA主按钮回退", () => candidate.AsButton().Invoke(),
                    captureAttempt, cancellationToken, getPhysicalAttempt))
                    return false;
                Log.Info("已通过左侧主发送UIA子控件执行发送: seller=" + SellerNick
                    + ", name=" + name + ", automationId=" + automationId
                    + ", rect=" + rect.Left + "," + rect.Top + "," + rect.Width + "x" + rect.Height);
                return true;
            }
            catch (Exception ex)
            {
                Log.Info("左侧主发送UIA候选不可Invoke，继续寻找父级/兄弟候选: " + ex.Message);
                return false;
            }
        }

        private static bool IsSafeMainSendInvokeCandidate(
            AutomationElement candidate,
            System.Drawing.Rectangle splitRect,
            int safeX,
            int safeY,
            int arrowGuard)
        {
            if (candidate == null) return false;
            try
            {
                var rect = candidate.BoundingRectangle;
                if (rect.Width <= 0 || rect.Height <= 0 || !rect.Contains(safeX, safeY)) return false;

                var name = candidate.Name ?? string.Empty;
                var automationId = candidate.AutomationId ?? string.Empty;
                var identity = (name + " " + automationId).ToLowerInvariant();
                if (identity.Contains("arrow")
                    || identity.Contains("dropdown")
                    || identity.Contains("drop-down")
                    || identity.Contains("menu")
                    || identity.Contains("downbutton")
                    || identity.Contains("下拉")
                    || identity.Contains("展开"))
                {
                    return false;
                }

                var almostWholeSplit = Math.Abs(rect.Left - splitRect.Left) <= 2
                    && Math.Abs(rect.Top - splitRect.Top) <= 2
                    && rect.Width >= splitRect.Width - 3
                    && rect.Height >= splitRect.Height - 3;
                if (almostWholeSplit) return false;

                var protectedArrowStart = splitRect.Right - arrowGuard;
                if (rect.Left >= protectedArrowStart) return false;
                if (rect.Right > splitRect.Right - Math.Max(4, arrowGuard / 5)) return false;
                if (rect.Left < splitRect.Left - 3 || rect.Top < splitRect.Top - 3) return false;
                if (rect.Bottom > splitRect.Bottom + 3) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task<bool> TrySendTextViaUiaAsync(
            string buyer, string text, DateTime sendStart, string shopKey, string watchdogId,
            Action manualReplyObserver, Func<bool> preSendGuard,
            Action<SendDeliveryWatchdog.CapturedPhysicalSend> recordPhysicalAttempt, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(shopKey) || string.IsNullOrWhiteSpace(watchdogId))
            {
                SetSendCancellation("兼容UIA物理动作", "缺少本次店铺或发送检查点，禁止发送与重试");
                return false;
            }
            // A delayed UI worker must not borrow a new same-text reservation.
            SendDeliveryWatchdog.CapturedPhysicalSend legacyAttempt = null;
            Func<string, bool> captureAttempt = currentShopKey =>
            {
                SendDeliveryWatchdog.CapturedPhysicalSend captured;
                if (!string.Equals(currentShopKey, shopKey, StringComparison.Ordinal)
                    || !SendDeliveryWatchdog.TryCapturePhysicalSendStarted(
                        SellerNick, buyer, text, shopKey, watchdogId, out captured))
                    return false;
                legacyAttempt = captured;
                recordPhysicalAttempt?.Invoke(captured);
                return true;
            };
            try
            {
                if ((_sendMessageButton == null || _sendMessageButtonRect.IsEmpty)
                    && !await RefreshChatControlsAsync(true).ConfigureAwait(false))
                {
                    return false;
                }
                if (_sendMessageButton == null || _sendMessageButtonRect.IsEmpty)
                {
                    SetSendFailure("UIA主发送", "当前卖家千牛窗口内未找到可点击的发送主按钮区域");
                    return false;
                }
                if (!await HasExpectedDraftFastAsync(text, 1000).ConfigureAwait(false))
                {
                    if (LastSendWasDeferred) return false;
                    SetSendFailure("UIA主发送", "发送前无法确认输入框仍为本次目标文本");
                    return false;
                }

                Log.Info("UIA定位完成，开始点击发送主按钮左侧区域: seller=" + SellerNick
                    + ", buyer=" + buyer);
                if (manualReplyObserver != null) manualReplyObserver();
                var clicked = await RunUiActionAsync(
                    () => TryClickCachedSendButtonNow(preSendGuard, captureAttempt, cancellationToken, () => legacyAttempt),
                    "发送主按钮坐标点击",
                    UiActionTimeoutMs).ConfigureAwait(false);
                if (!clicked && (LastSendWasIndeterminate || LastSendWasCancelled || LastSendWasDeferred)) return false;
                if (clicked)
                {
                    var confirmed = await WaitForTextSubmissionAcceptedAsync(
                        buyer, text, sendStart, "发送主按钮坐标", 3600,
                        shopKey, legacyAttempt).ConfigureAwait(false);
                    if (!confirmed && !LastSendWasCancelled)
                        SetSendIndeterminate("发送主按钮坐标点击后确认",
                            "发送按钮已点击但未取得可靠提交/回显证据，禁止再次点击或自动重试");
                    return confirmed;
                }

                if (!_lastSendButtonCoordinateClickRejected)
                {
                    SetSendFailure("发送主按钮坐标点击", "未能点击已验证发送按钮的左侧主操作区域");
                    return false;
                }

                Log.Info("发送主按钮坐标输入被系统拒绝，准备定位左侧主发送UIA子控件；禁止Invoke整块分裂按钮: seller="
                    + SellerNick + ", buyer=" + buyer);

                if (!await HasExpectedDraftFastAsync(text, 900).ConfigureAwait(false))
                {
                    Log.Info("坐标点击异常后目标草稿已不存在或无法确认，禁止UIA二次动作: buyer=" + buyer);
                    if (LastSendWasDeferred) return false;
                    if (await WaitForTextSubmissionAcceptedAsync(
                        buyer, text, sendStart, "坐标点击异常后确认", 1800,
                        shopKey, legacyAttempt).ConfigureAwait(false)) return true;
                    if (!LastSendWasCancelled)
                        SetSendIndeterminate("坐标点击异常后确认", "无法确认草稿及提交结果，禁止二次发送");
                    return false;
                }

                if (manualReplyObserver != null) manualReplyObserver();
                var invoked = await RunUiActionAsync(
                    () => TryInvokeCachedSendButtonNow(preSendGuard, captureAttempt, cancellationToken, () => legacyAttempt),
                    "发送按钮左侧UIA安全调用",
                    UiActionTimeoutMs).ConfigureAwait(false);
                if (!invoked)
                {
                    if (LastSendWasIndeterminate || LastSendWasCancelled || LastSendWasDeferred) return false;
                    SetSendFailure("发送按钮UIA回退", "坐标输入被系统拒绝且未找到安全主发送UIA子控件（已禁止整块分裂按钮Invoke）");
                    return false;
                }

                var invokedConfirmed = await WaitForTextSubmissionAcceptedAsync(
                    buyer, text, sendStart, "发送按钮左侧UIA安全调用", 3600,
                    shopKey, legacyAttempt).ConfigureAwait(false);
                if (!invokedConfirmed && !LastSendWasCancelled)
                    SetSendIndeterminate("发送按钮左侧UIA安全调用后确认",
                        "UIA主发送动作已执行但未取得可靠提交/回显证据，禁止再次点击或自动重试");
                return invokedConfirmed;
            }
            catch (Exception ex)
            {
                if (legacyAttempt != null)
                    SetSendIndeterminate("UIA主发送异常", "发送检查点已占用但结果未知，禁止重复发送");
                else
                    SetSendFailure("UIA主发送异常", ex.Message);
                Log.Exception(ex);
                return false;
            }
        }

        public async Task SendImageAsync(string buyer, string imagePath)
        {
            var image = await Task.Run(() => BitmapImageEx.CreateFromFile(imagePath)).ConfigureAwait(false);
            await OpenAndSendImageAsync(buyer, image).ConfigureAwait(false);
        }

        private async Task<bool> OpenAndSendImageAsync(string buyer, BitmapImage image)
        {
            ResetSendFailure();
            if (_qn.Buyer == null || !IsExpectedBuyer(buyer, _qn.Buyer.Nick))
            {
                if (!await RunCdpActionAsync(() => _qn.OpenChat(buyer), "图片发送打开目标买家", CdpActionTimeoutMs).ConfigureAwait(false))
                    return false;
                await Task.Delay(500).ConfigureAwait(false);
            }
            if (_qn.Buyer == null || !IsExpectedBuyer(buyer, _qn.Buyer.Nick))
            {
                SetSendFailure("图片发送会话确认", "当前会话不是目标买家");
                return false;
            }
            if (!await VerifyCurrentBuyerAsync(buyer, "图片发送前会话确认").ConfigureAwait(false)) return false;

            if (!EnsureSellerDeskBinding(false))
            {
                SetSendFailure("图片发送", "当前店铺尚未取得可验证的千牛窗口绑定");
                return false;
            }
            var sellerDesk = ResolveSellerDesk();
            if (sellerDesk == null)
            {
                SetSendFailure("图片发送", "未找到当前卖家对应千牛窗口");
                return false;
            }
            if (!sellerDesk.IsVisible)
            {
                try { sellerDesk.Show(); } catch (Exception ex) { Log.Info("显示图片发送窗口失败: " + ex.Message); }
            }
            if (!await RefreshChatControlsAsync(true).ConfigureAwait(false)) return false;
            if (!await ClearStaleComposerBeforeNewDraftAsync(buyer, string.Empty).ConfigureAwait(false)) return false;

            var setOk = await RunUiActionAsync(() => SetImage(image), "图片草稿写入", 3500).ConfigureAwait(false);
            if (!setOk) return false;
            return await TrySendImageViaUiaAsync(buyer).ConfigureAwait(false);
        }

        private async Task<bool> TrySendImageViaUiaAsync(string buyer)
        {
            if ((_sendMessageButton == null || _sendMessageButtonRect.IsEmpty)
                && !await RefreshChatControlsAsync(true).ConfigureAwait(false))
            {
                return false;
            }
            if (_sendMessageButton == null || _sendMessageButtonRect.IsEmpty)
            {
                SetSendFailure("图片UIA发送", "当前卖家窗口内未找到可点击的发送主按钮区域");
                return false;
            }

            Log.Info("图片发送开始点击发送主按钮左侧区域: seller=" + SellerNick + ", buyer=" + buyer);
            var clicked = await RunUiActionAsync(
                () => TryClickCachedSendButtonNow(),
                "图片发送主按钮坐标点击",
                UiActionTimeoutMs).ConfigureAwait(false);
            if (!clicked) return false;
            await Task.Delay(500).ConfigureAwait(false);
            var empty = await RunUiActionAsync(() => IsEditorEmptySafe(), "图片坐标发送确认", UiActionTimeoutMs).ConfigureAwait(false);
            if (empty) BotConnectionDiagnostics.RecordSendAttempt(true, "图片发送主按钮坐标，输入框已清空");
            else SetSendFailure("图片发送", "发送主按钮坐标点击后未确认图片草稿已发送");
            return empty;
        }

        private bool SetImage(BitmapImage img)
        {
            var isok = false;
            if ((DateTime.Now - _preSendPlainTextAndImageTime).TotalSeconds < 1.1
                && _preSendPlainTextAndImageImage == img)
            {
                return false;
            }
            _preSendPlainTextAndImageTime = DateTime.Now;
            _preSendPlainTextAndImageImage = img;

            ClipboardEx.UseClipboardWithAutoRestoreInUiThread(() =>
            {
                if (!FocusEditor()) return;
                Clipboard.Clear();
                Clipboard.SetImage(img);
                WinApi.PressCtrlV();
                var started = DateTime.Now;
                do
                {
                    if (_messageInputTextArea != null && !string.IsNullOrEmpty(_messageInputTextArea.Text))
                    {
                        isok = true;
                        break;
                    }
                    DispatcherEx.DoEvents();
                } while ((DateTime.Now - started).TotalSeconds < 2.0);
                Util.WriteTimeElapsed(started, "等待时间");
            });
            return isok;
        }

        public bool FocusEditor()
        {
            var isok = false;
            DispatcherEx.xInvoke(() =>
            {
                if (!EnsureSellerDeskBinding(false))
                {
                    SetSendFailure("聚焦输入框", "当前店铺尚未取得可验证的千牛窗口绑定");
                    return;
                }
                var sellerDesk = ResolveSellerDesk();
                if (sellerDesk == null)
                {
                    SetSendFailure("聚焦输入框", "未找到当前卖家对应千牛窗口");
                    return;
                }
                sellerDesk.BringTop();
                try
                {
                    if (_messageInputTextArea == null)
                    {
                        SetSendFailure("聚焦输入框", "聊天输入框尚未异步刷新完成");
                        return;
                    }

                    try
                    {
                        _messageInputTextArea.Focus();
                        Thread.Sleep(120);
                        isok = true;
                        return;
                    }
                    catch (Exception ex)
                    {
                        Log.Info("输入框 Focus 失败，改用鼠标点击: " + ex.Message);
                    }

                    var point = _messageInputTextArea.GetClickablePoint();
                    FlaUI.Core.Input.Mouse.Click(new System.Drawing.Point { X = point.X + 5, Y = point.Y + 5 });
                    Thread.Sleep(120);
                    isok = true;
                }
                catch (Exception e)
                {
                    SetSendFailure("聚焦输入框", e.Message);
                    Log.Exception(e);
                }
            });
            return isok;
        }

        private Func<Action, bool> CreatePhysicalSendFence(
            Func<bool> preSendGuard, string stage, Func<string, bool> captureAttempt = null)
        {
            try
            {
                lock (_uiMutationLock)
                {
                    if (_cdpComposerWriteInProgress)
                    {
                        SetSendDeferred(stage, "CDP草稿写入尚未结束，禁止并发物理发送");
                        return null;
                    }
                    if (_activeUiMutationTask != null && !_activeUiMutationTask.IsCompleted)
                    {
                        SetSendCancellation(stage,
                            "输入框仍由草稿写入/清理租约占用，禁止并发物理发送");
                        return null;
                    }
                }
                var shopKey = ResolveShopKeyForDeliveryWatchdog();
                var fence = KnowledgeEngineV2Repository.CreateSendDispatchFence(
                    shopKey,
                    preSendGuard == null ? (Func<bool>)null : () => IsPreSendGuardSatisfied(preSendGuard, stage));
                if (fence != null)
                {
                    return dispatch => fence(() =>
                    {
                        if (captureAttempt != null && !captureAttempt(shopKey))
                            throw new InvalidOperationException("发送物理动作前无法持久化本次提交检查点，已阻止点击。");
                        dispatch();
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Info("发送版本栅栏建立失败: " + ex.GetType().Name);
            }
            SetSendCancellation(stage, "无法确认当前知识版本或业务状态，禁止发送与重试");
            return null;
        }

        private bool DispatchPhysicalSend(
            Func<bool> preSendGuard, string stage, Action dispatch, Func<string, bool> captureAttempt = null,
            CancellationToken cancellationToken = default(CancellationToken),
            Func<SendDeliveryWatchdog.CapturedPhysicalSend> getPhysicalAttempt = null)
        {
            var fence = CreatePhysicalSendFence(preSendGuard, stage, captureAttempt);
            if (fence == null) return false;
            bool cancelledBeforeDispatch = false;
            try
            {
                lock (_uiMutationLock)
                {
                    if (_cdpComposerWriteInProgress)
                    {
                        SetSendDeferred(stage, "CDP草稿写入尚未结束，禁止并发物理发送");
                        return false;
                    }
                    if (_activeUiMutationTask != null && !_activeUiMutationTask.IsCompleted)
                    {
                        SetSendCancellation(stage, "输入框仍有写入/清理任务持有UI修改租约，已阻止发送按钮与草稿操作交错");
                        Log.Info("物理发送因UI修改租约占用而停止: seller=" + SellerNick + ", stage=" + stage);
                        return false;
                    }
                    if (cancellationToken.IsCancellationRequested)
                    {
                        SetSendCancellation(stage, "发送已取消，未执行物理动作");
                        return false;
                    }
                    var allowed = fence(() =>
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            cancelledBeforeDispatch = true;
                            return;
                        }
                        dispatch();
                    });
                    if (allowed && !cancelledBeforeDispatch) return true;
                }
                // No Windows action was issued. Retire only this checkpoint after releasing the UI lock.
                if (cancelledBeforeDispatch)
                {
                    var exactAttempt = getPhysicalAttempt?.Invoke();
                    if (exactAttempt != null && !SendDeliveryWatchdog.TryCancelRejectedPhysicalSend(exactAttempt))
                    {
                        SetSendIndeterminate(stage, "未能撤销未派发的发送检查点，禁止重试");
                        return false;
                    }
                    SetSendCancellation(stage, "发送已取消，未执行物理动作");
                    return false;
                }
            }
            catch (Exception ex)
            {
                SetSendIndeterminate(stage, "物理发送动作状态不确定，禁止重复发送: " + ex.GetType().Name);
                return false;
            }
            SetSendCancellation(stage, "发送期间知识版本已变化或写入正在进行，禁止发送与重试");
            return false;
        }

        private bool IsPreSendGuardSatisfied(Func<bool> preSendGuard, string stage)
        {
            if (preSendGuard == null) return true;
            try
            {
                if (preSendGuard()) return true;
                SetSendCancellation("发送前业务状态复核", "会话或业务证据在" + (stage ?? "发送") + "前发生变化，已阻止发送");
                Log.Info("千牛RPA在最终业务状态复核处停止发送: stage=" + (stage ?? string.Empty));
                return false;
            }
            catch (Exception ex)
            {
                SetSendCancellation("发送前业务状态复核", "复核异常，已按安全策略阻止发送");
                Log.ErrorWithMaxCount("千牛RPA最终业务状态复核异常，已阻止发送: " + ex.Message, 10);
                return false;
            }
        }

        public async Task<bool> SendTextAsync(string buyer, string text, Func<bool> preSendGuard = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return await SendTextWithDeliveryProofAsync(buyer, text, preSendGuard, cancellationToken, null).ConfigureAwait(false);
        }

        internal async Task<bool> SendTextWithDeliveryProofAsync(string buyer, string text, Func<bool> preSendGuard,
            CancellationToken cancellationToken, Action<Func<bool>> bindDeliveryProof)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var shopKey = ResolveShopKeyForDeliveryWatchdog();
            if (shopKey.Length == 0)
            {
                SetSendFailure("店铺身份确认", "当前CDP未绑定有效ShopKey或身份已变化，已阻止发送");
                return false;
            }
            SendDeliveryWatchdog.CapturedPhysicalSend currentAttempt = null;
            Action<SendDeliveryWatchdog.CapturedPhysicalSend> recordPhysicalAttempt = null;
            if (bindDeliveryProof != null)
            {
                bindDeliveryProof(() => SendDeliveryWatchdog.IsCapturedPhysicalSendDelivered(Volatile.Read(ref currentAttempt)));
                recordPhysicalAttempt = attempt => Interlocked.Exchange(ref currentAttempt, attempt);
            }
            return await OpenAndSendText(buyer, text, shopKey, preSendGuard, cancellationToken, recordPhysicalAttempt).ConfigureAwait(false);
        }

        private string SellerNick
        {
            get { return _qn == null || _qn.Seller == null ? string.Empty : (_qn.Seller.Nick ?? string.Empty).Trim(); }
        }

        private static string AttemptKey(string shopKey, string seller, string buyer, string text)
        {
            return (shopKey ?? string.Empty).Trim() + "#" + (seller ?? string.Empty).Trim()
                + "#" + (buyer ?? string.Empty).Trim() + "#" + (text ?? string.Empty).Trim();
        }

        private DateTime GetOrCreateAttemptStartedAt(string shopKey, string buyer, string text)
        {
            CleanupAttemptLeases();
            return AnswerAttemptStartedAt.GetOrAdd(AttemptKey(shopKey, SellerNick, buyer, text), _ => DateTime.Now);
        }

        private void CompleteAttemptLease(string shopKey, string buyer, string text)
        {
            DateTime ignored;
            AnswerAttemptStartedAt.TryRemove(AttemptKey(shopKey, SellerNick, buyer, text), out ignored);
        }

        private static void CleanupAttemptLeases()
        {
            var threshold = DateTime.Now.AddMinutes(-2);
            foreach (var pair in AnswerAttemptStartedAt)
            {
                if (pair.Value >= threshold) continue;
                DateTime ignored;
                AnswerAttemptStartedAt.TryRemove(pair.Key, out ignored);
            }
        }

        private bool VerifyAnswerFreshness(string shopKey, string buyer, string text, DateTime attemptStartedAt, string stage, Func<bool> preSendGuard = null)
        {
            // Canonical generation-owned replies use their semantic/policy/cancellation
            // fence, not the legacy timestamp test which cancels independent questions.
            // Keep the older timestamp gate for unowned compatibility callers.
            if (preSendGuard != null)
            {
                if (!IsPreSendGuardSatisfied(preSendGuard, stage))
                {
                    SetSendCancellation(stage, "回复generation或业务发送门禁已失效");
                    return false;
                }
                if (BuyerMessageBurstCoordinator.CurrentDispatchGeneration(shopKey, SellerNick, buyer) > 0)
                    return true;
            }
            string authorityReason;
            if (ReliableSendAuthority.IsProtectedFromBuyerUpdate(
                shopKey, SellerNick, buyer, text, out authorityReason))
            {
                Log.Info("业务可靠发送权限受保护，买家后续聊天不会取消已由业务动作ledger授权的本次发送: seller="
                    + SellerNick + ", buyer=" + buyer + ", stage=" + stage
                    + ", authority=" + authorityReason);
                return true;
            }
            if (_qn == null || !_qn.HasBuyerMessageAfter(SellerNick, buyer, attemptStartedAt)) return true;
            SetSendCancellation(stage, "买家已发送更新消息，旧答案不会发送");
            CompleteAttemptLease(shopKey, buyer, text);
            Log.Info("旧答案发送/重试已取消: seller=" + SellerNick + ", buyer=" + buyer
                + ", stage=" + stage + ", reason=买家已发送更新消息");
            return false;
        }

        private bool IsExpectedBuyer(string expected, string current)
        {
            expected = (expected ?? string.Empty).Trim();
            current = (current ?? string.Empty).Trim();
            if (expected.Length == 0 || current.Length == 0) return false;
            if (string.Equals(expected, current, StringComparison.Ordinal)) return true;
            return BuyerIdentityAliasService.AreEquivalent(SellerNick, expected, current);
        }

        private async Task<string> ReadCurrentBuyerNickAsync()
        {
            var current = await _qn.GetCurrentConversationID().ConfigureAwait(false);
            return current == null || current.Result == null
                ? string.Empty
                : (current.Result.Nick ?? string.Empty).Trim();
        }

        private async Task<bool> HasLiveOwnedDraftAsync()
        {
            var expected = (LastSetPlainText ?? string.Empty).Trim();
            if (!HasOwnedRecentDraft(expected)) return false;
            var exact = false;
            return await RunUiActionAsync(
                () =>
                {
                    string current;
                    exact = TryGetEditorText(out current) && EditorMatchesExpectedText(current, expected);
                    return exact;
                },
                "当前Bot草稿精确确认", UiActionTimeoutMs).ConfigureAwait(false);
        }

        private async Task<bool> VerifyCurrentBuyerWithoutNavigationAsync(string buyer, string stage)
        {
            buyer = (buyer ?? string.Empty).Trim();
            try
            {
                var currentNick = await ReadCurrentBuyerNickAsync().ConfigureAwait(false);
                if (IsExpectedBuyer(buyer, currentNick))
                {
                    _qn.SetActiveConversationByNick(SellerNick,
                        BuyerIdentityAliasService.ResolveInternalNick(SellerNick, currentNick), stage + "-只读确认");
                    return true;
                }

                SetSendFailure(stage, "目标买家=" + buyer + "，当前买家="
                    + (string.IsNullOrWhiteSpace(currentNick) ? "<空>" : currentNick)
                    + "；Bot草稿已写入，禁止重开/切换会话");
                return false;
            }
            catch (Exception ex)
            {
                SetSendFailure(stage, "Bot草稿已写入，只读会话确认失败：" + ex.Message);
                return false;
            }
        }

        private async Task<bool> VerifyCurrentBuyerAsync(string buyer, string stage, CancellationToken cancellationToken = default(CancellationToken))
        {
            buyer = (buyer ?? string.Empty).Trim();
            try
            {
                if (_qn == null || _qn.CDP == null)
                {
                    SetSendFailure(stage, "千牛消息连接不可用");
                    return false;
                }

                if (await HasLiveOwnedDraftAsync().ConfigureAwait(false))
                {
                    Log.Info("检测到本次Bot草稿已写入，发送前会话确认降级为只读快照，禁止重开/切换会话: stage="
                        + stage + ", buyer=" + buyer);
                    return await VerifyCurrentBuyerWithoutNavigationAsync(buyer, stage).ConfigureAwait(false);
                }

                for (var attempt = 0; attempt < 7; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var currentNick = await ReadCurrentBuyerNickAsync().ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsExpectedBuyer(buyer, currentNick))
                    {
                        _qn.SetActiveConversationByNick(SellerNick,
                            BuyerIdentityAliasService.ResolveInternalNick(SellerNick, currentNick), stage);
                        return true;
                    }
                    if (!string.IsNullOrWhiteSpace(currentNick))
                    {
                        SetSendFailure(stage, "目标买家=" + buyer + "，当前买家=" + currentNick);
                        return false;
                    }
                    Log.Info("会话确认暂时为空，等待稳定: stage=" + stage + ", buyer=" + buyer
                        + ", attempt=" + (attempt + 1) + "/7");
                    await Task.Delay(180, cancellationToken).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Log.Info("会话持续为空，重新打开目标买家后再次确认: stage=" + stage + ", buyer=" + buyer);
                if (!await RunCdpActionAsync(() => _qn.OpenChat(buyer), "重开目标买家", CdpActionTimeoutMs).ConfigureAwait(false))
                    return false;
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var currentNick = await ReadCurrentBuyerNickAsync().ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsExpectedBuyer(buyer, currentNick))
                    {
                        _qn.SetActiveConversationByNick(SellerNick,
                            BuyerIdentityAliasService.ResolveInternalNick(SellerNick, currentNick), stage + "-重开确认");
                        return true;
                    }
                    if (!string.IsNullOrWhiteSpace(currentNick))
                    {
                        SetSendFailure(stage, "目标买家=" + buyer + "，重开后当前买家=" + currentNick);
                        return false;
                    }
                    await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                }

                SetSendFailure(stage, "目标买家=" + buyer + "，当前会话持续为空");
                return false;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SetSendFailure(stage, ex.Message);
                return false;
            }
        }

        /// <summary>
        /// A timed-out / superseded send must never hold QN._sendGate waiting for
        /// FlaUI/COM. Read the current buyer with a bounded CDP wait and perform
        /// editor mutation on the existing single-owner UIA lease with a deadline.
        /// The worker rechecks the exact owned text after focus, and if UIA stalls
        /// past the deadline, it must not type/delete after waking up.
        /// </summary>
        private async Task ClearExpectedDraftIfSafeAsync(string buyer, string expected, string reason)
        {
            BotDraftRecoveryRow recovery = null;
            try
            {
                if (string.IsNullOrWhiteSpace(expected)) return;
                if (_ownedDraftCheckpoint == null) TryRestoreOwnedDraft(buyer);
                var owner = _ownedDraftCheckpoint;
                if (owner == null || !string.Equals(owner.ShopKey, ResolveShopKey(), StringComparison.Ordinal)
                    || !IsExpectedBuyer(buyer, owner.Buyer)
                    || !string.Equals(owner.ContentHash, ComputeDraftContentHash(expected.Trim()), StringComparison.Ordinal))
                    return;
                EnsureDraftOwnershipStore();
                lock (DraftOwnershipStoreSync)
                {
                    var current = ReadDraftOwner(owner.Id);
                    if (current == null || RecoveryId(current) != RecoveryId(owner)) return;
                    recovery = ReadDraftRecovery(RecoveryId(owner));
                    if (recovery == null)
                    {
                        recovery = BuildDraftRecovery(owner);
                        DbHelper.Db.SaveRecordsInTransaction(new System.Collections.Generic.List<object> { recovery });
                    }
                }
                var expedited = LastSendWasCancelled;
                PersistDraftRecovery(recovery, "cleanup_pending", reason, expedited ? 1 : 15, true);
                // If the previous write is still unwinding, do not hold the send gate
                // behind that worker. Its exclusive mutation lease prevents a new write.
                lock (_uiMutationLock)
                {
                    if (_activeUiMutationTask != null && !_activeUiMutationTask.IsCompleted) return;
                }
                if (DateTime.Now.Ticks - owner.UpdatedAtTicks > OwnedDraftRetention.Ticks)
                {
                    PersistDraftRecovery(recovery, "cleanup_expired", "草稿所有权超过安全恢复期限", 0);
                    return;
                }
                var cleanupDeadlineUtc = DateTime.UtcNow.AddMilliseconds(expedited ? 3000 : 10000);
                var identity = VerifyShopIdentityBeforeSendAsync(owner.ShopKey);
                if (expedited && await Task.WhenAny(identity, Task.Delay(900)).ConfigureAwait(false) != identity)
                {
                    identity.ContinueWith(t => { var ignored = t.Exception; }, TaskScheduler.Default);
                    return;
                }
                if (!await identity.ConfigureAwait(false)) return;
                var currentBuyer = await ReadCurrentBuyerForDraftCleanupAsync("清理前会话确认",
                    Math.Max(1, Math.Min(1500, (int)(cleanupDeadlineUtc - DateTime.UtcNow).TotalMilliseconds))).ConfigureAwait(false);
                if (!IsExpectedBuyer(buyer, currentBuyer) || DateTime.UtcNow >= cleanupDeadlineUtc) return;
                var buyerBeforeClear = await ReadCurrentBuyerForDraftCleanupAsync("清理前二次会话确认",
                    Math.Max(1, Math.Min(1500, (int)(cleanupDeadlineUtc - DateTime.UtcNow).TotalMilliseconds))).ConfigureAwait(false);
                if (!IsExpectedBuyer(buyer, buyerBeforeClear)) return;
                if (DateTime.UtcNow >= cleanupDeadlineUtc) return;
                var cleared = await RunUiMutationAsync(() =>
                {
                    if (DateTime.UtcNow >= cleanupDeadlineUtc) return false;
                    string currentText;
                    if (!TryGetEditorText(out currentText)) return false;
                    if (string.IsNullOrWhiteSpace(NormalizeEditorText(currentText))) return true;
                    if (!ReferenceEquals(_ownedDraftCheckpoint, owner)
                        || !string.Equals(owner.InputIdentity, ResolveDraftInputIdentity(), StringComparison.Ordinal)
                        || !EditorMatchesExpectedText(currentText, expected)
                        || !IsOwnedDraftForBuyer(buyer, currentText)) return false;
                    if (DateTime.UtcNow >= cleanupDeadlineUtc || !FocusEditor()) return false;
                    string focusedText;
                    if (DateTime.UtcNow >= cleanupDeadlineUtc
                        || !ReferenceEquals(_ownedDraftCheckpoint, owner)
                        || !string.Equals(owner.InputIdentity, ResolveDraftInputIdentity(), StringComparison.Ordinal)
                        || !TryGetEditorText(out focusedText)
                        || !EditorMatchesExpectedText(focusedText, expected)
                        || !IsOwnedDraftForBuyer(buyer, focusedText)) return false;
                    if (DateTime.UtcNow >= cleanupDeadlineUtc) return false;
                    PressCtrlA();
                    if (DateTime.UtcNow >= cleanupDeadlineUtc) return false;
                    PressBackspace();
                    return true;
                }, "发送失败精确草稿有界清理", false, timeoutMs:
                    Math.Max(1, Math.Min(UiMutationTimeoutMs, (int)(cleanupDeadlineUtc - DateTime.UtcNow).TotalMilliseconds))).ConfigureAwait(false);
                if (!cleared)
                {
                    PersistDraftRecovery(recovery, "cleanup_failed", "输入框身份、精确内容或UI租约未确认", expedited ? 1 : 15);
                    return;
                }
                // A cancelled task must not monopolize the send gate for a second
                // full verification round. Persisted recovery will finish the read-back.
                if (expedited && DateTime.UtcNow.AddMilliseconds(1500) >= cleanupDeadlineUtc) return;
                var uiReadBack = await RunUiActionAsync(() =>
                {
                    string actual;
                    return TryGetEditorText(out actual) && string.IsNullOrWhiteSpace(NormalizeEditorText(actual));
                }, "发送失败草稿清理后UIA回读", expedited ? 500 : UiActionTimeoutMs).ConfigureAwait(false);
                if (expedited && DateTime.UtcNow.AddMilliseconds(1000) >= cleanupDeadlineUtc) return;
                var cdpReadBack = await ProbeInputboxEmptyAsync("发送失败草稿清理后CDP回读", expedited ? 500 : CdpQuickProbeTimeoutMs).ConfigureAwait(false);
                if (expedited && DateTime.UtcNow.AddMilliseconds(500) >= cleanupDeadlineUtc) return;
                var finalBuyer = await ReadCurrentBuyerForDraftCleanupAsync("清理后会话确认",
                    Math.Max(1, Math.Min(1500, (int)(cleanupDeadlineUtc - DateTime.UtcNow).TotalMilliseconds))).ConfigureAwait(false);
                if (!uiReadBack || !cdpReadBack.Completed || !cdpReadBack.IsEmpty || !IsExpectedBuyer(buyer, finalBuyer))
                {
                    PersistDraftRecovery(recovery, "cleanup_failed", "UIA/CDP或买家回读未确认", 15);
                    return;
                }
                lock (_uiMutationLock)
                {
                    if (_activeUiMutationTask != null && !_activeUiMutationTask.IsCompleted) return;
                    if (!ReferenceEquals(_ownedDraftCheckpoint, owner)) return;
                    lock (DraftOwnershipStoreSync)
                    {
                        if (!SameDraftOwner(ReadDraftOwner(owner.Id), recovery)) return;
                        // Persist the recovery obligation before releasing ownership. A crash
                        // after the verified clear can therefore resume the latest generation.
                        if (!PersistDraftRecovery(recovery, "cleanup_verified", string.Empty, 1))
                        {
                            Log.ErrorWithMaxCount("输入框已清空，但cleanup_verified检查点未能持久化；保留草稿所有权并交由恢复监控重试。", 10);
                            return;
                        }
                        ForgetOwnedDraft();
                    }
                }
                Log.Info("发送失败草稿清理已由UIA与CDP双重回读确认输入框为空: buyer=" + buyer);
            }
            catch (Exception ex)
            {
                if (recovery != null) PersistDraftRecovery(recovery, "cleanup_failed", ex.GetType().Name, 15);
                Log.Info("安全清理发送失败草稿异常，已保留输入框避免误删人工内容: " + ex.Message);
            }
        }

        private async Task RestoreBuyerConversationAsync(string previousBuyer, string stage)
        {
            previousBuyer = (previousBuyer ?? string.Empty).Trim();
            if (previousBuyer.Length == 0)
            {
                Log.Info(stage + "：原会话为空，跳过会话恢复");
                return;
            }
            var restored = await RunCdpActionAsync(
                () => _qn.OpenChat(previousBuyer), stage, CdpActionTimeoutMs).ConfigureAwait(false);
            var restoredBuyer = restored
                ? await ReadCurrentBuyerForDraftCleanupAsync(stage + "确认", 1800).ConfigureAwait(false)
                : string.Empty;
            if (IsExpectedBuyer(previousBuyer, restoredBuyer))
            {
                _qn.SetActiveConversationByNick(SellerNick,
                    BuyerIdentityAliasService.ResolveInternalNick(SellerNick, restoredBuyer), stage);
                Log.Info(stage + "成功: buyer=" + previousBuyer);
            }
            else
            {
                Log.ErrorWithMaxCount(stage + "失败: previousBuyer=" + previousBuyer, 10);
            }
        }

        private async Task<string> ReadCurrentBuyerForDraftCleanupAsync(string stage, int timeoutMs = 1500)
        {
            Task<string> read;
            try
            {
                read = ReadCurrentBuyerNickAsync();
            }
            catch (Exception ex)
            {
                Log.Info(stage + "无法启动，跳过清理: " + ex.Message);
                return string.Empty;
            }
            var winner = await Task.WhenAny(read, Task.Delay(Math.Max(1, timeoutMs))).ConfigureAwait(false);
            if (winner != read)
            {
                // CDP can outlive the caller; observe any late fault without
                // awaiting a stalled provider call while the send gate is held.
                read.ContinueWith(
                    task => { var ignored = task.Exception; },
                    System.Threading.CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
                Log.Info(stage + "超过" + timeoutMs + "ms，放弃清理但不阻塞后续发送");
                return string.Empty;
            }
            try
            {
                return await read.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Info(stage + "失败，放弃清理: " + ex.Message);
                return string.Empty;
            }
        }

        private async Task<bool> ClearStaleComposerBeforeNewDraftAsync(string buyer, string expected)
        {
            try
            {
                var currentBuyer = await ReadCurrentBuyerNickAsync().ConfigureAwait(false);
                if (!IsExpectedBuyer(buyer, currentBuyer))
                {
                    SetSendFailure("残留草稿清理", "清理前无法证明当前会话仍为目标买家；target=" + buyer
                        + ", current=" + currentBuyer);
                    return false;
                }

                if (_messageInputTextArea == null
                    && !await RefreshChatControlsAsync(false).ConfigureAwait(false))
                {
                    SetSendFailure("残留草稿清理", "无法定位当前目标买家的千牛输入框");
                    return false;
                }

                string observedText = string.Empty;
                var editorRead = await RunUiActionAsync(
                    () => TryGetEditorText(out observedText),
                    "新任务写入前读取残留草稿", UiActionTimeoutMs).ConfigureAwait(false);
                if (!editorRead)
                {
                    SetSendDeferred("残留草稿清理", "UIA输入框读取超时或仍被旧操作占用，已停止本轮重试");
                    return false;
                }
                if (string.IsNullOrWhiteSpace(NormalizeEditorText(observedText))) return true;

                // A concurrent retry may already have placed this exact current answer. Adopt it;
                // never delete it and never append another copy.
                if (!string.IsNullOrEmpty(expected)
                    && CanReuseOwnedDraft(buyer, expected)
                    && EditorMatchesExpectedText(observedText, expected))
                {
                    Log.Info("输入框已存在本次任务精确草稿，已接管且不会重复写入: buyer=" + buyer);
                    return true;
                }

                // Only a draft previously recorded by this QNRpa instance for the same buyer may be
                // deleted. Unknown/manual text is preserved fail-closed.
                if (!IsOwnedDraftForBuyer(buyer, observedText))
                {
                    SetSendFailure("残留草稿清理",
                        "输入框存在所有权无法证明的内容，已保留并阻止覆盖/追加发送");
                    Log.Info("残留草稿未清理：无法证明属于同一买家的Bot历史草稿。buyer=" + buyer
                        + ", chars=" + NormalizeEditorText(observedText).Length);
                    return false;
                }

                var ownedText = observedText;
                var clearingOwner = _ownedDraftCheckpoint;
                var cleanupDeadlineUtc = DateTime.UtcNow.AddMilliseconds(10000);
                Log.Info("检测到同一买家的Bot历史残留草稿，准备安全清空后执行新发送任务: buyer="
                    + buyer + ", chars=" + NormalizeEditorText(ownedText).Length);

                var cleared = await RunUiMutationAsync(() =>
                {
                    string latestText;
                    if (DateTime.UtcNow >= cleanupDeadlineUtc || !ReferenceEquals(_ownedDraftCheckpoint, clearingOwner)
                        || !TryGetEditorText(out latestText)
                        || !EditorMatchesExpectedText(latestText, ownedText)
                        || !IsOwnedDraftForBuyer(buyer, latestText)
                        || !FocusEditor())
                    {
                        return false;
                    }

                    // Focus/UIA may have been delayed. Revalidate the exact Bot-owned text
                    // immediately before the destructive key sequence so a late worker cannot
                    // erase a newer Bot draft or a human-authored draft.
                    string postFocusText;
                    if (DateTime.UtcNow >= cleanupDeadlineUtc || !ReferenceEquals(_ownedDraftCheckpoint, clearingOwner)
                        || !TryGetEditorText(out postFocusText)
                        || !EditorMatchesExpectedText(postFocusText, ownedText)
                        || !IsOwnedDraftForBuyer(buyer, postFocusText))
                    {
                        Log.Info("Bot历史残留草稿清理在聚焦后检测到内容已变化，已取消清空: buyer=" + buyer);
                        return false;
                    }
                    PressCtrlA();
                    if (DateTime.UtcNow >= cleanupDeadlineUtc) return false;
                    PressBackspace();
                    Thread.Sleep(120);
                    string afterClear;
                    if (TryGetEditorText(out afterClear)
                        && string.IsNullOrWhiteSpace(NormalizeEditorText(afterClear)))
                    {
                        return true;
                    }

                    // Do not release the durable owner until both UIA and CDP read-backs confirm empty.
                    // Keep the legacy diagnostic wording "UIA文本尚未刷新，交由CDP二次确认" for existing
                    // incident parsers; the following UIA+CDP read-back is stricter than that old path.
                    Log.Info("Bot历史残留草稿已执行清空键序列，UIA文本尚未刷新，交由CDP二次确认并随后执行UIA回读: buyer=" + buyer);
                    return true;
                }, "Bot历史残留草稿清理").ConfigureAwait(false);

                if (!cleared)
                {
                    SetSendFailure("残留草稿清理", "Bot历史残留草稿清空失败，已阻止追加写入");
                    return false;
                }

                var buyerAfterClear = await ReadCurrentBuyerNickAsync().ConfigureAwait(false);
                if (!IsExpectedBuyer(buyer, buyerAfterClear))
                {
                    SetSendFailure("残留草稿清理", "清理后当前会话发生变化；target=" + buyer
                        + ", current=" + buyerAfterClear);
                    return false;
                }

                var after = await ProbeInputboxEmptyAsync("残留草稿清理后确认", CdpQuickProbeTimeoutMs).ConfigureAwait(false);
                if (!after.Completed || !after.IsEmpty)
                {
                    SetSendFailure("残留草稿清理", "清空后CDP未确认输入框为空，禁止盲目追加写入；保留草稿所有权");
                    return false;
                }

                var uiEmpty = await RunUiMutationAsync(() =>
                {
                    string latest;
                    return TryGetEditorText(out latest)
                        && string.IsNullOrWhiteSpace(NormalizeEditorText(latest));
                }, "残留草稿清理后UIA回读", false).ConfigureAwait(false);
                if (!uiEmpty)
                {
                    SetSendFailure("残留草稿清理", "清空后UIA未确认输入框为空，保留草稿所有权并禁止追加写入");
                    return false;
                }
                var cleanupCheckpointPersisted = false;
                lock (_uiMutationLock)
                {
                    if (!ReferenceEquals(_ownedDraftCheckpoint, clearingOwner)
                        || clearingOwner == null
                        || (_activeUiMutationTask != null && !_activeUiMutationTask.IsCompleted)) return false;
                    lock (DraftOwnershipStoreSync)
                    {
                        var persistedOwner = ReadDraftOwner(clearingOwner.Id);
                        if (persistedOwner == null
                            || persistedOwner.UpdatedAtTicks != clearingOwner.UpdatedAtTicks
                            || persistedOwner.Generation != clearingOwner.Generation
                            || !string.Equals(persistedOwner.ContentHash, clearingOwner.ContentHash, StringComparison.Ordinal)
                            || !string.Equals(persistedOwner.InputIdentity, clearingOwner.InputIdentity, StringComparison.Ordinal))
                            return false;
                        var recovery = ReadDraftRecovery(RecoveryId(persistedOwner));
                        if (recovery == null)
                        {
                            recovery = BuildDraftRecovery(persistedOwner);
                            DbHelper.Db.SaveRecordsInTransaction(new System.Collections.Generic.List<object> { recovery });
                            recovery = ReadDraftRecovery(RecoveryId(persistedOwner));
                        }
                        if (recovery != null && SameDraftOwner(persistedOwner, recovery)
                            && PersistDraftRecovery(recovery, "cleanup_verified", string.Empty, 1))
                        {
                            ForgetOwnedDraft();
                            cleanupCheckpointPersisted = true;
                        }
                    }
                }
                if (!cleanupCheckpointPersisted)
                {
                    SetSendFailure("残留草稿清理", "输入框虽已清空，但草稿恢复检查点未能持久化；保留所有权并阻止新答案覆盖");
                    return false;
                }
                Log.Info("同一买家的Bot历史残留草稿已清空并二次确认为空（UIA与CDP双重回读），恢复检查点已持久化，可继续写入新任务: buyer=" + buyer);
                return true;
            }
            catch (Exception ex)
            {
                SetSendFailure("残留草稿清理异常", ex.Message);
                Log.Exception(ex);
                return false;
            }
        }

        private async Task<bool> TrySetPlainTextByCdpAsync(string buyer, string text,
            Func<bool> mayWrite, CancellationToken cancellationToken)
        {
            try
            {
                if (_qn == null || !mayWrite() || !CanStartComposerMutation("CDP写入输入框")) return false;

                var before = await ProbeInputboxEmptyAsync("写入前输入框检查", CdpQuickProbeTimeoutMs).ConfigureAwait(false);
                if (!before.Completed)
                {
                    SetSendDeferred("CDP写入输入框", "写入前无法在CDP预算内确认输入框状态，停止本轮重试");
                    return false;
                }

                if (!mayWrite() || !CanStartComposerMutation("CDP写入输入框")) return false;
                if (!before.IsEmpty)
                {
                    if (CanReuseOwnedDraft(buyer, text)
                        && await RunUiActionAsync(() => HasExpectedDraft(text), "已有草稿严格确认", UiActionTimeoutMs).ConfigureAwait(false))
                    {
                        Log.Info("检测到本次Bot草稿仍在输入框，重试直接复用且不再次追加: buyer=" + buyer);
                        return true;
                    }

                    if (_messageInputTextArea == null)
                        await RefreshChatControlsAsync(false).ConfigureAwait(false);
                    if (!await ClearStaleComposerBeforeNewDraftAsync(buyer, text).ConfigureAwait(false))
                        return false;

                    var afterClear = await ProbeInputboxEmptyAsync("新任务写入前清空确认", CdpQuickProbeTimeoutMs).ConfigureAwait(false);
                    if (!afterClear.Completed || !afterClear.IsEmpty)
                    {
                        SetSendDeferred("CDP写入输入框", "历史Bot草稿清理后无法确认输入框为空，停止本轮重试");
                        return false;
                    }
                }

                if (!mayWrite() || !CanStartComposerMutation("CDP写入输入框")) return false;
                var client = _qn.CDP;
                var writeShopKey = ResolveShopKey();
                if (client == null || !RememberOwnedDraft(buyer, text))
                {
                    SetSendFailure("CDP写入输入框", "CDP会话不可用或无法在写入前持久化精确草稿所有权");
                    return false;
                }

                Log.Info("准备通过CDP写入输入框（独立于UIA租约，写入前已持久化所有权）: buyer=" + buyer);
                var reservedWrite = false;
                string response;
                try
                {
                    response = await client.InsertPinnedTextAsync(buyer, text, dispatch =>
                    {
                        if (cancellationToken.IsCancellationRequested || !mayWrite()
                            || !IsExpectedShopSessionCurrent(client, writeShopKey)) return false;
                        lock (_uiMutationLock)
                        {
                            if (cancellationToken.IsCancellationRequested
                                || !IsExpectedShopSessionCurrent(client, writeShopKey)
                                || !CanStartComposerMutation("CDP写入派发门禁")) return false;
                            _cdpComposerWriteInProgress = true;
                            reservedWrite = true;
                        }
                        // Do not hold the UI lock during a synchronous WebSocket send
                        // or the asynchronous, time-limited CDP response wait.
                        if (cancellationToken.IsCancellationRequested || !mayWrite()
                            || !IsExpectedShopSessionCurrent(client, writeShopKey)) return false;
                        dispatch();
                        return true;
                    }).ConfigureAwait(false);
                }
                finally
                {
                    if (reservedWrite)
                    {
                        lock (_uiMutationLock)
                            _cdpComposerWriteInProgress = false;
                    }
                }

                if (string.IsNullOrWhiteSpace(response) || response == "__QNBOT_SEND_FENCE_REJECTED__")
                {
                    if (LastSendWasDeferred || LastSendWasCancelled) return false;
                    SetSendFailure("CDP写入输入框", "CDP未确认写入命令已完成派发");
                    return false;
                }
                if (!mayWrite()) return false;

                // This is a cheap CDP state check, not a second UIA tree scan. Exact text is
                // checked once by the native-send path immediately before the first send action.
                var writtenProbe = await ProbeInputboxEmptyAsync(
                    "CDP写入后输入框状态确认", CdpQuickProbeTimeoutMs).ConfigureAwait(false);
                if (!writtenProbe.Completed || writtenProbe.IsEmpty)
                {
                    SetSendFailure("CDP写入输入框", "CDP写入后输入框仍为空或状态未知，禁止发送");
                    return false;
                }
                Log.Info("CDP写入命令已返回且输入框非空；跳过重复UIA刷新，进入一次精确草稿确认和发送: buyer=" + buyer);
                return true;
            }
            catch (OperationCanceledException)
            {
                SetSendCancellation("CDP写入输入框", "Generation/发送阶段已取消，禁止继续派发写入");
                return false;
            }
            catch (Exception ex)
            {
                SetSendFailure("CDP写入输入框异常", ex.Message);
                Log.Exception(ex);
                return false;
            }
        }

        private async Task<bool> OpenAndSendText(
            string buyer, string text, string shopKey, Func<bool> preSendGuard, CancellationToken cancellationToken,
            Action<SendDeliveryWatchdog.CapturedPhysicalSend> recordPhysicalAttempt)
        {
            var sendResult = false;
            var writeAttempted = false;
            var physicalAttemptStarted = 0;
            var originalRecordPhysicalAttempt = recordPhysicalAttempt;
            recordPhysicalAttempt = attempt =>
            {
                if (attempt != null)
                {
                    System.Threading.Interlocked.Exchange(ref physicalAttemptStarted, 1);
                    if (originalRecordPhysicalAttempt != null) originalRecordPhysicalAttempt(attempt);
                }
            };
            ResetSendFailure();
            var attemptStartedAt = GetOrCreateAttemptStartedAt(shopKey, buyer, text);
            Func<bool> mayWrite = () =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    SetSendCancellation("发送前答案时效检查", "Generation/发送阶段已取消，禁止继续写入或物理发送");
                    return false;
                }
                // Reuse the canonical stale-answer gate at every irreversible dispatch point.
                // This also preserves the explicit buyer-update reason and completes its attempt lease.
                return VerifyAnswerFreshness(
                    shopKey, buyer, text, attemptStartedAt, "发送前答案时效检查", preSendGuard);
            };
            Action manualReplyObserver = () =>
                KnowledgeLearningService.ObserveManualReplyForLearning(_qn, buyer, text, shopKey);
            try
            {
                Log.Info("自动发送开始: buyer=" + buyer + ", current=" + (_qn.Buyer == null ? "" : _qn.Buyer.Nick));

                cancellationToken.ThrowIfCancellationRequested();
                if (!VerifyAnswerFreshness(shopKey, buyer, text, attemptStartedAt, "写入前答案时效检查", preSendGuard)) return false;
                if (manualReplyObserver != null) manualReplyObserver();
                if (!await VerifyShopIdentityBeforeSendAsync(shopKey).ConfigureAwait(false))
                {
                    SetSendFailure("店铺身份确认", "当前千牛CDP登录身份已变化或无法验证，已阻止写入和发送");
                    return false;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (_qn.Buyer == null || !IsExpectedBuyer(buyer, _qn.Buyer.Nick))
                {
                    if (!await RunCdpActionAsync(() => _qn.OpenChat(buyer), "打开目标买家", CdpActionTimeoutMs).ConfigureAwait(false))
                        return false;
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                    var conv = await _qn.GetCurrentConversationID().ConfigureAwait(false);
                    if (conv != null && conv.Result != null && !string.IsNullOrWhiteSpace(conv.Result.Nick))
                    {
                        _qn.SetActiveConversationByNick(SellerNick,
                            BuyerIdentityAliasService.ResolveInternalNick(SellerNick, conv.Result.Nick), "beforeSend");
                    }
                }

                if (_qn.Buyer == null || !IsExpectedBuyer(buyer, _qn.Buyer.Nick))
                {
                    SetSendFailure("会话确认", "当前会话不是目标买家；target=" + buyer
                        + ", current=" + (_qn.Buyer == null ? "" : _qn.Buyer.Nick));
                    SendDeliveryWatchdog.CancelPending(
                        SellerNick, buyer, text, GetSendFailureReason(), shopKey);
                    return false;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!await VerifyCurrentBuyerAsync(buyer, "写入前会话确认", cancellationToken).ConfigureAwait(false))
                {
                    SendDeliveryWatchdog.CancelPending(
                        SellerNick, buyer, text, GetSendFailureReason(), shopKey);
                    return false;
                }

                if (!VerifyAnswerFreshness(shopKey, buyer, text, attemptStartedAt, "写入前答案时效检查", preSendGuard))
                {
                    SendDeliveryWatchdog.CancelPending(
                        SellerNick, buyer, text, GetSendFailureReason(), shopKey);
                    return false;
                }

                // EnsureSellerDeskBinding can reconstruct a lost ShopId->Desk mapping
                // from the exact active QN/CDP session plus a fresh focus proof and one
                // foreground Desk. ResolveSellerDesk first would return null and short-circuit
                // that recovery path permanently.
                if (!EnsureSellerDeskBinding(false))
                {
                    if (TryDeferUntilTargetSellerActive("发送窗口")) return false;
                    SetSendFailure("发送窗口", "当前店铺尚未取得可验证的千牛窗口绑定");
                    SendDeliveryWatchdog.CancelPending(
                        SellerNick, buyer, text, GetSendFailureReason(), shopKey);
                    return false;
                }
                var sellerDesk = ResolveSellerDesk();
                if (sellerDesk == null)
                {
                    SetSendFailure("发送窗口", "未找到当前卖家对应千牛窗口");
                    SendDeliveryWatchdog.CancelPending(
                        SellerNick, buyer, text, GetSendFailureReason(), shopKey);
                    return false;
                }
                if (!sellerDesk.IsVisible)
                {
                    try { sellerDesk.Show(); } catch (Exception ex) { Log.Info("显示文本发送窗口失败: " + ex.Message); }
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!await RefreshChatControlsAsync(true).ConfigureAwait(false))
                {
                    if (TryDeferUntilTargetSellerActive("UIA扫描")) return false;
                    SendDeliveryWatchdog.CancelPending(
                        SellerNick, buyer, text, GetSendFailureReason(), shopKey);
                    return false;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!VerifyAnswerFreshness(shopKey, buyer, text, attemptStartedAt, "实际写入前门禁", preSendGuard))
                {
                    SendDeliveryWatchdog.CancelPending(SellerNick, buyer, text, GetSendFailureReason(), shopKey);
                    return false;
                }
                writeAttempted = true;
                var setOk = await TrySetPlainTextByCdpAsync(buyer, text, mayWrite, cancellationToken).ConfigureAwait(false);
                if (!setOk)
                {
                    if (!mayWrite())
                        SetSendCancellation("写入输入框", "generation或业务门禁取消，禁止继续发送");
                    await ClearExpectedDraftIfSafeAsync(buyer, text, GetSendFailureReason()).ConfigureAwait(false);
                    SendDeliveryWatchdog.CancelPending(
                        SellerNick, buyer, text, GetSendFailureReason(), shopKey);
                    return false;
                }

                // Exact text is verified once in TrySendTextNativeFirstAsync. Keep only the
                // post-write buyer snapshot here; generation/relevance is rechecked by mayWrite
                // at the actual physical dispatch fence.
                cancellationToken.ThrowIfCancellationRequested();
                if (!await VerifyCurrentBuyerWithoutNavigationAsync(buyer, "发送前会话确认").ConfigureAwait(false))
                {
                    await ClearExpectedDraftIfSafeAsync(buyer, text, GetSendFailureReason()).ConfigureAwait(false);
                    SendDeliveryWatchdog.CancelPending(
                        SellerNick, buyer, text, GetSendFailureReason(), shopKey);
                    return false;
                }
                if (manualReplyObserver != null) manualReplyObserver();
                var watchdogId = SendDeliveryWatchdog.EnsurePending(
                    SellerNick, buyer, text, shopKey);
                if (string.IsNullOrWhiteSpace(watchdogId))
                {
                    SetSendCancellation("发送监控检查点", "发送监控检查点无法持久化，已阻止物理发送以避免重启后丢失结果核验");
                    await ClearExpectedDraftIfSafeAsync(buyer, text, GetSendFailureReason()).ConfigureAwait(false);
                    return false;
                }
                var sendStart = DateTime.Now;
                sendResult = await TrySendTextNativeFirstAsync(
                    buyer, text, sendStart, shopKey, watchdogId, manualReplyObserver, mayWrite, recordPhysicalAttempt, cancellationToken).ConfigureAwait(false);
                if (!sendResult && string.IsNullOrWhiteSpace(LastSendFailureReason))
                {
                    SetSendFailure("发送确认", "发送主按钮动作后未确认消息真实回显");
                }
                if (sendResult)
                {
                    CompleteAttemptLease(shopKey, buyer, text);
                    if (_ownedDraftCheckpoint != null)
                    {
                        try
                        {
                            var recovery = ReadDraftRecovery(RecoveryId(_ownedDraftCheckpoint));
                            if (recovery != null)
                            {
                                PersistDraftRecovery(recovery, "delivered", string.Empty, 0);
                                var committed = ReadDraftRecovery(recovery.Id);
                                if (committed != null && committed.State == "delivered")
                                    ForgetOwnedDraft();
                                else
                                    Log.ErrorWithMaxCount("Bot发送已确认，但草稿交付终态未能持久化；保留所有权供后续物理证据复核。", 10);
                            }
                        }
                        catch (Exception recoveryError)
                        {
                            // A durable recovery bookkeeping failure must never turn a confirmed
                            // physical delivery into a reported send failure or a duplicate retry.
                            Log.ErrorWithMaxCount("Bot发送已确认，但草稿交付检查点更新失败；保留所有权并维持发送成功: "
                                + recoveryError.GetType().Name, 10);
                        }
                    }
                }
                else
                {
                    await ClearExpectedDraftIfSafeAsync(buyer, text, GetSendFailureReason()).ConfigureAwait(false);
                    // If every path stopped before a durable physical-dispatch marker,
                    // close the pre-send checkpoint instead of generating a false timeout.
                    SendDeliveryWatchdog.CancelPending(
                        SellerNick, buyer, text, GetSendFailureReason(), shopKey);
                }
                Log.Info("自动发送完成: result=" + sendResult + ", buyer=" + buyer
                    + ", method=CDP页面按钮+HWND安全消息+UIA安全回退, failure="
                    + (sendResult ? string.Empty : GetSendFailureReason()));
            }
            catch (OperationCanceledException)
            {
                SetSendCancellation("自动发送取消", "generation已失效，立即停止未提交发送");
                if (writeAttempted)
                    await ClearExpectedDraftIfSafeAsync(buyer, text, GetSendFailureReason()).ConfigureAwait(false);
                SendDeliveryWatchdog.CancelPending(SellerNick, buyer, text, GetSendFailureReason(), shopKey);
                return false;
            }
            catch (Exception ex)
            {
                SetSendFailure("自动发送异常", ex.Message);
                if (writeAttempted)
                    await ClearExpectedDraftIfSafeAsync(buyer, text, GetSendFailureReason()).ConfigureAwait(false);
                SendDeliveryWatchdog.CancelPending(
                        SellerNick, buyer, text, GetSendFailureReason(), shopKey);
                Log.Exception(ex);
                sendResult = false;
            }
            finally
            {
                // Only a no-dispatch UIA lease collision is resumable. Once any physical
                // attempt has been captured, the delivery watchdog owns the outcome and this
                // wrapper must never replay the same text.
                if (!sendResult
                    && System.Threading.Volatile.Read(ref physicalAttemptStarted) == 0
                    && LastSendWasDeferred
                    && !LastSendWasCancelled
                    && !LastSendWasIndeterminate
                    && IsUiMutationLeaseBusyFailure(LastSendFailureReason))
                {
                    LastSendWasUiLeaseBusy = true;
                    Log.Info("自动发送已标记为可恢复UIA租约等待任务: buyer=" + buyer
                        + ", reason=" + GetSendFailureReason());
                }
            }
            return sendResult;
        }

        private static bool IsUiMutationLeaseBusyFailure(string reason)
        {
            reason = reason ?? string.Empty;
            return reason.IndexOf("上一条UIA读写操作", StringComparison.Ordinal) >= 0
                || reason.IndexOf("上一条UIA草稿修改", StringComparison.Ordinal) >= 0
                || reason.IndexOf("UIA输入框读取超时或仍被旧操作占用", StringComparison.Ordinal) >= 0
                || reason.IndexOf("旧操作继续隔离，禁止并发UIA调用", StringComparison.Ordinal) >= 0
                || reason.IndexOf("旧任务仍隔离且禁止并发输入框操作", StringComparison.Ordinal) >= 0
                || reason.IndexOf("UIA操作租约仍在后台退出", StringComparison.Ordinal) >= 0;
        }
    }
}
