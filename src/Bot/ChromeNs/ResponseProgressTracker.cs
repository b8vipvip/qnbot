using Bot.AssistWindow.Widget.Robot;
using Bot.Automation.ChatDeskNs;
using Bot.ShopScope;
using BotLib;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace Bot.ChromeNs
{
    /// <summary>
    /// UI/metrics observer only. BuyerSessionAgent is the sole business lifecycle authority.
    /// A terminal/stale observation may remove or update an existing turn, but must never recreate
    /// a turn or fall through onto another generation.
    /// </summary>
    internal static class ResponseProgressTracker
    {
        private sealed class Entry
        {
            public readonly object Sync = new object();
            public string ConversationKey = string.Empty;
            public string TurnKey = string.Empty;
            public CtlConversation Control;
            public string Question = string.Empty;
            public string Answer = string.Empty;
            public DateTime DetectedAt = DateTime.MinValue;
            public DateTime AnswerStartedAt = DateTime.MinValue;
            public DateTime AnswerReadyAt = DateTime.MinValue;
        }

        private sealed class DeliveryUiEntry
        {
            public readonly object Sync = new object();
            public CtlConversation Control;
            public string Source = string.Empty;
            public string TurnKey = string.Empty;
            public string LastTraceStatus = string.Empty;
            public bool TerminalRecorded;
            public DateTime ExpiresAt;
        }

        // Entries are keyed by seller+buyer+turn timestamp rather than only seller+buyer. This is
        // required because ordinary later buyer messages no longer cancel an already-dispatched Bot
        // generation; Q1 and Q2 can therefore legitimately be in-flight at the same time.
        private static readonly ConcurrentDictionary<string, Entry> Entries =
            new ConcurrentDictionary<string, Entry>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, string> CurrentTurns =
            new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, DeliveryUiEntry> DeliveryUi =
            new ConcurrentDictionary<string, DeliveryUiEntry>(StringComparer.Ordinal);
        private static readonly AsyncLocal<string> OperationTurnKey = new AsyncLocal<string>();

        private static string Key(string seller, string buyer, string shopKey = null)
        {
            return ScopeKey(seller, shopKey) + "#" + (seller ?? string.Empty).Trim()
                + "#" + (buyer ?? string.Empty).Trim();
        }

        private static string ScopeKey(string seller, string shopKey = null)
        {
            shopKey = (shopKey ?? string.Empty).Trim();
            if (shopKey.Length > 0) return shopKey;
            var current = ShopSettingsScope.Current;
            if (current != null)
            {
                return string.Equals((current.SellerNick ?? string.Empty).Trim(),
                    (seller ?? string.Empty).Trim(), StringComparison.Ordinal)
                    ? current.ShopKey
                    : "unresolved:" + Guid.NewGuid().ToString("N");
            }
            try { return ShopContextLocator.ResolveRuntimeBySellerNick(seller).ShopKey; }
            catch { return "unresolved:" + Guid.NewGuid().ToString("N"); }
        }

        private static string TurnKey(string seller, string buyer, DateTime detectedAt, string shopKey = null)
        {
            return Key(seller, buyer, shopKey) + "#turn:" + detectedAt.Ticks;
        }

        internal static string GetTraceTurnKey(string seller, string buyer, DateTime detectedAt, string shopKey = null)
        {
            var detected = NormalizeDetectedAt(detectedAt);
            var exactShopKey = (shopKey ?? string.Empty).Trim();
            if (exactShopKey.Length > 0)
                return exactShopKey + "#" + (seller ?? string.Empty).Trim()
                    + "#" + (buyer ?? string.Empty).Trim() + "#turn:" + detected.Ticks;
            return TurnKey(seller, buyer, detected, shopKey);
        }

        internal static string ResolveCurrentTraceTurnKey(string seller, string buyer, string shopKey = null)
        {
            var operationKey = OperationTurnKey.Value;
            var exactShopKey = (shopKey ?? string.Empty).Trim();
            if (exactShopKey.Length == 0) return string.Empty;
            var expectedPrefix = exactShopKey + "#" + (seller ?? string.Empty).Trim()
                + "#" + (buyer ?? string.Empty).Trim() + "#turn:";
            return !string.IsNullOrWhiteSpace(operationKey)
                && operationKey.StartsWith(expectedPrefix, StringComparison.Ordinal)
                ? operationKey
                : string.Empty;
        }

        private static string DeliveryKey(
            string seller, string buyer, string answer, string shopKey = null, string turnKey = null)
        {
            var key = Key(seller, buyer, shopKey) + "#"
                + Regex.Replace((answer ?? string.Empty).Trim(), @"\s+", string.Empty);
            return string.IsNullOrWhiteSpace(turnKey) ? key : key + "#turn:" + turnKey;
        }

        public static CtlConversation ObserveQuestion(
            string seller,
            string buyer,
            string question,
            DateTime detectedAt,
            string shopKey = null)
        {
            seller = (seller ?? string.Empty).Trim();
            buyer = (buyer ?? string.Empty).Trim();
            question = (question ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(seller) || string.IsNullOrWhiteSpace(buyer)) return null;

            var observedAt = NormalizeDetectedAt(detectedAt);
            ObserveNewBuyerTurn(seller, buyer, shopKey);
            SendDeliveryWatchdog.OnBuyerMessageObserved(seller, buyer, observedAt);
            CleanupEntries();
            CleanupDeliveryUi();
            if (ShouldDeferUnsupportedMediaCard(question)) return null;

            var conversationKey = Key(seller, buyer, shopKey);
            var turnKey = TurnKey(seller, buyer, observedAt, shopKey);
            var entry = Entries.GetOrAdd(turnKey, _ => new Entry
            {
                ConversationKey = conversationKey,
                TurnKey = turnKey,
                DetectedAt = observedAt
            });

            var firstObservation = false;
            lock (entry.Sync)
            {
                firstObservation = string.IsNullOrWhiteSpace(entry.Question);
                if (entry.DetectedAt == DateTime.MinValue) entry.DetectedAt = observedAt;
                entry.Question = MergeQuestion(entry.Question, question);
                if (entry.Control == null)
                {
                    try
                    {
                        var expectedShopKey = ScopeKey(seller, shopKey);
                        var sellerDesk = DeskSellerBindingRegistry.FindSellerDesk(seller, expectedShopKey);
                        if (sellerDesk != null)
                        {
                            var cardShop = ShopContextLocator.ResolveRuntimeByShopKey(expectedShopKey);
                            entry.Control = sellerDesk.AddConversationForShop(
                                cardShop, seller, buyer, entry.Question,
                                "正在识别并等待买家本轮消息结束...", false, "处理中");
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.ErrorWithMaxCount("创建本店回复进度卡片失败，已忽略UI异常继续处理消息：" + ex.Message, 10);
                        entry.Control = null;
                    }
                }
                if (entry.Control != null)
                {
                    entry.Control.SetQuestion(entry.Question, entry.DetectedAt);
                    if (entry.AnswerStartedAt == DateTime.MinValue)
                        entry.Control.SetProcessing("已识别，等待合并本轮消息...");
                }
            }

            PromoteCurrentTurn(conversationKey, entry, seller, buyer);
            if (firstObservation)
                MessageProcessingTraceService.RecordQuestion(seller, buyer, entry.Question, shopKey, turnKey);
            return entry.Control;
        }

        public static void MarkContextualContinuationMerged(
            string seller,
            string buyer,
            DateTime previousDetectedAt,
            string currentFragment,
            string shopKey = null)
        {
            if (previousDetectedAt == DateTime.MinValue) return;
            var turnKey = TurnKey(seller, buyer, NormalizeDetectedAt(previousDetectedAt), shopKey);
            Entry entry;
            if (!Entries.TryGetValue(turnKey, out entry) || entry == null) return;

            lock (entry.Sync)
            {
                // Once an answer is already ready it is historical evidence, not a pending card.
                if (entry.AnswerReadyAt != DateTime.MinValue) return;
                if (entry.Control != null)
                {
                    entry.Control.SetStatus(
                        "买家后续发送了省略补充/催问，本条已合并到最新问题语义中，不再独立生成答案",
                        false);
                }
            }
            Entry removed;
            Entries.TryRemove(turnKey, out removed);
            Log.Info("未完成买家问题已并入后续省略/催问: seller=" + seller
                + ", buyer=" + buyer + ", fragment=" + (currentFragment ?? string.Empty));
        }

        public static CtlConversation BeginAnswer(
            string seller, string buyer, string combinedQuestion, DateTime detectedAt, string shopKey = null)
        {
            var detected = NormalizeDetectedAt(detectedAt);
            var control = ObserveQuestion(seller, buyer, combinedQuestion, detected, shopKey);
            var turnKey = TurnKey(seller, buyer, detected, shopKey);
            ConsolidatePendingBurstEntries(seller, buyer, combinedQuestion, detected, turnKey, shopKey);
            OperationTurnKey.Value = turnKey;
            control = SetExactQuestionByTurn(turnKey, combinedQuestion, detected) ?? control;
            var startedAt = MarkAnswerStarted(turnKey, DateTime.Now);
            if (control != null) control.SetProcessing("正在获取答案...");
            var queueMs = Math.Max(0, (long)(startedAt - detected).TotalMilliseconds);
            MessageProcessingTraceService.RecordGenerationStarted(
                seller, buyer, combinedQuestion, queueMs, shopKey, turnKey);
            Log.Info("本店回复进度进入答案生成: seller=" + seller + ", buyer=" + buyer
                + ", turn=" + turnKey + ", queueMs=" + queueMs);
            return control;
        }

        public static CtlConversation SetAnswerReady(
            string seller,
            string buyer,
            string question,
            string answer,
            string source,
            DateTime detectedAt,
            DateTime answerReadyAt,
            string shopKey = null)
        {
            if (answerReadyAt == DateTime.MinValue) answerReadyAt = DateTime.Now;
            var detected = detectedAt == DateTime.MinValue ? answerReadyAt : detectedAt;
            var turnKey = ResolveOperationOrDetectedTurnKey(seller, buyer, detected, shopKey);
            Entry entry;
            if (string.IsNullOrWhiteSpace(turnKey)
                || !Entries.TryGetValue(turnKey, out entry)
                || entry == null)
            {
                Log.Info("已丢弃失效turn的迟到答案就绪观察，不重建回复进度: seller=" + seller
                    + ", buyer=" + buyer + ", turn=" + (turnKey ?? string.Empty));
                return null;
            }
            OperationTurnKey.Value = turnKey;

            // Normalize provenance before exposing the answer in the UI. Every ready Bot
            // answer receives a durable source stamp; missing route metadata is explicitly
            // marked for operator review instead of leaving a blank/unqueryable source.
            BotReplyPreset preset;
            if (string.Equals(source, "商品链接预设回复", StringComparison.Ordinal)
                && BotReplyPresetService.TryFindPreset(seller, answer, out preset))
            {
                // Resolve a known legacy product-link producer; never override a verified
                // Knowledge V2 / AI / rule origin with a coincidentally equal preset.
                source = BotReplyPresetService.BuildSourceLabel(preset);
            }
            if (string.IsNullOrWhiteSpace(source))
                source = KnowledgeLearningService.ResolveAnswerSource(seller, buyer, question, answer);
            if (string.IsNullOrWhiteSpace(source))
                source = "自动回复链路（来源标签未提供，需人工核验）";
            if (!string.IsNullOrWhiteSpace(answer)
                && !answer.StartsWith("错误：", StringComparison.Ordinal))
                KnowledgeLearningService.RegisterAnswerSource(seller, buyer, question, answer, source);

            var control = SetExactQuestionByTurn(turnKey, question, detected);
            var answerStartedAt = detected;
            lock (entry.Sync)
            {
                entry.AnswerReadyAt = answerReadyAt;
                entry.Answer = answer ?? string.Empty;
                answerStartedAt = entry.AnswerStartedAt == DateTime.MinValue ? detected : entry.AnswerStartedAt;
                control = entry.Control ?? control;
            }
            if (control != null)
            {
                control.SetAnswer(answer, source, answerReadyAt);
                control.SetSendPending("答案已生成，准备发送...");
                var deliveryUi = new DeliveryUiEntry
                {
                    Control = control,
                    Source = source ?? string.Empty,
                    TurnKey = turnKey,
                    ExpiresAt = DateTime.Now.AddMinutes(3)
                };
                // Keep an exact per-turn entry and a compatibility alias for older
                // marker-only echoes that do not carry a source timestamp.
                DeliveryUi[DeliveryKey(seller, buyer, answer, shopKey, turnKey)] = deliveryUi;
                DeliveryUi[DeliveryKey(seller, buyer, answer, shopKey)] = deliveryUi;
            }
            var responseMs = Math.Max(0, (long)(answerReadyAt - detected).TotalMilliseconds);
            MessageProcessingTraceService.RecordAnswerReady(
                seller, buyer, question, answer, source, responseMs, shopKey, turnKey);
            Log.Info("本店回复进度答案就绪: seller=" + seller + ", buyer=" + buyer
                + ", turn=" + turnKey
                + ", responseMs=" + responseMs
                + ", source=" + (source ?? string.Empty));

            if (!string.IsNullOrWhiteSpace(answer) && !answer.StartsWith("错误：", StringComparison.Ordinal))
            {
                ReplyQualityMetricsService.RecordRoute(ResolveQualityRoute(source), false, 0);
                ReplyQualityMetricsService.RecordAnswerReady(
                    Math.Max(0, (long)(answerReadyAt - answerStartedAt).TotalMilliseconds),
                    Math.Max(0, (long)(answerReadyAt - detected).TotalMilliseconds),
                    Params.Robot.GetIsAutoReply());
            }

            SlowResponseAnomalyService.QueueIfSlow(
                seller, buyer, question, answer, source, detected, answerStartedAt, answerReadyAt);
            SendDeliveryWatchdog.ExpectDelivery(
                seller, buyer, question, answer, source, detected, answerReadyAt, shopKey: shopKey);
            return control;
        }

        public static void MarkDeliveryConfirmed(
            string seller, string buyer, string answer, string detail, string shopKey = null,
            DateTime detectedAt = default(DateTime))
        {
            if (!string.IsNullOrWhiteSpace(shopKey))
            {
                ShopContext shop;
                try { shop = ShopContextLocator.ResolveRuntimeByShopKey(shopKey); }
                catch { return; }
                using (ShopSettingsScope.Enter(shop))
                    MarkDeliveryConfirmedCore(seller, buyer, answer, detail, shopKey, detectedAt);
                return;
            }
            MarkDeliveryConfirmedCore(seller, buyer, answer, detail, shopKey, detectedAt);
        }

        private static void MarkDeliveryConfirmedCore(
            string seller, string buyer, string answer, string detail, string shopKey, DateTime detectedAt)
        {
            var traceTurnKey = detectedAt == DateTime.MinValue
                ? string.Empty
                : GetTraceTurnKey(seller, buyer, detectedAt, shopKey);
            var deliveryKey = DeliveryKey(seller, buyer, answer, shopKey, traceTurnKey);
            DeliveryUiEntry ui;
            var hasUi = DeliveryUi.TryGetValue(deliveryKey, out ui) && ui != null;
            var keepTraceOpen = false;
            var shouldRecordDelivery = true;
            if (hasUi)
            {
                lock (ui.Sync)
                {
                    var isFirstInquiryPrelude = string.Equals(
                        ui.Source, "首条咨询固定回复", StringComparison.Ordinal);
                    var turnStillActive = isFirstInquiryPrelude
                        && !string.IsNullOrWhiteSpace(ui.TurnKey)
                        && Entries.ContainsKey(ui.TurnKey);
                    if (ui.TerminalRecorded)
                    {
                        shouldRecordDelivery = false;
                    }
                    else if (isFirstInquiryPrelude && turnStillActive)
                    {
                        // The greeting is a prelude, not the terminal answer for this buyer
                        // message. Keep its identity briefly so the second raw-event observer
                        // cannot close the same trace or append a duplicate delivery event.
                        keepTraceOpen = true;
                        if (string.Equals(ui.LastTraceStatus, "success", StringComparison.Ordinal))
                            shouldRecordDelivery = false;
                        else
                            ui.LastTraceStatus = "success";
                    }
                    else if (isFirstInquiryPrelude)
                    {
                        ui.TerminalRecorded = true;
                        shouldRecordDelivery = false;
                    }
                    else
                    {
                        // A late positive echo may still reconcile a previously timed-out
                        // normal delivery. Only the first terminal result wins.
                        ui.LastTraceStatus = "success";
                        ui.TerminalRecorded = true;
                    }
                    ui.ExpiresAt = DateTime.Now.AddMinutes(10);
                }

                if (string.Equals(ui.Source, "首条咨询固定回复", StringComparison.Ordinal))
                    FirstInquiryFixedReplyService.MarkDelivered(seller, buyer, shopKey);
                if (ui.Control != null)
                    ui.Control.SetSendResult(true,
                        string.IsNullOrWhiteSpace(detail) ? "已通过卖家消息回显确认真实发送" : detail);
            }
            BotConnectionDiagnostics.RecordSendAttempt(true,
                string.IsNullOrWhiteSpace(detail) ? "卖家消息回显确认真实发送" : detail);
            if (shouldRecordDelivery)
                MessageProcessingTraceService.RecordDelivery(
                    seller, buyer, true, detail, terminal: !keepTraceOpen, shopKey: shopKey,
                    turnKey: hasUi ? ui.TurnKey : traceTurnKey);
            Log.Info("本店回复卡片已按卖家回显恢复为发送成功: seller=" + seller
                + ", buyer=" + buyer + ", detail=" + (detail ?? string.Empty));
        }

        public static void MarkDeliveryTimedOut(
            string seller, string buyer, string answer, string detail, string shopKey = null,
            DateTime detectedAt = default(DateTime))
        {
            if (!string.IsNullOrWhiteSpace(shopKey))
            {
                ShopContext shop;
                try { shop = ShopContextLocator.ResolveRuntimeByShopKey(shopKey); }
                catch { return; }
                using (ShopSettingsScope.Enter(shop))
                    MarkDeliveryTimedOutCore(seller, buyer, answer, detail, shopKey, detectedAt);
                return;
            }
            MarkDeliveryTimedOutCore(seller, buyer, answer, detail, shopKey, detectedAt);
        }

        private static void MarkDeliveryTimedOutCore(
            string seller, string buyer, string answer, string detail, string shopKey, DateTime detectedAt)
        {
            var traceTurnKey = detectedAt == DateTime.MinValue
                ? string.Empty
                : GetTraceTurnKey(seller, buyer, detectedAt, shopKey);
            var deliveryKey = DeliveryKey(seller, buyer, answer, shopKey, traceTurnKey);
            DeliveryUiEntry ui;
            var hasUi = DeliveryUi.TryGetValue(deliveryKey, out ui) && ui != null;
            var keepTraceOpen = false;
            var shouldRecordDelivery = true;
            if (hasUi)
            {
                lock (ui.Sync)
                {
                    var isFirstInquiryPrelude = string.Equals(
                        ui.Source, "首条咨询固定回复", StringComparison.Ordinal);
                    var turnStillActive = isFirstInquiryPrelude
                        && !string.IsNullOrWhiteSpace(ui.TurnKey)
                        && Entries.ContainsKey(ui.TurnKey);
                    if (ui.TerminalRecorded
                        || string.Equals(ui.LastTraceStatus, "success", StringComparison.Ordinal)
                        || string.Equals(ui.LastTraceStatus, "failed", StringComparison.Ordinal))
                    {
                        shouldRecordDelivery = false;
                    }
                    else if (isFirstInquiryPrelude && turnStillActive)
                    {
                        keepTraceOpen = true;
                        ui.LastTraceStatus = "failed";
                    }
                    else if (isFirstInquiryPrelude)
                    {
                        ui.TerminalRecorded = true;
                        shouldRecordDelivery = false;
                    }
                    else
                    {
                        // Keep a normal failed delivery reconcilable if a delayed seller
                        // echo proves that the physical send actually succeeded.
                        ui.LastTraceStatus = "failed";
                    }
                    ui.ExpiresAt = DateTime.Now.AddMinutes(10);
                }
                if (ui.Control != null)
                    ui.Control.SetSendResult(false, "发送失败：" + (detail ?? string.Empty));
            }
            if (shouldRecordDelivery)
                MessageProcessingTraceService.RecordDelivery(
                    seller, buyer, false, detail, terminal: !keepTraceOpen, shopKey: shopKey,
                    turnKey: hasUi ? ui.TurnKey : traceTurnKey);
        }

        /// <summary>
        /// A human seller reply is observation/learning evidence only. Every active turn keeps its
        /// own card and Bot generation; no turn is removed or cancelled here.
        /// </summary>
        public static void SuppressDeliveryExpectationKeepTurn(
            string seller, string buyer, DateTime detectedAt, string detail, string shopKey = null)
        {
            var turnKey = TurnKey(seller, buyer, NormalizeDetectedAt(detectedAt), shopKey);
            Entry entry;
            if (!Entries.TryGetValue(turnKey, out entry) || entry == null) return;
            string answer;
            lock (entry.Sync)
            {
                answer = entry.Answer ?? string.Empty;
                entry.AnswerReadyAt = DateTime.MinValue;
                entry.Answer = string.Empty;
            }
            if (string.IsNullOrWhiteSpace(answer)) return;

            var exactDeliveryKey = DeliveryKey(seller, buyer, answer, shopKey, turnKey);
            DeliveryUiEntry ignored;
            if (DeliveryUi.TryRemove(exactDeliveryKey, out ignored) && ignored != null)
            {
                ((ICollection<KeyValuePair<string, DeliveryUiEntry>>)DeliveryUi).Remove(
                    new KeyValuePair<string, DeliveryUiEntry>(
                        DeliveryKey(seller, buyer, answer, shopKey), ignored));
            }
            try
            {
                SendDeliveryWatchdog.CancelPending(
                    seller, buyer, answer,
                    string.IsNullOrWhiteSpace(detail) ? "前置问候已跳过，后续主答复继续同一消息" : detail,
                    shopKey);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("清理被跳过的前置固定回复回显检查点失败: " + ex.GetType().Name, 10);
            }
        }

        public static void MarkManualIntervention(
            string seller, string buyer, string sellerReply, string shopKey = null)
        {
            var observationDetail = sellerReply ?? string.Empty;
            try
            {
                if (ParallelReplyRelevanceGate.IsGreetingOnly(observationDetail))
                    observationDetail = "观察到客服简短接待语；未将其当作完整人工答案";
            }
            catch { /* Trace the original seller text if greeting classification is unavailable. */ }
            MessageProcessingTraceService.RecordManualObservation(seller, buyer, observationDetail, shopKey);
            var conversationKey = Key(seller, buyer, shopKey);
            foreach (var entry in Entries.Values
                .Where(x => x != null
                    && string.Equals(x.ConversationKey, conversationKey, StringComparison.Ordinal)
                    && x.DetectedAt >= DateTime.Now.AddMinutes(-30))
                .ToList())
            {
                lock (entry.Sync)
                {
                    if (entry.Control == null) continue;
                    if (entry.AnswerReadyAt == DateTime.MinValue)
                        entry.Control.SetProcessing("已观察到人工客服回复；不阻止Bot继续完成本轮自动答复");
                    else
                        entry.Control.SetStatus("已观察到人工客服回复；不阻止Bot本轮自动答复，继续执行发送前事实与买家问题校验", false);
                }
            }
            Log.Info("已观察到人工客服回复但不取消Bot任务: seller=" + seller + ", buyer=" + buyer
                + ", reply=" + (sellerReply ?? string.Empty));
        }

        public static void ObserveNewBuyerTurn(string seller, string buyer, string shopKey = null)
        {
            // Human replies no longer create a conversation-wide intervention latch.
        }

        public static bool HasActiveManualIntervention(string seller, string buyer)
        {
            // Compatibility API: callers must not block Bot sending merely because a human replied.
            return false;
        }

        public static void Fail(string seller, string buyer, string detail, string shopKey = null)
        {
            var turnKey = ResolveTerminalTurnKey(seller, buyer, shopKey);
            Entry entry;
            if (!TryRemoveTurn(turnKey, out entry) || entry == null) return;
            CancelUnstartedDeliveryExpectation(
                seller, buyer, entry, "回复任务失败，物理发送尚未开始", shopKey);
            MessageProcessingTraceService.RecordFailure(seller, buyer, detail, shopKey, entry.TurnKey);
            lock (entry.Sync)
            {
                if (entry.Control != null)
                {
                    entry.Control.SetAnswer(detail ?? string.Empty, "系统", DateTime.Now);
                    entry.Control.SetSkipped(detail);
                }
            }
        }

        public static void Cancel(string seller, string buyer, string detail, string shopKey = null)
        {
            var turnKey = ResolveTerminalTurnKey(seller, buyer, shopKey);
            Entry entry;
            if (!TryRemoveTurn(turnKey, out entry) || entry == null) return;
            CancelUnstartedDeliveryExpectation(
                seller, buyer, entry, detail ?? "回复任务已取消，物理发送尚未开始", shopKey);
            MessageProcessingTraceService.RecordCancelled(seller, buyer, detail, shopKey, entry.TurnKey);
            lock (entry.Sync)
            {
                if (entry.Control != null)
                    entry.Control.SetStatus(string.IsNullOrWhiteSpace(detail) ? "回复任务已取消" : detail, false);
            }
        }

        public static void FailTurn(
            string seller, string buyer, DateTime detectedAt, string detail, string shopKey = null)
        {
            var turnKey = TurnKey(seller, buyer, NormalizeDetectedAt(detectedAt), shopKey);
            Entry entry;
            if (!TryRemoveTurn(turnKey, out entry) || entry == null) return;
            CancelUnstartedDeliveryExpectation(
                seller, buyer, entry, "回复任务失败，物理发送尚未开始", shopKey);
            MessageProcessingTraceService.RecordFailure(seller, buyer, detail, shopKey, entry.TurnKey);
            lock (entry.Sync)
            {
                if (entry.Control != null)
                {
                    entry.Control.SetAnswer(detail ?? string.Empty, "系统", DateTime.Now);
                    entry.Control.SetSkipped(detail);
                }
            }
        }

        public static void CancelTurn(
            string seller, string buyer, DateTime detectedAt, string detail, string shopKey = null)
        {
            var turnKey = TurnKey(seller, buyer, NormalizeDetectedAt(detectedAt), shopKey);
            Entry entry;
            if (!TryRemoveTurn(turnKey, out entry) || entry == null) return;
            CancelUnstartedDeliveryExpectation(
                seller, buyer, entry, detail ?? "回复任务已取消，物理发送尚未开始", shopKey);
            MessageProcessingTraceService.RecordCancelled(seller, buyer, detail, shopKey, entry.TurnKey);
            lock (entry.Sync)
            {
                if (entry.Control != null)
                    entry.Control.SetStatus(string.IsNullOrWhiteSpace(detail) ? "回复任务已取消" : detail, false);
            }
        }

        public static void Complete(string seller, string buyer, string shopKey = null)
        {
            var turnKey = ResolveTerminalTurnKey(seller, buyer, shopKey);
            Entry entry;
            if (!Entries.TryGetValue(turnKey, out entry) || entry == null) return;
            lock (entry.Sync)
            {
                if (entry.AnswerReadyAt == DateTime.MinValue) return;
            }
            Entry ignored;
            if (TryRemoveTurn(turnKey, out ignored) && ignored != null)
                CancelUnstartedDeliveryExpectation(
                    seller, buyer, ignored, "回复任务已结束且物理发送尚未开始", shopKey);
        }

        private static void CancelUnstartedDeliveryExpectation(
            string seller, string buyer, Entry entry, string reason, string shopKey)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.Answer)) return;
            try
            {
                // Only remove a watchdog row whose physical-dispatch marker is still zero.
                // CancelPending performs that check again under the row lock, so an
                // in-flight/uncertain physical send keeps its durable reconciliation.
                SendDeliveryWatchdog.CancelPending(
                    seller, buyer, entry.Answer, reason ?? string.Empty, shopKey);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("清理尚未物理发送的回显监控检查点失败: " + ex.GetType().Name, 10);
            }
        }

        private static void PromoteCurrentTurn(string conversationKey, Entry entry, string seller, string buyer)
        {
            if (entry == null) return;
            while (true)
            {
                string previousKey;
                if (!CurrentTurns.TryGetValue(conversationKey, out previousKey))
                {
                    if (CurrentTurns.TryAdd(conversationKey, entry.TurnKey)) return;
                    continue;
                }
                if (string.Equals(previousKey, entry.TurnKey, StringComparison.Ordinal)) return;

                Entry previous;
                if (!Entries.TryGetValue(previousKey, out previous) || previous == null)
                {
                    if (CurrentTurns.TryUpdate(conversationKey, entry.TurnKey, previousKey)) return;
                    continue;
                }
                if (previous.DetectedAt > entry.DetectedAt) return;
                if (!CurrentTurns.TryUpdate(conversationKey, entry.TurnKey, previousKey)) continue;

                lock (previous.Sync)
                {
                    if (previous.Control != null)
                    {
                        previous.Control.SetStatus(
                  previous.AnswerReadyAt == DateTime.MinValue
                      ? "买家补充了新消息，上一条Bot任务继续独立处理，发送前会再次检查相关性"
                      : "买家已补充新消息，上一条答案保留；实际发送资格由业务/会话权威层决定",
                  false);
                    }
                }
                return;
            }
        }

        private static void ConsolidatePendingBurstEntries(
            string seller,
            string buyer,
            string combinedQuestion,
            DateTime detectedAt,
            string selectedTurnKey,
            string shopKey = null)
        {
            var conversationKey = Key(seller, buyer, shopKey);
            foreach (var pair in Entries.ToArray())
            {
                var entry = pair.Value;
                if (entry == null
                    || string.Equals(pair.Key, selectedTurnKey, StringComparison.Ordinal)
                    || !string.Equals(entry.ConversationKey, conversationKey, StringComparison.Ordinal)
                    || entry.DetectedAt <= detectedAt
                    || entry.DetectedAt > detectedAt.AddSeconds(6)
                    || entry.AnswerStartedAt != DateTime.MinValue
                    || !QuestionIncluded(combinedQuestion, entry.Question))
                {
                    continue;
                }

                Entry removed;
                if (!Entries.TryRemove(pair.Key, out removed) || removed == null) continue;
                lock (removed.Sync)
                {
                    if (removed.Control != null)
                        removed.Control.SetStatus("该条消息已合并到同一轮连续消息中，由合并后的Bot任务统一处理", true);
                }
            }

            // Do not overwrite a newer live card promoted while this burst was consolidated.
            while (Entries.ContainsKey(selectedTurnKey))
            {
                string existingCurrent;
                if (!CurrentTurns.TryGetValue(conversationKey, out existingCurrent))
                {
                    if (CurrentTurns.TryAdd(conversationKey, selectedTurnKey)) return;
                    continue;
                }
                if (Entries.ContainsKey(existingCurrent)) return;
                if (CurrentTurns.TryUpdate(conversationKey, selectedTurnKey, existingCurrent)) return;
            }
        }

        private static bool QuestionIncluded(string combinedQuestion, string candidate)
        {
            var combined = NormalizeQuestionForMerge(combinedQuestion);
            var part = NormalizeQuestionForMerge(candidate);
            return part.Length > 0 && combined.Contains(part);
        }

        private static string NormalizeQuestionForMerge(string value)
        {
            return Regex.Replace((value ?? string.Empty).Trim().ToLowerInvariant(), @"\s+", string.Empty);
        }

        private static DateTime MarkAnswerStarted(string turnKey, DateTime startedAt)
        {
            Entry entry;
            if (!Entries.TryGetValue(turnKey, out entry) || entry == null) return startedAt;
            lock (entry.Sync)
            {
                var effectiveStartedAt = startedAt == DateTime.MinValue ? DateTime.Now : startedAt;
                if (entry.AnswerReadyAt != DateTime.MinValue)
                {
                    // Reuse the same buyer turn and progress card, but start a new answer phase
                    // after the first-inquiry prelude has been sent.
                    entry.AnswerStartedAt = effectiveStartedAt;
                    entry.AnswerReadyAt = DateTime.MinValue;
                    entry.Answer = string.Empty;
                }
                else if (entry.AnswerStartedAt == DateTime.MinValue)
                {
                    entry.AnswerStartedAt = effectiveStartedAt;
                }
                return entry.AnswerStartedAt;
            }
        }

        private static CtlConversation SetExactQuestionByTurn(
            string turnKey, string question, DateTime detectedAt)
        {
            Entry entry;
            if (!Entries.TryGetValue(turnKey, out entry) || entry == null) return null;
            lock (entry.Sync)
            {
                entry.Question = (question ?? string.Empty).Trim();
                if (entry.DetectedAt == DateTime.MinValue) entry.DetectedAt = NormalizeDetectedAt(detectedAt);
                if (entry.Control != null)
                {
                    entry.Control.SetQuestion(entry.Question, entry.DetectedAt);
                    return entry.Control;
                }
            }
            return null;
        }

        private static string ResolveOperationOrDetectedTurnKey(
            string seller, string buyer, DateTime detectedAt, string shopKey = null)
        {
            var conversationKey = Key(seller, buyer, shopKey);
            var operationKey = OperationTurnKey.Value;
            var detectedTurnKey = TurnKey(seller, buyer, NormalizeDetectedAt(detectedAt), shopKey);
            var expectedPrefix = conversationKey + "#turn:";
            if (!string.IsNullOrWhiteSpace(operationKey)
                && operationKey.StartsWith(expectedPrefix, StringComparison.Ordinal)
                && string.Equals(operationKey, detectedTurnKey, StringComparison.Ordinal))
                return operationKey;
            return detectedTurnKey;
        }

        private static string ResolveTerminalTurnKey(string seller, string buyer, string shopKey = null)
        {
            var conversationKey = Key(seller, buyer, shopKey);
            var operationKey = OperationTurnKey.Value;
            var expectedPrefix = conversationKey + "#turn:";
            if (!string.IsNullOrWhiteSpace(operationKey)
                && operationKey.StartsWith(expectedPrefix, StringComparison.Ordinal))
                return operationKey;
            string currentKey;
            return CurrentTurns.TryGetValue(conversationKey, out currentKey)
                ? currentKey
                : string.Empty;
        }

        private static bool TryRemoveTurn(string turnKey, out Entry entry)
        {
            entry = null;
            if (string.IsNullOrWhiteSpace(turnKey) || !Entries.TryRemove(turnKey, out entry)) return false;
            var conversationKey = entry == null ? string.Empty : entry.ConversationKey;
            if (!string.IsNullOrWhiteSpace(conversationKey))
            {
                string currentKey;
                if (CurrentTurns.TryGetValue(conversationKey, out currentKey)
                    && string.Equals(currentKey, turnKey, StringComparison.Ordinal))
                {
                    var replacement = Entries.Values
                        .Where(x => x != null && string.Equals(x.ConversationKey, conversationKey, StringComparison.Ordinal))
                        .OrderByDescending(x => x.DetectedAt)
                        .FirstOrDefault();
                    if (replacement == null)
                    {
                        // Remove only if this exact turn still owns the conversation pointer.
                        // A newer turn may have been promoted after the earlier read.
                        ((ICollection<KeyValuePair<string, string>>)CurrentTurns).Remove(
                            new KeyValuePair<string, string>(conversationKey, turnKey));
                    }
                    else
                    {
                        // Compare-and-swap prevents an older terminal callback from
                        // overwriting a newer turn that won the conversation concurrently.
                        CurrentTurns.TryUpdate(conversationKey, replacement.TurnKey, turnKey);
                    }
                }
            }
            if (string.Equals(OperationTurnKey.Value, turnKey, StringComparison.Ordinal))
                OperationTurnKey.Value = null;
            return true;
        }

        private static void CleanupEntries()
        {
            var cutoff = DateTime.Now.AddMinutes(-30);
            foreach (var pair in Entries.ToArray())
            {
                var entry = pair.Value;
                if (entry != null && entry.DetectedAt >= cutoff) continue;
                Entry ignored;
                TryRemoveTurn(pair.Key, out ignored);
            }
        }

        private static void CleanupDeliveryUi()
        {
            var now = DateTime.Now;
            foreach (var pair in DeliveryUi)
            {
                var entry = pair.Value;
                if (entry == null)
                {
                    ((ICollection<KeyValuePair<string, DeliveryUiEntry>>)DeliveryUi).Remove(pair);
                    continue;
                }
                // Expiry can be extended by a delayed positive echo. Hold the same entry
                // lock used by the echo path so cleanup cannot remove a freshly refreshed
                // checkpoint based on an earlier ExpiresAt read.
                lock (entry.Sync)
                {
                    if (entry.ExpiresAt >= now) continue;
                    ((ICollection<KeyValuePair<string, DeliveryUiEntry>>)DeliveryUi).Remove(pair);
                }
            }
        }

        internal static void CleanupForMaintenance()
        {
            CleanupEntries();
            CleanupDeliveryUi();
        }

        private static DateTime NormalizeDetectedAt(DateTime value)
        {
            return value == DateTime.MinValue ? DateTime.Now : value;
        }

        private static bool ShouldDeferUnsupportedMediaCard(string question)
        {
            question = (question ?? string.Empty).Trim();
            if (!IncomingMessageSafety.IsMediaPlaceholder(question)) return false;
            if (string.Equals(question, "[图片]", StringComparison.Ordinal)
                && AiEndpointStore.GetVisionEnabledEndpoints().Count > 0) return false;
            return true;
        }

        private static string MergeQuestion(string existing, string latest)
        {
            existing = (existing ?? string.Empty).Trim();
            latest = (latest ?? string.Empty).Trim();
            if (latest.Length == 0) return existing;
            if (existing.Length == 0) return latest;
            if (string.Equals(existing, latest, StringComparison.Ordinal)) return existing;
            foreach (var line in existing.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                if (string.Equals(line.Trim(), latest, StringComparison.Ordinal)) return existing;
            var merged = existing + "\n" + latest;
            return merged.Length <= 1600 ? merged : merged.Substring(merged.Length - 1600);
        }

        private static string ResolveQualityRoute(string source)
        {
            source = (source ?? string.Empty).Trim();
            if (source.IndexOf("本地直答", StringComparison.OrdinalIgnoreCase) >= 0) return "DIRECT_KNOWLEDGE";
            if (source.IndexOf("知识上下文", StringComparison.OrdinalIgnoreCase) >= 0
                || source.IndexOf("本地知识库上下文", StringComparison.OrdinalIgnoreCase) >= 0)
                return "CONTEXTUAL_KNOWLEDGE";
            if (source.IndexOf("视觉", StringComparison.OrdinalIgnoreCase) >= 0) return "VISION";
            if (source.IndexOf("转人工", StringComparison.OrdinalIgnoreCase) >= 0
                || source.IndexOf("人工确认", StringComparison.OrdinalIgnoreCase) >= 0) return "MANUAL";
            if (source.IndexOf("本地", StringComparison.OrdinalIgnoreCase) >= 0
                || source.IndexOf("预设", StringComparison.OrdinalIgnoreCase) >= 0) return "PRESET";
            return "AI_GENERAL";
        }
    }
}