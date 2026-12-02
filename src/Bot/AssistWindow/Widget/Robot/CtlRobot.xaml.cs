using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Markup;
using Bot.Automation.ChatDeskNs;
using DbEntity;
using BotLib.Db.Sqlite;
using BotLib.Wpf.Extensions;
using System.Security.Cryptography;
using Bot.ChromeNs;
using Bot.ShopScope;
using Bot.Knowledge;
using Bot.AssistWindow.Widget.Robot;
using System.Collections.Concurrent;
using System.Linq;
using OpenAI.Chat;
using BotLib.Extensions;
using SuperSocket.SocketEngine.Configuration;
using BotLib;
using System.Windows.Threading;
using System.Windows.Media;
using System.Threading.Tasks;

namespace Bot.AssistWindow.Widget.Robot
{
    public partial class CtlRobot : UserControl
    {
        private Desk _desk;
        private RightPanel _rightPanel;
        private WndAssist _wndDontUse;
        private QN _preQN;
        private ConcurrentDictionary<string, List<CtlConversation>> buyerConversations;
        private DispatcherTimer _statsTimer;
        private bool _dashboardVisible;
        private string _lastApiStatsSignature = string.Empty;
        // Only recent UI answer cards are retained; the durable history stays in SQLite.
        private const int MaxCachedBuyerPanels = 16;
        private const int MaxCachedAnswerCardsPerBuyer = 120;
        private readonly ConcurrentDictionary<string, long> _buyerPanelAccessTicks =
            new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        private int _goodsRefreshGeneration;

        public CtlRobot(Desk desk, RightPanel rp)
        {
            InitializeComponent();
            _desk = desk;
            _rightPanel = rp;
            buyerConversations = new ConcurrentDictionary<string, List<CtlConversation>>();
            Loaded += CtlRobot_Loaded;
            Unloaded += CtlRobot_Unloaded;
        }

        private WndAssist Wnd
        {
            get
            {
                if (_wndDontUse == null)
                {
                    _wndDontUse = (this.xFindParentWindow() as WndAssist);
                }
                return _wndDontUse;
            }
            set
            {
                _wndDontUse = value;
            }
        }

        private void CtlRobot_Loaded(object sender, RoutedEventArgs e)
        {
            RefreshRunStatus();
            RefreshStats();
            StartMessageMirror();
            if (_statsTimer == null)
            {
                _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                _statsTimer.Tick += (s, args) =>
                {
                    if (_dashboardVisible) RefreshStats();
                };
            }
            _statsTimer.Start();
        }

        private void CtlRobot_Unloaded(object sender, RoutedEventArgs e)
        {
            if (_statsTimer != null) _statsTimer.Stop();
            CloseDataDesk();
        }

        private void RefreshRunStatus()
        {
            if (!Params.Robot.CanUseRobotReal)
            {
                txtRunStatus.Text = "Bot已停用";
                return;
            }
            txtRunStatus.Text = Params.Robot.GetIsAutoReply() ? "自动回复中" : "仅生成答案";
        }

        public void RefreshSwitchState()
        {
            RefreshRunStatus();
        }

        public void ToggleDashboard()
        {
            ShowDashboard(!_dashboardVisible);
        }

        public void ShowDashboard(bool visible)
        {
            _dashboardVisible = visible;
            gridDashboard.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            colDashboard.Width = visible ? new GridLength(310) : new GridLength(0);
            if (visible)
            {
                RefreshStats();
            }
        }

