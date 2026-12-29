using Bot.Knowledge;
using Bot.ChromeNs;
using DbEntity.Response;
using DbEntity;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bot.Automation.ChatDeskNs;
using Bot.ChatRecord;
using Newtonsoft.Json;
using BotLib;
using Bot.ShopScope;

namespace Bot.ChromeNs
{
    public partial class QN
    {
        public event EventHandler<BuyerSwitchedEventArgs> EvBuyerSwitched;
        public event EventHandler<SellerSwitchedEventArgs> EvSellerSwitched;
        public event EventHandler<MessageNotifyEventArgs> EvMessageNotity;
        public event EventHandler<RecieveNewMessageEventArgs> EvRecieveNewMessage;
        public event EventHandler<ShopRobotReceriveNewMessageEventArgs> EvShopRobotReceriveNewMessage;
        public static HashSet<QN> QNSet { get; set; }
        private static readonly object QNSetLock = new object();
        private static readonly AsyncLocal<int> ShopOwnerSendHandoffDepth = new AsyncLocal<int>();
        public string QnVersion { get; set; }

        private CDPClient cdp;
        public CDPClient CDP
        {
            get { return cdp; }
            set
            {
                // 千牛新版会同时打开多个 recent.html / iframe，多个 WebSocket session 会重复初始化。
                // 旧代码先把 cdp 字段替换成新对象，再 -= 事件，导致旧 CDP 事件没有真正解绑，
                // 后续同一个买家第二条消息可能由旧 session 触发、却用新 session 发送，表现为 Bot 右侧有答案但千牛未发送。
                if (cdp != null)
                {
                    cdp.EvBuyerSwitched -= Cdp_EvBuyerSwitched;
                    cdp.EvMessageNotity -= Cdp_EvMessageNotity;
                    cdp.EvRecieveNewMessage -= Cdp_EvRecieveNewMessage;
                    cdp.EvSellerSwitched -= Cdp_EvSellerSwitched;
                    cdp.EvShopRobotReceriveNewMessage -= Cdp_EvShopRobotReceriveNewMessage;
                }

                cdp = value;
                if (cdp == null) return;

                cdp.EvBuyerSwitched -= Cdp_EvBuyerSwitched;
                cdp.EvMessageNotity -= Cdp_EvMessageNotity;
                cdp.EvRecieveNewMessage -= Cdp_EvRecieveNewMessage;
                cdp.EvSellerSwitched -= Cdp_EvSellerSwitched;
                cdp.EvShopRobotReceriveNewMessage -= Cdp_EvShopRobotReceriveNewMessage;

                cdp.EvBuyerSwitched += Cdp_EvBuyerSwitched;
                cdp.EvMessageNotity += Cdp_EvMessageNotity;
                cdp.EvRecieveNewMessage += Cdp_EvRecieveNewMessage;
                cdp.EvSellerSwitched += Cdp_EvSellerSwitched;
                cdp.EvShopRobotReceriveNewMessage += Cdp_EvShopRobotReceriveNewMessage;
            }
        }

        private LocalUser _seller;
        public LocalUser Seller
        {
            get { return _seller; }
            set { _seller = value; }
        }

        public QNRpa rpa;
        public QNRpa Rpa { get { return rpa; } }
        public Conversation Buyer { get; set; }

        private readonly object _sellerEchoLock = new object();
        private sealed class SellerEchoEntry
        {
            public string ShopKey;
            public string Buyer;
            public string Text;
            public DateTime ReceivedAt;
            public long SortValue;
            public DateTime? SourceMessageLatestTime;
        }
        private const int MaxRecentSellerEchoes = 512;
        private static readonly TimeSpan SellerEchoRetention = TimeSpan.FromMinutes(20);
        private readonly Queue<SellerEchoEntry> _recentSellerEchoes = new Queue<SellerEchoEntry>();
        private readonly SemaphoreSlim _incomingMessageGate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _sendGate = new SemaphoreSlim(1, 1);
        private long _sendGateHeldSinceUtcTicks;
        // Idle-only probes should yield even during the first second of a send.
        internal bool IsReliableSendBusy { get { return _sendGate.CurrentCount == 0; } }
        private const int ReliableSendSettleMs = 300;
        internal const int ReliableSendBudgetSeconds = 45;
        // A timed-out UIA COM cleanup worker may remain isolated after CoCancelCall fails.
        // Keep the generation alive while the send gate is released and the worker exits.
        internal const int UiLeaseRecoveryBudgetSeconds = 20 * 60;

        internal long CurrentSendGateHeldSeconds
        {
            get
            {
                var since = Interlocked.Read(ref _sendGateHeldSinceUtcTicks);
                if (since <= 0) return 0;
                return Math.Max(0, (DateTime.UtcNow.Ticks - since) / TimeSpan.TicksPerSecond);
            }
        }
        private const int ActiveBuyerConfirmDeadlineMs = 9000;
        private const int ActiveBuyerConfirmPollMs = 250;
        // Seller echoes may be repeated by several injected pages. Keep their transport-level
        // dedupe separate from buyer business ownership so a malformed/non-business duplicate page
        // can never consume a buyer key before the authoritative processing path claims it.
        private readonly IncomingMessageDeduplicator _incomingMessageDeduplicator = new IncomingMessageDeduplicator(2000);
        // This is the single side-effect claim for buyer messages. Duplicate CDP pages are forwarded
        // into the authoritative QN instance, and only the path that reaches this ledger first may
        // enqueue/order-route the buyer event. Background recovery consults the same ledger.
        // Shared across all QN wrappers in this process. The canonical timeline key includes
        // ShopKey and survives live/history transport ID changes, so two wrappers cannot
        // independently route the same buyer message into duplicate order/reply workflows.
        private static readonly IncomingMessageDeduplicator _handledBuyerMessageDeduplicator =
            new IncomingMessageDeduplicator(40000);
        private readonly DateTime _messageSafetyStartedAt = DateTime.Now;
        private readonly VisionRequestService _visionRequestService = new VisionRequestService();
        private readonly BuyerMessageBurstCoordinator _buyerMessageBurstCoordinator;

        public static QN CurQN = null;

        static QN()
        {
            QNSet = new HashSet<QN>();
        }

        public QN(LocalUser seller)
        {
            this._seller = seller;
            this.rpa = new QNRpa(this);
            this._buyerMessageBurstCoordinator = new BuyerMessageBurstCoordinator(ProcessBuyerBurstAsync);
            QNRpa.InitializeDraftRecoveryMonitor();
            // One low-frequency scheduler per stable ShopKey. Resolve the identity
            // through the same profile path used by GetByShopIdentity; never key a timer
            // by the mutable seller nickname.
            try
            {
                if (seller != null)
                    ShopProductCatalogService.EnsureScheduled(
                        ShopContextLocator.ResolveRuntimeBySellerIdentity(seller));
            }
            catch (Exception ex)
            {
                // Scheduling is optional; an unresolved/ambiguous identity must not
                // prevent a valid Qianniu connection from being constructed.
                Log.Info("店铺商品周期更新未安排: identity resolution failed; type="
                    + ex.GetType().Name);
            }
        }

        internal async Task SweepPersistedDraftAsync(BotDraftRecoveryRow row)
        {
            if (row == null || rpa == null || _buyerMessageBurstCoordinator == null) return;
            if (!await _sendGate.WaitAsync(0).ConfigureAwait(false)) return;
            try
            {
                var shop = ShopContextLocator.ResolveRuntimeByShopId(row.ShopKey);
                if (shop == null) return;
                using (ShopSettingsScope.Enter(shop))
                {
                    string reason;
                    if (!ReferenceEquals(FindAuthoritativeShopSendOwner(row.ShopKey), this)
                        || !IsCurrentShopScopeValidForSend(out reason)) return;
                    await rpa.ResumePersistedDraftAsync(row, _buyerMessageBurstCoordinator).ConfigureAwait(false);
                }
            }
            finally { _sendGate.Release(); }
        }

        public async Task<bool> SendTextAsync(string buyer, string text, Func<bool> preSendGuard = null, CancellationToken cancellationToken = default(CancellationToken))
        {
            return await SendTextCoreAsync(buyer, text, preSendGuard, cancellationToken, null);
        }

        private async Task<bool> SendTextCoreAsync(string buyer, string text, Func<bool> preSendGuard,
            CancellationToken cancellationToken, Action<Func<bool>> bindDeliveryProof)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var originalGuard = preSendGuard;
            if (cancellationToken.CanBeCanceled)
                preSendGuard = () => !cancellationToken.IsCancellationRequested
                    && (originalGuard == null || originalGuard());
            var comparison = String.Compare(QnVersion, "9.19.06N", StringComparison.OrdinalIgnoreCase);
            if (comparison < 0)
            {
                SendDeliveryWatchdog.CapturedPhysicalSend physicalAttempt = null;
                Func<bool> hasDeliveryProof = () => SendDeliveryWatchdog.IsCapturedPhysicalSendDelivered(physicalAttempt);
                bindDeliveryProof?.Invoke(hasDeliveryProof);

                ShopContext shop;
                try { shop = ShopContextLocator.ResolveRuntimeBySeller(this); }
                catch
                {
                    rpa.SetSendFailure("旧版发送店铺身份确认", "无法解析当前QN的唯一ShopKey，已阻止旧版接口发送");
                    return false;
                }
                var client = CDP;
                var server = MyWebSocketServer.WSocketSvrInst;
                if (shop == null || client == null || server == null
                    || !await rpa.VerifyShopIdentityBeforeSendAsync(shop.ShopKey).ConfigureAwait(false)
                    || !ReferenceEquals(CDP, client))
                {
                    rpa.SetSendFailure("旧版发送店铺身份确认", "当前CDP不是该ShopKey的权威登录会话，已阻止旧版接口发送");
                    return false;
                }

                Func<Action, bool> dispatchFence;
                try
                {
                    dispatchFence = KnowledgeEngineV2Repository.CreateSendDispatchFence(shop.ShopKey,
                        preSendGuard == null ? (Func<bool>)null : () => IsPreSendGuardSatisfied(preSendGuard, "旧版接口发送"));
                }
                catch { dispatchFence = null; }
                if (dispatchFence == null)
                {
                    rpa.SetSendCancellation("旧版接口发送", "知识版本或业务状态无法确认");
                    return false;
                }

                var seller = Seller == null ? string.Empty : (Seller.Nick ?? string.Empty).Trim();
                var now = DateTime.Now;
                var watchdogId = SendDeliveryWatchdog.ExpectDelivery(
                    seller, buyer, null, text, null, now, now,
                    force: true, shopKey: shop.ShopKey)
                    ? SendDeliveryWatchdog.EnsurePending(seller, buyer, text, shop.ShopKey)
                    : null;
                if (string.IsNullOrWhiteSpace(watchdogId))
                {
                    rpa.SetSendCancellation("旧版接口发送监控检查点", "发送前监控检查点无法持久化，已阻止旧版接口发送");
                    return false;
                }

                try
                {
                    var response = await client.SendPinnedTimiMsgAsync(buyer, text, dispatch =>
                    {
                        if (!ReferenceEquals(CDP, client) || client.IsInvalidated || client.IsShopIdentityRetired
                            || !server.IsAuthoritativeShopSession(shop.ShopKey, client.SessionId)) return false;

                        // The physical checkpoint must precede the transport action, not
                        // the response. A crash/echo while awaiting the response must be
                        // recoverable and must never create an untracked second send.
                        var issued = false;
                        var allowed = dispatchFence(() =>
                        {
                            // Cancellation may arrive while CDP or the corpus fence waits.
                            // Read the token here without running a business callback under the fence.
                            if (cancellationToken.IsCancellationRequested) return;
                            if (!SendDeliveryWatchdog.TryCapturePhysicalSendStarted(
                                seller, buyer, text, shop.ShopKey, watchdogId, out var captured))
                                return;
                            physicalAttempt = captured;
                            // Persistence can also outlive cancellation. The rejected-fence
                            // path retires this exact checkpoint if nothing went to transport.
                            if (cancellationToken.IsCancellationRequested) return;
                            dispatch();
                            issued = true;
                        });
                        return allowed && issued;
                    }).ConfigureAwait(false);
                    if (response == "__QNBOT_SEND_FENCE_REJECTED__")
                    {
                        // This sentinel means the transport did not issue the request.
                        if (physicalAttempt != null && !SendDeliveryWatchdog.TryCancelRejectedPhysicalSend(physicalAttempt))
                        {
                            rpa.SetSendIndeterminate("旧版接口发送检查点", "未能撤销物理发送检查点，禁止重复发送");
                            return false;
                        }
                        if (physicalAttempt == null)
                            SendDeliveryWatchdog.CancelPending(seller, buyer, text, "旧版发送版本复核拒绝", shop.ShopKey, watchdogId);
                        rpa.SetSendCancellation("旧版接口发送", "知识或会话已变更，禁止重试");
                        return false;
                    }
                    if (physicalAttempt == null)
                    {
                        SendDeliveryWatchdog.CancelPending(seller, buyer, text, "旧版发送未进入物理动作", shop.ShopKey, watchdogId);
                        rpa.SetSendCancellation("旧版接口发送", "未进入物理发送动作");
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    if (physicalAttempt != null)
                        rpa.SetSendIndeterminate("旧版接口发送", "提交结果不确定：" + ex.GetType().Name);
                    else
                    {
                        SendDeliveryWatchdog.CancelPending(
                            seller, buyer, text, "旧版SendSmartTipMsg执行异常：" + ex.GetType().Name, shop.ShopKey, watchdogId);
                        rpa.SetSendCancellation("旧版接口发送", "发送动作尚未执行");
                    }
                    return false;
                }

                // The legacy smart-tip API has no verified delivery-ack schema.
                // Only the source-validated observer's durable terminal for this
                // physical generation can prove delivery. A text cache cannot.
                if (hasDeliveryProof())
                {
                    BotConnectionDiagnostics.RecordSendAttempt(true, "旧版接口卖家回显确认");
                    return true;
                }
                rpa.SetSendIndeterminate("旧版接口发送结果不确定", "等待真实卖家回显，禁止盲目重试");
                return false;
            }
            else
            {
                return await rpa.SendTextWithDeliveryProofAsync(buyer, text, preSendGuard, cancellationToken, bindDeliveryProof);
            }
        }


        public Task<bool> SendTextWithRetryAsync(string buyer, string text, int retryCount = 1)
        {
            return SendTextWithRetryAsync(buyer, text, retryCount, CancellationToken.None);
        }

        public async Task<bool> SendTextWithRetryAsync(
            string buyer,
            string text,
            int retryCount,
            CancellationToken cancellationToken,
            Func<bool> preSendGuard = null)
        {
            return await SendTextWithRetryAsync(
                buyer, text, retryCount, cancellationToken, preSendGuard, null).ConfigureAwait(false);
        }

