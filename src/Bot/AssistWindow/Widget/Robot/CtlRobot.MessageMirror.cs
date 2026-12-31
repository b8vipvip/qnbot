using Bot.Automation.ChatDeskNs;
using Bot.ChromeNs;
using Bot.ShopScope;
using Bot.Knowledge;
using Bot.ShopScope;
using BotLib;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Bot.AssistWindow.Widget.Robot
{
    public partial class CtlRobot
    {
        private DispatcherTimer _messageMirrorTimer;
        private string _messageMirrorShopId = string.Empty;
        private string _messageMirrorSeller = string.Empty;
        private string _messageMirrorBuyer = string.Empty;
        private string _messageMirrorSignature = string.Empty;
        private List<ConversationContextTurn> _messageMirrorRenderedTurns;
        private DateTime _messageMirrorLastRemoteRefresh = DateTime.MinValue;
        private readonly ConcurrentDictionary<string, byte> _messageMirrorHistoryRequests =
            new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        private bool _buyerDirectAnswerSaveInProgress;
        private string _messageMirrorStatus = string.Empty;
        private string _messageMirrorHistoryStatus = string.Empty;
        private long _messageMirrorViewGeneration;
        private bool _messageMirrorShowHistoryStatus;

        private void SetMessageMirrorStatus(string status)
        {
            if (txtMirrorStatus == null) return;
            status = status ?? "消息镜像状态未知";
            if (string.Equals(_messageMirrorStatus, status, StringComparison.Ordinal)) return;
            txtMirrorStatus.Text = status + " · " + DateTime.Now.ToString("HH:mm:ss");
            _messageMirrorStatus = status;
        }

        // Async history diagnostics belong to one rendered conversation, not
        // the next buyer's view, and must not overwrite a populated timeline.
        private void SetMessageMirrorHistoryStatus(long viewGeneration, string status)
        {
            if (viewGeneration != _messageMirrorViewGeneration) return;
            _messageMirrorHistoryStatus = status;
            if (_messageMirrorShowHistoryStatus && IsVisible)
                SetMessageMirrorStatus(status);
        }

        private static void LogMessageMirrorStage(string shopId, string seller, string buyer, string stage, string detail)
        {
            Log.Info("千牛消息镜像阶段: shopRef="
                + MyWebSocketServer.DiagnosticRef("shop", shopId)
                + ", sellerRef=" + MyWebSocketServer.DiagnosticRef("seller", seller)
                + ", buyerRef=" + MyWebSocketServer.DiagnosticRef("buyer", buyer)
                + ", stage=" + (stage ?? string.Empty)
                + ", detail=" + (detail ?? string.Empty));
        }

        private void StartMessageMirror()
        {
            if (_messageMirrorTimer == null)
            {
                _messageMirrorTimer = new DispatcherTimer
                {
                    // Realtime arrivals and buyer switches already request an immediate refresh.
                    // The fallback polling must not rescan up to 100 messages 3x/second.
                    Interval = TimeSpan.FromSeconds(1)
                };
                _messageMirrorTimer.Tick += (s, e) => RefreshMessageMirror(false);
                Unloaded += CtlRobot_MessageMirrorUnloaded;
            }

            _messageMirrorTimer.Start();
            RefreshMessageMirror(true);
        }

        private void CtlRobot_MessageMirrorUnloaded(object sender, RoutedEventArgs e)
        {
            if (_messageMirrorTimer != null) _messageMirrorTimer.Stop();
        }

        private QN ResolveMessageMirrorQn()
        {
            var qn = _preQN;
            if (qn == null || qn.Seller == null || qn.Buyer == null)
                qn = QN.CurQN;
            if (qn == null || qn.Seller == null || qn.Buyer == null) return null;

            var seller = (qn.Seller.Nick ?? string.Empty).Trim();
            var buyer = (qn.Buyer.Nick ?? string.Empty).Trim();
            if (seller.Length == 0 || buyer.Length == 0) return null;

            var activeShopId = ActiveShopSessionRegistry.GetActiveShopId();
            if (activeShopId.Length > 0)
            {
                string candidateShopId;
                try { candidateShopId = ShopIdentityResolver.Resolve(qn.Seller).ShopId; }
                catch { return null; }
                if (!string.Equals(candidateShopId, activeShopId, StringComparison.Ordinal)
                    || !ActiveShopSessionRegistry.IsCurrentSessionForReadOnlyUi(qn))
                {
                    // _preQN can outlive a seller-tab switch or CDP replacement.
                    // Rebind only to the exact globally arbitrated ShopId/session;
                    // a shared nickname or even the same ShopId is not enough to
                    // keep rendering a stale conversation wrapper.
                    // QN.CurQN is a convenience pointer and can be temporarily stale
                    // while the authoritative CDP session remains connected. Resolve the
                    // exact registry-owned ShopId + SessionId instead of trusting that
                    // global pointer to recover a read-only conversation.
                    var activeSessionId = ActiveShopSessionRegistry.GetActiveSessionId();
                    var current = ShopContextLocator.FindConnectedQnByShopId(
                        activeShopId, activeSessionId);
                    if (current == null || current.Seller == null || current.Buyer == null
                        || !ActiveShopSessionRegistry.IsCurrentSessionForReadOnlyUi(current))
                        return null;
                    qn = current;
                    seller = (qn.Seller.Nick ?? string.Empty).Trim();
                    buyer = (qn.Buyer.Nick ?? string.Empty).Trim();
                    if (seller.Length == 0 || buyer.Length == 0) return null;
                }
            }

            if (_desk != null)
            {
                ShopContext shop;
                try { shop = ShopContextLocator.ResolveRuntimeBySeller(qn); }
                catch { return null; }
                if (shop == null || !DeskSellerBindingRegistry.IsBoundToDeskForReadOnlyUi(
                    _desk, seller, shop.ShopId))
                    return null;
            }

            return qn;
        }

        private List<ConversationContextTurn> LoadMessageMirrorTurns(QN qn, string seller, string buyer)
        {
            // Let transient scope/store failures reach RefreshMessageMirror's outer
            // handler. Returning an empty list here makes a read failure indistinguishable
            // from a genuinely empty conversation and clears the last good UI timeline.
            var shop = ShopContextLocator.ResolveRuntimeBySeller(qn);
            using (ShopSettingsScope.Enter(shop))
            {
                var internalBuyer = BuyerIdentityAliasService.ResolveInternalNick(seller, buyer);
                if (string.IsNullOrWhiteSpace(internalBuyer)) internalBuyer = buyer;
                return ConversationContextStore.GetMirrorTurns(seller, internalBuyer, 100);
            }
        }

        private async void RequestMessageMirrorHistory(QN qn, string seller, string buyer, bool force)
        {
            if (qn == null || qn.Buyer == null) return;

            ShopContext shop;
            try
            {
                shop = ShopContextLocator.ResolveRuntimeBySeller(qn);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("请求千牛镜像历史刷新失败：未能确认ShopId: " + ex.Message, 10);
                return;
            }
            if (shop == null || string.IsNullOrWhiteSpace(shop.ShopId)) return;

            // Bind this history request to the exact physical CDP session that
            // produced the conversation snapshot. A same-ShopId replacement may
            // become authoritative while an async identity/history read is pending.
            var sourceClient = qn.CDP;
            var sourceSessionId = sourceClient == null ? string.Empty : sourceClient.SessionId;
            if (sourceClient == null || sourceClient.IsInvalidated || sourceClient.IsShopIdentityRetired
                || !ActiveShopSessionRegistry.IsCurrentSessionForReadOnlyUi(qn))
            {
                SetMessageMirrorHistoryStatus(_messageMirrorViewGeneration, "当前千牛 CDP 会话不是本店权威会话，已暂停历史同步");
                LogMessageMirrorStage(shop.ShopId, seller, buyer, "history-source-not-authoritative", "dispatch=blocked");
                return;
            }

            string internalBuyer;
            using (ShopSettingsScope.Enter(shop))
            {
                internalBuyer = BuyerIdentityAliasService.ResolveInternalNick(seller, buyer);
                if (string.IsNullOrWhiteSpace(internalBuyer)) internalBuyer = buyer;
            }
            var requestKey = BuildConversationKey(shop.ShopId, seller, internalBuyer);

            if (!force && _messageMirrorLastRemoteRefresh != DateTime.MinValue
                && DateTime.Now - _messageMirrorLastRemoteRefresh < TimeSpan.FromSeconds(5))
            {
                return;
            }
            if (!_messageMirrorHistoryRequests.TryAdd(requestKey, 0)) return;

            var viewGeneration = _messageMirrorViewGeneration;
            SetMessageMirrorHistoryStatus(viewGeneration, "正在尝试从千牛补抓历史");
            LogMessageMirrorStage(shop.ShopId, seller, internalBuyer, "history-request-start", force ? "forced=true" : "forced=false");
            _messageMirrorLastRemoteRefresh = DateTime.Now;
            try
            {
                // Reuse the active QN conversation's CCode when it is already known.
                // SetActiveConversationByNick may create a lightweight Nick/Display-only
                // snapshot; only that case needs an extra live CDP identity read.
                var current = qn.Buyer;
                var ccode = current != null
                    && BuyerIdentityAliasService.AreEquivalent(seller, current.Nick, buyer)
                    ? (current.Ccode ?? string.Empty).Trim()
                    : string.Empty;
                if (ccode.Length == 0)
                {
                    if (qn.CDP == null)
                    {
                        SetMessageMirrorHistoryStatus(viewGeneration, "等待千牛 CDP 通道就绪，稍后自动重试");
                        LogMessageMirrorStage(shop.ShopId, seller, internalBuyer, "waiting-cdp", "cdpReady=false");
                        Log.ErrorWithMaxCount("千牛镜像历史刷新暂缓：当前千牛CDP通道尚未就绪，等待重试。", 10);
                        return;
                    }
                    var response = await qn.CDP.GetCurrentConversationIDForHistory();
                    current = response == null ? null : response.Result;
                }
                if (current == null || string.IsNullOrWhiteSpace(current.Nick))
                {
                    SetMessageMirrorHistoryStatus(viewGeneration, "无法读取当前买家会话身份，等待千牛会话就绪");
                    LogMessageMirrorStage(shop.ShopId, seller, internalBuyer, "waiting-conversation-identity", "identityAvailable=false");
                    Log.ErrorWithMaxCount("千牛镜像历史刷新暂缓：无法读取当前会话身份，等待重试。", 10);
                    return;
                }

                if (!ReferenceEquals(qn.CDP, sourceClient)
                    || sourceClient.IsInvalidated || sourceClient.IsShopIdentityRetired
                    || !string.Equals(sourceClient.SessionId, sourceSessionId, StringComparison.Ordinal)
                    || !ActiveShopSessionRegistry.IsCurrentSessionForReadOnlyUi(qn))
                {
                    SetMessageMirrorHistoryStatus(viewGeneration, "千牛 CDP 会话已切换，已取消旧会话历史请求");
                    LogMessageMirrorStage(shop.ShopId, seller, buyer, "history-source-session-changed", "dispatch=blocked");
                    return;
                }

                using (ShopSettingsScope.Enter(shop))
                {
                    BuyerIdentityAliasService.Observe(
                        seller,
                        current.Nick,
                        current.Display,
                        current.TargetId);
                    if (!BuyerIdentityAliasService.AreEquivalent(seller, current.Nick, buyer))
                    {
                        SetMessageMirrorHistoryStatus(viewGeneration, "当前千牛会话已切换，已阻止跨买家历史同步");
                        Log.Info("千牛镜像历史刷新已取消：当前会话已切换，避免跨买家历史串入。");
                        return;
                    }

                    if (ccode.Length == 0) ccode = (current.Ccode ?? string.Empty).Trim();
                    if (ccode.Length == 0
                        && BuyerIdentityAliasService.AreEquivalent(seller, qn.Buyer.Nick, current.Nick))
                    {
                        // Use a cached CCode only after the live endpoint confirms the same buyer.
                        ccode = (qn.Buyer.Ccode ?? string.Empty).Trim();
                    }
                    if (ccode.Length == 0)
                    {
                        SetMessageMirrorHistoryStatus(viewGeneration, "当前会话尚未提供历史记录标识 CCode，等待重试");
                        LogMessageMirrorStage(shop.ShopId, seller, internalBuyer, "waiting-ccode", "ccodeAvailable=false");
                        Log.ErrorWithMaxCount("千牛镜像历史刷新暂缓：当前会话尚未提供可用 CCode，等待重试。", 10);
                        return;
                    }

                    var activeQn = ResolveMessageMirrorQn();
                    if (activeQn == null || activeQn.Seller == null || activeQn.Buyer == null)
                    {
                        SetMessageMirrorHistoryStatus(viewGeneration, "当前权威会话暂不可用，已暂停历史同步");
                        return;
                    }
                    var activeShopId = ShopIdentityResolver.Resolve(activeQn.Seller).ShopId;
                    if (!string.Equals(activeShopId, shop.ShopId, StringComparison.Ordinal)
                        || !BuyerIdentityAliasService.AreEquivalent(seller, activeQn.Buyer.Nick, buyer)
                        || !ActiveShopSessionRegistry.IsCurrentSessionForReadOnlyUi(activeQn)
                        || !ReferenceEquals(activeQn.CDP, sourceClient)
                        || !string.Equals(activeQn.CDP.SessionId, sourceSessionId, StringComparison.Ordinal))
                    {
                        SetMessageMirrorHistoryStatus(viewGeneration, "权威店铺或买家身份不匹配，或 CDP 会话不匹配，已阻止跨会话同步");
                        LogMessageMirrorStage(shop.ShopId, seller, buyer, "history-dispatch-authority-mismatch", "dispatch=blocked");
                        return;
                    }

                    internalBuyer = BuyerIdentityAliasService.ResolveInternalNick(seller, current.Nick);
                    if (string.IsNullOrWhiteSpace(internalBuyer)) internalBuyer = buyer;
                    LogMessageMirrorStage(shop.ShopId, seller, internalBuyer, "history-request-dispatched",
                        "ccodeAvailable=true, sessionRef=" + MyWebSocketServer.DiagnosticRef("session", sourceSessionId));
                    var historyResult = await ConversationContextStore.RequestMirrorRemoteRefresh(
                        seller, internalBuyer, ccode, sourceClient, sourceSessionId);
                    if (historyResult == null)
                    {
                        SetMessageMirrorHistoryStatus(viewGeneration, "千牛历史同步未返回结果，稍后重试");
                        LogMessageMirrorStage(shop.ShopId, seller, internalBuyer, "history-result-missing", "resultPresent=false");
                    }
                    else if (historyResult.IsComplete)
                    {
                        var historyStatus = historyResult.MessagesFetched == 0
                            ? "千牛历史接口返回 0 条消息；等待实时消息或再次核对会话"
                            : "千牛历史已读取 " + historyResult.MessagesFetched + " 条，成功归并 " + historyResult.MessagesInWindow + " 条";
                        SetMessageMirrorHistoryStatus(viewGeneration, historyStatus);
                        LogMessageMirrorStage(shop.ShopId, seller, internalBuyer, "history-result-complete",
                            "fetched=" + historyResult.MessagesFetched + ", merged=" + historyResult.MessagesInWindow
                                + ", stopReason=" + historyResult.StopReason);
                    }
                    else if (string.Equals(historyResult.StopReason, "already_in_flight", StringComparison.Ordinal))
                    {
                        SetMessageMirrorHistoryStatus(viewGeneration, "已有千牛历史读取请求正在进行，等待其完成");
                        LogMessageMirrorStage(shop.ShopId, seller, internalBuyer, "history-result-in-flight", "requestAlreadyRunning=true");
                    }
                    else if (string.Equals(historyResult.StopReason, "throttled", StringComparison.Ordinal))
                    {
                        SetMessageMirrorHistoryStatus(viewGeneration, "历史接口刚刚查询过，等待下一次核对");
                        LogMessageMirrorStage(shop.ShopId, seller, internalBuyer, "history-result-throttled", "retryDeferred=true");
                    }
                    else if (string.Equals(historyResult.StopReason, "cdp_busy_deferred", StringComparison.Ordinal))
                    {
                        SetMessageMirrorHistoryStatus(viewGeneration, "千牛正在处理实时消息，历史补抓已让路，稍后自动重试");
                        LogMessageMirrorStage(shop.ShopId, seller, internalBuyer, "history-result-cdp-busy",
                            "retryDeferred=true, liveIngressPriority=preserved");
                    }
                    else
                    {
                        var historyStatus = "千牛历史同步未完成：" + (historyResult.StopReason ?? "unknown")
                            + (string.IsNullOrWhiteSpace(historyResult.ErrorCode) ? string.Empty : "（" + historyResult.ErrorCode + "）")
                            + "，稍后重试";
                        SetMessageMirrorHistoryStatus(viewGeneration, historyStatus);
                        LogMessageMirrorStage(shop.ShopId, seller, internalBuyer, "history-result-incomplete",
                            "stopReason=" + (historyResult.StopReason ?? string.Empty)
                                + ", errorCode=" + (historyResult.ErrorCode ?? string.Empty));
                    }
                }
            }
            catch (Exception ex)
            {
                SetMessageMirrorHistoryStatus(viewGeneration, "千牛历史读取失败：" + ex.GetType().Name + "，稍后重试");
                LogMessageMirrorStage(shop.ShopId, seller, buyer, "history-request-failed", ex.GetType().Name);
                Log.ErrorWithMaxCount("请求千牛镜像历史刷新失败：" + ex.Message, 10);
            }
            finally
            {
                byte ignored;
                _messageMirrorHistoryRequests.TryRemove(requestKey, out ignored);
            }
        }

        private void RefreshMessageMirror(bool force)
        {
            // Hidden WPF panels still exist and may retain DispatcherTimer ticks.
            // The authoritative transport timeline keeps updating without the UI.
            if (!IsVisible) return;
            try
            {
                var qn = ResolveMessageMirrorQn();
                if (qn == null)
                {
                    _messageMirrorShowHistoryStatus = false;
                    SetMessageMirrorStatus("无法确认当前店铺或会话身份，消息镜像暂停");
                    // A failed read-only identity probe is not proof that the buyer
                    // conversation ended. Preserve the last good timeline only when
                    // the raw candidate still proves the exact same ShopId/seller/
                    // buyer. A real buyer or shop switch must clear the old messages.
                    var candidate = _preQN;
                    if (candidate == null || candidate.Seller == null || candidate.Buyer == null)
                        candidate = QN.CurQN;
                    var preserveCurrentTimeline = false;
                    if (candidate != null && candidate.Seller != null && candidate.Buyer != null
                        && !string.IsNullOrWhiteSpace(_messageMirrorShopId)
                        && _messageMirrorRenderedTurns != null
                        && _messageMirrorRenderedTurns.Count > 0)
                    {
                        try
                        {
                            var candidateSeller = (candidate.Seller.Nick ?? string.Empty).Trim();
                            var candidateBuyer = (candidate.Buyer.Nick ?? string.Empty).Trim();
                            var candidateShopId = ShopIdentityResolver.Resolve(candidate.Seller).ShopId;
                            preserveCurrentTimeline =
                                string.Equals(candidateShopId, _messageMirrorShopId, StringComparison.Ordinal)
                                && string.Equals(candidateSeller, _messageMirrorSeller, StringComparison.Ordinal)
                                && BuyerIdentityAliasService.AreEquivalent(
                                    candidateSeller, candidateBuyer, _messageMirrorBuyer);
                        }
                        catch
                        {
                            preserveCurrentTimeline = false;
                        }
                    }
                    if (!preserveCurrentTimeline) RenderEmptyMessageMirror();
                    return;
                }

                var seller = (qn.Seller.Nick ?? string.Empty).Trim();
                var buyerDisplay = (qn.Buyer.Nick ?? string.Empty).Trim();
                var buyer = BuyerIdentityAliasService.ResolveInternalNick(seller, buyerDisplay);
                if (string.IsNullOrWhiteSpace(buyer)) buyer = buyerDisplay;
                var buyerLabel = BuyerIdentityAliasService.ResolveDisplay(seller, buyer);
                if (string.IsNullOrWhiteSpace(buyerLabel)) buyerLabel = buyerDisplay;

                var shopId = ShopIdentityResolver.Resolve(qn.Seller).ShopId;
                var identityChanged = !string.Equals(_messageMirrorShopId, shopId, StringComparison.Ordinal)
                    || !string.Equals(_messageMirrorSeller, seller, StringComparison.Ordinal)
                    || !string.Equals(_messageMirrorBuyer, buyer, StringComparison.Ordinal);

                if (identityChanged)
                {
                    _messageMirrorViewGeneration++;
                    _messageMirrorHistoryStatus = string.Empty;
                    _messageMirrorShowHistoryStatus = true;
                    SetMessageMirrorStatus("已确认当前会话，正在读取本地消息并补抓历史");
                    LogMessageMirrorStage(shopId, seller, buyer, "identity-bound", "identityChanged=true");
                    _messageMirrorShopId = shopId;
                    _messageMirrorSeller = seller;
                    _messageMirrorBuyer = buyer;
                    _messageMirrorSignature = string.Empty;
                    _messageMirrorRenderedTurns = null;
                    _messageMirrorLastRemoteRefresh = DateTime.MinValue;

                    // Never leave the previous shop/buyer's messages visible while
                    // the new identity is loading. For the same identity, however,
                    // a transient read failure must preserve the last good timeline.
                    stkDialog.Children.Clear();
                    grdTipNoConv.Visibility = Visibility.Visible;
                    stkDialog.Children.Add(grdTipNoConv);
                    RequestMessageMirrorHistory(qn, seller, buyer, true);
                }

                var turns = LoadMessageMirrorTurns(qn, seller, buyer);
                _messageMirrorShowHistoryStatus = turns.Count == 0;
                if (turns.Count == 0)
                {
                    // A throttled poll is not a new history attempt. Keep the
                    // last specific result (waiting for identity, missing CCode,
                    // failure, etc.) visible until a real attempt updates it.
                    SetMessageMirrorStatus(string.IsNullOrEmpty(_messageMirrorHistoryStatus)
                        ? "本地暂无消息，正在尝试从千牛补抓历史"
                        : _messageMirrorHistoryStatus);
                    RequestMessageMirrorHistory(qn, seller, buyer, false);
                    // A transient empty local snapshot is not proof that the current
                    // conversation has no messages. This can happen while a history
                    // backfill is being applied or the mirror store is momentarily
                    // unavailable; never replace a populated same-identity timeline
                    // with the "暂无聊天消息" placeholder on a refresh.
                    if (!identityChanged && _messageMirrorRenderedTurns != null
                        && _messageMirrorRenderedTurns.Count > 0)
                    {
                        return;
                    }
                }

                var signature = BuildMessageMirrorSignature(seller, buyer, turns);
                if (identityChanged || force || turns.Count != (_messageMirrorRenderedTurns == null ? 0 : _messageMirrorRenderedTurns.Count))
                    LogMessageMirrorStage(shopId, seller, buyer, turns.Count == 0 ? "timeline-empty" : "timeline-loaded", "turnCount=" + turns.Count + ", force=" + force);
                if (!force && string.Equals(signature, _messageMirrorSignature, StringComparison.Ordinal))
                {
                    if (turns.Count > 0) SetMessageMirrorStatus("已同步 " + turns.Count + " 条消息");
                    return;
                }

                var keepBottom = force || identityChanged
                    || scvBody.ScrollableHeight - scvBody.VerticalOffset < 48;
                try
                {
                    var appended = false;
                    if (!force && !identityChanged)
                        appended = TryAppendBuyerMessages(seller, buyerLabel, turns, keepBottom);
                    if (!appended)
                        RenderMessageMirror(seller, buyerLabel, buyer, turns, keepBottom);
                }
                catch
                {
                    // A partial visual update cannot be treated as a complete
                    // render or a valid append prefix. Retry a full render next tick.
                    _messageMirrorSignature = string.Empty;
                    _messageMirrorRenderedTurns = null;
                    throw;
                }

                _messageMirrorSignature = signature;
                _messageMirrorRenderedTurns = turns;
                if (turns.Count > 0) SetMessageMirrorStatus("已同步 " + turns.Count + " 条消息");
            }
            catch (Exception ex)
            {
                _messageMirrorShowHistoryStatus = false;
                SetMessageMirrorStatus("读取消息失败或界面刷新异常：" + ex.GetType().Name + "，等待重试");
                Log.ErrorWithMaxCount("刷新千牛镜像聊天区失败：" + ex.Message, 10);
            }
        }

        private static bool SameDisplayedTurn(ConversationContextTurn x, ConversationContextTurn y)
        {
            return x != null && y != null
                && string.Equals(x.Role, y.Role, StringComparison.Ordinal)
                && x.Timestamp == y.Timestamp
                && string.Equals(x.MessageKey, y.MessageKey, StringComparison.Ordinal)
                && x.Withdrawn == y.Withdrawn
                && string.Equals(x.Text, y.Text, StringComparison.Ordinal);
        }

        private bool TryAppendBuyerMessages(
            string seller, string buyer, IList<ConversationContextTurn> turns, bool keepBottom)
        {
            var displayed = _messageMirrorRenderedTurns;
            if (displayed == null || displayed.Count == 0
                || turns == null || turns.Count <= displayed.Count
                || stkDialog.Children.Count == 0
                || grdTipNoConv.Visibility != Visibility.Collapsed)
                return false;

            // Validate the entire immutable visible prefix *before* adding controls.
            // History backfills, deletions, withdrawals, Bot echoes, source edits,
            // date/order changes and 100-message window shifts must use the
            // original full render path to preserve provenance and action menus.
            for (var i = 0; i < displayed.Count; i++)
                if (!SameDisplayedTurn(displayed[i], turns[i])) return false;
            for (var i = displayed.Count; i < turns.Count; i++)
            {
                var turn = turns[i];
                if (turn == null
                    || !string.Equals(turn.Role, "user", StringComparison.Ordinal)
                    || turn.Withdrawn)
                    return false;
            }

            DateTime? previousDate = null;
            for (var i = displayed.Count - 1; i >= 0; i--)
            {
                if (displayed[i] == null || displayed[i].Timestamp == DateTime.MinValue)
                    continue;
                previousDate = displayed[i].Timestamp.Date;
                break;
            }

            for (var i = displayed.Count; i < turns.Count; i++)
            {
                var turn = turns[i];
                if (turn.Timestamp != DateTime.MinValue
                    && (!previousDate.HasValue || previousDate.Value != turn.Timestamp.Date))
                {
                    stkDialog.Children.Add(BuildMessageMirrorDateSeparator(turn.Timestamp.Date));
                    previousDate = turn.Timestamp.Date;
                }
                stkDialog.Children.Add(BuildMessageMirrorBubble(turn, seller, buyer));
            }

            if (keepBottom)
                Dispatcher.BeginInvoke(
                    new Action(() => scvBody.ScrollToEnd()),
                    DispatcherPriority.Background);
            return true;
        }

        private static string BuildMessageMirrorSignature(
            string seller,
            string buyer,
            IList<ConversationContextTurn> turns)
        {
            unchecked
            {
                long hash = 1469598103934665603L;
                foreach (var turn in turns ?? new List<ConversationContextTurn>())
                {
                    var value = (turn == null ? string.Empty
                        : (turn.Role ?? string.Empty) + "|" + turn.Timestamp.Ticks + "|"
                            + (turn.MessageKey ?? string.Empty) + "|" + turn.Withdrawn + "|"
                            + (turn.Text ?? string.Empty));
                    foreach (var ch in value)
                    {
                        hash ^= ch;
                        hash *= 1099511628211L;
                    }
                }
                return seller + "#" + buyer + "#" + (turns == null ? 0 : turns.Count) + "#" + hash;
            }
        }

        private void RenderEmptyMessageMirror()
        {
            var signature = "empty";
            if (string.Equals(_messageMirrorSignature, signature, StringComparison.Ordinal)
                && stkDialog.Children.Count > 0)
            {
                return;
            }

            _messageMirrorViewGeneration++;
            _messageMirrorHistoryStatus = string.Empty;
            _messageMirrorShowHistoryStatus = false;
            _messageMirrorSignature = signature;
            _messageMirrorShopId = string.Empty;
            _messageMirrorSeller = string.Empty;
            _messageMirrorBuyer = string.Empty;
            _messageMirrorRenderedTurns = null;
            stkDialog.Children.Clear();
            grdTipNoConv.Visibility = Visibility.Visible;
            stkDialog.Children.Add(grdTipNoConv);
        }

        private void RenderMessageMirror(
            string seller,
            string buyerDisplay,
            string buyerIdentity,
            IList<ConversationContextTurn> turns,
            bool keepBottom)
        {
            stkDialog.Children.Clear();

            if (turns == null || turns.Count == 0)
            {
                grdTipNoConv.Visibility = Visibility.Visible;
                stkDialog.Children.Add(grdTipNoConv);
                return;
            }

            grdTipNoConv.Visibility = Visibility.Collapsed;
            DateTime? previousDate = null;
            var usedNativeBotConversations = new HashSet<CtlConversation>();
            var lastBuyerQuestion = string.Empty;
            foreach (var turn in turns.Where(x => x != null))
            {
                if (string.Equals(turn.Role, "user", StringComparison.Ordinal)
                    && !turn.Withdrawn && !string.IsNullOrWhiteSpace(turn.Text))
                    lastBuyerQuestion = turn.Text;
                UIElement messageElement = null;
                string botAnswer;
                if (TryExtractBotEchoAnswer(turn, out botAnswer))
                {
                    // [A] is a transport marker, not display text. A confirmed Qianniu
                    // echo is authoritative even if the transient local answer card was
                    // lost (e.g. fixed/preset reply, restart, race or history refresh).
                    // Never discard a real sent message just because local matching failed.
                    var nativeBotConversation = FindMessageMirrorActionConversation(
                        seller,
                        buyerIdentity,
                        botAnswer,
                        turn.Timestamp,
                        usedNativeBotConversations);
                    var source = nativeBotConversation == null
                        ? string.Empty
                        : (nativeBotConversation.MirrorAnswerSource ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(source))
                        source = BotConversationHistoryStore.ResolveAnswerSourceStamp(
                            seller, buyerIdentity, lastBuyerQuestion, botAnswer);
                    BotReplyPreset matchedPreset;
                    var isPresetReply = BotReplyPresetService.TryFindPreset(seller, botAnswer, out matchedPreset);
                    // Legacy reply-type labels do not prove which *version* of a
                    // preset generated a message; never resolve an exact ID merely
                    // because today's preset text happens to be the same.
                    if (isPresetReply && (source == "商品链接预设回复"
                        || source == "商品链接预设回复（内置固定话术，非知识库条目）"))
                        source = "商品链接预设回复（历史记录未保存话术ID）";
                    if (string.IsNullOrWhiteSpace(source))
                        source = "来源未记录（千牛回显已确认，需人工补录）";

                    if (nativeBotConversation == null)
                    {
                        // Every observed Bot echo gets a durable history row even if
                        // the transient answer card disappeared or the app restarted.
                        var actionShopId = string.IsNullOrWhiteSpace(_messageMirrorShopId)
                            ? ResolveShopKeyForConversation(seller, buyerIdentity)
                            : _messageMirrorShopId;
                        nativeBotConversation = CtlConversation.Create(
                            seller, buyerIdentity, lastBuyerQuestion, botAnswer, true, source, actionShopId);
                        nativeBotConversation.SetSendResult(true, "千牛回显确认已发送");
                        nativeBotConversation.ResendRequested += CtlConversation_ResendRequested;
                        nativeBotConversation.EditRequested += CtlConversation_EditRequested;
                    }
                    else if (!string.Equals(nativeBotConversation.MirrorAnswerSource, source, StringComparison.Ordinal))
                    {
                        nativeBotConversation.MirrorSetAnswerSource(source);
                    }

                    // Keep provenance available after restart and associate the visible
                    // transport echo with the nearest answer card where possible.
                    var botEchoRecordId = BotConversationHistoryStore.RecordBotEcho(
                        seller, buyerIdentity, lastBuyerQuestion, botAnswer, source, turn.Timestamp, turn.MessageKey);
                    var operatorCorrection = BotConversationHistoryStore.GetManualSource(
                        ResolveShopKeyForConversation(seller, buyerIdentity), seller, botEchoRecordId);
                    if (!string.IsNullOrWhiteSpace(operatorCorrection))
                    {
                        // An explicit correction is more authoritative than a
                        // reconstructed temporary answer card on every refresh.
                        source = operatorCorrection;
                        nativeBotConversation.MirrorSetAnswerSource(operatorCorrection);
                        // Operator corrections belong only to this exact transport
                        // message; never rewrite the shared question+answer source
                        // stamp used by subsequent Bot replies.
                    }

                    usedNativeBotConversations.Add(nativeBotConversation);
                    messageElement = BuildMessageMirrorBubble(
                        turn, seller, buyerDisplay, botAnswer, nativeBotConversation,
                        botEchoRecordId, lastBuyerQuestion, buyerIdentity);
                }
                else
                {
                    messageElement = BuildMessageMirrorBubble(
                        turn, seller, buyerDisplay, null, null, null, null, buyerIdentity);
                }

                if (messageElement == null) continue;

                var messageDate = turn.Timestamp == DateTime.MinValue
                    ? (DateTime?)null
                    : turn.Timestamp.Date;
                if (messageDate.HasValue
                    && (!previousDate.HasValue || previousDate.Value != messageDate.Value))
                {
                    stkDialog.Children.Add(BuildMessageMirrorDateSeparator(messageDate.Value));
                    previousDate = messageDate;
                }

                stkDialog.Children.Add(messageElement);
            }

            if (keepBottom)
            {
                Dispatcher.BeginInvoke(
                    new Action(() => scvBody.ScrollToEnd()),
                    DispatcherPriority.Background);
            }
        }

        private UIElement BuildMessageMirrorDateSeparator(DateTime date)
        {
            return new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(238, 242, 247)),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 7, 0, 5),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new TextBlock
                {
                    Text = date.ToString("yyyy-MM-dd"),
                    Foreground = new SolidColorBrush(Color.FromRgb(120, 132, 148)),
                    FontSize = 10
                }
            };
        }

        private UIElement BuildMessageMirrorBubble(
            ConversationContextTurn turn,
            string seller,
            string buyer,
            string botAnswer = null,
            CtlConversation botAction = null,
            string botEchoRecordId = null,
            string botQuestion = null,
            string buyerIdentity = null)
        {
            var isSeller = string.Equals(turn.Role, "assistant", StringComparison.Ordinal);
            var isBot = isSeller && botAction != null;
            // Seller + Bot both appear on the right; the buyer stays on the left.
            // Do not infer Bot solely from the role: only [A] transport echoes are Bot.
            var sender = isBot ? "Bot" : (isSeller ? seller : buyer);
            var timestamp = turn.Timestamp == DateTime.MinValue
                ? string.Empty
                : turn.Timestamp.ToString("yyyy-MM-dd HH:mm:ss");
            // Buyer metadata reads naturally left-to-right (name then time).
            // Bot and operator metadata keep the established time-before-name style.
            var caption = string.IsNullOrEmpty(timestamp)
                ? sender
                : (isSeller ? timestamp + " " + sender : sender + " " + timestamp);
            var maxWidth = Math.Max(210, Math.Min(380, scvBody.ActualWidth > 80
                ? scvBody.ActualWidth - 64
                : 300));

            var meta = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = isSeller ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Margin = new Thickness(2, 0, 2, 3)
            };
            meta.Children.Add(new TextBlock
            {
                Text = caption,
                Foreground = new SolidColorBrush(Color.FromRgb(107, 114, 128)),
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = maxWidth,
                TextAlignment = isSeller ? TextAlignment.Right : TextAlignment.Left
            });

            var messageText = turn.Withdrawn ? "已撤回一条消息"
                : isBot ? botAnswer : (turn.Text ?? string.Empty);
            var text = new TextBlock
            {
                Text = messageText,
                Foreground = new SolidColorBrush(turn.Withdrawn
                    ? Color.FromRgb(107, 114, 128)
                    : Color.FromRgb(31, 41, 55)),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18
            };

            var bubble = new Border
            {
                Background = new SolidColorBrush(isSeller
                    ? Color.FromRgb(221, 243, 255)
                    : Color.FromRgb(255, 255, 255)),
                BorderBrush = new SolidColorBrush(isSeller
                    ? Color.FromRgb(190, 226, 247)
                    : Color.FromRgb(225, 231, 239)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 7, 10, 7),
                HorizontalAlignment = isSeller ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                MaxWidth = maxWidth,
                Child = text
            };
            buyerIdentity = string.IsNullOrWhiteSpace(buyerIdentity) ? buyer : buyerIdentity;
            bubble.ContextMenu = isBot
                ? BuildMessageMirrorBotContextMenu(botAction, turn, seller, buyerIdentity, buyer,
                    string.IsNullOrWhiteSpace(botQuestion) ? botAction.MirrorQuestionText : botQuestion,
                    messageText, botEchoRecordId, bubble)
                : BuildCopyOnlyContextMenu(messageText, bubble);
            // Only genuine, non-withdrawn buyer text can become a reviewed direct
            // answer. Seller/Bot/system rows keep their existing context menus.
            if (!isSeller
                && string.Equals(turn.Role, "user", StringComparison.Ordinal)
                && !turn.Withdrawn
                && !string.IsNullOrWhiteSpace(turn.Text))
            {
                bubble.ContextMenu = BuildMessageMirrorBuyerContextMenu(
                    seller, buyerIdentity, turn, bubble);
            }

            var stack = new StackPanel
            {
                HorizontalAlignment = isSeller ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Margin = isSeller
                    ? new Thickness(38, 3, 9, 7)
                    : new Thickness(9, 3, 38, 7)
            };
            stack.Children.Add(meta);
            stack.Children.Add(bubble);
            return stack;
        }

        private static string ResolveMirrorBotSource(
            string seller, string buyer, string question, CtlConversation action, string messageText)
        {
            var source = action == null ? string.Empty : (action.MirrorAnswerSource ?? string.Empty).Trim();
            if (source.IndexOf("本地答复卡片未找到", StringComparison.Ordinal) >= 0
                || source == "千牛已发送回显（来源未记录，需人工补录）"
                || source == "千牛已发送回显（来源记录未留存，不能确定知识库命中）")
                source = string.Empty;

            BotReplyPreset preset;
            var isPreset = BotReplyPresetService.TryFindPreset(seller, messageText, out preset);
            if (isPreset && (source == "商品链接预设回复"
                || source == "商品链接预设回复（内置固定话术，非知识库条目）"))
                source = "商品链接预设回复（历史记录未保存话术ID）";

            if (string.IsNullOrWhiteSpace(source))
                source = BotConversationHistoryStore.ResolveAnswerSourceStamp(
                    seller, buyer, question, messageText);
            // Never infer a concrete preset ID from the text of a history echo.
            return string.IsNullOrWhiteSpace(source)
                ? "来源未记录（千牛回显已确认，需人工补录）"
                : source;
        }

        private ContextMenu BuildMessageMirrorBotContextMenu(
            CtlConversation action,
            ConversationContextTurn turn,
            string seller,
            string buyerIdentity,
            string buyerDisplay,
            string question,
            string messageText,
            string sourceRecordId,
            FrameworkElement placementTarget)
        {
            var menu = BuildCopyOnlyContextMenu(messageText, placementTarget);
            // The real transport message row takes priority over a transient
            // reply card or a text-only guess. Manual corrections remain scoped
            // to this exact message ID.
            var shopId = ResolveShopKeyForConversation(seller, buyerIdentity);
            Func<string> currentSource = () =>
            {
                var corrected = BotConversationHistoryStore.GetManualSource(
                    shopId, seller, sourceRecordId);
                if (!string.IsNullOrWhiteSpace(corrected)) return corrected;
                var row = string.IsNullOrWhiteSpace(shopId)
                    ? null
                    : BotConversationHistoryStore.LoadRecent(shopId, seller, buyerIdentity, 200)
                        .FirstOrDefault(x => string.Equals(x.EntityId, sourceRecordId, StringComparison.Ordinal));
                return row != null && !string.IsNullOrWhiteSpace(row.AnswerSource)
                    ? row.AnswerSource.Trim()
                    : ResolveMirrorBotSource(seller, buyerIdentity, question, action, messageText);
            };
            var timestamp = turn == null || turn.Timestamp == DateTime.MinValue
                ? "时间未记录" : turn.Timestamp.ToString("yyyy-MM-dd HH:mm:ss");

            var view = new MenuItem { Header = "查看" };
            view.Click += (s, e) =>
            {
                var source = currentSource();
                var manuallyCorrected = !string.IsNullOrWhiteSpace(
                    BotConversationHistoryStore.GetManualSource(shopId, seller, sourceRecordId));
                KnowledgeCenterV2UiBridge.ShowBotReplyTarget(
                    Window.GetWindow(this), seller, buyerIdentity, messageText,
                    sourceRecordId, source, manuallyCorrected, shopId);
            };
            menu.Items.Insert(0, view);

            var searchKnowledge = new MenuItem { Header = "知识库检索问题" };
            searchKnowledge.Click += (s, e) =>
                KnowledgeCenterV2UiBridge.ShowBotReplySearch(
                    Window.GetWindow(this), seller, buyerIdentity, question, messageText, shopId);
            menu.Items.Add(searchKnowledge);

            if (action != null && action.MirrorCanResend)
            {
                var resend = new MenuItem { Header = "重发" };
                resend.Click += (s, e) => action.MirrorRequestResend();
                menu.Items.Add(resend);
            }

            var edit = new MenuItem { Header = "修改" };
            edit.Click += (s, e) =>
            {
                if (action == null) return;
                // Use the exact observed message source. A manually corrected
                // provenance label is never treated as verified knowledge ID.
                var manuallyCorrected = !string.IsNullOrWhiteSpace(
                    BotConversationHistoryStore.GetManualSource(shopId, seller, sourceRecordId));
                action.MirrorRequestEdit(currentSource(), sourceRecordId, manuallyCorrected);
            };
            menu.Items.Add(edit);

            var provenance = new MenuItem { Header = "来源" };
            provenance.Click += (s, e) =>
            {
                var source = currentSource();
                var correction = BotConversationHistoryStore.GetManualSource(
                    shopId, seller, sourceRecordId);
                var original = BotConversationHistoryStore.GetOriginalSourceBeforeCorrection(
                    shopId, seller, sourceRecordId);
                var route = BotReplySourceRouting.Resolve(source,
                    !string.IsNullOrWhiteSpace(correction));
                var description = "来源路径：" + route.Path
                    + "\n来源标签：" + source
                    + "\n来源依据：" + route.Evidence
                    + "\n\n消息所属客服：" + seller
                    + "\n买家：" + buyerDisplay
                    + "\n发送时间：" + timestamp
                    + "\n发送者：Bot"
                    + "\n消息记录ID：" + (string.IsNullOrWhiteSpace(sourceRecordId)
                        ? "未记录" : sourceRecordId)
                    + "\n千牛消息Key：" + (turn == null
                        || string.IsNullOrWhiteSpace(turn.MessageKey)
                            ? "未记录" : turn.MessageKey);
                if (!string.IsNullOrWhiteSpace(correction))
                    description += "\n\n原始来源：" + (string.IsNullOrWhiteSpace(original)
                        ? "原始来源未留存" : original)
                        + "\n人工更正：" + correction
                        + "\n说明：人工更正只修改本消息来源，不改变原始生成链路。";
                MessageBox.Show(Window.GetWindow(this), description,
                    "Bot 消息来源路径", MessageBoxButton.OK, MessageBoxImage.Information);
            };
            menu.Items.Add(provenance);

            // Editing provenance is an explicit different action; the Source item
            // above is evidence-only and never silently overwrites history.
            var editSource = new MenuItem { Header = "修改来源" };
            editSource.Click += (s, e) =>
            {
                var edited = BotReplySourceEditorWindow.Edit(
                    Window.GetWindow(this), currentSource());
                if (edited == null) return;
                if (!BotConversationHistoryStore.UpdateAnswerSource(
                    shopId, seller, sourceRecordId, edited))
                {
                    MessageBox.Show(Window.GetWindow(this),
                        "来源文本未能保存到持久化记录。请打开知识中心 V2 → 回复与来源 → Bot 回复溯源重试。",
                        "来源管理", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                // This is a per-message operator correction, not a new
                // producer stamp for future replies with the same answer.
                if (action != null) action.MirrorSetAnswerSource(edited);
                Log.Info("Bot回复来源标签已由消息菜单修改: seller=" + seller
                    + ", buyer=" + buyerDisplay + ", record=" + sourceRecordId);
            };
            menu.Items.Add(editSource);
            return menu;
        }

        private ContextMenu BuildMessageMirrorBuyerContextMenu(
            string seller, string buyer, ConversationContextTurn turn, FrameworkElement placementTarget)
        {
            var question = turn == null ? string.Empty : (turn.Text ?? string.Empty);
            var sourceMessageId = turn == null ? string.Empty : (turn.MessageKey ?? string.Empty);
            var menu = BuildCopyOnlyContextMenu(question, placementTarget);
            var normalizedQuestion = (question ?? string.Empty).Trim();
            var isImageMessage = !string.IsNullOrWhiteSpace(sourceMessageId)
                && ((turn != null && turn.HasImage)
                    || string.Equals(normalizedQuestion, "[图片]", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(normalizedQuestion, "图片消息", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(normalizedQuestion, "[image]", StringComparison.OrdinalIgnoreCase));
            if (isImageMessage)
            {
                var importImage = new MenuItem { Header = "导入图片知识" };
                importImage.Click += async (s, e) =>
                {
                    var shopId = ResolveShopKeyForConversation(seller, buyer);
                    if (string.IsNullOrWhiteSpace(shopId))
                    {
                        MessageBox.Show(Window.GetWindow(this), "无法确认这条图片消息所属店铺，已阻止导入。",
                            "导入图片知识", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    var imagePath = await VisionImageCacheService.TryGetCachedImagePathAsync(
                        shopId, seller, buyer, sourceMessageId);
                    if (string.IsNullOrWhiteSpace(imagePath))
                    {
                        MessageBox.Show(Window.GetWindow(this),
                            "未找到与这条消息匹配的本地原图缓存，或原图下载失败。请先在千牛中打开原图后再重试。",
                            "图片暂不可用", MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }
                    KnowledgeCenterV2UiBridge.ImportBuyerImage(
                        Window.GetWindow(this), seller, buyer, shopId, sourceMessageId);
                };
                menu.Items.Add(importImage);
            }
            var add = new MenuItem { Header = "添加直答消息" };
            add.Click += async (s, e) =>
                await AddBuyerDirectAnswerFromMirror(seller, question, sourceMessageId);
            menu.Items.Add(add);
            return menu;
        }

        private async Task AddBuyerDirectAnswerFromMirror(
            string seller, string question, string sourceMessageId)
        {
            if (_buyerDirectAnswerSaveInProgress
                || string.IsNullOrWhiteSpace(seller)
                || string.IsNullOrWhiteSpace(question))
                return;

            var owner = Window.GetWindow(this);
            // Prefill only the selected buyer question. The operator must
            // explicitly supply and approve an answer; nothing is sent to Qianniu.
            var editor = new ConversationEditWindow(question, string.Empty, true);
            if (owner != null) editor.Owner = owner;
            if (editor.ShowDialog() != true)
            {
                if (editor.RequiresKnowledgeEditor)
                    KnowledgeV2RecordsPage.OpenReviewedDirectAnswerEditor(
                        owner, seller, editor.EditedQuestion, editor.EditedAnswer, sourceMessageId);
                return;
            }

            // Snapshot input and seller before the async DB write, so a chat
            // switch cannot attach the approved answer to a different store.
            var approvedQuestion = editor.EditedQuestion;
            var approvedAnswer = editor.EditedAnswer;
            _buyerDirectAnswerSaveInProgress = true;
            try
            {
                string status = string.Empty;
                string savedId = string.Empty;
                var saved = await Task.Run(() =>
                    KnowledgeEngineV2Repository.TrySaveReviewedDirectAnswer(
                        seller, approvedQuestion, approvedAnswer, sourceMessageId,
                        out status, out savedId));
                if (saved)
                    Log.Info("买家消息右键人工直答已保存: knowledge_id=" + savedId);
                MessageBox.Show(owner, status,
                    saved ? "直答保存成功" : "直答未保存",
                    MessageBoxButton.OK,
                    saved ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
                MessageBox.Show(owner, "保存直答失败，知识库没有确认更新。请检查运行日志。",
                    "直答保存失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _buyerDirectAnswerSaveInProgress = false;
            }
        }

        private ContextMenu BuildCopyOnlyContextMenu(string messageText, FrameworkElement placementTarget)
        {
            var menu = new ContextMenu();
            var copy = new MenuItem { Header = "复制" };
            copy.Click += (s, e) =>
            {
                try
                {
                    Clipboard.SetText(messageText ?? string.Empty);
                }
                catch
                {
                }
            };
            menu.Items.Add(copy);
            menu.PlacementTarget = placementTarget;
            return menu;
        }

        private static bool TryExtractBotEchoAnswer(
            ConversationContextTurn turn,
            out string answer)
        {
            answer = string.Empty;
            if (turn == null
                || turn.Withdrawn
                || !string.Equals(turn.Role, "assistant", StringComparison.Ordinal))
            {
                return false;
            }

            var text = (turn.Text ?? string.Empty).TrimEnd();
            const string marker = "[A]";
            if (!text.EndsWith(marker, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            answer = text.Substring(0, text.Length - marker.Length).TrimEnd();
            return answer.Length > 0;
        }

        private CtlConversation FindMessageMirrorActionConversation(
            string seller,
            string buyer,
            string messageText,
            DateTime messageTimestamp,
            ISet<CtlConversation> usedConversations)
        {
            var shopId = ResolveShopKeyForConversation(seller, buyer);
            if (string.IsNullOrWhiteSpace(shopId)) return null;
            var key = BuildConversationKey(shopId, seller, buyer);
            List<CtlConversation> conversations;
            if (buyerConversations == null
                || !buyerConversations.TryGetValue(key, out conversations)
                || conversations == null)
            {
                return null;
            }

            var normalized = NormalizeMessageMirrorText(messageText);
            if (normalized.Length == 0) return null;
            try
            {
                var matches = conversations
                    .Where(x => x != null
                        && (usedConversations == null || !usedConversations.Contains(x))
                        && string.Equals(
                            NormalizeMessageMirrorText(x.MirrorAnswerText),
                            normalized,
                            StringComparison.Ordinal))
                    .ToList();
                if (matches.Count == 0) return null;

                if (messageTimestamp == DateTime.MinValue)
                {
                    return matches
                        .OrderByDescending(x => x.HistorySortTicks)
                        .FirstOrDefault();
                }

                var targetTicks = messageTimestamp.Ticks;
                return matches
                    .OrderBy(x => Math.Abs((double)x.HistorySortTicks - targetTicks))
                    .ThenByDescending(x => x.HistorySortTicks)
                    .FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }

        private static string NormalizeMessageMirrorText(string value)
        {
            return (value ?? string.Empty)
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Trim();
        }
    }
}