        public CtlConversation AddConversation(string seller, string buyer, string question, string answer, bool isAutoReply = false, string answerSource = "")
        {
            BotRuntimeStats.RecordDisplayedAnswer(isAutoReply);
            RefreshStats();

            var shopKey = ResolveShopKeyForConversation(seller, buyer);
            var ctlConversation = CtlConversation.Create(
                seller, buyer, question, answer, isAutoReply, answerSource, shopKey);
            ctlConversation.ResendRequested += CtlConversation_ResendRequested;
            ctlConversation.EditRequested += CtlConversation_EditRequested;
            if (string.IsNullOrWhiteSpace(shopKey))
            {
                // A display nickname is not a shop identity. Do not mix cards when
                // the active QN instance cannot prove which shop produced this reply.
                Log.Info("Bot问答卡片未归档：无法唯一确认ShopKey，seller=" + seller);
                return ctlConversation;
            }
            var key = BuildConversationKey(shopKey, seller, buyer);
            var conversations = buyerConversations.xTryGetValue(key);
            if (conversations == null || conversations.Count < 1)
            {
                conversations = new List<CtlConversation>() { ctlConversation };
            }
            else
            {
                conversations.Add(ctlConversation);
            }

            buyerConversations.AddOrUpdate(key, id => conversations, (k, v) => conversations);
            PruneConversationUiCache(key);

            var activeQn = _preQN ?? QN.CurQN;
            if (activeQn != null && activeQn.Seller != null && activeQn.Buyer != null
                && string.Equals(activeQn.Seller.Nick, seller, StringComparison.Ordinal)
                && string.Equals(activeQn.Buyer.Nick, buyer, StringComparison.Ordinal))
            {
                try
                {
                    var activeShopKey = ShopIdentityResolver.Resolve(activeQn.Seller).ShopKey;
                    if (string.Equals(activeShopKey, shopKey, StringComparison.Ordinal))
                        RefreshMessageMirror(false);
                }
                catch
                {
                    // The answer card remains visible, but never refresh a mirror
                    // whose exact QN-to-ShopKey relationship cannot be verified.
                }
            }
            return ctlConversation;
        }

        private void PruneConversationUiCache(string currentKey)
        {
            if (string.IsNullOrEmpty(currentKey)) return;
            _buyerPanelAccessTicks[currentKey] = DateTime.UtcNow.Ticks;
            List<CtlConversation> current;
            if (buyerConversations.TryGetValue(currentKey, out current) && current != null
                && current.Count > MaxCachedAnswerCardsPerBuyer)
            {
                var excess = current.Count - MaxCachedAnswerCardsPerBuyer;
                var released = current.Take(excess).ToList();
                current.RemoveRange(0, excess);
                ReleaseConversationUiHandlers(released);
            }

            if (buyerConversations.Count <= MaxCachedBuyerPanels) return;
            var activeQn = _preQN ?? QN.CurQN;
            var activeShopKey = string.Empty;
            if (activeQn != null && activeQn.Seller != null)
            {
                try { activeShopKey = ShopIdentityResolver.Resolve(activeQn.Seller).ShopKey; }
                catch { activeShopKey = string.Empty; }
            }
            var activeKey = activeQn != null && activeQn.Seller != null && activeQn.Buyer != null
                && !string.IsNullOrWhiteSpace(activeShopKey)
                ? BuildConversationKey(activeShopKey, activeQn.Seller.Nick, activeQn.Buyer.Nick)
                : string.Empty;
            // LRU applies only to transient WPF answer controls, never the persisted
            // question/answer records or the currently viewed buyer. Background
            // sellers must not evict the visible buyer's live action cards.
            foreach (var key in _buyerPanelAccessTicks
                .OrderBy(item => item.Value).Select(item => item.Key).ToList())
            {
                if (buyerConversations.Count <= MaxCachedBuyerPanels) break;
                if (string.Equals(key, currentKey, StringComparison.Ordinal)
                    || string.Equals(key, activeKey, StringComparison.Ordinal)) continue;
                List<CtlConversation> stale;
                if (buyerConversations.TryRemove(key, out stale))
                {
                    ReleaseConversationUiHandlers(stale);
                    byte ignoredHistory;
                    _historyLoadedKeys.TryRemove(key, out ignoredHistory);
                }
                long ignoredTimestamp;
                _buyerPanelAccessTicks.TryRemove(key, out ignoredTimestamp);
            }
        }