        // This callback is per invocation and must follow any exact-shop owner handoff.
        // Reading shared RPA state after the send gate was released races another send.
        private async Task<bool> SendTextWithRetryAsync(string buyer, string text, int retryCount,
            CancellationToken cancellationToken, Func<bool> preSendGuard, Action onIndeterminate)
        {
            var callerToken = cancellationToken;
            var uiLeaseRecoveryDeadlineUtc = DateTime.UtcNow.AddSeconds(UiLeaseRecoveryBudgetSeconds);
            const int maxUiLeaseRecoveryAttempts = 2;
            var uiLeaseRecoveryAttempts = 0;

            while (true)
            {
                // Only the core path that held the send gate can nominate a retry.
                // Do not read or clear another send's mutable RPA diagnostics after release.
                QNRpa recoveryRpa = null;
                var recoveryWaitForActiveSeller = false;
                Action<QNRpa> captureRecoveryOwner = owner => recoveryRpa = owner;
                var attemptIndeterminate = false;
                Action reportIndeterminate = () =>
                {
                    attemptIndeterminate = true;
                    onIndeterminate?.Invoke();
                };
                using (var sendBudget = CancellationTokenSource.CreateLinkedTokenSource(callerToken))
                {
                    sendBudget.CancelAfter(TimeSpan.FromSeconds(ReliableSendBudgetSeconds));
                    try
                    {
                        var result = await SendTextWithRetryCoreAsync(
                            buyer, text, retryCount, sendBudget.Token, preSendGuard, reportIndeterminate,
                            owner =>
                            {
                                captureRecoveryOwner(owner);
                                recoveryWaitForActiveSeller = owner != null && owner.LastSendWasActiveSellerDeferred;
                            }).ConfigureAwait(false);
                        if (result) return true;
                        if (recoveryRpa == null && sendBudget.IsCancellationRequested
                            && !callerToken.IsCancellationRequested && !attemptIndeterminate)
                        {
                            Log.Info("发送阶段预算超时；已停止本轮重试，持久化草稿恢复监控接管");
                        }
                    }
                    catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
                    {
                        if (recoveryRpa == null && !attemptIndeterminate)
                            Log.Info("发送阶段预算超时；Generation仍有效，已停止本轮重试");
                    }
                }

                if (recoveryRpa == null || attemptIndeterminate || callerToken.IsCancellationRequested)
                    return false;
                var remainingWait = uiLeaseRecoveryDeadlineUtc - DateTime.UtcNow;
                if (uiLeaseRecoveryAttempts >= maxUiLeaseRecoveryAttempts || remainingWait <= TimeSpan.Zero)
                {
                    Log.Info("UIA操作租约恢复次数或等待预算耗尽；停止重试，保留草稿恢复检查点");
                    return false;
                }

                uiLeaseRecoveryAttempts++;
                var activeSellerDeferred = recoveryWaitForActiveSeller;
                if (activeSellerDeferred)
                {
                    Log.Info("自动发送因目标店铺尚无真实前台证明而延期：已释放发送锁，等待该ShopId/CDP会话获得焦点/前台Desk证明后再恢复。buyerRef="
                        + MyWebSocketServer.DiagnosticRef("buyer", buyer)
                        + ", attempt=" + uiLeaseRecoveryAttempts + "/" + maxUiLeaseRecoveryAttempts
                        + ", remainingMs=" + (long)remainingWait.TotalMilliseconds);
                }
                else
                {
                    Log.Info("自动发送因旧UIA/COM操作占用而延期：已释放发送锁，等待UIA租约退出后重新验证买家与Generation再恢复。buyerRef="
                        + MyWebSocketServer.DiagnosticRef("buyer", buyer)
                        + ", attempt=" + uiLeaseRecoveryAttempts + "/" + maxUiLeaseRecoveryAttempts
                        + ", remainingMs=" + (long)remainingWait.TotalMilliseconds);
                }

                var ready = activeSellerDeferred
                    ? await recoveryRpa.WaitForActiveSellerSessionAsync(callerToken, remainingWait).ConfigureAwait(false)
                    : await recoveryRpa.WaitForUiMutationIdleAsync(callerToken, remainingWait).ConfigureAwait(false);
                if (!ready || callerToken.IsCancellationRequested)
                    return false;

                // Both paths release _sendGate before waiting. Revalidate the generation
                // and buyer before reacquiring; the core path checks again at every write
                // and physical-dispatch fence.
                var generationStillCurrent = activeSellerDeferred
                    ? IsPreSendGuardSatisfied(preSendGuard, "目标店铺前台证明恢复后")
                    : IsPreSendGuardSatisfied(preSendGuard, "UIA租约释放后恢复");
                if (!generationStillCurrent)
                    return false;
                Log.Info(activeSellerDeferred
                    ? "目标店铺已取得真实前台证明，可靠发送将以新的45秒预算重新进入并复核买家/草稿"
                    : "UIA操作租约已释放，可靠发送将以新的45秒预算重新进入并复核输入框草稿");
            }
        }

        private async Task<bool> SendTextWithRetryCoreAsync(
            string buyer,
            string text,
            int retryCount,
            CancellationToken cancellationToken,
            Func<bool> preSendGuard, Action onIndeterminate, Action<QNRpa> onUiLeaseDeferred)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var shopOwnerHandoffDepth = ShopOwnerSendHandoffDepth.Value;
            var scopedShop = ShopSettingsScope.Current;
            var expectedShopKey = scopedShop == null
                ? string.Empty
                : (scopedShop.ShopKey ?? string.Empty).Trim();
            if (expectedShopKey.Length > 0 && shopOwnerHandoffDepth < 1)
            {
                var owner = FindAuthoritativeShopSendOwner(expectedShopKey);
                if (owner != null && !ReferenceEquals(owner, this))
                {
                    var handoff = await TryHandoffToAuthoritativeShopQnAsync(
                        owner, expectedShopKey, buyer, text, retryCount,
                        cancellationToken, preSendGuard, shopOwnerHandoffDepth, onIndeterminate).ConfigureAwait(false);
                    if (handoff.HasValue) return handoff.Value;
                }
            }

            const string segmentToken = "{分段符}";
            if (!string.IsNullOrEmpty(text) && text.IndexOf(segmentToken, StringComparison.Ordinal) >= 0)
            {
                var segments = text.Split(new[] { segmentToken }, StringSplitOptions.None)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .ToList();
                if (segments.Count == 0) return false;
                using (SendDeliveryWatchdog.BeginSegmentTraceSource(
                    scopedShop, Seller == null ? string.Empty : Seller.Nick, buyer, text))
                {
                    for (var segmentIndex = 0; segmentIndex < segments.Count; segmentIndex++)
                    {
                        var segment = segments[segmentIndex];
                        Log.Info("分段自动发送: buyer=" + buyer + ", segment=" + (segmentIndex + 1) + "/" + segments.Count);
                        // If another segment was already sent, never nominate the entire
                        // multi-part message for replay; only the first segment may do so.
                        if (!await SendTextWithRetryCoreAsync(buyer, segment, retryCount, cancellationToken,
                            preSendGuard, onIndeterminate, segmentIndex == 0 ? onUiLeaseDeferred : null))
                            return false;
                        if (segmentIndex + 1 < segments.Count) await Task.Delay(220, cancellationToken);
                    }
                }
                return true;
            }

            text = BotMessageSuffixService.Apply(
                Seller == null ? string.Empty : Seller.Nick,
                text);

            var sendGateWaitAt = DateTime.UtcNow;
            await _sendGate.WaitAsync(cancellationToken);
            var sendGateAcquiredAt = DateTime.UtcNow;
            var sendGateHeld = true;
            var sendSucceeded = false;
            long sendGateHeldMs = 0;
            Interlocked.Exchange(ref _sendGateHeldSinceUtcTicks, sendGateAcquiredAt.Ticks);
            var sendGateWaitMs = (long)(sendGateAcquiredAt - sendGateWaitAt).TotalMilliseconds;
            if (sendGateWaitMs >= 2000)
            {
                Log.Info("可靠发送等待锁耗时较长: buyerRef="
                    + MyWebSocketServer.DiagnosticRef("buyer", buyer)
                    + ", waitMs=" + sendGateWaitMs);
            }
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                // A long wait behind another buyer's native send can outlive the CDP wrapper
                // that originally received this message. Re-resolve only the exact ShopKey
                // after the gate is acquired; never borrow the globally active QN.
                if (expectedShopKey.Length > 0 && shopOwnerHandoffDepth < 1)
                {
                    var currentOwner = FindAuthoritativeShopSendOwner(expectedShopKey);
                    if (currentOwner != null && !ReferenceEquals(currentOwner, this))
                    {
                        ReleaseSendGate(ref sendGateHeld, sendGateAcquiredAt, ref sendGateHeldMs);
                        var handoff = await TryHandoffToAuthoritativeShopQnAsync(
                            currentOwner, expectedShopKey, buyer, text, retryCount,
                            cancellationToken, preSendGuard, shopOwnerHandoffDepth, onIndeterminate).ConfigureAwait(false);
                        if (handoff.HasValue) return handoff.Value;
                        rpa.SetSendFailure("同ShopKey权威会话转交", "转交期间本店权威会话再次变化，已停止发送");
                        return false;
                    }
                }

                rpa.ResetSendFailure();
                if (!IsPreSendGuardSatisfied(preSendGuard, "等待发送锁后")) return false;
                string shopScopeReason;
                shopScopeReason = await WaitForCurrentShopAuthorityAsync(
                    cancellationToken, 5000, "发送").ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(shopScopeReason))
                {
                    var replacement = expectedShopKey.Length == 0 || shopOwnerHandoffDepth >= 1
                        ? null
                        : FindAuthoritativeShopSendOwner(expectedShopKey);
                    if (replacement != null && !ReferenceEquals(replacement, this))
                    {
                        ReleaseSendGate(ref sendGateHeld, sendGateAcquiredAt, ref sendGateHeldMs);
                        var handoff = await TryHandoffToAuthoritativeShopQnAsync(
                            replacement, expectedShopKey, buyer, text, retryCount,
                            cancellationToken, preSendGuard, shopOwnerHandoffDepth, onIndeterminate).ConfigureAwait(false);
                        if (handoff.HasValue) return handoff.Value;
                        rpa.SetSendFailure("同ShopKey权威会话转交", "转交期间本店权威会话再次变化，已停止发送");
                        return false;
                    }
                    rpa.SetSendFailure("发送ShopKey作用域确认", shopScopeReason);
                    return false;
                }
                if (!IsCurrentShopScopeValidForSend(out shopScopeReason))
                {
                    var replacement = expectedShopKey.Length == 0 || shopOwnerHandoffDepth >= 1
                        ? null
                        : FindAuthoritativeShopSendOwner(expectedShopKey);
                    if (replacement != null && !ReferenceEquals(replacement, this))
                    {
                        ReleaseSendGate(ref sendGateHeld, sendGateAcquiredAt, ref sendGateHeldMs);
                        var handoff = await TryHandoffToAuthoritativeShopQnAsync(
                            replacement, expectedShopKey, buyer, text, retryCount,
                            cancellationToken, preSendGuard, shopOwnerHandoffDepth, onIndeterminate).ConfigureAwait(false);
                        if (handoff.HasValue) return handoff.Value;
                        rpa.SetSendFailure("同ShopKey权威会话转交", "转交期间本店权威会话再次变化，已停止发送");
                        return false;
                    }
                    rpa.SetSendFailure("发送ShopKey作用域确认", shopScopeReason);
                    return false;
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsPreSendGuardSatisfied(preSendGuard, "会话激活前")) return false;
                if (!await EnsureActiveBuyerForSendAsync(buyer, cancellationToken))
                {
                    rpa.SetSendFailure("会话确认", "无法确认目标买家会话");
                    return false;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!IsCurrentShopScopeValidForSend(out shopScopeReason))
                {
                    var replacement = expectedShopKey.Length == 0 || shopOwnerHandoffDepth >= 1
                        ? null
                        : FindAuthoritativeShopSendOwner(expectedShopKey);
                    if (replacement != null && !ReferenceEquals(replacement, this))
                    {
                        ReleaseSendGate(ref sendGateHeld, sendGateAcquiredAt, ref sendGateHeldMs);
                        var handoff = await TryHandoffToAuthoritativeShopQnAsync(
                            replacement, expectedShopKey, buyer, text, retryCount,
                            cancellationToken, preSendGuard, shopOwnerHandoffDepth, onIndeterminate).ConfigureAwait(false);
                        if (handoff.HasValue) return handoff.Value;
                        rpa.SetSendFailure("同ShopKey权威会话转交", "转交期间本店权威会话再次变化，已停止发送");
                        return false;
                    }
                    rpa.SetSendFailure("发送ShopKey作用域复核", shopScopeReason);
                    return false;
                }
                if (!IsPreSendGuardSatisfied(preSendGuard, "首次发送"))
                    return false;
                var sendStartedAt = DateTime.Now;
                Func<bool> currentDeliveryProof = null;
                Action<Func<bool>> bindDeliveryProof = proof => currentDeliveryProof = proof;
                Func<bool> hasDeliveryProof = () => currentDeliveryProof != null && currentDeliveryProof();
                var ok = await SendTextCoreAsync(buyer, text, preSendGuard, cancellationToken, bindDeliveryProof);
                if (!ok && rpa.LastSendWasDeferred)
                {
                    // Capture eligibility while this exact invocation still owns _sendGate.
                    // A later internal retry cannot nominate replay after an earlier dispatch.
                    if (rpa.LastSendWasUiLeaseBusy)
                    {
                        // Existing UIA lease recovery path; callback remains outside the send lock.
                    }
                    else if (rpa.LastSendWasActiveSellerDeferred)
                    {
                        // Wait for exact seller foreground proof; no draft write or physical send occurred.
                    }
                    if (rpa.LastSendWasUiLeaseBusy || rpa.LastSendWasActiveSellerDeferred)
                        onUiLeaseDeferred?.Invoke(rpa);
                    Log.Info("自动发送在未发生物理派发前安全延期: buyer=" + buyer
                        + ", activeSellerDeferred=" + rpa.LastSendWasActiveSellerDeferred
                        + ", reason=" + rpa.GetSendFailureReason());
                    return false;
                }
                if (!ok && rpa.LastSendWasCancelled)
                {
                    Log.Info("自动发送因发送前会话状态门禁取消，禁止重试: buyer=" + buyer
                        + ", reason=" + rpa.GetSendFailureReason());
                    return false;
                }
                if (!ok && rpa.LastSendWasIndeterminate)
                {
                    onIndeterminate?.Invoke();
                    if (await WaitForSellerEchoGraceAsync(hasDeliveryProof, 2800, cancellationToken))
                    {
                        rpa.ResetSendFailure();
                        ok = true;
                        Log.Info("发送动作结果不确定，但已从本店当前/旧QN会话收到精确卖家回显，按真实送达处理: buyer=" + buyer);
                    }
                    else
                    {
                        Log.Error("发送动作结果不确定，已禁止自动重试以避免重复消息；保留SendDeliveryWatchdog等待提交/回显核验: buyer="
                            + buyer + ", reason=" + rpa.GetSendFailureReason());
                        return false;
                    }
                }
                if (!ok && await WaitForSellerEchoGraceAsync(hasDeliveryProof, 900, cancellationToken))
                {
                    rpa.ResetSendFailure();
                    ok = true;
                    Log.Info("自动发送动作结果未确认，但已收到同买家同文本卖家回显，按真实送达处理并取消重试: buyer="
                        + buyer + ", text=" + text);
                }