        private string ResolveShopKeyForConversation(string seller, string buyer)
        {
            seller = (seller ?? string.Empty).Trim();
            if (seller.Length == 0) return string.Empty;

            // Incoming QN events enter an explicit scope from the exact QN object.
            // Prefer that source identity over _preQN, which can outlive a tab switch.
            var scopedShop = ShopSettingsScope.Current;
            if (scopedShop != null)
            {
                return string.Equals((scopedShop.SellerNick ?? string.Empty).Trim(),
                    seller, StringComparison.Ordinal)
                    ? scopedShop.ShopKey
                    : string.Empty;
            }

            // UI actions run outside the inbound event scope. Resolve them only
            // against the currently elected ShopKey/CDP session; a stale _preQN
            // with the same display nickname must never select another shop.
            var activeShopKey = ActiveShopSessionRegistry.GetActiveShopKey();
            if (activeShopKey.Length > 0)
            {
                if (!string.Equals(ActiveShopSessionRegistry.GetActiveSellerNick(),
                    seller, StringComparison.Ordinal)) return string.Empty;

                var activeQn = QN.CurQN;
                if (activeQn == null || !ActiveShopSessionRegistry.IsActive(activeQn))
                    activeQn = ShopContextLocator.FindConnectedQnByShopKey(activeShopKey);
                if (activeQn == null || activeQn.Seller == null
                    || !string.Equals((activeQn.Seller.Nick ?? string.Empty).Trim(),
                        seller, StringComparison.Ordinal)) return string.Empty;

                try
                {
                    var resolved = ShopContextLocator.ResolveRuntimeBySeller(activeQn);
                    return string.Equals(resolved.ShopKey, activeShopKey, StringComparison.Ordinal)
                        ? resolved.ShopKey
                        : string.Empty;
                }
                catch
                {
                    return string.Empty;
                }
            }

            // Compatibility path for startup before the active-session arbiter has
            // elected a visible shop. Ambiguous nicknames still fail closed.
            var qn = _preQN;
            if (qn == null || qn.Seller == null
                || !string.Equals((qn.Seller.Nick ?? string.Empty).Trim(), seller, StringComparison.Ordinal))
            {
                var current = QN.CurQN;
                if (current != null && current.Seller != null
                    && string.Equals((current.Seller.Nick ?? string.Empty).Trim(), seller, StringComparison.Ordinal))
                    qn = current;
            }

            if (qn != null && qn.Seller != null
                && string.Equals((qn.Seller.Nick ?? string.Empty).Trim(), seller, StringComparison.Ordinal))
            {
                try { return ShopContextLocator.ResolveRuntimeBySeller(qn).ShopKey; }
                catch { return string.Empty; }
            }

            try { return ShopContextLocator.ResolveRuntimeBySellerNick(seller).ShopKey; }
            catch { return string.Empty; }
        }

        private static string BuildConversationKey(string shopKey, string seller, string buyer)
        {
            return (shopKey ?? string.Empty).Trim() + "#"
                + (seller ?? string.Empty).Trim() + "#"
                + (buyer ?? string.Empty).Trim();
        }

        private void ReleaseConversationUiHandlers(IEnumerable<CtlConversation> controls)
        {
            if (controls == null) return;
            foreach (var control in controls)
            {
                if (control == null) continue;
                control.ResendRequested -= CtlConversation_ResendRequested;
                control.EditRequested -= CtlConversation_EditRequested;
            }
        }

        private async void CtlConversation_ResendRequested(object sender, ConversationResendEventArgs e)
        {
            var ctl = sender as CtlConversation;
            if (ctl == null) return;
            if (string.IsNullOrWhiteSpace(e.Answer))
            {
                ctl.SetSendResult(false, "重发失败：答案为空");
                return;
            }

            try
            {
                ctl.SetSendPending("手动重发中...");
                if (string.IsNullOrWhiteSpace(e.ShopKey))
                {
                    ctl.SetSendResult(false, "重发失败：历史卡片缺少ShopKey，已阻止按昵称猜测店铺");
                    return;
                }
                var shop = ShopContextLocator.ResolveRuntimeByShopKey(e.ShopKey);
                var qn = ShopContextLocator.FindConnectedQnByShopKey(e.ShopKey);
                if (qn == null || qn.CDP == null)
                {
                    ctl.SetSendResult(false, "重发失败：原店铺未连接或CDP不可用");
                    return;
                }

                var resendStartedAt = DateTime.Now;
                using (ShopSettingsScope.Enter(shop))
                {
                    if (!SendDeliveryWatchdog.ExpectDelivery(
                        e.Seller,
                        e.Buyer,
                        e.Question,
                        e.Answer,
                        "手动重发",
                        resendStartedAt,
                        resendStartedAt,
                        force: true,
                        shopKey: shop.ShopKey))
                    {
                        ctl.SetSendResult(false, "重发失败：无法持久化发送监控检查点，已阻止发送");
                        return;
                    }
                    KnowledgeLearningService.AllowNextManualSend(e.Seller, e.Buyer, e.Answer);
                    var ok = await qn.SendTextWithRetryAsync(e.Buyer, e.Answer, 1);
                    ctl.SetSendResult(ok, ok ? "重发成功" : "重发失败，已重试1次");
                    if (!ok)
                    {
                        SendFailureAnomalyService.Queue(
                            e.Seller,
                            e.Buyer,
                            e.Question,
                            e.Answer,
                            "手动重发",
                            "按ShopKey精确匹配到客服账号后，SendTextWithRetryAsync 重试结束仍返回失败。",
                            resendStartedAt,
                            resendStartedAt,
                            DateTime.Now);
                    }
                }
            }
            catch (Exception ex)
            {
                ctl.SetSendResult(false, "重发异常");
                SendFailureAnomalyService.Queue(
                    e.Seller,
                    e.Buyer,
                    e.Question,
                    e.Answer,
                    "手动重发",
                    "手动重发抛出异常：" + ex.Message,
                    DateTime.Now,
                    DateTime.Now,
                    DateTime.Now);
                Log.Exception(ex);
            }
        }