                var retry = Math.Max(0, retryCount);
                for (var i = 0; !ok && i < retry; i++)
                {
                    Log.Info("自动发送失败，准备重试第" + (i + 1) + "次。buyer=" + buyer
                        + ", reason=" + rpa.GetSendFailureReason() + ", text=" + text);
                    cancellationToken.ThrowIfCancellationRequested();
                    rpa.InvalidateChatControls();
                    await Task.Delay(1800, cancellationToken);

                    // Seller echo is the source of truth. It can arrive after UIA timed out but
                    // before this retry window ends; sending again would create a duplicate.
                    if (hasDeliveryProof())
                    {
                        rpa.ResetSendFailure();
                        ok = true;
                        Log.Info("重试前已收到同买家同文本卖家回显，按真实送达处理并取消重复发送: buyer="
                            + buyer + ", text=" + text);
                        break;
                    }

                    if (StopForUnattributedSellerEcho(buyer, text, sendStartedAt))
                    {
                        onIndeterminate?.Invoke();
                        return false;
                    }

                    shopScopeReason = await WaitForCurrentShopAuthorityAsync(
                        cancellationToken, 3000, "重试发送").ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(shopScopeReason))
                    {
                        rpa.SetSendFailure("重试ShopKey作用域复核", shopScopeReason);
                        return false;
                    }
                    if (!await EnsureActiveBuyerForSendAsync(buyer, cancellationToken))
                    {
                        rpa.SetSendFailure("重试会话确认", "无法确认目标买家会话");
                        return false;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsCurrentShopScopeValidForSend(out shopScopeReason))
                    {
                        rpa.SetSendFailure("重试ShopKey作用域复核", shopScopeReason);
                        return false;
                    }
                    // Shop authority and buyer activation can take several seconds.
                    // An echo arriving during those awaits still confirms the first send.
                    if (hasDeliveryProof())
                    {
                        rpa.ResetSendFailure();
                        ok = true;
                        Log.Info("重试会话确认期间收到卖家回显，取消重复发送: buyer=" + buyer);
                        break;
                    }
                    if (StopForUnattributedSellerEcho(buyer, text, sendStartedAt))
                    {
                        onIndeterminate?.Invoke();
                        return false;
                    }
                    if (!IsPreSendGuardSatisfied(preSendGuard, "重试发送"))
                        return false;
                    currentDeliveryProof = null;
                    ok = await SendTextCoreAsync(buyer, text, preSendGuard, cancellationToken, bindDeliveryProof);
                    if (!ok && rpa.LastSendWasDeferred)
                    {
                        Log.Info("自动发送重试因UIA/输入框资源仍不可用而延期，停止后续重试: buyer=" + buyer
                            + ", reason=" + rpa.GetSendFailureReason());
                        return false;
                    }
                    if (!ok && rpa.LastSendWasCancelled)
                    {
                        Log.Info("自动发送重试期间发送前会话状态门禁取消，立即停止后续重试: buyer=" + buyer
                            + ", reason=" + rpa.GetSendFailureReason());
                        return false;
                    }
                    if (!ok && rpa.LastSendWasIndeterminate)
                    {
                        onIndeterminate?.Invoke();
                        if (await WaitForSellerEchoGraceAsync(hasDeliveryProof, 2800, cancellationToken))
                        {
                            rpa.ResetSendFailure();
                            ok = true;
                            Log.Info("重试动作结果不确定，但已从本店当前/旧QN会话收到精确卖家回显: buyer=" + buyer);
                        }
                        else
                        {
                            Log.Error("重试动作结果不确定，停止后续重试并等待发送回显监控: buyer="
                                + buyer + ", reason=" + rpa.GetSendFailureReason());
                            return false;
                        }
                    }
                    if (!ok && await WaitForSellerEchoGraceAsync(hasDeliveryProof, 900, cancellationToken))
                    {
                        rpa.ResetSendFailure();
                        ok = true;
                        Log.Info("重试动作结果未确认，但卖家回显已证明真实送达: buyer=" + buyer
                            + ", text=" + text);
                    }
                }

                if (!ok && await WaitForSellerEchoGraceAsync(hasDeliveryProof, 1400, cancellationToken))
                {
                    rpa.ResetSendFailure();
                    ok = true;
                    Log.Info("最终失败判定前收到延迟卖家回显，改判真实送达: buyer=" + buyer
                        + ", text=" + text);
                }
                if (!ok && StopForUnattributedSellerEcho(buyer, text, sendStartedAt))
                {
                    onIndeterminate?.Invoke();
                    return false;
                }

                if (!ok)
                {
                    Log.Error("自动发送最终失败: buyer=" + buyer + ", reason=" + rpa.GetSendFailureReason());
                }
                sendSucceeded = ok;
                return ok;
            }
            finally
            {
                // Keep the same gate until the successful UI submission has settled.
                // No extra delay on failures, cancellations or ownership handoffs.
                try
                {
                    if (sendSucceeded && sendGateHeld)
                        await Task.Delay(ReliableSendSettleMs).ConfigureAwait(false);
                }
                finally { ReleaseSendGate(ref sendGateHeld, sendGateAcquiredAt, ref sendGateHeldMs); }
                if (sendGateHeldMs >= 5000)
                {
                    Log.Info("可靠发送锁已释放: buyerRef="
                        + MyWebSocketServer.DiagnosticRef("buyer", buyer)
                        + ", heldMs=" + sendGateHeldMs
                        + ", cancelled=" + rpa.LastSendWasCancelled
                        + ", reason=" + (sendSucceeded ? "success" : rpa.GetSendFailureReason()));
                }
            }
        }

        private QN FindAuthoritativeShopSendOwner(string expectedShopKey)
        {
            expectedShopKey = (expectedShopKey ?? string.Empty).Trim();
            var scope = ShopSettingsScope.Current;
            if (expectedShopKey.Length == 0 || scope == null
                || !string.Equals((scope.ShopKey ?? string.Empty).Trim(),
                    expectedShopKey, StringComparison.Ordinal))
                return null;

            try
            {
                var qn = ShopContextLocator.FindConnectedQnByShopId(expectedShopKey);
                var client = qn == null ? null : qn.CDP;
                var server = MyWebSocketServer.WSocketSvrInst;
                if (qn == null || qn.Seller == null || client == null
                    || client.IsInvalidated || client.IsShopIdentityRetired
                    || !string.Equals((client.ShopKey ?? string.Empty).Trim(),
                        expectedShopKey, StringComparison.Ordinal)
                    || server == null
                    || !server.IsAuthoritativeShopSession(expectedShopKey, client.SessionId))
                    return null;
                return qn;
            }
            catch (Exception ex)
            {
                Log.Info("解析本店当前权威发送QN失败，保持fail-closed: shopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", expectedShopKey)
                    + ", errorType=" + ex.GetType().Name);
                return null;
            }
        }

        private async Task<bool?> TryHandoffToAuthoritativeShopQnAsync(
            QN owner,
            string expectedShopKey,
            string buyer,
            string text,
            int retryCount,
            CancellationToken cancellationToken,
            Func<bool> preSendGuard,
            int handoffDepth,
            Action onIndeterminate)
        {
            if (owner == null || ReferenceEquals(owner, this) || handoffDepth >= 1)
                return null;

            var currentOwner = FindAuthoritativeShopSendOwner(expectedShopKey);
            if (currentOwner == null || !ReferenceEquals(currentOwner, owner))
                return null;

            var fromClient = CDP;
            var toClient = owner.CDP;
            Log.Info("自动回复发送已转交同ShopKey当前权威QN实例: shopRef="
                + MyWebSocketServer.DiagnosticRef("shop", expectedShopKey)
                + ", fromSessionRef=" + MyWebSocketServer.DiagnosticRef("session", fromClient == null ? string.Empty : fromClient.SessionId)
                + ", toSessionRef=" + MyWebSocketServer.DiagnosticRef("session", toClient == null ? string.Empty : toClient.SessionId)
                + ", buyerRef=" + MyWebSocketServer.DiagnosticRef("buyer", buyer));

            var previousDepth = ShopOwnerSendHandoffDepth.Value;
            ShopOwnerSendHandoffDepth.Value = handoffDepth + 1;
            try
            {
                var ok = await owner.SendTextWithRetryAsync(
                    buyer, text, retryCount, cancellationToken, preSendGuard, onIndeterminate).ConfigureAwait(false);
                if (!ok && rpa != null && owner.rpa != null)
                {
                    var reason = owner.rpa.GetSendFailureReason();
                    if (owner.rpa.LastSendWasCancelled)
                        rpa.SetSendCancellation("同ShopKey权威会话转交", reason);
                    else
                        rpa.SetSendFailure("同ShopKey权威会话转交", reason);
                }
                return ok;
            }
            finally
            {
                ShopOwnerSendHandoffDepth.Value = previousDepth;
            }
        }

        private void ReleaseSendGate(ref bool sendGateHeld, DateTime sendGateAcquiredAt, ref long sendGateHeldMs)
        {
            if (!sendGateHeld) return;
            sendGateHeldMs = (long)(DateTime.UtcNow - sendGateAcquiredAt).TotalMilliseconds;
            sendGateHeld = false;
            Interlocked.Exchange(ref _sendGateHeldSinceUtcTicks, 0);
            _sendGate.Release();
        }

        private bool IsPreSendGuardSatisfied(Func<bool> preSendGuard, string stage)
        {
            if (preSendGuard == null) return true;
            try
            {
                if (preSendGuard()) return true;
                rpa.SetSendCancellation(
                    "发送前业务状态复核",
                    "会话或业务证据在" + (stage ?? "发送") + "前发生变化，已阻止发送");
                Log.Info("可靠发送在最终业务状态复核处被抑制: stage=" + (stage ?? string.Empty));
                return false;
            }
            catch (Exception ex)
            {
                rpa.SetSendCancellation(
                    "发送前业务状态复核",
                    "复核发生异常，已按安全策略阻止发送");
                Log.ErrorWithMaxCount(
                    "可靠发送最终业务状态复核异常，已阻止发送: " + ex.Message, 10);
                return false;
            }
        }

        private bool StopForUnattributedSellerEcho(string buyer, string text, DateTime since)
        {
            // A cached echo can warn of a duplicate, but cannot confirm this send.
            if (!HasRecentBotEcho(buyer, text, since)) return false;
            rpa.SetSendIndeterminate("重试前回显归属", "同文本回显未绑定本次物理发送，保留待核验并禁止重试");
            return true;
        }

        private async Task<bool> WaitForSellerEchoGraceAsync(
            Func<bool> hasDeliveryProof,
            int milliseconds,
            CancellationToken cancellationToken)
        {
            var deadline = DateTime.Now.AddMilliseconds(Math.Max(0, milliseconds));
            while (DateTime.Now <= deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (hasDeliveryProof()) return true;
                await Task.Delay(120, cancellationToken);
            }
            return hasDeliveryProof();
        }

        private bool IsCurrentShopScopeValidForSend(out string reason)
        {
            reason = string.Empty;
            var scopedShop = ShopSettingsScope.Current;
            if (scopedShop == null) return true;

            var expectedShopKey = (scopedShop.ShopKey ?? string.Empty).Trim();
            var client = CDP;
            var server = MyWebSocketServer.WSocketSvrInst;
            if (expectedShopKey.Length == 0 || client == null || server == null
                || client.IsInvalidated || client.IsShopIdentityRetired
                || !string.Equals(client.ShopKey, expectedShopKey, StringComparison.Ordinal)
                || !server.IsAuthoritativeShopSession(expectedShopKey, client.SessionId))
            {
                reason = "当前CDP会话不属于显式ShopSettingsScope，已阻止跨店发送: expectedShopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", expectedShopKey)
                    + ", actualShopRef=" + MyWebSocketServer.DiagnosticRef("shop", client == null ? string.Empty : client.ShopKey)
                    + ", sessionRef=" + MyWebSocketServer.DiagnosticRef("session", client == null ? string.Empty : client.SessionId);
                return false;
            }

            try
            {
                var runtimeShop = ShopContextLocator.ResolveRuntimeBySeller(this);
                if (runtimeShop == null
                    || !string.Equals(runtimeShop.ShopKey, expectedShopKey, StringComparison.Ordinal))
                {
                    reason = "当前QN运行身份与显式ShopSettingsScope不匹配，已阻止跨店发送";
                    return false;
                }
            }
            catch (Exception ex)
            {
                reason = "无法解析当前QN的ShopKey，已阻止跨店发送: " + ex.Message;
                return false;
            }

            if (!ReferenceEquals(CDP, client) || client.IsInvalidated || client.IsShopIdentityRetired
                || !server.IsAuthoritativeShopSession(expectedShopKey, client.SessionId))
            {
                reason = "发送准备期间CDP权威会话发生变化，已阻止跨店发送";
                return false;
            }
            return true;
        }

        // A message may wait behind the single native send gate while the authoritative WebView
        // session is being replaced. Wait only for the same ShopKey to reclaim authority; never
        // borrow QN.CurQN or relax the last-mile cross-shop guard.
        private async Task<string> WaitForCurrentShopAuthorityAsync(
            CancellationToken cancellationToken,
            int timeoutMs,
            string stage)
        {
            var scopedShop = ShopSettingsScope.Current;
            if (scopedShop == null) return string.Empty;

            var expectedShopKey = (scopedShop.ShopKey ?? string.Empty).Trim();
            if (expectedShopKey.Length == 0) return "显式店铺作用域缺少ShopKey，已阻止发送";

            var deadlineUtc = DateTime.UtcNow.AddMilliseconds(Math.Max(0, timeoutMs));
            var loggedWaiting = false;
            var loggedMismatch = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var currentScope = ShopSettingsScope.Current;
                if (currentScope == null
                    || !string.Equals((currentScope.ShopKey ?? string.Empty).Trim(),
                        expectedShopKey, StringComparison.Ordinal))
                    return "等待期间显式ShopKey作用域发生变化，已阻止发送";

                var client = CDP;
                var server = MyWebSocketServer.WSocketSvrInst;
                var clientShopMismatch = client != null
                    && !string.IsNullOrWhiteSpace(client.ShopKey)
                    && !string.Equals((client.ShopKey ?? string.Empty).Trim(),
                        expectedShopKey, StringComparison.Ordinal);
                if (clientShopMismatch)
                {
                    if (!loggedMismatch)
                    {
                        Log.Info((stage ?? "发送") + "当前QN实例绑定了其他ShopKey，已阻止跨店发送并等待同店权威会话接管: expectedShopRef="
                            + MyWebSocketServer.DiagnosticRef("shop", expectedShopKey)
                            + ", actualShopRef=" + MyWebSocketServer.DiagnosticRef("shop", client.ShopKey)
                            + ", sessionRef=" + MyWebSocketServer.DiagnosticRef("session", client.SessionId));
                        loggedMismatch = true;
                    }
                }
                else
                {
                    var authoritative = client != null
                        && !client.IsInvalidated
                        && !client.IsShopIdentityRetired
                        && string.Equals((client.ShopKey ?? string.Empty).Trim(),
                            expectedShopKey, StringComparison.Ordinal)
                        && server != null
                        && server.IsAuthoritativeShopSession(expectedShopKey, client.SessionId);
                    if (authoritative)
                    {
                        string reason;
                        return IsCurrentShopScopeValidForSend(out reason) ? string.Empty : reason;
                    }
                }

                // The old QN wrapper may remain alive after the same ShopKey is rebound to a
                // replacement wrapper. Detect that exact authoritative owner while waiting,
                // then let SendTextWithRetryAsync release this gate and hand off before any send.
                var replacement = FindAuthoritativeShopSendOwner(expectedShopKey);
                if (replacement != null && !ReferenceEquals(replacement, this))
                {
                    Log.Info((stage ?? "发送") + "检测到同ShopKey权威QN实例已切换，交由发送层安全转交: shopRef="
                        + MyWebSocketServer.DiagnosticRef("shop", expectedShopKey)
                        + ", fromSessionRef=" + MyWebSocketServer.DiagnosticRef("session", client == null ? string.Empty : client.SessionId)
                        + ", toSessionRef=" + MyWebSocketServer.DiagnosticRef("session", replacement.CDP == null ? string.Empty : replacement.CDP.SessionId));
                    return "同ShopKey权威QN实例已切换，等待发送层安全转交";
                }

                if (!loggedWaiting)
                {
                    Log.Info((stage ?? "发送") + "等待本店权威CDP会话恢复: shopRef="
                        + MyWebSocketServer.DiagnosticRef("shop", expectedShopKey)
                        + ", timeoutMs=" + Math.Max(0, timeoutMs));
                    loggedWaiting = true;
                }

                var remainingMs = (int)Math.Max(0, (deadlineUtc - DateTime.UtcNow).TotalMilliseconds);
                if (remainingMs <= 0) break;
                await Task.Delay(Math.Min(150, remainingMs), cancellationToken).ConfigureAwait(false);
            }

            string finalReason;
            if (IsCurrentShopScopeValidForSend(out finalReason)) return string.Empty;
            Log.Info((stage ?? "发送") + "等待本店权威CDP会话恢复超时: shopRef="
                + MyWebSocketServer.DiagnosticRef("shop", expectedShopKey)
                + ", reason=" + (finalReason ?? string.Empty));
            return string.IsNullOrWhiteSpace(finalReason)
                ? "等待本店权威CDP会话恢复超时"
                : finalReason;
        }

        private async Task<bool> EnsureActiveBuyerForSendAsync(string buyer, CancellationToken cancellationToken)
        {
            buyer = (buyer ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(buyer) || cdp == null) return false;
            string shopScopeReason;
            if (!IsCurrentShopScopeValidForSend(out shopScopeReason))
            {
                rpa.SetSendFailure("发送ShopKey作用域确认", shopScopeReason);
                return false;
            }
            var sellerNick = Seller == null ? string.Empty : (Seller.Nick ?? string.Empty).Trim();
            var deadlineUtc = DateTime.UtcNow.AddMilliseconds(ActiveBuyerConfirmDeadlineMs);

            for (var attempt = 0; attempt < 22 && DateTime.UtcNow < deadlineUtc; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsCurrentShopScopeValidForSend(out shopScopeReason))
                {
                    rpa.SetSendFailure("发送ShopKey作用域确认", shopScopeReason);
                    return false;
                }
                try
                {
                    var current = await GetCurrentConversationID();
                    if (!IsCurrentShopScopeValidForSend(out shopScopeReason))
                    {
                        rpa.SetSendFailure("发送ShopKey作用域复核", shopScopeReason);
                        return false;
                    }
                    var currentConversation = current == null ? null : current.Result;
                    var currentNick = currentConversation == null ? string.Empty : (currentConversation.Nick ?? string.Empty).Trim();
                    if (currentConversation != null)
                    {
                        BuyerIdentityAliasService.Observe(
                            sellerNick,
                            currentConversation.Nick,
                            currentConversation.Display,
                            currentConversation.TargetId);
                    }
                    if (BuyerIdentityAliasService.AreEquivalent(sellerNick, currentNick, buyer))
                    {
                        if (!IsCurrentShopScopeValidForSend(out shopScopeReason))
                        {
                            rpa.SetSendFailure("发送ShopKey作用域复核", shopScopeReason);
                            return false;
                        }
                        SetActiveConversationByNick(sellerNick, currentNick, "sendVerified");
                        return true;
                    }
                    if (attempt == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!IsCurrentShopScopeValidForSend(out shopScopeReason))
                        {
                            rpa.SetSendFailure("发送ShopKey作用域复核", shopScopeReason);
                            return false;
                        }
                        Log.Info("发送前切换目标买家: target=" + buyer + ", current=" + currentNick);
                        OpenChat(buyer);
                    }
                }
                catch (Exception ex)
                {
                    Log.Info("发送前确认买家会话失败: " + ex.Message);
                    if (attempt == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!IsCurrentShopScopeValidForSend(out shopScopeReason))
                        {
                            rpa.SetSendFailure("发送ShopKey作用域复核", shopScopeReason);
                            return false;
                        }
                        OpenChat(buyer);
                    }
                }

                var remainingMs = (int)Math.Max(0, (deadlineUtc - DateTime.UtcNow).TotalMilliseconds);
                if (remainingMs <= 0) break;
                await Task.Delay(Math.Min(ActiveBuyerConfirmPollMs, remainingMs), cancellationToken);
            }

            Log.Error("发送已阻止：无法在会话确认总预算内确认当前会话为目标买家。target=" + buyer
                + ", deadlineMs=" + ActiveBuyerConfirmDeadlineMs);
            return false;
        }

        public async void SendImageAsync(string buyer, string imagePath)
        {
            await rpa.SendImageAsync(buyer, imagePath);
        }

        private static string GetMessageText(QNChatMessage m)
        {
            if (m == null) return string.Empty;
            try
            {
                if (m.originalData != null)
                {
                    var text = m.originalData.text ?? string.Empty;
                    if (m.originalData.header != null)
                    {
                        text += m.originalData.header.summary ?? string.Empty;
                    }
                    if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
                }
            }
            catch
            {
            }
            return (m.summary ?? string.Empty).Trim();
        }

        private static string NormalizeMessageText(string value)
        {
            return (value ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
        }

        private void RecordSellerEcho(string buyerNick, string text, long sourceSortValue, DateTime? sourceMessageLatestTime)
        {
            buyerNick = (buyerNick ?? string.Empty).Trim();
            text = NormalizeMessageText(text);
            if (string.IsNullOrWhiteSpace(buyerNick) || string.IsNullOrWhiteSpace(text)) return;

            var client = CDP;
            var shopKey = client == null ? string.Empty : (client.ShopKey ?? string.Empty).Trim();
            var scopedShop = ShopSettingsScope.Current;
            if (shopKey.Length == 0 || client.IsInvalidated || client.IsShopIdentityRetired
                || (scopedShop != null && !string.Equals(scopedShop.ShopKey, shopKey, StringComparison.Ordinal))) return;
            var now = DateTime.Now;
            lock (_sellerEchoLock)
            {
                while (_recentSellerEchoes.Count > 0
                    && (_recentSellerEchoes.Count >= MaxRecentSellerEchoes
                        || _recentSellerEchoes.Peek().ReceivedAt < now - SellerEchoRetention))
                    _recentSellerEchoes.Dequeue();
                _recentSellerEchoes.Enqueue(new SellerEchoEntry
                {
                    ShopKey = shopKey,
                    Buyer = buyerNick,
                    Text = text,
                    ReceivedAt = now,
                    SortValue = sourceSortValue,
                    SourceMessageLatestTime = sourceMessageLatestTime
                });
            }
            Log.Info("已记录卖家消息回显: buyer=" + buyerNick + ", text=" + text);
        }

        public bool HasRecentBotEcho(string buyerNick, string text, DateTime since)
        {
            buyerNick = (buyerNick ?? string.Empty).Trim();
            text = NormalizeMessageText(text);
            if (string.IsNullOrWhiteSpace(buyerNick) || string.IsNullOrWhiteSpace(text)) return false;

            var scopedShop = ShopSettingsScope.Current;
            var client = CDP;
            var shopKey = scopedShop == null
                ? (client == null ? string.Empty : (client.ShopKey ?? string.Empty).Trim())
                : (scopedShop.ShopKey ?? string.Empty).Trim();
            if (shopKey.Length == 0) return false;

            var owner = FindAuthoritativeShopSendOwner(shopKey);
            if (owner != null && !ReferenceEquals(owner, this)
                && owner.HasRecentBotEchoLocal(buyerNick, text, since, shopKey))
                return true;

            return HasRecentBotEchoLocal(buyerNick, text, since, shopKey);
        }

        private bool HasRecentBotEchoLocal(
            string buyerNick, string text, DateTime since, string expectedShopKey)
        {
            expectedShopKey = (expectedShopKey ?? string.Empty).Trim();
            if (expectedShopKey.Length == 0) return false;
            // ReceivedAt and since use the same local clock. A prior attempt's
            // identical echo must not confirm this attempt, even milliseconds apart.
            var cutoff = since;
            var now = DateTime.Now;
            if (cutoff < now - SellerEchoRetention) cutoff = now - SellerEchoRetention;
            var sellerNick = Seller == null ? string.Empty : (Seller.Nick ?? string.Empty).Trim();
            List<SellerEchoEntry> candidates;
            lock (_sellerEchoLock)
            {
                candidates = _recentSellerEchoes
                    .Where(echo => echo.ReceivedAt >= cutoff
                        && (!echo.SourceMessageLatestTime.HasValue
                            || echo.SourceMessageLatestTime.Value >= cutoff)
                        && string.Equals(echo.ShopKey, expectedShopKey, StringComparison.Ordinal)
                        && BuyerIdentityAliasService.AreEquivalent(sellerNick, echo.Buyer, buyerNick))
                    .OrderByDescending(echo => echo.ReceivedAt)
                    .Take(20)
                    .ToList();
            }
            if (candidates.Count == 0) return false;

            ShopContext shop = ShopSettingsScope.Current;
            if (shop == null || !string.Equals(shop.ShopId, expectedShopKey, StringComparison.Ordinal))
            {
                try { shop = ShopContextLocator.ResolveRuntimeByShopId(expectedShopKey); }
                catch { shop = null; }
            }
            if (shop == null
                || !string.Equals((shop.SellerNick ?? string.Empty).Trim(), sellerNick, StringComparison.Ordinal))
                return false;

            using (ShopSettingsScope.Enter(shop))
            {
                var expected = NormalizeMessageText(BotOutboundMessageFormatter.StripAiMarker(
                    BotMessageSuffixService.StripConfiguredSuffixAndTransportMarker(text)));
                foreach (var echo in candidates)
                {
                    if (!BotMessageSuffixService.IsBotAuthoredEcho(echo.Text)) continue;
                    var actual = NormalizeMessageText(BotOutboundMessageFormatter.StripAiMarker(
                        BotMessageSuffixService.StripConfiguredSuffixAndTransportMarker(echo.Text)));
                    if (string.Equals(actual, expected, StringComparison.Ordinal)) return true;
                }
            }
            return false;
        }

        public bool HasRecentSellerEcho(string buyerNick, string text, DateTime since)
        {
            buyerNick = (buyerNick ?? string.Empty).Trim();
            text = NormalizeMessageText(text);
            if (string.IsNullOrWhiteSpace(buyerNick) || string.IsNullOrWhiteSpace(text)) return false;

            var scopedShop = ShopSettingsScope.Current;
            var client = CDP;
            var shopKey = scopedShop == null
                ? (client == null ? string.Empty : (client.ShopKey ?? string.Empty).Trim())
                : (scopedShop.ShopKey ?? string.Empty).Trim();
            if (shopKey.Length == 0) return false;

            // The send may have started on an old QN wrapper just before CDP authority moved
            // to a replacement wrapper for the same ShopKey. The seller echo is then recorded
            // on the replacement's queue, not this instance's queue. Check that exact current
            // owner first; never inspect another ShopKey or the global active QN.
            var owner = FindAuthoritativeShopSendOwner(shopKey);
            if (owner != null && !ReferenceEquals(owner, this)
                && owner.HasRecentSellerEchoLocal(buyerNick, text, since, shopKey))
                return true;

            // Retain this wrapper's exact-ShopKey observations as a second source. They may
            // contain the echo that arrived immediately before the authoritative handoff.
            return HasRecentSellerEchoLocal(buyerNick, text, since, shopKey);
        }

        private bool HasRecentSellerEchoLocal(
            string buyerNick, string text, DateTime since, string expectedShopKey)
        {
            expectedShopKey = (expectedShopKey ?? string.Empty).Trim();
            if (expectedShopKey.Length == 0) return false;
            var cutoff = since.AddMilliseconds(-500);
            var now = DateTime.Now;
            if (cutoff < now - SellerEchoRetention) cutoff = now - SellerEchoRetention;
            var sellerNick = Seller == null ? string.Empty : (Seller.Nick ?? string.Empty).Trim();
            lock (_sellerEchoLock)
            {
                return _recentSellerEchoes.Any(echo => echo.ReceivedAt >= cutoff
                    && string.Equals(echo.ShopKey, expectedShopKey, StringComparison.Ordinal)
                    && echo.Text == text
                    && BuyerIdentityAliasService.AreEquivalent(sellerNick, echo.Buyer, buyerNick));
            }
        }

        internal DateTime LastSellerEchoTimeForShop(string shopKey)
        {
            if (string.IsNullOrWhiteSpace(shopKey)) return DateTime.MinValue;
            lock (_sellerEchoLock)
            {
                return _recentSellerEchoes.Where(x => string.Equals(x.ShopKey, shopKey, StringComparison.Ordinal))
                    .Select(x => x.ReceivedAt).DefaultIfEmpty(DateTime.MinValue).Max();
            }
        }

        internal bool TryGetRecentSellerEchoForLearning(string shopKey, string buyer, DateTime since,
            out string text, out DateTime receivedAt, out long sourceSortValue)
        {
            text = string.Empty;
            receivedAt = DateTime.MinValue;
            sourceSortValue = 0;
            var client = CDP;
            if (client == null || client.IsInvalidated || client.IsShopIdentityRetired
                || string.IsNullOrWhiteSpace(shopKey)
                || !string.Equals(client.ShopKey, shopKey, StringComparison.Ordinal)) return false;
            var cutoff = since.AddMilliseconds(-500);
            var oldest = DateTime.Now - SellerEchoRetention;
            if (cutoff < oldest) cutoff = oldest;
            lock (_sellerEchoLock)
            {
                // Preserve the strict buyer identity used by the learning path; never
                // turn a fuzzy alias or a different shop's echo into human evidence.
                var candidates = _recentSellerEchoes
                    .Where(x => x.ReceivedAt >= cutoff
                        && string.Equals(x.ShopKey, shopKey, StringComparison.Ordinal)
                        && string.Equals(x.Buyer, (buyer ?? string.Empty).Trim(), StringComparison.Ordinal))
                    .ToList();
                if (candidates.Count == 0) return false;

                // Source ordering is authoritative. A delayed old echo must not hide a
                // newer human answer merely because it arrived later in the observer.
                var latestKnown = candidates
                    .Where(x => x.SortValue > 0)
                    .OrderByDescending(x => x.SortValue)
                    .ThenByDescending(x => x.ReceivedAt)
                    .FirstOrDefault();
                var latestUnknown = candidates
                    .Where(x => x.SortValue <= 0)
                    .OrderByDescending(x => x.ReceivedAt)
                    .FirstOrDefault();
                var echo = latestUnknown != null
                    && (latestKnown == null || latestUnknown.ReceivedAt >= latestKnown.ReceivedAt)
                    ? latestUnknown
                    : latestKnown;
                if (echo == null) return false;
                text = echo.Text;
                receivedAt = echo.ReceivedAt;
                sourceSortValue = echo.SortValue;
                return true;
            }
        }

        private bool IsBuyerMessage(QNChatMessage m)
        {
            return m != null && m.fromid != null && m.toid != null && _seller != null
                && !DirectOrderIdentityResolver.IdentityEquals(m.fromid.nick, _seller.Nick)
                && IsCurrentSellerEndpoint(m, false);
        }

        private bool IsSellerMessage(QNChatMessage m)
        {
            return m != null && m.fromid != null && m.toid != null && _seller != null
                && !DirectOrderIdentityResolver.IdentityEquals(m.toid.nick, _seller.Nick)
                && IsCurrentSellerEndpoint(m, true);
        }

        private bool IsCurrentSellerEndpoint(QNChatMessage message, bool sellerIsFrom)
        {
            if (message == null || _seller == null) return false;
            var sellerNick = (_seller.Nick ?? string.Empty).Trim();
            if (sellerNick.Length == 0) return false;

            var endpointNick = sellerIsFrom
                ? (message.fromid == null ? string.Empty : (message.fromid.nick ?? string.Empty).Trim())
                : (message.toid == null ? string.Empty : (message.toid.nick ?? string.Empty).Trim());
            if (!DirectOrderIdentityResolver.IdentityEquals(endpointNick, sellerNick))
                return false;

            var loginNick = message.loginid == null ? string.Empty : (message.loginid.nick ?? string.Empty).Trim();
            if (loginNick.Length > 0
                && !DirectOrderIdentityResolver.IdentityEquals(loginNick, sellerNick))
                return false;

            // Nicknames are not unique across logged-in Qianniu accounts. When the
            // session has a stable TargetId, reject any conflicting seller identity
            // carried by the message instead of routing it into this shop's pipeline.
            var expectedTargetId = (_seller.TargetId ?? string.Empty).Trim();
            if (expectedTargetId.Length == 0) return true;

            var endpointTargetId = sellerIsFrom
                ? (message.fromid == null ? string.Empty : (message.fromid.targetId ?? string.Empty).Trim())
                : (message.toid == null ? string.Empty : (message.toid.targetId ?? string.Empty).Trim());
            if (endpointTargetId.Length > 0
                && !string.Equals(endpointTargetId, expectedTargetId, StringComparison.Ordinal))
                return false;

            var loginTargetId = message.loginid == null ? string.Empty : (message.loginid.targetId ?? string.Empty).Trim();
            if (loginTargetId.Length > 0
                && !string.Equals(loginTargetId, expectedTargetId, StringComparison.Ordinal))
                return false;

            return true;
        }

        public void SetActiveConversationByNick(string sellerNick, string buyerNick, string source)
        {
            try
            {
                sellerNick = (sellerNick ?? string.Empty).Trim();
                buyerNick = (buyerNick ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(sellerNick) && string.IsNullOrWhiteSpace(buyerNick)) return;

                string nonBuyerReason;
                if (NonBuyerConversationGuard.ShouldBlockIdentity(sellerNick, buyerNick, out nonBuyerReason))
                {
                    Log.Info("非买家会话身份已拒绝，不更新当前buyer: source=" + source + ", reason=" + nonBuyerReason);
                    return;
                }

                if (!string.IsNullOrWhiteSpace(sellerNick) && (_seller == null || _seller.Nick != sellerNick))
                {
                    _seller = new LocalUser { Nick = sellerNick, Display = sellerNick };
                }

                if (!string.IsNullOrWhiteSpace(buyerNick) && (Buyer == null || Buyer.Nick != buyerNick))
                {
                    Buyer = new Conversation { Nick = buyerNick, Display = buyerNick };
                }

                CurQN = this;
                BotConnectionDiagnostics.RecordBuyerSeller(_seller == null ? sellerNick : _seller.Nick, Buyer == null ? buyerNick : Buyer.Nick);

                try
                {
                    // Desk.Inst is replaced/disposed during startup reconciliation. Snapshot it once;
                    // checking Desk.Inst and then dereferencing it again creates a classic TOCTOU null
                    // race that was observed in the 1.1.1406 field log.
                    var desk = Desk.Inst;
                    if (desk != null)
                    {
                        if (_seller != null && !string.IsNullOrWhiteSpace(_seller.Nick)) desk.ChangeSeller(_seller.Nick);
                        if (Buyer != null && !string.IsNullOrWhiteSpace(Buyer.Nick)) desk.ChangeBuyer(Buyer.Nick);
                    }
                }
                catch (Exception ex)
                {
                    Log.Exception(ex);
                }

                Log.Info("当前会话已更新: source=" + source + ", seller=" + (_seller == null ? string.Empty : _seller.Nick) + ", buyer=" + (Buyer == null ? string.Empty : Buyer.Nick));
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
            }
        }

        private void Cdp_EvShopRobotReceriveNewMessage(object sender, ShopRobotReceriveNewMessageEventArgs e)
        {
            string nonBuyerReason;
            if (e != null && e.Seller != null && e.Buyer != null
                && NonBuyerConversationGuard.ShouldBlockConversation(e.Seller, e.Buyer, out nonBuyerReason))
            {
                Log.Info("非买家后台消息通知已丢弃，不触发首问/补偿/学习: reason=" + nonBuyerReason);
                return;
            }

            // 这是后台新消息通知，不等于千牛当前可见聊天已经切换。
            // 绝不能在这里修改 QN.Buyer 或提前打开聊天，否则后台买家的答案可能发到当前可见买家。
            if (e != null && e.Seller != null && e.Buyer != null)
            {
                Log.Info("收到后台买家消息通知: seller=" + e.Seller.Nick + ", buyer=" + e.Buyer.Nick);
                ScheduleBackgroundMessageRecovery(e);
            }
            if (EvShopRobotReceriveNewMessage != null)
            {
                EvShopRobotReceriveNewMessage(this, e);
            }
        }

        private void Cdp_EvSellerSwitched(object sender, SellerSwitchedEventArgs e)
        {
            if (e == null || e.Seller == null) return;
            var client = sender as CDPClient;
            var server = MyWebSocketServer.WSocketSvrInst;
            ShopContext shop;
            try { shop = ShopContextLocator.ResolveRuntimeBySellerIdentity(e.Seller); }
            catch { return; }
            if (client == null || !ReferenceEquals(CDP, client)
                || client.IsInvalidated || client.IsShopIdentityRetired
                || server == null || shop == null
                || !string.Equals(client.ShopId, shop.ShopId, StringComparison.Ordinal)
                || !server.IsAuthoritativeShopSession(shop.ShopId, client.SessionId))
            {
                Log.Info("QN已拒绝非当前ShopId权威CDP的SellerSwitched事件，不修改Seller/Buyer/CurQN: shopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", shop == null ? string.Empty : shop.ShopKey)
                    + ", sessionRef=" + MyWebSocketServer.DiagnosticRef("session", client == null ? string.Empty : client.SessionId));
                return;
            }
            string nonBuyerReason;
            if (e.Buyer != null && NonBuyerConversationGuard.ShouldBlockConversation(e.Seller, e.Buyer, out nonBuyerReason))
            {
                Log.Info("卖家切换事件携带非买家会话，保留当前真实buyer: reason=" + nonBuyerReason);
                return;
            }
            Seller = e.Seller;
            // A programmatic application.openChat may emit onChatDlgActive from a
            // background WebView. Update this QN only; never steal the global current-shop pointer.
            if (!e.IsProgrammatic) CurQN = this;
            Buyer = e.Buyer;
            SetActiveConversationByNick(e.Seller.Nick, e.Buyer == null ? string.Empty : e.Buyer.Nick, "sellerSwitched");

            if (EvSellerSwitched != null)
            {
                EvSellerSwitched(this, e);
            }
        }

        private Task ProcessIncomingMessageAsync(QNChatMessage message)
        {
            bool acceptedByPipeline;
            return ProcessIncomingMessageAsync(message, out acceptedByPipeline);
        }

        // Recovery needs to distinguish a message accepted by the normal business pipeline
        // from a completed no-op (for example, an identity/scope guard rejecting a stale
        // history frame). A completed Task alone is not proof that ingress was accepted.
        // "Accepted" means the normal pipeline owns the turn or has deliberately disposed of it;
        // it does not mean AI generation or physical delivery has already completed.
        private Task ProcessIncomingMessageAsync(QNChatMessage message, out bool acceptedByPipeline)
        {
            acceptedByPipeline = false;
            if (message == null) return Task.CompletedTask;
            var messageText = GetMessageText(message);
            string nonBuyerReason;
            if (NonBuyerConversationGuard.ShouldBlockMessage(
                message,
                _seller == null ? string.Empty : _seller.Nick,
                messageText,
                out nonBuyerReason))
            {
                Log.Info("非买家普通入站消息已丢弃，未进入订单/首问/商品链接/AI链: reason=" + nonBuyerReason);
                return Task.CompletedTask;
            }
            var messageKey = IncomingMessageSafety.BuildMessageKey(message, messageText);

            // Classify before consuming any transport dedupe key. A duplicate/partially hydrated CDP
            // page can emit a frame that is not yet a valid buyer business event; allowing that frame
            // to reserve the key would make the later authoritative copy disappear. Seller echoes use
            // the transport ledger, while valid buyer messages use the handled-business ledger below.
            if (IsSellerMessage(message))
            {
                // Only learn aliases from a classified seller echo with both endpoint
                // identities present; partially hydrated CDP frames are not identity evidence.
                if (string.IsNullOrWhiteSpace(message.fromid.nick)
                    || string.IsNullOrWhiteSpace(message.toid.nick))
                {
                    LogInboundStage(CDP == null ? string.Empty : CDP.ShopId,
                        _seller == null ? string.Empty : _seller.Nick,
                        message.toid == null ? string.Empty : message.toid.nick,
                        "seller-echo-identity-incomplete", "endpointNickPresent=false");
                    return Task.CompletedTask;
                }
                BuyerIdentityAliasService.ObserveMessage(_seller == null ? string.Empty : _seller.Nick, message);
                if (!_incomingMessageDeduplicator.TryAccept(messageKey))
                {
                    Log.Info("重复卖家回显已跳过: key=" + messageKey);
                    return Task.CompletedTask;
                }
                try
                {
                    ConversationContextStore.RefreshAndRecord(message, messageText);
                    DateTime sourceMessageLatestTime;
                    var hasSourceMessageLatestTime = IncomingMessageSafety.TryGetMessageTimeUpperBound(message, out sourceMessageLatestTime);
                    RecordSellerEcho(
                        message.toid.nick,
                        messageText,
                        IncomingMessageSafety.GetSortValue(message),
                        hasSourceMessageLatestTime ? (DateTime?)sourceMessageLatestTime : null);
                    acceptedByPipeline = true;
                    return Task.CompletedTask;
                }
                catch (Exception ex)
                {
                    // A transport claim is not delivery evidence. If timeline/echo recording
                    // fails synchronously, let the same seller echo be replayed from history.
                    _incomingMessageDeduplicator.TryRelease(messageKey);
                    Log.ErrorWithMaxCount("卖家发送回显记录失败，已释放传输去重占位以便历史补偿重试: " + ex.Message, 20);
                    throw;
                }
            }
            if (!IsBuyerMessage(message))
            {
                LogInboundStage(CDP == null ? string.Empty : CDP.ShopId, _seller == null ? string.Empty : _seller.Nick,
                    message.fromid == null ? string.Empty : message.fromid.nick, "message-not-buyer", "classification=not-buyer");
                return Task.CompletedTask;
            }

            var sellerNick = (message.toid.nick ?? string.Empty).Trim();
            var buyerNick = (message.fromid.nick ?? string.Empty).Trim();
            if (sellerNick.Length == 0 || buyerNick.Length == 0)
            {
                // IsBuyerMessage validates the seller endpoint but historically allowed
                // an empty buyer nickname. Such a frame cannot be safely keyed, mirrored,
                // deduplicated, or routed; reject before any timeline or alias mutation.
                LogInboundStage(CDP == null ? string.Empty : CDP.ShopId,
                    sellerNick.Length == 0 ? (_seller == null ? string.Empty : _seller.Nick) : sellerNick,
                    buyerNick, "buyer-identity-incomplete",
                    "sellerNickPresent=" + (sellerNick.Length > 0)
                        + ", buyerNickPresent=" + (buyerNick.Length > 0));
                return Task.CompletedTask;
            }
            BuyerIdentityAliasService.ObserveMessage(_seller == null ? string.Empty : _seller.Nick, message);
            DateTime detectedAt;
            if (!IncomingMessageSafety.TryGetMessageTime(message, out detectedAt)
                || detectedAt == DateTime.MinValue)
                detectedAt = DateTime.Now;
            string shopKey;
            try
            {
                shopKey = ShopContextLocator.ResolveRuntimeBySeller(this).ShopKey;
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("买家消息缺少可验证ShopKey，已阻断回复链路: seller="
                    + sellerNick + ", error=" + ex.Message, 20);
                return Task.CompletedTask;
            }

            LogInboundStage(shopKey, sellerNick, buyerNick, "buyer-classified", "messageTextLength=" + (messageText ?? string.Empty).Length);
            string businessMessageKey = string.Empty;
            var businessClaimed = false;
            try
            {
                // Resolve the canonical timeline identity before claiming business work.
                // Live and recovered copies may expose different native IDs; the timeline
                // reconciles their shared aliases/source time and returns one stable key.
                string canonicalBuyer;
                var canonicalMessageKey = ConversationContextStore.RefreshAndRecordForIngress(
                    message, messageText, shopKey, false,
                    out businessMessageKey, out canonicalBuyer);
                if (!string.IsNullOrWhiteSpace(canonicalMessageKey))
                    businessMessageKey = canonicalMessageKey;
                if (!string.IsNullOrWhiteSpace(canonicalBuyer)) buyerNick = canonicalBuyer;
                if (string.IsNullOrWhiteSpace(businessMessageKey))
                    businessMessageKey = shopKey + "|" + messageKey;

                // Static per-process ledger prevents two QN wrappers for the same ShopKey
                // from independently routing the same physical buyer message.
                if (!_handledBuyerMessageDeduplicator.TryAccept(businessMessageKey))
                {
                    Log.Info("已由本店其他入站路径处理的买家消息不再重复入队: shopRef="
                        + MyWebSocketServer.DiagnosticRef("shop", shopKey)
                        + ", key=" + businessMessageKey);
                    acceptedByPipeline = true;
                    return Task.CompletedTask;
                }
                businessClaimed = true;
                LogInboundStage(shopKey, sellerNick, buyerNick, "timeline-recorded-and-dedup-claimed", "canonicalKeyPresent=" + (!string.IsNullOrWhiteSpace(canonicalMessageKey)));
                MarkBuyerMessageObserved(sellerNick, buyerNick);

                OrderPlacedReplyPlan orderPlan;
                if (OrderPlacedAutoReplyService.TryCreatePlan(
                    message,
                    messageText,
                    sellerNick,
                    buyerNick,
                    _messageSafetyStartedAt,
                    out orderPlan,
                    null,
                    shopKey))
                {
                    if (orderPlan != null && orderPlan.IsBuyerFollowUp)
                        ResponseProgressTracker.ObserveNewBuyerTurn(sellerNick, buyerNick, shopKey);
                    if (orderPlan != null) acceptedByPipeline = true;
                    return orderPlan == null
                        ? Task.CompletedTask
                        : ProcessOrderPlacedReplyAsync(orderPlan);
                }

                var decision = IncomingMessageSafety.Evaluate(message, messageText, _messageSafetyStartedAt, shopKey, CDP);
                var displayQuestion = IncomingMessageSafety.GetDisplayText(message, messageText);
                var visionDecision = VisionMessageDecision.Decide(
                    message,
                    messageText,
                    decision,
                    shopKey);
                Log.Info("买家消息路由决策: seller=" + sellerNick
                    + ", buyer=" + buyerNick
                    + ", shopRef=" + MyWebSocketServer.DiagnosticRef("shop", shopKey)
                    + ", kind=" + (visionDecision == null ? "null" : visionDecision.Kind.ToString())
                    + ", label=" + (visionDecision == null ? string.Empty : visionDecision.QuestionLabel)
                    + ", note=" + (visionDecision == null ? string.Empty : visionDecision.Note));

                if (!Params.Robot.CanUseRobotReal)
                {
                    AddSkippedConversation(sellerNick, buyerNick, displayQuestion, "Bot已停用，未调用AI，也未发送给买家。");
                    acceptedByPipeline = true;
                    return Task.CompletedTask;
                }

                if (visionDecision.Kind == VisionDecisionKind.Skip
                    && !IncomingMessageSafety.IsMediaPlaceholder(displayQuestion))
                {
                    AddSkippedConversation(sellerNick, buyerNick, visionDecision.QuestionLabel, visionDecision.Note);
                    Log.Info("买家消息安全跳过: buyer=" + buyerNick + ", reason=" + visionDecision.Note);
                    acceptedByPipeline = true;
                    return Task.CompletedTask;
                }

                ResponseProgressTracker.ObserveQuestion(sellerNick, buyerNick, displayQuestion, detectedAt, shopKey);
                if (visionDecision.Kind == VisionDecisionKind.Text)
                {
                    BotFlowTestService.RecordCandidate(sellerNick, buyerNick, displayQuestion, detectedAt, shopKey);
                }
                Log.Info("买家消息已识别并展示: seller=" + sellerNick + ", buyer=" + buyerNick
                    + ", detectedAt=" + detectedAt.ToString("HH:mm:ss.fff") + ", question=" + displayQuestion);

                LogInboundStage(shopKey, sellerNick, buyerNick, "burst-enqueued", "visionKind=" + (visionDecision == null ? "null" : visionDecision.Kind.ToString()));
                _buyerMessageBurstCoordinator.Enqueue(new BuyerMessageBurstItem
                {
                    ShopKey = shopKey,
                    SellerNick = sellerNick,
                    BuyerNick = buyerNick,
                    MessageKey = businessMessageKey,
                    DisplayText = displayQuestion,
                    Message = message,
                    SafetyDecision = decision,
                    VisionDecision = visionDecision,
                    SortValue = IncomingMessageSafety.GetSortValue(message),
                    ReceivedAt = detectedAt
                });
                acceptedByPipeline = true;
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                // Release only this exact canonical claim if synchronous ingress failed.
                if (businessClaimed)
                    _handledBuyerMessageDeduplicator.TryRelease(businessMessageKey);
                Log.ErrorWithMaxCount("买家消息同步入站处理异常，已释放去重占位以便后台补偿重试: " + ex.Message, 20);
                throw;
            }
        }

        private async Task ProcessBuyerBurstAsync(BuyerMessageBurstLease lease)
        {
            var burst = lease == null ? null : lease.Burst;
            if (burst == null || burst.Items.Count < 1) return;

            Log.Info("买家消息批次开始: trace=" + burst.CorrelationId
                + ", shopRef=" + MyWebSocketServer.DiagnosticRef("shop", burst.ShopKey)
                + ", generation=" + burst.SessionGeneration
                + ", itemCount=" + burst.Items.Count
                + ", vision=" + (burst.LatestVisionItem != null));

            if (burst.InputOverflow)
            {
                if (!lease.IsCurrent) return;
                var note = string.IsNullOrWhiteSpace(burst.InputOverflowReason)
                    ? "本轮买家连续消息超过安全处理上限，已停止自动回复，避免因截断造成答非所问。"
                    : burst.InputOverflowReason;
                var detectedAt = burst.Items.Min(x => x.ReceivedAt);
                ResponseProgressTracker.BeginAnswer(
                    burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, detectedAt, burst.ShopKey);
                lease.MarkFailed("buyer_burst_input_overflow");
                ResponseProgressTracker.Fail(
                    burst.SellerNick, burst.BuyerNick, note, burst.ShopKey);
                Log.ErrorWithMaxCount("买家连续消息超过安全处理上限，已拒绝将截断预览发送给文本/视觉AI: seller="
                    + burst.SellerNick + ", buyer=" + burst.BuyerNick
                    + ", itemCount=" + burst.Items.Count
                    + ", previewChars=" + (burst.CombinedQuestion ?? string.Empty).Length
                    + ", shopRef=" + MyWebSocketServer.DiagnosticRef("shop", burst.ShopKey), 20);
                return;
            }

            if (string.IsNullOrWhiteSpace(burst.CombinedQuestion)) return;

            if (!burst.HasReplyableItem)
            {
                if (!lease.IsCurrent) return;
                var note = "已合并收到买家的媒体消息，但当前未配置对应内容理解能力，未自动回复。";
                AddSkippedConversation(burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, note);
                Log.Info("买家媒体消息合并跳过: buyer=" + burst.BuyerNick + ", messages=" + burst.CombinedQuestion.Replace("\n", " | "));
                return;
            }

            var visionItem = burst.LatestVisionItem;
            if (visionItem != null)
            {
                await ProcessVisionBurstAsync(lease, visionItem);
                return;
            }
            await ProcessTextBurstAsync(lease);
        }

        private async Task ProcessTextBurstAsync(BuyerMessageBurstLease lease)
        {
            var burst = lease.Burst;
            var detectedAt = burst.Items.Min(x => x.ReceivedAt);
            var autoSend = Params.Robot.GetIsAutoReply();
            var conversationCtl = ResponseProgressTracker.BeginAnswer(
                burst.SellerNick,
                burst.BuyerNick,
                burst.CombinedQuestion,
                detectedAt,
                burst.ShopKey);
            var aiStartedAt = DateTime.Now;
            Log.Info("文本回复开始: trace=" + burst.CorrelationId
                + ", shopRef=" + MyWebSocketServer.DiagnosticRef("shop", burst.ShopKey)
                + ", generation=" + burst.SessionGeneration
                + ", queueMs=" + Math.Max(0, (long)(aiStartedAt - detectedAt).TotalMilliseconds));

            string answer;
            var usedFirstInquiryFixedReply = FirstInquiryFixedReplyService.TryResolve(
                burst.SellerNick,
                burst.BuyerNick,
                burst.CombinedQuestion,
                out answer,
                burst.ShopKey);
            if (usedFirstInquiryFixedReply)
            {
                answer = BotOutboundMessageFormatter.EnsureAiMarker(answer);
                KnowledgeLearningService.RegisterAnswerSource(
                    burst.SellerNick,
                    burst.BuyerNick,
                    burst.CombinedQuestion,
                    answer,
                    "首条咨询固定回复");
                Log.Info("首条咨询固定回复已命中，跳过AI调用: trace=" + burst.CorrelationId
                    + ", shopRef=" + MyWebSocketServer.DiagnosticRef("shop", burst.ShopKey));
            }
            else
            {
                answer = await Task.Run(() => MyOpenAI.GetAnswer(
                    burst.SellerNick,
                    burst.BuyerNick,
                    string.IsNullOrWhiteSpace(burst.ModelQuestion) ? burst.CombinedQuestion : burst.ModelQuestion,
                    true));
            }

            if (!lease.IsCurrent)
            {
                Log.Info("买家在AI生成期间发送了新消息，旧文本草稿已作废。buyer=" + burst.BuyerNick);
                return;
            }

            if (!usedFirstInquiryFixedReply)
            {
                Log.Info("文本AI处理返回: trace=" + burst.CorrelationId
                    + ", answerPresent=" + !string.IsNullOrWhiteSpace(answer)
                    + ", answerIsError=" + (!string.IsNullOrWhiteSpace(answer) && answer.StartsWith("错误：", StringComparison.Ordinal)));
                var deduplication = ReplyDeduplicationService.EnsureDistinct(
                    burst.SellerNick,
                    burst.BuyerNick,
                    burst.CombinedQuestion,
                    answer);
                answer = deduplication.Answer;
            }

            if (!await lease.ConfirmStableAsync(220))
            {
                Log.Info("发送前发现买家补充了新消息，旧文本答案未展示也未发送。buyer=" + burst.BuyerNick);
                return;
            }

            // Defensive legacy path: never publish an error/empty model result as AnswerReady.
            // BuyerStreamingReplyPipeline normally replaces this handler, but if that patch is ever
            // unavailable the fallback must preserve the same terminal failure semantics.
            if (string.IsNullOrWhiteSpace(answer) || answer.StartsWith("错误：", StringComparison.Ordinal))
            {
                var failure = string.IsNullOrWhiteSpace(answer) ? "错误：AI未返回有效答案。" : answer;
                if (conversationCtl != null)
                {
                    conversationCtl.SetProcessing("AI未生成可用答案");
                    conversationCtl.SetStatus(failure, false);
                }
                ResponseProgressTracker.Fail(burst.SellerNick, burst.BuyerNick, failure, burst.ShopKey);
                Log.Info("旧文本回复路径AI失败，保持失败态且不进入答案就绪/完成: buyer="
                    + burst.BuyerNick);
                return;
            }

            var answerReadyAt = DateTime.Now;
            var answerSource = KnowledgeLearningService.ResolveAnswerSource(
                burst.SellerNick,
                burst.BuyerNick,
                burst.CombinedQuestion,
                answer);
            conversationCtl = ResponseProgressTracker.SetAnswerReady(
                burst.SellerNick,
                burst.BuyerNick,
                burst.CombinedQuestion,
                answer,
                answerSource,
                detectedAt,
                answerReadyAt,
                burst.ShopKey);
            BotRuntimeStats.RecordDisplayedAnswer(autoSend);
            Log.Info("文本答案已生成: trace=" + burst.CorrelationId
                + ", answerSource=" + (answerSource ?? string.Empty)
                + ", aiMs=" + Math.Max(0, (long)(answerReadyAt - aiStartedAt).TotalMilliseconds)
                + ", totalToAnswerMs=" + Math.Max(0, (long)(answerReadyAt - detectedAt).TotalMilliseconds));

            if (!autoSend)
            {
                if (conversationCtl != null) conversationCtl.SetStatus("仅生成答案", true);
                ResponseProgressTracker.Complete(burst.SellerNick, burst.BuyerNick, burst.ShopKey);
                return;
            }

            if (!lease.IsCurrent)
            {
                if (conversationCtl != null) conversationCtl.SetSendResult(false, "未发送：买家刚刚补充了新消息，正在重新组织回复");
                return;
            }

            if (!lease.MarkSending("legacy_text_send_started"))
            {
                ResponseProgressTracker.Cancel(
                    burst.SellerNick, burst.BuyerNick, "旧文本发送路径generation已失效", burst.ShopKey);
                return;
            }
            Func<bool> preSendGuard = () =>
            {
                if (!lease.IsCurrent || lease.CancellationToken.IsCancellationRequested
                    || !Params.Robot.CanUseRobotReal || !Params.Robot.GetIsAutoReply())
                    return false;
                string latestReason;
                var shouldSend = ParallelReplyRelevanceGate.ShouldSend(
                    burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, detectedAt,
                    out latestReason, false, burst.ShopKey);
                return shouldSend;
            };
            Log.Info("文本物理发送开始: trace=" + burst.CorrelationId
                + ", generation=" + burst.SessionGeneration);
            var sendOk = await SendTextWithRetryAsync(
                burst.BuyerNick, answer, 1, lease.CancellationToken, preSendGuard);
            var sendCancelled = !sendOk && rpa != null && rpa.LastSendWasCancelled;
            var sendIsIndeterminate = !sendOk && rpa != null && rpa.LastSendWasIndeterminate;
            var sendFailureReason = rpa == null
                ? "发送器不可用，未能确认实际送达状态"
                : rpa.GetSendFailureReason();
            if (sendOk)
            {
                lease.MarkCompleted("legacy_text_send_completed");
                ReplyDeduplicationService.RememberDelivered(
                    burst.SellerNick, burst.BuyerNick, answer, burst.ShopKey);
                if (usedFirstInquiryFixedReply)
                    FirstInquiryFixedReplyService.MarkDelivered(
                        burst.SellerNick, burst.BuyerNick, burst.ShopKey);
            }
            else if (sendCancelled)
            {
                lease.MarkCompleted("legacy_text_send_cancelled");
            }
            else
            {
                lease.MarkFailed("legacy_text_send_failed");
            }
            if (usedFirstInquiryFixedReply && !sendOk)
            {
                if (sendIsIndeterminate)
                {
                    Log.Error("旧文本路径首条咨询发送结果不确定，保留首条资格占位等待回显核验: seller="
                        + burst.SellerNick + ", buyer=" + burst.BuyerNick
                        + ", reason=" + sendFailureReason);
                }
                else
                {
                    FirstInquiryFixedReplyService.ReleaseReservation(
                        burst.SellerNick, burst.BuyerNick, sendFailureReason, burst.ShopKey);
                }
            }
            if (conversationCtl != null)
            {
                conversationCtl.SetSendResult(sendOk, sendOk
                    ? "已发送（合并本轮买家消息）"
                    : sendCancelled ? "未发送：发送前会话状态门禁已取消"
                    : "发送失败：" + sendFailureReason);
            }
            Log.Info("文本真实流程完成: trace=" + burst.CorrelationId
                + ", success=" + sendOk
                + ", cancelled=" + sendCancelled
                + ", indeterminate=" + sendIsIndeterminate
                + ", totalMs=" + Math.Max(0, (long)(DateTime.Now - detectedAt).TotalMilliseconds));
            if (sendCancelled)
                ResponseProgressTracker.Cancel(
                    burst.SellerNick, burst.BuyerNick, "旧文本发送前会话门禁取消", burst.ShopKey);
            else if (sendOk)
                ResponseProgressTracker.Complete(burst.SellerNick, burst.BuyerNick, burst.ShopKey);
            else
                ResponseProgressTracker.Fail(
                    burst.SellerNick, burst.BuyerNick,
                    "文本答案已生成，但实际发送未确认：" + sendFailureReason, burst.ShopKey);
        }

        private async Task ProcessVisionBurstAsync(
            BuyerMessageBurstLease lease,
            BuyerMessageBurstItem visionItem)
        {
            var burst = lease.Burst;
            var detectedAt = burst.Items.Min(x => x.ReceivedAt);
            var autoSend = Params.Robot.GetIsAutoReply();
            var ctl = ResponseProgressTracker.BeginAnswer(
                burst.SellerNick,
                burst.BuyerNick,
                burst.CombinedQuestion,
                detectedAt,
                burst.ShopKey);
            var task = new VisionReplyTask
            {
                ShopId = burst.ShopKey,
                SellerNick = burst.SellerNick,
                BuyerNick = burst.BuyerNick,
                MessageKey = visionItem.MessageKey,
                Message = visionItem.Message,
                BrowserClient = CDP,
                CombinedQuestion = burst.CombinedQuestion,
                DeferLearningUntilDelivered = true
            };
            Log.Info("视觉AI处理开始: trace=" + burst.CorrelationId
                + ", generation=" + burst.SessionGeneration
                + ", messageRef=" + MyWebSocketServer.DiagnosticRef("message", visionItem.MessageKey));
            var result = await _visionRequestService.ExecuteAsync(task, CancellationToken.None);
            Log.Info("视觉AI处理返回: trace=" + burst.CorrelationId
                + ", success=" + (result != null && result.Success)
                + ", answerPresent=" + (result != null && !string.IsNullOrWhiteSpace(result.Answer))
                + ", latencyMs=" + (result == null ? -1 : result.LatencyMs));
            if (!lease.IsCurrent)
            {
                Log.Info("买家在视觉AI生成期间发送了新消息，旧视觉草稿已作废。buyer=" + burst.BuyerNick);
                return;
            }

            if (!result.Success || string.IsNullOrWhiteSpace(result.Answer))
            {
                var note = "已跳过：" + (string.IsNullOrWhiteSpace(result.Error) ? "视觉识别失败" : result.Error) + "，未向买家发送消息。";
                ResponseProgressTracker.Fail(burst.SellerNick, burst.BuyerNick, note, burst.ShopKey);
                Log.Info("视觉消息跳过: seller=" + burst.SellerNick + ", buyer=" + burst.BuyerNick + ", messageId=" + visionItem.MessageKey + ", endpoint=" + result.EndpointName + ", model=" + result.VisionModel + ", latencyMs=" + result.LatencyMs + ", reason=" + result.Error);
                return;
            }

            var deduplication = ReplyDeduplicationService.EnsureDistinct(
                burst.SellerNick,
                burst.BuyerNick,
                burst.CombinedQuestion,
                result.Answer,
                lease.CancellationToken,
                result.IsKnowledgeV2DirectAnswer,
                result.ApprovedV2KnowledgeEvidence);
            var answer = deduplication.Answer;
            if (string.IsNullOrWhiteSpace(answer) || answer.StartsWith("错误：", StringComparison.Ordinal))
            {
                lease.MarkFailed("vision_pre_send_validation_failed");
                ResponseProgressTracker.Fail(burst.SellerNick, burst.BuyerNick, "视觉答案校验失败", burst.ShopKey);
                return;
            }
            if (!await lease.ConfirmStableAsync(220))
            {
                Log.Info("发送前发现买家补充了新消息，旧视觉答案未展示也未发送。buyer=" + burst.BuyerNick);
                return;
            }

            var source = deduplication.Regenerated && !string.IsNullOrWhiteSpace(deduplication.Source)
                ? deduplication.Source
                : "AI生成";
            var answerReadyAt = DateTime.Now;
            ctl = ResponseProgressTracker.SetAnswerReady(
                burst.SellerNick,
                burst.BuyerNick,
                burst.CombinedQuestion,
                answer,
                source,
                detectedAt,
                answerReadyAt,
                burst.ShopKey);
            BotRuntimeStats.RecordDisplayedAnswer(autoSend);
            Log.Info("视觉答案已生成: trace=" + burst.CorrelationId
                + ", answerSource=" + source
                + ", totalToAnswerMs=" + Math.Max(0, (long)(answerReadyAt - detectedAt).TotalMilliseconds)
                + ", visionApiMs=" + result.LatencyMs);
            if (!autoSend)
            {
                if (ctl != null) ctl.SetStatus("仅生成答案", true);
                ResponseProgressTracker.Complete(burst.SellerNick, burst.BuyerNick, burst.ShopKey);
                return;
            }
            if (!lease.IsCurrent)
            {
                if (ctl != null) ctl.SetSendResult(false, "未发送：买家刚刚补充了新消息，正在重新组织回复");
                ResponseProgressTracker.Cancel(
                    burst.SellerNick, burst.BuyerNick, "视觉回复generation已失效", burst.ShopKey);
                return;
            }

            string visionRelevanceReason;
            if (!ParallelReplyRelevanceGate.ShouldSend(
                burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, detectedAt,
                out visionRelevanceReason, false, burst.ShopKey))
            {
                var suppressed = "发送前检测到人工接管或买家问题已变化，已阻止视觉旧回复：" + visionRelevanceReason;
                lease.MarkCompleted("vision_final_relevance_suppressed");
                if (ctl != null) ctl.SetSendResult(false, suppressed);
                ResponseProgressTracker.Cancel(burst.SellerNick, burst.BuyerNick, suppressed, burst.ShopKey);
                Log.Info("视觉自动回复最终发送门禁阻止迟到回复: buyer=" + burst.BuyerNick
                    + ", reason=" + visionRelevanceReason);
                return;
            }
            if (!lease.MarkSending("vision_send_started"))
            {
                const string invalidBeforeVisionSend = "未发送：视觉回复generation在发送前已失效";
                if (ctl != null) ctl.SetSendResult(false, invalidBeforeVisionSend);
                ResponseProgressTracker.Cancel(
                    burst.SellerNick, burst.BuyerNick, invalidBeforeVisionSend, burst.ShopKey);
                return;
            }

            if (!string.IsNullOrWhiteSpace(result.ConditionalAdviceKey)
                && !ConditionalBusinessAdviceService.IsSafeRefundSuggestionText(answer))
            {
                if (ctl != null) ctl.SetSendResult(false, "未发送：条件性售后建议最终话术未通过安全复核");
                lease.MarkCompleted("conditional_advice_final_text_unsafe");
                ResponseProgressTracker.Complete(burst.SellerNick, burst.BuyerNick, burst.ShopKey);
                return;
            }

            var conditionalAdviceReserved = false;
            if (!string.IsNullOrWhiteSpace(result.ConditionalAdviceKey))
            {
                string reserveReason;
                conditionalAdviceReserved = ConditionalBusinessAdviceService.TryReserveDelivery(
                    burst.ShopKey, burst.SellerNick, burst.BuyerNick,
                    result.ConditionalAdviceOrderId, result.ConditionalAdviceItemId,
                    result.ConditionalAdviceItemTitle, result.ConditionalAdviceSkuText, result.ConditionalAdviceKey,
                    result.ConditionalAdviceImageMessageKey, result.ConditionalAdviceImageKnowledgeId,
                    out reserveReason);
                if (!conditionalAdviceReserved)
                {
                    if (ctl != null) ctl.SetSendResult(false, "未发送：" + reserveReason);
                    lease.MarkCompleted("conditional_business_advice_duplicate_or_unverified");
                    ResponseProgressTracker.Complete(burst.SellerNick, burst.BuyerNick, burst.ShopKey);
                    return;
                }
            }

            // A later cancellation may follow an earlier transport attempt; do not
            // release the idempotency key unless no attempt ever passed this guard.
            var conditionalAdviceSendMayHaveStarted = false;
            Func<bool> visionPreSendGuard = () =>
            {
                if (!lease.IsCurrent || lease.CancellationToken.IsCancellationRequested
                    || !Params.Robot.CanUseRobotReal || !Params.Robot.GetIsAutoReply())
                    return false;
                if (conditionalAdviceReserved
                    && !ConditionalBusinessAdviceService.IsEvidenceStillValid(
                        burst.ShopKey, burst.SellerNick, burst.BuyerNick,
                        result.ConditionalAdviceOrderId,
                        result.ConditionalAdviceItemId,
                        result.ConditionalAdviceItemTitle,
                        result.ConditionalAdviceSkuText,
                        result.ConditionalAdviceImageMessageKey,
                        result.ConditionalAdviceImageKnowledgeId))
                    return false;
                string globalLeaseReason;
                if (conditionalAdviceReserved
                    && !ConditionalBusinessAdviceService.RenewDistributedDelivery(
                        burst.ShopKey, burst.SellerNick, burst.BuyerNick,
                        result.ConditionalAdviceOrderId, result.ConditionalAdviceKey,
                        out globalLeaseReason))
                {
                    Log.Info("旧视觉发送路径全局幂等租约已失效，阻止发送: " + globalLeaseReason);
                    return false;
                }
                string latestReason;
                var shouldSend = ParallelReplyRelevanceGate.ShouldSend(
                    burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, detectedAt,
                    out latestReason, false, burst.ShopKey);
                if (!shouldSend || !VisionRequestService.CanSendCurrentAnswer(
                    burst, result, answer, false, result.IsKnowledgeV2DirectAnswer))
                    return false;
                if (conditionalAdviceReserved)
                    conditionalAdviceSendMayHaveStarted = true;
                return true;
            };
            bool sendOk;
            try
            {
                sendOk = await SendTextWithRetryAsync(
                    burst.BuyerNick, answer, 1, lease.CancellationToken, visionPreSendGuard);
            }
            catch (OperationCanceledException)
            {
                if (conditionalAdviceReserved)
                    ConditionalBusinessAdviceService.CompleteDelivery(
                        burst.ShopKey, burst.SellerNick, burst.BuyerNick,
                        result.ConditionalAdviceOrderId, result.ConditionalAdviceKey, false, !conditionalAdviceSendMayHaveStarted);
                throw;
            }
            var sendCancelled = !sendOk && rpa != null && rpa.LastSendWasCancelled;
            var sendFailureReason = rpa == null
                ? "发送器不可用，未能确认实际送达状态"
                : rpa.GetSendFailureReason();
            if (conditionalAdviceReserved)
                ConditionalBusinessAdviceService.CompleteDelivery(
                    burst.ShopKey, burst.SellerNick, burst.BuyerNick,
                    result.ConditionalAdviceOrderId, result.ConditionalAdviceKey,
                    sendOk, !conditionalAdviceSendMayHaveStarted);
            if (sendOk) lease.MarkCompleted("vision_send_completed");
            else if (sendCancelled) lease.MarkCompleted("vision_send_cancelled");
            else lease.MarkFailed("vision_send_failed");
            if (sendOk)
            {
                ReplyDeduplicationService.RememberDelivered(
                    burst.SellerNick, burst.BuyerNick, answer, burst.ShopKey);
            }
            if (ctl != null) ctl.SetSendResult(sendOk, sendOk
                ? "已发送（合并图片与本轮消息）"
                : sendCancelled ? "未发送：发送前会话状态门禁已取消"
                : "识别完成，但目标买家会话未确认，未发送。原因：" + sendFailureReason);
            Log.Info("视觉真实流程完成: buyer=" + burst.BuyerNick + ", success=" + sendOk
                + ", cancelled=" + sendCancelled
                + ", totalMs=" + Math.Max(0, (long)(DateTime.Now - detectedAt).TotalMilliseconds));
            if (sendCancelled)
                ResponseProgressTracker.Cancel(
                    burst.SellerNick, burst.BuyerNick, "旧视觉发送前会话门禁取消", burst.ShopKey);
            else if (sendOk)
                ResponseProgressTracker.Complete(burst.SellerNick, burst.BuyerNick, burst.ShopKey);
            else
                ResponseProgressTracker.Fail(
                    burst.SellerNick, burst.BuyerNick,
                    "视觉答案已生成，但实际发送未确认：" + sendFailureReason, burst.ShopKey);
        }

        private void AddSkippedConversation(string seller, string buyer, string question, string note)
        {
            if (Desk.Inst == null) return;
            var ctl = Desk.Inst.AddConversation(seller, buyer, question, note, false);
            if (ctl != null) ctl.SetSkipped(note);
        }

        private static void LogInboundStage(string shopId, string seller, string buyer, string stage, string detail)
        {
            Log.Info("千牛买家入站阶段: shopRef="
                + MyWebSocketServer.DiagnosticRef("shop", shopId)
                + ", sellerRef=" + MyWebSocketServer.DiagnosticRef("seller", seller)
                + ", buyerRef=" + MyWebSocketServer.DiagnosticRef("buyer", buyer)
                + ", stage=" + (stage ?? string.Empty)
                + ", detail=" + (detail ?? string.Empty));
        }

        private async void Cdp_EvRecieveNewMessage(object sender, RecieveNewMessageEventArgs e)
        {
            if (e == null || string.IsNullOrWhiteSpace(e.Message))
            {
                LogInboundStage(CDP == null ? string.Empty : CDP.ShopId, _seller == null ? string.Empty : _seller.Nick, string.Empty, "event-empty", "payloadPresent=false");
                return;
            }
            var sourceClient = sender as CDPClient;
            var sourceServer = MyWebSocketServer.WSocketSvrInst;
            if (sourceClient == null || !ReferenceEquals(CDP, sourceClient))
            {
                LogInboundStage(sourceClient == null ? string.Empty : sourceClient.ShopId, _seller == null ? string.Empty : _seller.Nick, string.Empty, "event-source-rejected", "sourceIsCurrentCdp=false");
                return;
            }
            ShopContext shop;
            try { shop = ShopContextLocator.ResolveRuntimeBySeller(this); }
            catch (Exception ex)
            {
                LogInboundStage(sourceClient.ShopId, _seller == null ? string.Empty : _seller.Nick, string.Empty, "shop-resolution-failed", ex.GetType().Name);
                Log.ErrorWithMaxCount("千牛消息处理因无法确认源店铺而停止: " + ex.Message, 10);
                return;
            }

            if (shop == null || !IsRemoteEchoSessionCurrent(sourceClient, sourceServer, shop.ShopKey))
            {
                LogInboundStage(shop == null ? sourceClient.ShopId : shop.ShopId, _seller == null ? string.Empty : _seller.Nick, string.Empty, "authority-rejected", "shopOrSessionNotAuthoritative=true");
                return;
            }
            LogInboundStage(shop.ShopId, _seller == null ? string.Empty : _seller.Nick, string.Empty, "event-accepted", "payloadLength=" + e.Message.Length);

            using (ShopSettingsScope.Enter(shop))
            {
                await _incomingMessageGate.WaitAsync();
                try
            {
                // The transport checked authority when it raised the event. Its
                // continuation may have queued behind our gate while CDP was rebound.
                if (!IsRemoteEchoSessionCurrent(sourceClient, sourceServer, shop.ShopKey))
                {
                    LogInboundStage(shop.ShopId, _seller == null ? string.Empty : _seller.Nick, string.Empty, "authority-expired-after-gate", "sessionNoLongerAuthoritative=true");
                    return;
                }
                var observers = EvRecieveNewMessage;
                if (observers != null)
                {
                    foreach (EventHandler<RecieveNewMessageEventArgs> observer in observers.GetInvocationList())
                    {
                        // An earlier observer can run synchronously while the WebSocket
                        // owner changes. Do not present this old payload to the next one.
                        if (!IsRemoteEchoSessionCurrent(sourceClient, sourceServer, shop.ShopKey)) return;
                        try
                        {
                            observer(this, e);
                        }
                        catch (Exception observerError)
                        {
                            // Raw-message observers are independent subscribers (learning,
                            // order bridges, diagnostics and UI). A faulty optional observer
                            // must never abort the authoritative ingress parser below.
                            LogInboundStage(
                                shop.ShopId,
                                _seller == null ? string.Empty : _seller.Nick,
                                string.Empty,
                                "observer-failed",
                                "handler=" + (observer.Method == null ? "unknown" : observer.Method.Name)
                                    + ", error=" + observerError.GetType().Name);
                            Log.ErrorWithMaxCount(
                                "千牛原始消息观察器执行失败，已隔离并继续核心入站处理: "
                                    + observerError.GetType().Name,
                                20);
                        }
                    }
                }

                Log.Info("收到千牛新消息事件: payloadLength=" + ((e == null || e.Message == null) ? 0 : e.Message.Length));
                var chatRes = JsonConvert.DeserializeObject<ChatResponse>(e.Message);
                if (chatRes == null || chatRes.result == null)
                {
                    LogInboundStage(shop.ShopId, _seller == null ? string.Empty : _seller.Nick, string.Empty, "payload-parse-failed", "resultPresent=false");
                    Log.Error("收到新消息但无法解析: payloadLength=" + ((e == null || e.Message == null) ? 0 : e.Message.Length));
                    return;
                }

                var messages = chatRes.result
                    .Where(m => m != null)
                    .OrderBy(IncomingMessageSafety.GetSortValue)
                    .ToList();
                LogInboundStage(shop.ShopId, _seller == null ? string.Empty : _seller.Nick, string.Empty, "payload-parsed", "messageCount=" + messages.Count);

                // 同一批次和随后几秒到达的消息全部进入按买家隔离的聚合器。
                // 聚合器只在买家停止输入后生成一次答案，不再丢弃较早的短片段。
                foreach (var message in messages)
                {
                    // Awaiting the preceding item or pacing delay may have retired this source.
                    if (!IsRemoteEchoSessionCurrent(sourceClient, sourceServer, shop.ShopKey)) break;
                    try
                    {
                        LogInboundStage(shop.ShopId, _seller == null ? string.Empty : _seller.Nick,
                            message == null || message.fromid == null ? string.Empty : message.fromid.nick,
                            "message-dispatched", "sort=" + IncomingMessageSafety.GetSortValue(message));
                        var processingTask = ProcessIncomingMessageAsync(message);
                        if (processingTask != null && !processingTask.IsCompleted)
                        {
                            // Order replies have a durable action ledger and may take much longer
                            // than ingress. Observe them asynchronously so the shared receive gate
                            // is released for the next buyer message instead of serializing on send.
                            _ = ObserveInboundProcessingAsync(processingTask);
                        }
                        else if (processingTask != null)
                        {
                            await processingTask;
                        }
                    }
                    catch (Exception ex)
                    {
                        // One malformed or transiently failing message must not abort the
                        // remaining messages in the same Qianniu payload.
                        Log.ErrorWithMaxCount("单条千牛消息处理失败，已隔离并继续处理同批次后续消息: " + ex.Message, 20);
                    }
                    await Task.Delay(30);
                }
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
            }
                finally
                {
                    _incomingMessageGate.Release();
                }
            }
        }

        private async Task ObserveInboundProcessingAsync(Task processingTask)
        {
            if (processingTask == null) return;
            try
            {
                await processingTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Log.Info("异步订单入站处理已取消；买家消息接收门禁不受影响。");
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("异步订单入站处理失败（独立于消息接收门禁）: " + ex.Message, 20);
            }
        }

        private void Cdp_EvMessageNotity(object sender, MessageNotifyEventArgs e)
        {
            if (EvMessageNotity != null)
            {
                EvMessageNotity(this, e);
            }
        }

        private void Cdp_EvBuyerSwitched(object sender, BuyerSwitchedEventArgs e)
        {
            if (e == null) return;
            Seller = e.Seller;
            // A programmatic application.openChat may update this QN's buyer but must
            // not steal the process-wide current-shop pointer from the visible seller.
            if (!e.IsProgrammatic) CurQN = this;
            string nonBuyerReason;
            if (e.Buyer != null && NonBuyerConversationGuard.ShouldBlockConversation(e.Seller, e.Buyer, out nonBuyerReason))
            {
                Log.Info("非买家会话切换已拒绝，不污染当前buyer也不触发买家切换订阅: reason=" + nonBuyerReason);
                return;
            }
            Buyer = e.Buyer;
            SetActiveConversationByNick(e.Seller == null ? string.Empty : e.Seller.Nick, e.Buyer == null ? string.Empty : e.Buyer.Nick, "buyerSwitched");
            if (EvBuyerSwitched != null)
            {
                EvBuyerSwitched(this, e);
            }
        }

        public static QN GetByShopIdentity(LocalUser seller)
        {
            if (seller == null) throw new ArgumentNullException("seller");
            var shop = ShopContextLocator.ResolveRuntimeBySellerIdentity(seller);
            lock (QNSetLock)
            {
                var matches = QNSet
                    .Where(q => q != null && q._seller != null)
                    .Select(q => new { Qn = q, ShopId = TryGetShopId(q._seller) })
                    .Where(x => string.Equals(x.ShopId, shop.ShopId, StringComparison.Ordinal))
                    .ToList();
                if (matches.Count > 1 && matches.Any(x =>
                    !ShopIdentityResolver.Resolve(x.Qn._seller).HasStableSellerId))
                    throw new InvalidOperationException("昵称回退身份对应多个千牛实例，已阻止合并。");

                var qn = matches
                    .OrderByDescending(x => ActiveShopSessionRegistry.IsActive(x.Qn))
                    .Select(x => x.Qn)
                    .FirstOrDefault();
                if (qn == null)
                {
                    qn = new QN(seller);
                    QNSet.Add(qn);
                }
                else
                {
                    // Same stable ShopId may receive refreshed login metadata/nickname.
                    qn._seller = seller;
                }
                return qn;
            }
        }

        // Compatibility alias. Identity is resolved by TargetId/ShopKey, not nick or display.
        public static QN GetByNick(LocalUser seller)
        {
            return GetByShopIdentity(seller);
        }

        // Legacy entry point retained; the supplied value is the canonical ShopId.
        public static QN FindExistingByShopKey(string shopKey)
        {
            return FindExistingByShopId(shopKey);
        }

        public static QN FindExistingByShopId(string shopId)
        {
            shopId = (shopId ?? string.Empty).Trim();
            if (shopId.Length == 0) return null;
            lock (QNSetLock)
            {
                return QNSet
                    .Where(q => q != null && q._seller != null)
                    .Select(q => new { Qn = q, ShopId = TryGetShopId(q._seller) })
                    .Where(x => string.Equals(x.ShopId, shopId, StringComparison.Ordinal))
                    .OrderByDescending(x => ActiveShopSessionRegistry.IsActive(x.Qn))
                    .Select(x => x.Qn)
                    .FirstOrDefault();
            }
        }

        public static QN FindExistingBySellerNick(string sellerNick)
        {
            sellerNick = (sellerNick ?? string.Empty).Trim();
            if (sellerNick.Length == 0) return null;

            var scopedShop = ShopSettingsScope.Current;
            if (scopedShop != null)
            {
                return string.Equals((scopedShop.SellerNick ?? string.Empty).Trim(),
                    sellerNick, StringComparison.Ordinal)
                    ? FindExistingByShopId(scopedShop.ShopId)
                    : null;
            }

            var activeShopId = ActiveShopSessionRegistry.GetActiveShopId();
            if (activeShopId.Length > 0)
            {
                if (!string.Equals(ActiveShopSessionRegistry.GetActiveSellerNick(),
                    sellerNick, StringComparison.Ordinal)) return null;
                return FindExistingByShopId(activeShopId);
            }

            try
            {
                var shop = ShopContextLocator.ResolveRuntimeBySellerNick(sellerNick);
                return FindExistingByShopId(shop.ShopId);
            }
            catch
            {
                return null;
            }
        }

        private static string TryGetShopId(LocalUser seller)
        {
            try { return ShopIdentityResolver.Resolve(seller).ShopId; }
            catch { return string.Empty; }
        }

        public void SendTimiMsg(string userId, string smartTip)
        {
            cdp.SendTimiMsg(userId, smartTip);
        }

        public void TransferContact(string contactID, string targetID, string reason = "")
        {
            cdp.TransferContact(contactID, targetID, reason);
        }

        public void LightOff(string ccode)
        {
            cdp.LightOff(ccode);
        }

        public void MarkRead(string ccode, string clientId, string messageId)
        {
            cdp.MarkRead(ccode, clientId, messageId);
        }

        public async Task<LocalUserResponse> GetCurrentUser()
        {
            return await cdp.GetCurrentUser();
        }

        public void InsertText2Inputbox(string uid, string text)
        {
            cdp.InsertText2Inputbox(uid, text);
        }

        public async Task<bool> IsInputboxEmpty()
        {
            return await cdp.IsInputboxEmpty();
        }

        public void BrowserUrl(string url)
        {
            cdp.BrowserUrl(url);
        }

        public void SendRemindPayCard(string encryptedBuyerId, string orderId)
        {
            cdp.SendRemindPayCard(encryptedBuyerId, orderId);
        }

        public void RecallMessage(string ccode, string clientId, string messageId)
        {
            cdp.RecallMessage(ccode, clientId, messageId);
        }

        public void OpenChat(string nick)
        {
            cdp.OpenChat(nick);
        }

        public void SendCoupon(string buyerNick, string activityId)
        {
            cdp.SendCoupon(buyerNick, activityId);
        }

        public void CloseChat(string contactID)
        {
            cdp.CloseChat(contactID);
        }

        public void GetRemoteHisMsg(string ccode)
        {
            cdp.GetRemoteHisMsg(ccode);
        }

        public async Task<AccountStatusResponse> GetAccountStatus()
        {
            return await cdp.GetAccountStatus();
        }

        public async Task<ItemRecordResponse> GetItemRecords(string encryptId)
        {
            return await cdp.GetItemRecords(encryptId);
        }

        public async Task<SearchUserResponse> SearchBuyerUser(string searchQuery)
        {
            return await cdp.SearchBuyerUser(searchQuery);
        }

        public async Task<BuyerInfoResponse> GetBuyerInfo(string encryptId)
        {
            return await cdp.GetBuyerInfo(encryptId);
        }

        public async Task<ZnkfTradeQueryResponse> GetBuyerTrades(string securityBuyerUid, string bizOrderId)
        {
            return await cdp.GetBuyerTrades(securityBuyerUid, bizOrderId);
        }

        public async Task<ConversationResponse> GetCurrentConversationID()
        {
            return await cdp.GetCurrentConversationID();
        }
    }
}