        private async void CtlConversation_EditRequested(object sender, ConversationEditEventArgs e)
        {
            var ctl = sender as CtlConversation;
            if (ctl == null) return;
            if (string.IsNullOrWhiteSpace(e.ShopKey))
            {
                ctl.SetStatus("无法确认原始店铺身份，已阻止修改写入。", false);
                return;
            }
            ShopContext shop;
            try { shop = ShopContextLocator.ResolveRuntimeByShopKey(e.ShopKey); }
            catch (Exception ex)
            {
                ctl.SetStatus("无法恢复原始店铺身份，已阻止修改写入。", false);
                Log.ErrorWithMaxCount("Bot回复修改拒绝未解析的ShopKey: " + ex.Message, 5);
                return;
            }
            var wnd = new ConversationEditWindow(e.Question, e.Answer) { Owner = Window.GetWindow(this) };
            if (wnd.ShowDialog() != true) return;
            // WPF controls must be read only on the UI thread, not inside Task.Run.
            var editedQuestion = wnd.EditedQuestion;
            var route = BotReplySourceRouting.Resolve(e.SourceLabel, e.SourceWasManuallyCorrected);
            if (!e.SourceWasManuallyCorrected
                && string.Equals(editedQuestion, e.Question, StringComparison.Ordinal)
                && route.Kind == BotReplySourceRouting.RouteKind.KnowledgeRecord)
            {
                // Do not run the generic AI organizer: it can change the question
                // title and accidentally create another similar, conflicting fact.
                try
                {
                    ctl.SetSendPending("正在按原始知识ID精确修订...");
                    var corrected = wnd.EditedAnswer;
                    string message = string.Empty;
                    var savedId = route.TargetId;
                    var success = await Task.Run(() =>
                    {
                        using (ShopSettingsScope.Enter(shop))
                            return KnowledgeEngineV2Repository.TryCorrectBotAnswer(e.Seller,
                                route.TargetId, e.Answer, corrected, e.MessageRecordId, e.Question, out message);
                    });
                    // If a historical source ID is stale, do not overwrite that
                    // unrelated record. A confirmed edit may instead create an
                    // exact-question reviewed direct answer under this seller.
                    if (!success)
                    {
                        string reviewedStatus = string.Empty;
                        var reviewed = await Task.Run(() =>
                        {
                            using (ShopSettingsScope.Enter(shop))
                                return KnowledgeEngineV2Repository.TrySaveReviewedDirectAnswer(
                                    e.Seller, editedQuestion, corrected, e.MessageRecordId,
                                    out reviewedStatus, out savedId);
                        });
                        if (reviewed)
                        {
                            success = true;
                            message = reviewedStatus;
                        }
                        else message += "；" + reviewedStatus;
                    }
                    if (success)
                    {
                        var source = "本地知识V2（记录ID：" + savedId + "）";
                        ctl.SetAnswer(corrected, source);
                        ctl.SetSource(source);
                    }
                    ctl.SetStatus(message, success);
                }
                catch (Exception ex)
                {
                    ctl.SetStatus("Knowledge V2精确修订异常，原知识未确认更新。请在知识中心检查。", false);
                    Log.Exception(ex);
                }
                return;
            }
            // Human-confirmed edits, including originally AI-generated answers,
            // write directly to approved V2 knowledge; no AI learning/observation queue.
            ctl.SetSendPending("正在保存人工审核的即时直答...");
            try
            {
                string status = string.Empty;
                string savedId = string.Empty;
                var correctedAnswer = wnd.EditedAnswer;
                var saved = await Task.Run(() =>
                {
                    using (ShopSettingsScope.Enter(shop))
                        return KnowledgeEngineV2Repository.TrySaveReviewedDirectAnswer(
                            e.Seller, editedQuestion, correctedAnswer, e.MessageRecordId,
                            out status, out savedId);
                });
                if (saved)
                {
                    var source = "本地知识V2（记录ID：" + savedId + "）";
                    ctl.SetAnswer(correctedAnswer, source);
                    ctl.SetSource(source);
                }
                ctl.SetStatus(status, saved);
            }
            catch (Exception ex)
            {
                ctl.SetStatus("保存人工直答异常；原知识没有确认更新。", false);
                Log.Exception(ex);
            }
        }

        private void ShowGridTip(Border gd)
        {
            grdTipNoConv.xIsVisible(gd == grdTipNoConv);
            grdShowConv.xIsVisible(false);
        }

        public void ReShowAfterQNChange()
        {
            var current = QN.CurQN;
            if (current == null || current.Seller == null || current.Buyer == null) return;
            var activeShopKey = ActiveShopSessionRegistry.GetActiveShopKey();
            if (activeShopKey.Length > 0
                && !ActiveShopSessionRegistry.IsCurrentSessionForReadOnlyUi(current))
                return;
            var seller = (current.Seller.Nick ?? string.Empty).Trim();
            string shopKey;
            try { shopKey = ShopContextLocator.ResolveRuntimeBySeller(current).ShopKey; }
            catch { return; }
            if (_desk != null && !DeskSellerBindingRegistry.IsBoundToDeskForReadOnlyUi(_desk, seller, shopKey))
                return;

            _preQN = current;
            RefreshItems();
            RefreshConversations();
            RefreshRunStatus();
        }

        private void RefreshConversations()
        {
            RefreshMessageMirror(true);
        }

        private static string BuildGoodsIdentity(ZnkfItem item)
        {
            if (item == null) return string.Empty;
            if (item.itemId > 0) return "id:" + item.itemId;
            if (!string.IsNullOrWhiteSpace(item.itemUrl)) return "url:" + item.itemUrl.Trim();
            return BuildGoodsDisplayIdentity(item);
        }

        private static string BuildGoodsDisplayIdentity(ZnkfItem item)
        {
            if (item == null) return string.Empty;
            var title = NormalizeGoodsIdentityText(item.title);
            var price = NormalizeGoodsIdentityText(item.price);
            var pic = NormalizeGoodsIdentityText(item.pic);
            if (title.Length == 0 && price.Length == 0 && pic.Length == 0)
            {
                return "empty:" + BuildGoodsIdentityFallback(item);
            }
            return "display:" + title + "|" + price + "|" + pic;
        }

        private static string BuildGoodsIdentityFallback(ZnkfItem item)
        {
            if (item == null) return string.Empty;
            return NormalizeGoodsIdentityText(item.itemUrl)
                + "|" + item.itemId
                + "|" + item.quantity;
        }

        private static string NormalizeGoodsIdentityText(string value)
        {
            return (value ?? string.Empty)
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Trim();
        }

        private bool IsGoodsRefreshCurrent(int generation, QN qn, string buyerTargetId)
        {
            if (generation != _goodsRefreshGeneration) return false;
            var current = _preQN;
            if (!ReferenceEquals(current, qn) || current == null || current.Buyer == null) return false;
            return string.Equals(
                (current.Buyer.TargetId ?? string.Empty).Trim(),
                (buyerTargetId ?? string.Empty).Trim(),
                StringComparison.Ordinal);
        }

        private async void RefreshItems()
        {
            var generation = System.Threading.Interlocked.Increment(ref _goodsRefreshGeneration);
            var requestQn = _preQN;
            var requestBuyer = requestQn == null ? null : requestQn.Buyer;
            var buyerTargetId = requestBuyer == null
                ? string.Empty
                : (requestBuyer.TargetId ?? string.Empty).Trim();
            if (requestQn == null || requestBuyer == null || buyerTargetId.Length == 0)
            {
                if (generation == _goodsRefreshGeneration)
                {
                    RemoveCtlGoods();
                    pgDownGoods.Visibility = Visibility.Collapsed;
                }
                return;
            }

            try
            {
                pgDownGoods.Visibility = Visibility.Visible;
                RemoveCtlGoods();

                var itemRecord = await requestQn.GetItemRecords(buyerTargetId);
                if (!IsGoodsRefreshCurrent(generation, requestQn, buyerTargetId)) return;

                if (itemRecord == null || itemRecord.data == null || itemRecord.data.underInquiryItemList == null)
                {
                    RemoveCtlGoods();
                    return;
                }

                // Qianniu can return repeated inquiry records, and buyer/session switch events can
                // also overlap while GetItemRecords is awaiting. The generation gate above makes
                // only the newest request authoritative; the second grouping removes visually
                // identical records even when upstream item IDs/URLs differ.
                var distinctItems = itemRecord.data.underInquiryItemList
                    .Where(item => item != null)
                    .GroupBy(BuildGoodsIdentity, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .GroupBy(BuildGoodsDisplayIdentity, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .Take(8)
                    .ToList();

                RemoveCtlGoods();
                foreach (var item in distinctItems)
                {
                    panelGoods.Children.Add(new CtlOneGoods(item));
                }
            }
            catch (Exception ex)
            {
                if (generation == _goodsRefreshGeneration)
                {
                    Log.Exception(ex);
                    RemoveCtlGoods();
                }
            }
            finally
            {
                if (generation == _goodsRefreshGeneration)
                {
                    pgDownGoods.Visibility = Visibility.Collapsed;
                }
            }
        }

        private void RemoveCtlGoods()
        {
            var idx = 0;
            while (idx < panelGoods.Children.Count)
            {
                if (panelGoods.Children[idx] is CtlOneGoods)
                {
                    panelGoods.Children.RemoveAt(idx);
                }
                else
                {
                    idx++;
                }
            }
        }

        public void ChangeBuyer(string buyer)
        {
            txtBuyer.Text = string.IsNullOrWhiteSpace(buyer) ? "..." : buyer;
            BotRuntimeStats.RecordReception();
            ReShowAfterQNChange();
            RefreshStats();
        }

        public void ChangeSeller(string seller)
        {
            txtSeller.Text = string.IsNullOrWhiteSpace(seller) ? "..." : seller;
            RefreshStats();
        }

        private string FormatNum(long value)
        {
            if (value >= 1000000) return (value / 10000.0).ToString("0.0") + "万";
            return value.ToString();
        }

        private void RefreshStats()
        {
            // The dashboard is collapsed by default. Do not allocate its API cards
            // during every message or periodic tick while it cannot be seen.
            if (!_dashboardVisible) return;
            try
            {
                var snapshot = BotRuntimeStats.GetSnapshot();
                txtTotalReception.Text = FormatNum(snapshot.TotalReceptionCount);
                txtTodayReception.Text = FormatNum(snapshot.TodayReceptionCount);
                txtTotalAutoReply.Text = FormatNum(snapshot.TotalAutoReplies);
                txtTodayAutoReply.Text = FormatNum(snapshot.TodayAutoReplies);
                txtTotalAiCall.Text = FormatNum(snapshot.TotalAiCalls);
                txtTodayAiCall.Text = FormatNum(snapshot.TodayAiCalls);
                txtTotalTokens.Text = FormatNum(snapshot.TotalTokens);
                txtTodayTokens.Text = FormatNum(snapshot.TodayTokens);
                txtAvgLatency.Text = "平均耗时：" + snapshot.AvgLatencyMs + "ms，失败：" + snapshot.TodayAiFailedCalls + "/今日";
                txtLastError.Text = string.IsNullOrWhiteSpace(snapshot.LastError) ? "" : "最近错误：" + snapshot.LastError;

                var apiSignature = snapshot.ApiUsages == null || snapshot.ApiUsages.Count == 0
                    ? "empty"
                    : string.Join("\u001f", snapshot.ApiUsages.Select(api =>
                        (api.EndpointName ?? string.Empty) + "|" + api.TodayCalls + "|"
                        + api.TodayTokens + "|" + api.TotalTokens + "|" + api.FailedCalls
                        + "|" + api.AvgLatencyMs));
                if (string.Equals(apiSignature, _lastApiStatsSignature, StringComparison.Ordinal))
                    return;
                _lastApiStatsSignature = apiSignature;
                panelApiStats.Children.Clear();
                if (snapshot.ApiUsages == null || snapshot.ApiUsages.Count < 1)
                {
                    panelApiStats.Children.Add(new TextBlock
                    {
                        Text = "暂无API调用数据",
                        Foreground = new SolidColorBrush(Color.FromRgb(107, 114, 128)),
                        FontSize = 12
                    });
                    return;
                }

                foreach (var api in snapshot.ApiUsages)
                {
                    var border = new Border
                    {
                        Background = Brushes.White,
                        BorderBrush = new SolidColorBrush(Color.FromRgb(230, 236, 242)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(8),
                        Margin = new Thickness(0, 0, 0, 6)
                    };
                    var sp = new StackPanel();
                    sp.Children.Add(new TextBlock { Text = api.EndpointName, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(31, 41, 55)) });
                    sp.Children.Add(new TextBlock { Text = "今日调用 " + api.TodayCalls + " 次｜今日Token " + api.TodayTokens, FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(107, 114, 128)), Margin = new Thickness(0, 4, 0, 0) });
                    sp.Children.Add(new TextBlock { Text = "总Token " + api.TotalTokens + "｜失败 " + api.FailedCalls + "｜均耗时 " + api.AvgLatencyMs + "ms", FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(107, 114, 128)) });
                    border.Child = sp;
                    panelApiStats.Children.Add(border);
                }
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
            }
        }
    }
}
