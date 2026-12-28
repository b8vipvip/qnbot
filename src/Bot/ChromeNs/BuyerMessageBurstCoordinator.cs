using Bot.ChatRecord;
using Bot.ShopScope;
using BotLib;
using BotLib.Db.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Bot.ChromeNs
{
    internal sealed class BuyerMessageBurstItem
    {
        public string ShopKey { get; set; }
        public string SellerNick { get; set; }
        public string BuyerNick { get; set; }
        public string MessageKey { get; set; }
        public string DisplayText { get; set; }
        public QNChatMessage Message { get; set; }
        public IncomingMessageDecision SafetyDecision { get; set; }
        public VisionMessageDecision VisionDecision { get; set; }
        public long SortValue { get; set; }
        public DateTime ReceivedAt { get; set; }
        public long SessionGeneration { get; set; }
        public string SemanticContinuationContext { get; set; }

        public BuyerMessageBurstItem()
        {
            ReceivedAt = DateTime.Now;
        }
    }

    internal sealed class BuyerMessageBurst
    {
        public string ShopKey { get; private set; }
        public string SellerNick { get; private set; }
        public string BuyerNick { get; private set; }
        public IList<BuyerMessageBurstItem> Items { get; private set; }
        public string CombinedQuestion { get; private set; }
        public string ModelQuestion { get; private set; }
        public int Version { get; private set; }
        public long SessionGeneration { get; private set; }
        // One opaque identifier follows a coalesced buyer burst through processing and delivery logs.
        public string CorrelationId { get; private set; }
        public bool InputOverflow { get; private set; }
        public string InputOverflowReason { get; private set; }

        private const int MaxBurstMessageCount = 40;
        private const int MaxBurstQuestionCharacters = 16000;
        private const int OverflowPreviewCharacters = 1200;

        public BuyerMessageBurstItem LatestVisionItem
        {
            get
            {
                return Items.LastOrDefault(
                    x => x != null
                        && x.VisionDecision != null
                        && x.VisionDecision.Kind == VisionDecisionKind.Vision);
            }
        }

        public bool HasReplyableItem
        {
            get
            {
                // Overflow bursts carry a diagnostic preview only. Mark them non-replyable
                // so every optional runtime wrapper delegates to the canonical handler, which
                // records the visible fail-closed outcome without sending the preview to a model.
                return !InputOverflow && Items.Any(
                    x => x != null
                        && x.VisionDecision != null
                        && x.VisionDecision.Kind != VisionDecisionKind.Skip);
            }
        }

        public BuyerMessageBurst(
            string sellerNick,
            string buyerNick,
            IEnumerable<BuyerMessageBurstItem> items,
            int version)
        {
            SellerNick = sellerNick ?? string.Empty;
            BuyerNick = buyerNick ?? string.Empty;
            Version = version;
            CorrelationId = Guid.NewGuid().ToString("N");
            Items = (items ?? new BuyerMessageBurstItem[0])
                .Where(x => x != null)
                .OrderBy(x => x.SortValue <= 0 ? x.ReceivedAt.Ticks : x.SortValue)
                .ThenBy(x => x.ReceivedAt)
                .ToList();
            var shopKeys = Items.Select(x => (x.ShopKey ?? string.Empty).Trim())
                .Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            if (shopKeys.Count != 1 || Items.Any(x => string.IsNullOrWhiteSpace(x.ShopKey)))
                throw new InvalidOperationException("一个买家消息聚合批次缺少唯一ShopKey，已拒绝跨店合并。");
            ShopKey = shopKeys[0];
            SessionGeneration = Items.Count < 1 ? 0 : Items.Max(x => x.SessionGeneration);
            bool inputOverflow;
            CombinedQuestion = BuildCombinedQuestion(Items, out inputOverflow);
            InputOverflow = inputOverflow;
            InputOverflowReason = inputOverflow
                ? "本轮买家连续消息超过安全处理上限（最多40条或16000字符），为避免因静默截断造成答非所问，已停止本轮自动回复。请拆分发送或转人工处理。"
                : string.Empty;
            var continuation = Items
                .Select(x => (x.SemanticContinuationContext ?? string.Empty).Trim())
                .LastOrDefault(x => !string.IsNullOrWhiteSpace(x));
            if (!string.IsNullOrWhiteSpace(continuation)
                && NormalizeCompare(CombinedQuestion).IndexOf(NormalizeCompare(continuation), StringComparison.Ordinal) < 0)
            {
                ModelQuestion = "【买家当前消息是对上一条未解决问题的省略补充或催问。请把主问题、后续片段以及最近商品/图片/订单上下文作为同一个问题整体理解，只回答一次，不要把‘？’、‘可以吗’、‘能用吗’之类片段当成新主题。】\n主问题："
                    + continuation + "\n后续片段：" + CombinedQuestion;
            }
            else
            {
                ModelQuestion = Items.Count <= 1
                    ? CombinedQuestion
                    : "【买家本轮连续消息，以下按发送顺序】\n" + CombinedQuestion;
            }
        }

        public static string BuildCombinedQuestion(IEnumerable<BuyerMessageBurstItem> items)
        {
            bool ignored;
            return BuildCombinedQuestion(items, out ignored);
        }

        private static string BuildCombinedQuestion(
            IEnumerable<BuyerMessageBurstItem> items,
            out bool inputOverflow)
        {
            inputOverflow = false;
            var orderedItems = (items ?? new BuyerMessageBurstItem[0])
                .Where(x => x != null)
                .OrderBy(x => x.SortValue <= 0 ? x.ReceivedAt.Ticks : x.SortValue)
                .ThenBy(x => x.ReceivedAt)
                .ToList();
            if (orderedItems.Count > MaxBurstMessageCount) inputOverflow = true;

            var parts = new List<string>();
            var accumulatedCharacters = 0;
            var processedItems = 0;
            foreach (var item in orderedItems)
            {
                processedItems++;
                if (processedItems > MaxBurstMessageCount)
                {
                    inputOverflow = true;
                    break;
                }
                var text = NormalizeDisplay(item.DisplayText);
                if (string.IsNullOrWhiteSpace(text)) continue;
                if (text.Length > MaxBurstQuestionCharacters)
                {
                    inputOverflow = true;
                    var remainingPreview = Math.Max(0, OverflowPreviewCharacters - accumulatedCharacters);
                    if (remainingPreview > 0)
                        parts.Add(text.Substring(0, Math.Min(remainingPreview, text.Length)));
                    break;
                }
                var normalized = NormalizeCompare(text);
                if (parts.Count > 0)
                {
                    var previous = parts[parts.Count - 1];
                    var previousNormalized = NormalizeCompare(previous);
                    if (normalized == previousNormalized) continue;
                    if (previousNormalized.Length <= 16
                        && normalized.Length > previousNormalized.Length
                        && normalized.StartsWith(previousNormalized, StringComparison.Ordinal))
                    {
                        var projectedCharacters = accumulatedCharacters + text.Length - previous.Length;
                        if (projectedCharacters > MaxBurstQuestionCharacters)
                        {
                            inputOverflow = true;
                            break;
                        }
                        accumulatedCharacters = projectedCharacters;
                        parts[parts.Count - 1] = text;
                        continue;
                    }
                    if (normalized.Length <= 8
                        && previousNormalized.Length > normalized.Length
                        && previousNormalized.EndsWith(normalized, StringComparison.Ordinal))
                    {
                        continue;
                    }
                }

                var projectedLength = accumulatedCharacters + text.Length + (parts.Count == 0 ? 0 : 1);
                if (projectedLength > MaxBurstQuestionCharacters)
                {
                    inputOverflow = true;
                    var previewRemaining = Math.Max(0, OverflowPreviewCharacters - accumulatedCharacters);
                    if (previewRemaining > 0)
                        parts.Add(text.Substring(0, Math.Min(previewRemaining, text.Length)));
                    break;
                }
                accumulatedCharacters = projectedLength;
                parts.Add(text);
            }

            var combined = string.Join("\n", parts);
            if (!inputOverflow) return combined;

            // Keep a short preview for diagnostics only. Callers must check InputOverflow
            // and fail closed before any text/vision provider sees this preview.
            var preview = combined.Length <= OverflowPreviewCharacters
                ? combined
                : combined.Substring(0, OverflowPreviewCharacters);
            return preview + "\n[本轮消息超过安全上限，完整内容未发送给AI]";
        }

        private static string NormalizeDisplay(string value)
        {
            value = (value ?? string.Empty).Replace("\r", " ").Trim();
            value = Regex.Replace(value, @"[ \t]+", " ");
            value = Regex.Replace(value, @"\n{3,}", "\n\n");
            return value;
        }

        private static string NormalizeCompare(string value)
        {
            return Regex.Replace((value ?? string.Empty).Trim().ToLowerInvariant(), @"\s+", string.Empty);
        }
    }

    internal sealed class BuyerMessageBurstLease
    {
        private readonly Func<bool> _isCurrent;
        private readonly BuyerSessionAgent _sessionAgent;

        public BuyerMessageBurst Burst { get; private set; }

        public bool IsCurrent
        {
            get
            {
                return _isCurrent != null
                    && _isCurrent()
                    && (_sessionAgent == null
                        || _sessionAgent.IsCurrent(Burst.SellerNick, Burst.BuyerNick, Burst.SessionGeneration, Burst.ShopKey));
            }
        }

        public CancellationToken CancellationToken
        {
            get
            {
                return _sessionAgent == null
                    ? CancellationToken.None
                    : _sessionAgent.GetCancellationToken(Burst.SellerNick, Burst.BuyerNick, Burst.SessionGeneration, Burst.ShopKey);
            }
        }

        public BuyerMessageBurstLease(
            BuyerMessageBurst burst,
            Func<bool> isCurrent,
            BuyerSessionAgent sessionAgent = null)
        {
            Burst = burst;
            _isCurrent = isCurrent;
            _sessionAgent = sessionAgent;
        }

        public async Task<bool> ConfirmStableAsync(int milliseconds)
        {
            try
            {
                await Task.Delay(Math.Max(0, milliseconds), CancellationToken);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            return IsCurrent && !CancellationToken.IsCancellationRequested;
        }

        public bool MarkProcessing(string reason) { return Transition(BuyerSessionAgentState.Processing, reason); }
        public bool MarkGenerating(string reason) { return Transition(BuyerSessionAgentState.Generating, reason); }
        public bool MarkReady(string reason) { return Transition(BuyerSessionAgentState.Ready, reason); }
        public bool MarkSending(string reason) { return Transition(BuyerSessionAgentState.Sending, reason); }
        public bool MarkWaiting(string reason) { return Transition(BuyerSessionAgentState.Waiting, reason); }
        public bool MarkCompleted(string reason) { return Transition(BuyerSessionAgentState.Completed, reason); }
        public bool MarkFailed(string reason) { return Transition(BuyerSessionAgentState.Failed, reason); }

        private bool Transition(BuyerSessionAgentState state, string reason)
        {
            return _sessionAgent != null
                && _sessionAgent.TryTransition(
                    Burst.SellerNick,
                    Burst.BuyerNick,
                    Burst.SessionGeneration,
                    state,
                    reason,
                    Burst.ShopKey);
        }
    }

    internal enum CanonicalPreMergeOutcome
    {
        Continue = 0,
        Consumed = 1,
        Failed = 2,
        Cancelled = 3,
        Suppressed = 4, // Policy consumed the turn without physical delivery.
        Indeterminate = 5 // A physical send may have happened; never send a second answer.
    }

    /// <summary>
    /// Pure policy/transport helper. It deliberately owns no same-buyer semaphore, worker,
    /// BuyerSessionAgent terminal transition, or BotActivityLease. BuyerMessageBurstCoordinator is
    /// the only runtime owner of those concerns.
    /// </summary>
    internal static class CanonicalPreMergeDecisionService
    {
        private const string DefaultOffHoursReply =
            "亲，人工客服当前已下班，工作时间为每天 {工作时间}。您的问题已记录，请在上班时间联系或等待人工处理。";
        private const int OffHoursRepeatMinutes = 2;
        private static readonly ConcurrentDictionary<string, DateTime> OffHoursDeliveredUntil =
            new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);
        private static long _lastOffHoursCleanupUtcTicks;

        private static void CleanupExpiredOffHoursDeliveredUntil()
        {
            // Sweep at most once per minute; the first message after an idle period
            // also removes expired buyer keys without relying on a high message rate.
            var nowUtcTicks = DateTime.UtcNow.Ticks;
            var previousTicks = Interlocked.Read(ref _lastOffHoursCleanupUtcTicks);
            if (nowUtcTicks - previousTicks < TimeSpan.FromMinutes(1).Ticks
                || Interlocked.CompareExchange(
                    ref _lastOffHoursCleanupUtcTicks, nowUtcTicks, previousTicks) != previousTicks)
                return;

            var now = DateTime.Now;
            var exactEntries = (ICollection<KeyValuePair<string, DateTime>>)OffHoursDeliveredUntil;
            foreach (var pair in OffHoursDeliveredUntil)
            {
                if (pair.Value <= now) exactEntries.Remove(pair);
            }
        }

        public static async Task<CanonicalPreMergeOutcome> HandleAsync(
            BuyerMessageBurstItem item,
            bool allowLocalShortReply,
            CancellationToken cancellationToken)
        {
            CleanupExpiredOffHoursDeliveredUntil();
            try { Bot.Knowledge.LocalShortReplyUi.Initialize(); } catch { }
            if (item == null
                || string.IsNullOrWhiteSpace(item.SellerNick)
                || string.IsNullOrWhiteSpace(item.BuyerNick)
                || string.IsNullOrWhiteSpace(item.DisplayText)
                || !Params.Robot.CanUseRobotReal)
                return CanonicalPreMergeOutcome.Continue;
            if (item.SafetyDecision != null && !item.SafetyDecision.ShouldCallAi)
                return CanonicalPreMergeOutcome.Continue;
            if (item.VisionDecision != null && item.VisionDecision.Kind == VisionDecisionKind.Skip)
                return CanonicalPreMergeOutcome.Continue;

            cancellationToken.ThrowIfCancellationRequested();
            ShopContext shop = null;
            try { shop = ShopContextLocator.ResolveRuntimeByShopId(item.ShopKey); }
            catch { shop = null; }
            var isVisionItem = item.VisionDecision != null
                && item.VisionDecision.Kind == VisionDecisionKind.Vision;
            var sellerMatchesShop = shop != null
                && string.Equals((shop.SellerNick ?? string.Empty).Trim(),
                    (item.SellerNick ?? string.Empty).Trim(), StringComparison.Ordinal);
            if (shop == null || (!isVisionItem && !sellerMatchesShop))
            {
                Log.ErrorWithMaxCount(
                    "统一买家生命周期缺少可验证的ShopKey店铺作用域，已阻断普通AI链路: shopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", item.ShopKey)
                    + ", seller=" + item.SellerNick + ", buyer=" + item.BuyerNick, 20);
                return CanonicalPreMergeOutcome.Failed;
            }
            if (isVisionItem && !sellerMatchesShop)
            {
                Log.Info("图片消息使用权威ShopKey店铺作用域继续处理；忽略消息展示昵称别名差异: shopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", item.ShopKey));
            }

            using (ShopSettingsScope.Enter(shop))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return await HandleScopedAsync(item, allowLocalShortReply, cancellationToken).ConfigureAwait(false);
            }
        }

        private static async Task<CanonicalPreMergeOutcome> HandleScopedAsync(
            BuyerMessageBurstItem item,
            bool allowLocalShortReply,
            CancellationToken cancellationToken)
        {
            if (!Params.Robot.GetIsAutoReply()) return CanonicalPreMergeOutcome.Continue;
            var previousQn = QN.FindExistingByShopKey(item.ShopKey);
            // A queued turn can reach pre-merge while its original CDP is being replaced.
            // Resolve only an authoritative owner of this ShopKey, with a bounded wait.
            var connected = ShopContextLocator.FindConnectedQnByShopId(item.ShopKey);
            if (connected == null)
            {
                var deadline = System.Diagnostics.Stopwatch.StartNew();
                Log.Info("预合并等待本店权威CDP恢复: shopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", item.ShopKey)
                    + ", previousQnPresent=" + (previousQn != null));
                while (connected == null && deadline.ElapsedMilliseconds < 5000)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!Params.Robot.CanUseRobotReal || !Params.Robot.GetIsAutoReply())
                        return CanonicalPreMergeOutcome.Cancelled;
                    await Task.Delay(150, cancellationToken).ConfigureAwait(false);
                    connected = ShopContextLocator.FindConnectedQnByShopId(item.ShopKey);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!Params.Robot.CanUseRobotReal || !Params.Robot.GetIsAutoReply())
                return CanonicalPreMergeOutcome.Cancelled;
            var qn = connected;
            if (qn == null || qn.CDP == null || qn.CDP.IsShopIdentityRetired)
            {
                Log.ErrorWithMaxCount(
                    "统一买家生命周期固定规则未发送：找不到当前ShopKey的活动客服/CDP实例，已阻断普通AI链路。seller="
                    + item.SellerNick + ", buyer=" + item.BuyerNick, 20);
                return CanonicalPreMergeOutcome.Failed;
            }

            var question = (item.DisplayText ?? string.Empty).Trim();
            string waitingReason;
            if (ShopReceptionPolicy.TryWaitForEvidence(
                item.SellerNick, item.BuyerNick, question, out waitingReason))
            {
                FirstInquiryFixedReplyService.ReleaseReservation(
                    item.SellerNick, item.BuyerNick, "接待流程等待证据，释放未领取首条资格", item.ShopKey, onlyUnclaimed: true);
                Log.Info("接待流程明确等待截图，已消费手机号消息且未发送回复: seller="
                    + item.SellerNick + ", buyer=" + item.BuyerNick + ", reason=" + waitingReason);
                return CanonicalPreMergeOutcome.Consumed;
            }

            if (await ManualRechargeAssistantService.TryHandleAsync(
                qn,
                item,
                cancellationToken).ConfigureAwait(false))
            {
                FirstInquiryFixedReplyService.ReleaseReservation(
                    item.SellerNick, item.BuyerNick, "接待安全状态机已接管当前消息", item.ShopKey, onlyUnclaimed: true);
                Log.Info("人工代充安全状态机已消费当前买家消息: seller="
                    + item.SellerNick + ", buyer=" + item.BuyerNick);
                return CanonicalPreMergeOutcome.Consumed;
            }

            var buyerKey = Key(item.ShopKey, item.SellerNick, item.BuyerNick);
            string offHoursReply;
            if (TryResolveOffHours(out offHoursReply))
            {
                FirstInquiryFixedReplyService.ReleaseReservation(
                    item.SellerNick, item.BuyerNick, "下班自动回复优先于首条咨询固定回复", item.ShopKey, onlyUnclaimed: true);
                DateTime until;
                if (!OffHoursDeliveredUntil.TryGetValue(buyerKey, out until) || until <= DateTime.Now)
                {
                    var outcome = await SendFixedAsync(
                        qn, item, offHoursReply, "下班自动回复", cancellationToken).ConfigureAwait(false);
                    // Only a delivered reply earns the normal cooldown. A policy veto or
                    // cancellation must not consume the next eligible off-hours reply.
                    if (outcome == CanonicalPreMergeOutcome.Consumed)
                        OffHoursDeliveredUntil[buyerKey] = DateTime.Now.AddMinutes(OffHoursRepeatMinutes);
                    else if (outcome == CanonicalPreMergeOutcome.Failed)
                        OffHoursDeliveredUntil[buyerKey] = DateTime.Now.AddSeconds(15);
                    else if (outcome == CanonicalPreMergeOutcome.Indeterminate)
                        OffHoursDeliveredUntil[buyerKey] = DateTime.Now.AddMinutes(OffHoursRepeatMinutes);
                    return outcome;
                }
                return CanonicalPreMergeOutcome.Consumed;
            }

            // Product cards/URLs are non-substantive context and must never consume the first-inquiry
            // slot. IncomingMessageSafety registers the shop-scoped local preset specifically so the
            // canonical buyer owner can send it without entering burst/Knowledge/AI at all.
            string productLinkReply;
            if (ConversationContextStore.TryTakeProductLinkReply(
                item.SellerNick, item.BuyerNick, question, out productLinkReply, item.ShopKey))
            {
                FirstInquiryFixedReplyService.ReleaseReservation(
                    item.SellerNick, item.BuyerNick, "商品链接预设优先于首条咨询固定回复", item.ShopKey, onlyUnclaimed: true);
                string supersededReason;
                if (HasNewerSubstantiveConversationTurn(item, question, out supersededReason))
                {
                    Log.Info("商品链接预设已被后续买家消息或人工客服指令取代，丢弃旧话术: seller="
                        + item.SellerNick + ", buyer=" + item.BuyerNick
                        + ", reason=" + supersededReason);
                    return CanonicalPreMergeOutcome.Consumed;
                }

                var productOutcome = await SendFixedAsync(
                    qn, item, productLinkReply, BotReplyPresetService.ResolveSourceLabel(item.SellerNick, productLinkReply, item.ShopKey), cancellationToken).ConfigureAwait(false);
                Log.Info("商品链接预设回复由统一买家生命周期消费: seller=" + item.SellerNick
                    + ", buyer=" + item.BuyerNick + ", outcome=" + productOutcome + ", aiCalled=false");
                return productOutcome;
            }

            // Explicit manual/handoff rules own the turn first, followed by exact local short
            // replies before the first-inquiry greeting and ordinary burst/context/AI pipeline.
            var manualDecision = BotFeatureStore.EvaluateAutoReplyRule(question);
            var manualRuleMatched = manualDecision != null && manualDecision.Matched;
            if (manualRuleMatched)
            {
                FirstInquiryFixedReplyService.ReleaseReservation(
                    item.SellerNick, item.BuyerNick,
                    "命中风险关键词自动处理规则，首条咨询固定回复让位于统一自动答复链路", item.ShopKey, onlyUnclaimed: true);
                Log.Info("买家消息命中风险关键词自动处理规则，跳过首条咨询和短语直答，交由Knowledge V2/AI自动答复链路处理: seller="
                    + item.SellerNick + ", buyer=" + item.BuyerNick);
            }

            if (!manualRuleMatched && allowLocalShortReply)
            {
                string localAnswer;
                string matchedPhrase;
                if (LocalShortReplyService.TryResolve(
                    item.SellerNick, question, out localAnswer, out matchedPhrase))
                {
                    FirstInquiryFixedReplyService.ReleaseReservation(
                        item.SellerNick, item.BuyerNick, "短语直答规则优先", item.ShopKey, onlyUnclaimed: true);
                    var localOutcome = await SendFixedAsync(
                        qn, item, localAnswer, "短语直答", cancellationToken).ConfigureAwait(false);
                    Log.Info("短语直答精确命中: seller=" + item.SellerNick
                        + ", buyer=" + item.BuyerNick + ", phrase=" + matchedPhrase
                        + ", outcome=" + localOutcome + ", aiCalled=false");
                    return localOutcome;
                }
            }

            // The first-inquiry text is a greeting prelude, never an answer to a substantive
            // buyer question. A real question must reach Knowledge V2 / AI without this
            // pre-merge send claiming the turn or becoming the candidate answer for learning.
            var isGreetingOnly = ParallelReplyRelevanceGate.IsGreetingOnly(question);
            if (!manualRuleMatched && !isGreetingOnly)
            {
                FirstInquiryFixedReplyService.ReleaseReservation(
                    item.SellerNick, item.BuyerNick,
                    "实质性买家问题优先进入Knowledge V2/AI问答，跳过首条咨询欢迎语",
                    item.ShopKey, onlyUnclaimed: true);
                Log.Info("首条咨询固定回复跳过实质性问题，继续正常知识检索与AI答复: seller="
                    + item.SellerNick + ", buyer=" + item.BuyerNick);
            }
            var firstReply = string.Empty;
            var firstReserved = !manualRuleMatched && isGreetingOnly
                && FirstInquiryFixedReplyService.TryResolve(
                    item.SellerNick, item.BuyerNick, question, out firstReply, item.ShopKey);
            if (firstReserved)
            {
                var firstOutcome = await SendFixedAsync(
                    qn,
                    item,
                    firstReply,
                    "首条咨询固定回复",
                    cancellationToken,
                    FirstInquiryFixedReplyService.GetDelaySeconds(item.SellerNick, item.ShopKey),
                    deferProgressTerminal: true).ConfigureAwait(false);
                if (firstOutcome == CanonicalPreMergeOutcome.Consumed)
                {
                    FirstInquiryFixedReplyService.MarkDelivered(item.SellerNick, item.BuyerNick, item.ShopKey);
                }
                else if (firstOutcome == CanonicalPreMergeOutcome.Continue)
                {
                    FirstInquiryFixedReplyService.ReleaseReservation(
                        item.SellerNick, item.BuyerNick,
                        "人工已发送接待语，跳过Bot固定问候并继续实际问题", item.ShopKey);
                    Log.Info("首条咨询固定问候已跳过，保留同一买家消息进度并继续实际问题处理: seller="
                        + item.SellerNick + ", buyer=" + item.BuyerNick);
                    return firstOutcome;
                }
                else
                {
                    var firstFailureReason = qn.Rpa == null
                        ? "首条咨询固定回复发送失败"
                        : qn.Rpa.GetSendFailureReason();
                    var sendIsIndeterminate = firstOutcome == CanonicalPreMergeOutcome.Indeterminate;
                    if (sendIsIndeterminate)
                    {
                        // Keep the in-flight reservation until the delivery watchdog confirms
                        // this exact answer or the reservation expires. Releasing now allows a
                        // later buyer fragment to trigger a duplicate first-inquiry greeting.
                        Log.Error("首条咨询发送结果不确定，保留首条资格占位等待回显核验: seller="
                            + item.SellerNick + ", buyer=" + item.BuyerNick
                            + ", reason=" + firstFailureReason);
                    }
                    else
                    {
                        FirstInquiryFixedReplyService.ReleaseReservation(
                            item.SellerNick,
                            item.BuyerNick,
                            firstFailureReason, item.ShopKey);
                    }

                    // Policy suppression is intentional consumption, never delivery or an
                    // invitation to try a different answer for this same turn.
                    if (firstOutcome == CanonicalPreMergeOutcome.Suppressed)
                    {
                        ResponseProgressTracker.SuppressDeliveryExpectationKeepTurn(
                            item.SellerNick, item.BuyerNick, item.ReceivedAt,
                            "首条咨询固定回复被接待规则阻止", item.ShopKey);
                        ResponseProgressTracker.CancelTurn(
                            item.SellerNick, item.BuyerNick, item.ReceivedAt,
                            "首条咨询固定回复被接待规则阻止", item.ShopKey);
                        return firstOutcome;
                    }

                    var failedBeforeSend = !sendIsIndeterminate
                        && (firstFailureReason.IndexOf(
                                "发送ShopKey作用域确认", StringComparison.OrdinalIgnoreCase) >= 0
                            || firstFailureReason.IndexOf(
                                "会话确认", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (!failedBeforeSend)
                    {
                        if (firstOutcome == CanonicalPreMergeOutcome.Cancelled)
                        {
                            ResponseProgressTracker.SuppressDeliveryExpectationKeepTurn(
                                item.SellerNick, item.BuyerNick, item.ReceivedAt,
                                firstFailureReason, item.ShopKey);
                            ResponseProgressTracker.CancelTurn(
                                item.SellerNick, item.BuyerNick, item.ReceivedAt,
                                firstFailureReason, item.ShopKey);
                        }
                        else
                        {
                            ResponseProgressTracker.FailTurn(
                                item.SellerNick, item.BuyerNick, item.ReceivedAt,
                                "首条咨询固定回复发送未确认：" + firstFailureReason, item.ShopKey);
                        }
                        return firstOutcome;
                    }

                    ResponseProgressTracker.SuppressDeliveryExpectationKeepTurn(
                        item.SellerNick, item.BuyerNick, item.ReceivedAt,
                        firstFailureReason, item.ShopKey);
                    var isImageQuestion = string.Equals(question, "[图片]", StringComparison.Ordinal);
                    Log.Info("首条咨询固定回复在物理发送前被店铺/会话门禁拒绝，已释放首条资格并继续当前消息的后续视觉理解/AI: seller="
                        + item.SellerNick + ", buyer=" + item.BuyerNick
                        + ", image=" + isImageQuestion + ", reason=" + firstFailureReason);
                }
            }

            return CanonicalPreMergeOutcome.Continue;
        }

        private static bool HasNewerSubstantiveConversationTurn(
            BuyerMessageBurstItem item,
            string question,
            out string reason)
        {
            reason = string.Empty;
            if (item == null) return false;
            var dispatchedAt = item.ReceivedAt == DateTime.MinValue ? DateTime.Now : item.ReceivedAt;
            var cutoff = dispatchedAt.AddMilliseconds(120);
            try
            {
                var shop = ShopContextLocator.ResolveRuntimeByShopId(item.ShopKey);
                var canonicalSeller = shop == null ? string.Empty : (shop.SellerNick ?? string.Empty).Trim();
                if (shop == null || canonicalSeller.Length == 0)
                {
                    reason = "无法通过权威ShopKey确认商品话术所属店铺";
                    return true;
                }

                using (ShopSettingsScope.Enter(shop, false))
                {
                    var turns = ConversationContextStore.GetRecentTurns(
                        canonicalSeller, item.BuyerNick, question, 24);
                    var newerBuyer = turns.Any(x => x != null
                        && x.Role == "user"
                        && !x.Withdrawn
                        && x.Timestamp != DateTime.MinValue
                        && x.Timestamp > cutoff
                        && !string.IsNullOrWhiteSpace(x.Text));
                    if (newerBuyer)
                    {
                        reason = "买家已发送更新消息";
                        return true;
                    }

                    var newerSeller = turns.Any(x => x != null
                        && x.Role == "assistant"
                        && !x.Withdrawn
                        && x.Timestamp != DateTime.MinValue
                        && x.Timestamp > cutoff
                        && !string.IsNullOrWhiteSpace(x.Text)
                        && !BotMessageSuffixService.IsBotAuthoredEcho(x.Text)
                        && !IsNonSubstantiveSellerGreeting(x.Text));
                    if (newerSeller)
                    {
                        reason = "客服已发送后续实质指令或回复";
                        return true;
                    }

                    return false;
                }
            }
            catch (Exception ex)
            {
                reason = "无法确认最新会话状态，按安全策略丢弃旧商品话术";
                Log.ErrorWithMaxCount("商品链接预设发送前会话新旧状态检查失败: " + ex.Message, 10);
                return true;
            }
        }

        private static bool IsNonSubstantiveSellerGreeting(string text)
        {
            if (ParallelReplyRelevanceGate.IsGreetingOnly(text)) return true;
            var compact = Regex.Replace((text ?? string.Empty).Trim(), @"\s+", string.Empty);
            return compact.StartsWith("欢迎", StringComparison.Ordinal)
                && (compact.Contains("光临") || compact.Contains("本店"));
        }

        private static async Task<CanonicalPreMergeOutcome> SendFixedAsync(
            QN qn,
            BuyerMessageBurstItem item,
            string answer,
            string source,
            CancellationToken cancellationToken,
            int delaySeconds = 0,
            bool deferProgressTerminal = false)
        {
            answer = BotOutboundMessageFormatter.EnsureAiMarker((answer ?? string.Empty).Trim());
            if (string.IsNullOrWhiteSpace(answer)) return CanonicalPreMergeOutcome.Failed;
            string policyReason;
            if (ShopReceptionPolicy.BlockOutgoing(
                item.SellerNick, item.BuyerNick, item.DisplayText, answer, out policyReason))
            {
                Log.Info("接待规则阻止固定回复：" + policyReason);
                return CanonicalPreMergeOutcome.Suppressed; // do not retry an unsafe fixed answer or record delivery
            }
            cancellationToken.ThrowIfCancellationRequested();
            var detectedAt = item.ReceivedAt == DateTime.MinValue ? DateTime.Now : item.ReceivedAt;
            var sendCancelled = false;
            var sendSucceeded = false;
            var physicalSendAttempted = false;
            var policySuppressed = false;
            var sendFailureReason = string.Empty;
            var ctl = ResponseProgressTracker.BeginAnswer(
                item.SellerNick, item.BuyerNick, item.DisplayText, detectedAt, item.ShopKey);
            try
            {
                KnowledgeLearningService.RegisterAnswerSource(
                    item.SellerNick, item.BuyerNick, item.DisplayText, answer, source);
                ctl = ResponseProgressTracker.SetAnswerReady(
                    item.SellerNick, item.BuyerNick, item.DisplayText, answer, source,
                    detectedAt, DateTime.Now, item.ShopKey);
                BotRuntimeStats.RecordDisplayedAnswer(true);
                Log.Info(source + "由统一买家生命周期在消息合并前命中，不等待合并窗口、不检查AI接口: seller="
                    + item.SellerNick + ", buyer=" + item.BuyerNick);
                var boundedDelay = Math.Max(0, Math.Min(300, delaySeconds));
                if (boundedDelay > 0)
                {
                    Log.Info(source + "等待独立发送延迟: seller=" + item.SellerNick
                        + ", buyer=" + item.BuyerNick + ", delaySeconds=" + boundedDelay);
                    await Task.Delay(TimeSpan.FromSeconds(boundedDelay), cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    // CDP may temporarily disappear or move to another QN for the same shop.
                    // The reliable send layer already performs bounded exact-ShopKey recovery.
                    if (!Params.Robot.CanUseRobotReal || !Params.Robot.GetIsAutoReply())
                    {
                        if (ctl != null) ctl.SetSendResult(false, "未发送：延迟期间Bot开关关闭");
                        sendCancelled = true;
                        return CanonicalPreMergeOutcome.Cancelled;
                    }
                    ShopContext verifiedShop;
                    try { verifiedShop = ShopContextLocator.ResolveRuntimeBySeller(qn); }
                    catch { verifiedShop = null; }
                    if (verifiedShop == null
                        || !string.Equals(verifiedShop.ShopKey, item.ShopKey, StringComparison.Ordinal)
                        || !string.Equals(verifiedShop.SellerNick, item.SellerNick, StringComparison.Ordinal))
                    {
                        if (ctl != null) ctl.SetSendResult(false, "未发送：延迟期间店铺身份发生变化");
                        sendCancelled = true;
                        return CanonicalPreMergeOutcome.Cancelled;
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                // Seller-human replies are observational and do not cancel the buyer generation.
                // Fixed pre-merge replies therefore need the same last-mile buyer-turn relevance
                // gate as streamed text replies, including every physical retry inside QN.
                // A seller-human reply is not a cancellation signal; only a newer buyer correction,
                // Bot-off switch, or current shop policy can reject this pending text send.
                Func<bool> preSendGuard = () =>
                {
                    if (cancellationToken.IsCancellationRequested) return false;
                    if (!Params.Robot.CanUseRobotReal || !Params.Robot.GetIsAutoReply())
                    {
                        Log.Info(source + "固定回复发送前检测到Bot开关已关闭，取消发送");
                        return false;
                    }
                    // A policy may change during a configured delay or while waiting for
                    // the send gate. Re-check before every physical attempt.
                    string currentPolicyReason;
                    if (ShopReceptionPolicy.BlockOutgoing(
                        item.SellerNick, item.BuyerNick, item.DisplayText, answer, out currentPolicyReason))
                    {
                        policySuppressed = true;
                        Log.Info(source + "发送前接待规则已阻止回复: " + currentPolicyReason);
                        return false;
                    }
                    // Human seller replies are observational only; they never suppress a Bot send.
                    string relevanceReason;
                    var shouldSend = ParallelReplyRelevanceGate.ShouldSend(
                        item.SellerNick,
                        item.BuyerNick,
                        item.DisplayText,
                        detectedAt,
                        out relevanceReason,
                        false,
                        item.ShopKey);
                    if (!shouldSend)
                        Log.Info(source + "固定回复最终发送门禁阻止旧答案: seller="
                            + item.SellerNick + ", buyer=" + item.BuyerNick
                            + ", reason=" + relevanceReason);
                    return shouldSend;
                };
                physicalSendAttempted = true;
                var ok = await qn.SendTextWithRetryAsync(
                    item.BuyerNick, answer, 3, cancellationToken, preSendGuard).ConfigureAwait(false);
                sendSucceeded = ok;
                sendCancelled = !ok && qn.Rpa != null && qn.Rpa.LastSendWasCancelled;
                sendFailureReason = ok
                    ? string.Empty
                    : qn.Rpa == null
                        ? "发送器不可用，未能确认实际送达状态"
                        : qn.Rpa.GetSendFailureReason();
                if (!ok && policySuppressed)
                {
                    sendCancelled = true;
                    if (ctl != null) ctl.SetSendResult(false, "未发送：接待规则已阻止回复");
                    return CanonicalPreMergeOutcome.Suppressed;
                }
                 if (ok)
                    ReplyDeduplicationService.RememberDelivered(
                        item.SellerNick, item.BuyerNick, answer, item.ShopKey);
                if (ctl != null)
                    ctl.SetSendResult(ok, ok
                        ? "已发送（" + source + "，由统一买家生命周期前置处理）"
                        : sendCancelled
                            ? "未发送：发送前会话状态门禁已取消"
                            : "发送失败：" + sendFailureReason);
                Log.Info(source + "前置真实发送完成: seller=" + item.SellerNick
                    + ", buyer=" + item.BuyerNick + ", success=" + ok + ", cancelled=" + sendCancelled);
                return ok
                    ? CanonicalPreMergeOutcome.Consumed
                    : sendCancelled
                        ? CanonicalPreMergeOutcome.Cancelled
                        : qn.Rpa != null && qn.Rpa.LastSendWasIndeterminate
                            ? CanonicalPreMergeOutcome.Indeterminate
                            : CanonicalPreMergeOutcome.Failed;
            }
            catch (OperationCanceledException)
            {
                if (physicalSendAttempted && qn.Rpa != null && qn.Rpa.LastSendWasIndeterminate)
                {
                    sendFailureReason = qn.Rpa.GetSendFailureReason();
                    if (ctl != null) ctl.SetSendResult(false, "发送结果不确定，等待回显核验：" + sendFailureReason);
                    return CanonicalPreMergeOutcome.Indeterminate;
                }
                sendCancelled = true;
                if (ctl != null) ctl.SetSendResult(false, "generation已失效，固定回复发送已取消");
                return CanonicalPreMergeOutcome.Cancelled;
            }
            catch (Exception ex)
            {
                sendFailureReason = ex.Message;
                if (ctl != null) ctl.SetSendResult(false, "发送失败：" + ex.Message);
                Log.ErrorWithMaxCount(source + "前置发送异常: seller=" + item.SellerNick
                    + ", buyer=" + item.BuyerNick + ", error=" + ex.Message, 20);
                return physicalSendAttempted && qn.Rpa != null && qn.Rpa.LastSendWasIndeterminate
                    ? CanonicalPreMergeOutcome.Indeterminate
                    : CanonicalPreMergeOutcome.Failed;
            }
            finally
            {
                if (!deferProgressTerminal)
                {
                    if (sendCancelled)
                        ResponseProgressTracker.Cancel(
                            item.SellerNick, item.BuyerNick,
                            "固定回复发送前会话状态门禁取消",
                            item.ShopKey);
                    else if (sendSucceeded)
                        ResponseProgressTracker.Complete(item.SellerNick, item.BuyerNick, item.ShopKey);
                    else
                        ResponseProgressTracker.Fail(
                            item.SellerNick, item.BuyerNick,
                            source + "答案已生成，但实际发送未确认：" + (string.IsNullOrWhiteSpace(sendFailureReason)
                                ? "发送失败或发送结果不确定"
                                : sendFailureReason), item.ShopKey);
                }
            }
        }

        private static bool TryResolveOffHours(out string answer)
        {
            answer = string.Empty;
            var cfg = BotFeatureStore.GetAutoReplyRules();
            if (cfg == null || !cfg.EnableWorkHours) return false;
            TimeSpan start;
            TimeSpan end;
            if (!TryParseClock(cfg.WorkStartTime, out start)
                || !TryParseClock(cfg.WorkEndTime, out end))
            {
                Log.ErrorWithMaxCount(
                    "下班自动回复工作时间配置无效，已停止固定回复。 workStart="
                    + (cfg.WorkStartTime ?? string.Empty) + ", workEnd=" + (cfg.WorkEndTime ?? string.Empty), 20);
                return false;
            }
            if (IsInsideWorkHours(DateTime.Now.TimeOfDay, start, end)) return false;
            var template = string.IsNullOrWhiteSpace(cfg.OffHoursFixedText)
                ? DefaultOffHoursReply
                : cfg.OffHoursFixedText.Trim();
            answer = template.Replace("{工作时间}", FormatClock(start) + "-" + FormatClock(end));
            return !string.IsNullOrWhiteSpace(answer);
        }

        private static bool TryParseClock(string value, out TimeSpan time)
        {
            time = TimeSpan.Zero;
            DateTime parsed;
            if (!DateTime.TryParseExact(
                (value ?? string.Empty).Trim(),
                new[] { "H:mm", "HH:mm" },
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out parsed)) return false;
            time = parsed.TimeOfDay;
            return true;
        }

        private static bool IsInsideWorkHours(TimeSpan now, TimeSpan start, TimeSpan end)
        {
            if (start == end) return true;
            if (start < end) return now >= start && now < end;
            return now >= start || now < end;
        }

        private static string FormatClock(TimeSpan value)
        {
            return ((int)value.TotalHours).ToString("00") + ":" + value.Minutes.ToString("00");
        }

        private static string Key(string shopKey, string seller, string buyer)
        {
            return (shopKey ?? string.Empty).Trim()
                + "#" + (seller ?? string.Empty).Trim().ToLowerInvariant()
                + "#" + (buyer ?? string.Empty).Trim().ToLowerInvariant();
        }
    }

    internal sealed class BuyerGenerationRecoveryRow
    {
        [PrimaryKey] public string Id { get; set; }
        public string ShopKey { get; set; }
        public string Seller { get; set; }
        public string Buyer { get; set; }
        public long Generation { get; set; }
        public string ProcessEpoch { get; set; }
        public string MessageKey { get; set; }
        public string ItemsJson { get; set; }
        public long ReceivedAtTicks { get; set; }
        public long AcceptedAtTicks { get; set; }
        public string State { get; set; }
        public string Reason { get; set; }
        public int Attempts { get; set; }
        public long UpdatedAtTicks { get; set; }
    }

    internal sealed class BuyerMessageBurstCoordinator
    {
        private sealed class BurstState
        {
            public readonly object Sync = new object();
            public readonly Queue<BuyerMessageBurstItem> PendingRules = new Queue<BuyerMessageBurstItem>();
            public readonly List<BuyerMessageBurstItem> Items = new List<BuyerMessageBurstItem>();
            public readonly HashSet<Task> InFlightDispatches = new HashSet<Task>();
            public CancellationTokenSource DelayCancellation = new CancellationTokenSource();
            public bool WorkerRunning;
            public bool Retired;
            public int Version;
            public int HardCancelVersion;
            public DateTime StartedAt = DateTime.MinValue;
            public BotActivityLease ActivityLease;
            public long LatestSessionGeneration;
        }

        private sealed class RecentBuyerText
        {
            public string AnchorText { get; set; }
            public DateTime AnchorReceivedAt { get; set; }
            public long AnchorGeneration { get; set; }
            public string LatestText { get; set; }
            public DateTime LatestReceivedAt { get; set; }
            public long LatestGeneration { get; set; }
            public DateTime LastTouchedUtc { get; set; }
        }

        private const int SemanticContinuationWindowSeconds = 180;
        private const int SoftRecentBuyerTextLimit = 512;
        private static readonly TimeSpan RecentBuyerTextMaxIdle = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan RecentBuyerTextSweepInterval = TimeSpan.FromMinutes(10);
        private readonly ConcurrentDictionary<string, BurstState> _states =
            new ConcurrentDictionary<string, BurstState>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, RecentBuyerText> _recentBuyerTexts =
            new ConcurrentDictionary<string, RecentBuyerText>(StringComparer.Ordinal);
        private long _lastRecentBuyerTextSweepTicks;
        private readonly Func<BuyerMessageBurstLease, Task> _handler;
        private readonly BuyerSessionAgent _sessionAgent = new BuyerSessionAgent();

        public BuyerMessageBurstCoordinator(Func<BuyerMessageBurstLease, Task> handler)
        {
            if (handler == null) throw new ArgumentNullException("handler");
            _handler = handler;
            try { Bot.Knowledge.LocalShortReplyUi.Initialize(); } catch { }
        }

        private static readonly object GenerationRecoverySync = new object();
        private static readonly object GenerationIngressSync = new object();
        private static readonly string GenerationRecoveryEpoch = Guid.NewGuid().ToString("N");
        private static readonly AsyncLocal<BuyerMessageBurst> RecoveryDispatchContext = new AsyncLocal<BuyerMessageBurst>();
        private static readonly AsyncLocal<BuyerMessageBurstItem> PreMergeDispatchContext = new AsyncLocal<BuyerMessageBurstItem>();
        private static bool _generationRecoveryStoreReady;

        private sealed class RecoveryContractResolver : DefaultContractResolver
        {
            protected override IList<JsonProperty> CreateProperties(Type type, MemberSerialization serialization)
            {
                // QNChatMessage includes computed getters that can throw on partial media data.
                return base.CreateProperties(type, serialization).Where(x => x.Writable && x.Readable).ToList();
            }
        }

        private static readonly JsonSerializerSettings RecoveryJsonSettings =
            new JsonSerializerSettings { ContractResolver = new RecoveryContractResolver() };

        internal static long CurrentDispatchGeneration(string shopKey, string seller, string buyer)
        {
            var burst = RecoveryDispatchContext.Value;
            if (burst != null)
                return string.Equals(burst.ShopKey, shopKey, StringComparison.Ordinal)
                    && string.Equals(burst.SellerNick, seller, StringComparison.Ordinal)
                    && BuyerIdentityAliasService.AreEquivalent(seller, burst.BuyerNick, buyer)
                    ? burst.SessionGeneration : 0;
            var item = PreMergeDispatchContext.Value;
            return item != null && string.Equals(item.ShopKey, shopKey, StringComparison.Ordinal)
                && string.Equals(item.SellerNick, seller, StringComparison.Ordinal)
                && BuyerIdentityAliasService.AreEquivalent(seller, item.BuyerNick, buyer)
                ? item.SessionGeneration : 0;
        }

        private static void EnsureGenerationRecoveryStore()
        {
            if (_generationRecoveryStoreReady) return;
            DbHelper.Db.Execute("create table if not exists BuyerGenerationRecoveryRow (Id text primary key not null,ShopKey text,Seller text,Buyer text,Generation integer not null default 0,ProcessEpoch text,MessageKey text,ItemsJson text,ReceivedAtTicks integer not null default 0,AcceptedAtTicks integer not null default 0,State text,Reason text,Attempts integer not null default 0,UpdatedAtTicks integer not null default 0)");
            _generationRecoveryStoreReady = true;
        }

        private static BuyerGenerationRecoveryRow LoadGenerationRecovery(string shopKey, string seller, string buyer)
        {
            EnsureGenerationRecoveryStore();
            return (DbHelper.Db.Select(typeof(BuyerGenerationRecoveryRow),
                "where Id=? limit 1", Key(shopKey, seller, buyer)) ?? new List<object>())
                .OfType<BuyerGenerationRecoveryRow>().FirstOrDefault();
        }

        private static bool SaveGenerationRecovery(BuyerGenerationRecoveryRow row)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.Id)) return false;
            Exception lastError = null;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                row.UpdatedAtTicks = DateTime.UtcNow.Ticks;
                try
                {
                    DbHelper.Db.SaveRecordsInTransaction(new List<object> { row });
                    var persisted = (DbHelper.Db.Select(typeof(BuyerGenerationRecoveryRow),
                        "where Id=? limit 1", row.Id) ?? new List<object>())
                        .OfType<BuyerGenerationRecoveryRow>().FirstOrDefault();
                    if (persisted != null
                        && persisted.UpdatedAtTicks == row.UpdatedAtTicks
                        && persisted.Generation == row.Generation
                        && persisted.ProcessEpoch == row.ProcessEpoch
                        && persisted.State == row.State
                        && persisted.MessageKey == row.MessageKey
                        && persisted.ItemsJson == row.ItemsJson
                        && persisted.ReceivedAtTicks == row.ReceivedAtTicks
                        && persisted.AcceptedAtTicks == row.AcceptedAtTicks
                        && persisted.Attempts == row.Attempts
                        && persisted.Reason == row.Reason
                        && persisted.ShopKey == row.ShopKey
                        && persisted.Seller == row.Seller
                        && persisted.Buyer == row.Buyer)
                        return true;
                    lastError = new InvalidOperationException("generation_checkpoint_readback_mismatch");
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
                if (attempt < 2) System.Threading.Thread.Sleep(40 * (attempt + 1));
            }
            Log.ErrorWithMaxCount("买家Generation检查点保存/回读失败：" 
                + (lastError == null ? "unknown" : lastError.GetType().Name), 20);
            return false;
        }

        private static void CheckpointAccepted(BuyerMessageBurstItem item)
        {
            try
            {
                lock (GenerationRecoverySync)
                {
                EnsureGenerationRecoveryStore();
                var row = new BuyerGenerationRecoveryRow
                {
                    Id = Key(item.ShopKey, item.SellerNick, item.BuyerNick),
                    ShopKey = item.ShopKey, Seller = item.SellerNick, Buyer = item.BuyerNick,
                    Generation = item.SessionGeneration, ProcessEpoch = GenerationRecoveryEpoch,
                    MessageKey = item.MessageKey, ReceivedAtTicks = item.ReceivedAt.Ticks,
                    AcceptedAtTicks = DateTime.Now.Ticks, State = "accepted", Reason = string.Empty
                };
                if (!SaveGenerationRecovery(row))
                    Log.ErrorWithMaxCount("买家消息已进入队列，但入口Generation检查点未能确认持久化；派发前将再次补齐完整批次。", 20);
                }
            }
            catch (Exception ex) { Log.ErrorWithMaxCount("买家恢复入口检查点失败：" + ex.GetType().Name, 20); }
        }

        private static bool CheckpointDispatched(BuyerMessageBurst burst)
        {
            if (burst == null || burst.Items == null || burst.Items.Count == 0) return false;
            try
            {
                lock (GenerationRecoverySync)
                {
                    var row = LoadGenerationRecovery(burst.ShopKey, burst.SellerNick, burst.BuyerNick);
                    if (row == null)
                    {
                        var latest = burst.Items.OrderByDescending(x => x.SortValue).First();
                        row = new BuyerGenerationRecoveryRow
                        {
                            Id = Key(burst.ShopKey, burst.SellerNick, burst.BuyerNick),
                            ShopKey = burst.ShopKey,
                            Seller = burst.SellerNick,
                            Buyer = burst.BuyerNick,
                            Generation = burst.SessionGeneration,
                            ProcessEpoch = GenerationRecoveryEpoch,
                            MessageKey = latest.MessageKey,
                            ReceivedAtTicks = burst.Items.Min(x => x.ReceivedAt).Ticks,
                            AcceptedAtTicks = DateTime.Now.Ticks,
                            State = "accepted",
                            Reason = "dispatch_checkpoint_recovered_from_complete_batch"
                        };
                    }
                    if (row.ProcessEpoch != GenerationRecoveryEpoch || row.Generation != burst.SessionGeneration)
                        return false;
                    // A delayed dispatch checkpoint must not reopen a terminal generation.
                    if (row.State != "accepted" && row.State != "processing") return false;
                    row.State = "processing";
                    row.ItemsJson = JsonConvert.SerializeObject(burst.Items, RecoveryJsonSettings);
                    row.ReceivedAtTicks = burst.Items.Min(x => x.ReceivedAt).Ticks;
                    return SaveGenerationRecovery(row);
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("买家回复完整批次恢复检查点失败：" + ex.GetType().Name, 20);
                return false;
            }
        }

        internal static void CheckpointGenerationTerminal(string shopKey, string seller, string buyer,
            long generation, BuyerSessionAgentState state, string reason)
        {
            if (state != BuyerSessionAgentState.Completed && state != BuyerSessionAgentState.Failed
                && state != BuyerSessionAgentState.Cancelled) return;
            try
            {
                lock (GenerationRecoverySync)
                {
                    var row = LoadGenerationRecovery(shopKey, seller, buyer);
                    if (row == null || row.ProcessEpoch != GenerationRecoveryEpoch || row.Generation != generation) return;
                    row.State = state.ToString().ToLowerInvariant();
                    row.Reason = reason ?? string.Empty;
                    SaveGenerationRecovery(row);
                }
            }
            catch (Exception ex) { Log.ErrorWithMaxCount("买家Generation持久化终态失败：" + ex.GetType().Name, 20); }
        }

        internal string RecoverLatestAfterVerifiedDraftCleanup(string shopKey, string seller, string buyer, long draftGeneration, long draftOwnerUpdatedAtTicks, long cleanupVerifiedAtTicks)
        {
            // Serialise replay claims with real inbound acceptance, but never take a lane lock
            // under the SQLite checkpoint lock (terminal transitions may hold a lane lock).
            lock (GenerationIngressSync)
            lock (GenerationRecoverySync)
            {
                try
                {
                    var row = LoadGenerationRecovery(shopKey, seller, buyer);
                    if (row == null) return "missing_generation_checkpoint";
                    if (draftGeneration <= 0) return "cleanup_no_reply_generation";
                    if (draftOwnerUpdatedAtTicks <= 0 || cleanupVerifiedAtTicks <= 0 || row.AcceptedAtTicks <= 0
                        || draftOwnerUpdatedAtTicks > cleanupVerifiedAtTicks)
                        return "missing_draft_cleanup_or_acceptance_checkpoint";
                    if (row.AcceptedAtTicks > cleanupVerifiedAtTicks)
                        return "generation_arrived_after_cleanup";
                    if (row.State == "completed" || row.State == "cancelled") return "generation_" + row.State;
                    if (row.State == "recovery_exhausted") return "recovery_exhausted";
                    if (row.ReceivedAtTicks <= 0 || DateTime.Now.Ticks - row.ReceivedAtTicks > TimeSpan.FromMinutes(30).Ticks)
                        return "generation_expired";
                    var snapshot = _sessionAgent.GetSnapshot(seller, buyer, shopKey);
                    var recoveryEventKeyOwned = (row.State == "recovery_claimed" || row.State == "processing")
                        && (row.MessageKey ?? string.Empty).StartsWith("draft-recovery|", StringComparison.Ordinal);
                    var snapshotOwnsRecoveryEvent = recoveryEventKeyOwned
                        && snapshot != null && snapshot.Generation > 0
                        && string.Equals(snapshot.LastMessageKey, row.MessageKey, StringComparison.Ordinal);
                    if (snapshot != null && snapshot.Generation > 0)
                    {
                        // A crash can occur after the deterministic recovery event is accepted
                        // in memory but before its new Generation is committed to SQLite. In
                        // that one exact case, LastMessageKey proves the snapshot belongs to
                        // this recovery claim; never mistake it for an unrelated newer buyer turn.
                        if ((row.ProcessEpoch != GenerationRecoveryEpoch || snapshot.Generation != row.Generation)
                            && !snapshotOwnsRecoveryEvent)
                            return "generation_replaced";
                        if (snapshot.State == BuyerSessionAgentState.Completed || snapshot.State == BuyerSessionAgentState.Cancelled)
                            return "generation_" + snapshot.State.ToString().ToLowerInvariant();
                        if (snapshotOwnsRecoveryEvent)
                        {
                            if (snapshot.State != BuyerSessionAgentState.Observed
                                && snapshot.State != BuyerSessionAgentState.Failed)
                                return "generation_active";
                        }
                        else if (snapshot.State != BuyerSessionAgentState.Failed) return "generation_active";
                    }
                    else if (row.ProcessEpoch == GenerationRecoveryEpoch && row.State != "failed")
                        return "generation_active";
                    // Only replay a previously dispatched complete batch. A pre-merge task may have
                    // executed business side effects that cannot safely be reconstructed here.
                    if (string.IsNullOrWhiteSpace(row.ItemsJson)) return "missing_dispatched_batch";
                    if (row.State != "failed" && row.State != "processing" && row.State != "recovery_claimed")
                        return "generation_not_replayable";
                    bool physicalEvidence;
                    if (!SendDeliveryWatchdog.TryGetPhysicalEvidenceSince(shopKey, seller, buyer, draftOwnerUpdatedAtTicks, out physicalEvidence))
                        return "recovery_store_unavailable";
                    if (physicalEvidence) return "delivery_evidence_or_unknown";
                    var retryPreviouslyFailedRecoveryEvent = snapshotOwnsRecoveryEvent
                        && snapshot.State == BuyerSessionAgentState.Failed;
                    var needsNewRecoveryAttempt = !recoveryEventKeyOwned || retryPreviouslyFailedRecoveryEvent;
                    if (row.Attempts >= 3 && needsNewRecoveryAttempt)
                    {
                        row.State = "recovery_exhausted";
                        row.Reason = "draft_cleanup_recovery_limit";
                        if (!SaveGenerationRecovery(row)) return "recovery_store_unavailable";
                        return "recovery_exhausted";
                    }
                    var items = JsonConvert.DeserializeObject<List<BuyerMessageBurstItem>>(row.ItemsJson, RecoveryJsonSettings);
                    if (items == null || items.Count == 0 || items.Any(x => x == null
                        || !string.Equals(x.ShopKey, shopKey, StringComparison.Ordinal)
                        || !string.Equals(x.SellerNick, seller, StringComparison.Ordinal)
                        || !BuyerIdentityAliasService.AreEquivalent(seller, x.BuyerNick, buyer)
                        || x.VisionDecision == null || x.SafetyDecision == null
                        || (x.VisionDecision.Kind == VisionDecisionKind.Vision && x.Message == null)))
                        return "invalid_dispatched_batch";
                    var latest = items.OrderByDescending(x => x.SessionGeneration).First();
                    if (needsNewRecoveryAttempt)
                    {
                        row.Attempts++;
                        row.State = "recovery_claimed";
                        row.MessageKey = "draft-recovery|" + row.Id + "|" + row.Attempts;
                        if (!SaveGenerationRecovery(row)) return "recovery_store_unavailable";
                    }
                    var recoveryEventKey = row.MessageKey;
                    var observed = _sessionAgent.ObserveBuyerMessage(seller, buyer,
                        recoveryEventKey, latest.SortValue, latest.ReceivedAt, shopKey);
                    if (observed.Duplicate)
                    {
                        var duplicateSnapshot = _sessionAgent.GetSnapshot(seller, buyer, shopKey);
                        if (duplicateSnapshot == null
                            || duplicateSnapshot.State != BuyerSessionAgentState.Observed
                            || duplicateSnapshot.Generation != observed.Generation
                            || !string.Equals(duplicateSnapshot.LastMessageKey, recoveryEventKey, StringComparison.Ordinal))
                            return "generation_active";
                    }
                    if (observed.Generation <= 0) return "generation_active";
                    foreach (var item in items) item.SessionGeneration = observed.Generation;
                    row.Generation = observed.Generation;
                    row.ProcessEpoch = GenerationRecoveryEpoch;
                    row.State = "processing";
                    row.ItemsJson = JsonConvert.SerializeObject(items, RecoveryJsonSettings);
                    if (!SaveGenerationRecovery(row)) return "recovery_store_unavailable";
                    var burst = new BuyerMessageBurst(seller, buyer, items, 0);
                    var lease = new BuyerMessageBurstLease(burst, () =>
                    {
                        var current = _sessionAgent.GetSnapshot(seller, buyer, shopKey);
                        return current != null && current.Generation == burst.SessionGeneration;
                    }, _sessionAgent);
                    lease.MarkProcessing("draft_cleanup_recovered");
                    lease.MarkGenerating("draft_cleanup_recovered");
                    // Re-enter the canonical generation/validation/send pipeline, not a raw send.
                    Task.Run(() => DispatchOwnedAsync(burst, lease));
                    Log.Info("草稿清理后已恢复最新完整买家回复批次: buyer=" + buyer + ", generation=" + observed.Generation);
                    return "recovery_dispatched";
                }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("恢复最新买家Generation异常：" + ex.GetType().Name, 20);
                    return "recovery_store_unavailable";
                }
            }
        }

        internal BuyerSessionAgent SessionAgent { get { return _sessionAgent; } }

        public void Enqueue(BuyerMessageBurstItem item)
        {
            lock (GenerationIngressSync) EnqueueCore(item);
        }

        private void EnqueueCore(BuyerMessageBurstItem item)
        {
            if (item == null
                || string.IsNullOrWhiteSpace(item.ShopKey)
                || string.IsNullOrWhiteSpace(item.SellerNick)
                || string.IsNullOrWhiteSpace(item.BuyerNick))
            {
                Log.ErrorWithMaxCount("买家消息缺少ShopKey，已拒绝进入共享generation/回复链路。", 20);
                return;
            }

            var observation = _sessionAgent.ObserveBuyerMessage(
                item.SellerNick,
                item.BuyerNick,
                item.MessageKey,
                item.SortValue,
                item.ReceivedAt,
                item.ShopKey);
            if (observation.Duplicate)
            {
                Log.Info("BuyerSessionAgent已跨入口去重，本条消息不再进入规则/合并/AI链路: seller="
                    + item.SellerNick + ", buyer=" + item.BuyerNick + ", key=" + (item.MessageKey ?? string.Empty));
                return;
            }

            item.SessionGeneration = observation.Generation;
            AttachSemanticContinuation(item);
            CheckpointAccepted(item);
            RememberRecentBuyerText(item);
            _sessionAgent.TryTransition(
                item.SellerNick,
                item.BuyerNick,
                item.SessionGeneration,
                BuyerSessionAgentState.Coalescing,
                "single_owner_lane",
                item.ShopKey);

            var key = Key(item.ShopKey, item.SellerNick, item.BuyerNick);
            while (true)
            {
                var state = _states.GetOrAdd(key, _ => new BurstState());
                var startWorker = false;
                var accepted = false;
                lock (state.Sync)
                {
                    if (!state.Retired)
                    {
                        state.PendingRules.Enqueue(item);
                        state.LatestSessionGeneration = item.SessionGeneration;
                        accepted = true;
                        if (!state.WorkerRunning)
                        {
                            state.WorkerRunning = true;
                            startWorker = true;
                        }
                    }
                }
                if (!accepted) continue;
                if (startWorker) Task.Run(() => RunAsync(key, state));
                return;
            }
        }

        private async Task RunAsync(string key, BurstState state)
        {
            try
            {
                while (true)
                {
                    BuyerMessageBurstItem ruleItem = null;
                    lock (state.Sync)
                    {
                        if (state.PendingRules.Count > 0)
                            ruleItem = state.PendingRules.Dequeue();
                        else if (state.Items.Count < 1)
                        {
                            state.WorkerRunning = false;
                            if (state.InFlightDispatches.Count == 0)
                            {
                                RetireStateLocked(key, state);
                            }
                            return;
                        }
                    }

                    if (ruleItem != null)
                    {
                        await ProcessPreMergeAsync(key, state, ruleItem).ConfigureAwait(false);
                        continue;
                    }

                    CancellationToken delayToken;
                    int capturedVersion;
                    int capturedHardCancelVersion;
                    int delayMilliseconds;
                    lock (state.Sync)
                    {
                        if (state.PendingRules.Count > 0) continue;
                        if (state.Items.Count < 1) continue;
                        delayToken = state.DelayCancellation.Token;
                        capturedVersion = state.Version;
                        capturedHardCancelVersion = state.HardCancelVersion;
                        delayMilliseconds = QuietDelayMilliseconds(state.Items, state.StartedAt);
                    }

                    try
                    {
                        await Task.Delay(delayMilliseconds, delayToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        continue;
                    }

                    BuyerMessageBurst burst;
                    lock (state.Sync)
                    {
                        if (state.PendingRules.Count > 0) continue;
                        if (state.Version != capturedVersion || state.Items.Count < 1) continue;
                        var dispatchedItems = state.Items.ToList();
                        state.Items.Clear();
                        state.StartedAt = DateTime.MinValue;
                        burst = new BuyerMessageBurst(
                            dispatchedItems[0].SellerNick,
                            dispatchedItems[0].BuyerNick,
                            dispatchedItems,
                            capturedVersion);
                    }

                    CompleteMergedAwayGenerations(burst);
                    if (!_sessionAgent.IsCurrent(burst.SellerNick, burst.BuyerNick, burst.SessionGeneration, burst.ShopKey))
                    {
                        Log.Info("统一买家生命周期派发前最终generation已失效，跳过本轮回复: seller="
                            + burst.SellerNick + ", buyer=" + burst.BuyerNick
                            + ", generation=" + burst.SessionGeneration);
                        continue;
                    }

                    var lease = new BuyerMessageBurstLease(
                        burst,
                        () =>
                        {
                            lock (state.Sync)
                            {
                                return !state.Retired
                                    && state.HardCancelVersion == capturedHardCancelVersion;
                            }
                        },
                        _sessionAgent);
                    var dispatchStartedAt = DateTime.Now;
                    var dispatchDetectedAt = burst.Items.Min(x => x.ReceivedAt);
                    Log.Info("买家消息合并队列派发: seller=" + burst.SellerNick
                        + ", buyer=" + burst.BuyerNick
                        + ", generation=" + burst.SessionGeneration
                        + ", queueMs=" + Math.Max(0, (long)(dispatchStartedAt - dispatchDetectedAt).TotalMilliseconds)
                        + ", itemCount=" + burst.Items.Count
                        + ", shopRef=" + MyWebSocketServer.DiagnosticRef("shop", burst.ShopKey));
                    if (!lease.IsCurrent) continue;
                    lease.MarkProcessing("single_owner_dispatch");
                    lease.MarkGenerating("reply_generation_started");
                    if (!CheckpointDispatched(burst))
                    {
                        lease.MarkFailed("generation_checkpoint_unavailable");
                        Log.ErrorWithMaxCount("买家回复完整批次恢复检查点未能持久化，已阻止生成/发送未登记任务: seller="
                            + burst.SellerNick + ", buyer=" + burst.BuyerNick
                            + ", generation=" + burst.SessionGeneration, 20);
                        continue;
                    }
                    StartOwnedDispatch(key, state, burst, lease);
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("统一买家生命周期工作器异常，已释放本买家队列运行权: error=" + Safe(ex.Message, 220), 50);
                lock (state.Sync)
                {
                    foreach (var pending in state.PendingRules.Concat(state.Items).Where(x => x != null).ToList())
                    {
                        if (pending.SessionGeneration > 0)
                            _sessionAgent.TryTransition(
                                pending.SellerNick,
                                pending.BuyerNick,
                                pending.SessionGeneration,
                                BuyerSessionAgentState.Failed,
                                "single_owner_worker_exception",
                                pending.ShopKey);
                    }
                    state.PendingRules.Clear();
                    state.Items.Clear();
                    state.WorkerRunning = false;
                    if (state.InFlightDispatches.Count == 0)
                    {
                        RetireStateLocked(key, state);
                    }
                }
            }
        }

        private void StartOwnedDispatch(
            string key,
            BurstState state,
            BuyerMessageBurst burst,
            BuyerMessageBurstLease lease)
        {
            var task = DispatchOwnedAsync(burst, lease);
            lock (state.Sync)
            {
                if (state.Retired) return;
                state.InFlightDispatches.Add(task);
            }
            task.ContinueWith(
                _ => OnOwnedDispatchCompleted(key, state, task),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private async Task DispatchOwnedAsync(BuyerMessageBurst burst, BuyerMessageBurstLease lease)
        {
            try
            {
                var dispatchTask = DispatchScopedAsync(burst, lease);
                var cancelledTask = Task.Delay(Timeout.Infinite, lease.CancellationToken);
                var winner = await Task.WhenAny(dispatchTask, cancelledTask).ConfigureAwait(false);
                if (!ReferenceEquals(winner, dispatchTask))
                {
                    dispatchTask.ContinueWith(
                        t => Log.ErrorWithMaxCount(
                            "已取消generation的底层回复任务迟到异常已观察并隔离: "
                            + Safe(t.Exception == null ? string.Empty : t.Exception.GetBaseException().Message, 220),
                            20),
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    Log.Info("统一买家生命周期已在generation取消时释放回复占用；底层非协作任务如继续运行也不再拥有发送/终态资格: seller="
                        + burst.SellerNick + ", buyer=" + burst.BuyerNick
                        + ", generation=" + burst.SessionGeneration);
                    return;
                }

                await dispatchTask.ConfigureAwait(false);
                FinalizeReplyOutcome(burst, lease);
            }
            catch (OperationCanceledException)
            {
                if (lease.IsCurrent) lease.MarkFailed("reply_pipeline_cancelled");
            }
            catch (Exception ex)
            {
                if (lease.IsCurrent) lease.MarkFailed("reply_pipeline_exception");
                Log.Exception(ex);
            }
            finally
            {
                _sessionAgent.Prune(TimeSpan.FromMinutes(30));
            }
        }

        private void OnOwnedDispatchCompleted(string key, BurstState state, Task task)
        {
            lock (state.Sync)
            {
                state.InFlightDispatches.Remove(task);
                if (!state.WorkerRunning
                    && state.PendingRules.Count == 0
                    && state.Items.Count == 0
                    && state.InFlightDispatches.Count == 0)
                {
                    RetireStateLocked(key, state);
                }
            }
        }

        private void RetireStateLocked(string key, BurstState state)
        {
            if (state == null || state.Retired) return;
            state.Retired = true;
            DisposeActivity(state);
            BurstState current;
            if (_states.TryGetValue(key, out current) && ReferenceEquals(current, state))
            {
                BurstState ignored;
                _states.TryRemove(key, out ignored);
            }
        }

        private async Task ProcessPreMergeAsync(string key, BurstState state, BuyerMessageBurstItem item)
        {
            if (item == null || item.SessionGeneration <= 0) return;
            if (!_sessionAgent.IsCurrent(item.SellerNick, item.BuyerNick, item.SessionGeneration, item.ShopKey)) return;

            var token = _sessionAgent.GetCancellationToken(
                item.SellerNick, item.BuyerNick, item.SessionGeneration, item.ShopKey);
            bool allowLocalShortReply;
            int pendingRulesCount;
            int mergeItemsCount;
            int inFlightDispatchesCount;
            lock (state.Sync)
            {
                pendingRulesCount = state.PendingRules.Count;
                mergeItemsCount = state.Items.Count;
                inFlightDispatchesCount = state.InFlightDispatches.Count;
                // Only another message still waiting in this burst may suppress phrase direct reply.
                // An older generation already dispatched to AI must not block an independent "谢谢".
                allowLocalShortReply = pendingRulesCount == 0 && mergeItemsCount == 0;
            }

            var preMergeStartedAt = DateTime.Now;
            var preMergeQueueMs = Math.Max(0, (long)(preMergeStartedAt - item.ReceivedAt).TotalMilliseconds);
            Log.Info("买家消息预合并规则开始: seller=" + item.SellerNick
                + ", buyer=" + item.BuyerNick
                + ", generation=" + item.SessionGeneration
                + ", queueMs=" + preMergeQueueMs
                + ", allowLocalShortReply=" + allowLocalShortReply
                + ", pendingRules=" + pendingRulesCount
                + ", mergeItems=" + mergeItemsCount
                + ", inFlightDispatches=" + inFlightDispatchesCount
                + ", shopRef=" + MyWebSocketServer.DiagnosticRef("shop", item.ShopKey));

            CanonicalPreMergeOutcome outcome;
            try
            {
                var previousPreMerge = PreMergeDispatchContext.Value;
                PreMergeDispatchContext.Value = item;
                try
                {
                    outcome = await CanonicalPreMergeDecisionService.HandleAsync(
                        item, allowLocalShortReply, token).ConfigureAwait(false);
                }
                finally { PreMergeDispatchContext.Value = previousPreMerge; }
            }
            catch (OperationCanceledException)
            {
                outcome = CanonicalPreMergeOutcome.Cancelled;
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount(
                    "统一买家生命周期固定规则异常，继续普通合并链路: seller=" + item.SellerNick
                    + ", buyer=" + item.BuyerNick + ", error=" + Safe(ex.Message, 220), 20);
                outcome = CanonicalPreMergeOutcome.Continue;
            }

            Log.Info("买家消息预合并规则完成: seller=" + item.SellerNick
                + ", buyer=" + item.BuyerNick
                + ", generation=" + item.SessionGeneration
                + ", queueMs=" + preMergeQueueMs
                + ", durationMs=" + Math.Max(0, (long)(DateTime.Now - preMergeStartedAt).TotalMilliseconds)
                + ", allowLocalShortReply=" + allowLocalShortReply
                + ", outcome=" + outcome
                + ", shopRef=" + MyWebSocketServer.DiagnosticRef("shop", item.ShopKey));

            if (outcome == CanonicalPreMergeOutcome.Continue)
            {
                if (_sessionAgent.IsCurrent(item.SellerNick, item.BuyerNick, item.SessionGeneration, item.ShopKey))
                    EnqueueForMerge(item);
                return;
            }

            if (outcome == CanonicalPreMergeOutcome.Failed)
            {
                _sessionAgent.TryTransition(
                    item.SellerNick, item.BuyerNick, item.SessionGeneration,
                    BuyerSessionAgentState.Failed, "canonical_pre_merge_failed", item.ShopKey);
                return;
            }
            if (outcome == CanonicalPreMergeOutcome.Consumed)
            {
                _sessionAgent.TryTransition(
                    item.SellerNick, item.BuyerNick, item.SessionGeneration,
                    BuyerSessionAgentState.Completed, "canonical_pre_merge_consumed", item.ShopKey);
                return;
            }
            if (outcome == CanonicalPreMergeOutcome.Suppressed)
            {
                _sessionAgent.TryTransition(
                    item.SellerNick, item.BuyerNick, item.SessionGeneration,
                    BuyerSessionAgentState.Cancelled, "canonical_pre_merge_policy_suppressed", item.ShopKey);
                return;
            }
            if (outcome == CanonicalPreMergeOutcome.Cancelled)
            {
                _sessionAgent.TryTransition(
                    item.SellerNick, item.BuyerNick, item.SessionGeneration,
                    BuyerSessionAgentState.Cancelled, "canonical_pre_merge_cancelled", item.ShopKey);
                return;
            }
            if (outcome == CanonicalPreMergeOutcome.Indeterminate)
            {
                _sessionAgent.TryTransition(
                    item.SellerNick, item.BuyerNick, item.SessionGeneration,
                    BuyerSessionAgentState.Failed, "canonical_pre_merge_send_indeterminate", item.ShopKey);
            }
        }

        private bool HasPendingBuyerMessages(string shopKey, string seller, string buyer)
        {
            BurstState state;
            if (!_states.TryGetValue(Key(shopKey, seller, buyer), out state) || state == null) return false;
            lock (state.Sync)
            {
                return state.PendingRules.Count > 0
                    || state.Items.Count > 0
                    || state.InFlightDispatches.Count > 0;
            }
        }

        private void EnqueueForMerge(BuyerMessageBurstItem item)
        {
            if (!_sessionAgent.IsCurrent(item.SellerNick, item.BuyerNick, item.SessionGeneration, item.ShopKey)) return;
            var key = Key(item.ShopKey, item.SellerNick, item.BuyerNick);
            BurstState state;
            if (!_states.TryGetValue(key, out state) || state == null) return;

            List<long> trimmedGenerations = null;
            lock (state.Sync)
            {
                if (state.Retired) return;
                if (!string.IsNullOrWhiteSpace(item.MessageKey)
                    && state.Items.Any(x => string.Equals(x.MessageKey, item.MessageKey, StringComparison.Ordinal)))
                    return;

                var previousReceivedAt = state.Items.Count == 0
                    ? DateTime.MinValue
                    : state.Items[state.Items.Count - 1].ReceivedAt;
                AdaptiveReplyTimingService.RecordInterval(
                    item.ShopKey, item.SellerNick, item.BuyerNick, previousReceivedAt, item.ReceivedAt);

                if (state.ActivityLease == null)
                    state.ActivityLease = BotActivityCoordinator.Begin("买家消息聚合/回复", item.SellerNick, item.BuyerNick, item.ShopKey);
                if (state.Items.Count == 0) state.StartedAt = DateTime.Now;
                state.Items.Add(item);
                if (state.Items.Count > 12)
                {
                    var removeCount = state.Items.Count - 12;
                    trimmedGenerations = state.Items.Take(removeCount)
                        .Where(x => x != null && x.SessionGeneration > 0)
                        .Select(x => x.SessionGeneration)
                        .Distinct()
                        .ToList();
                    state.Items.RemoveRange(0, removeCount);
                }
                state.Version++;
                state.LatestSessionGeneration = item.SessionGeneration;
                try { state.DelayCancellation.Cancel(); } catch { }
                state.DelayCancellation.Dispose();
                state.DelayCancellation = new CancellationTokenSource();
            }

            foreach (var generation in trimmedGenerations ?? new List<long>())
            {
                _sessionAgent.TryTransition(
                    item.SellerNick, item.BuyerNick, generation,
                    BuyerSessionAgentState.Completed, "coalescing_buffer_trimmed", item.ShopKey);
            }
        }

        public void CancelBuyer(string seller, string buyer, string reason, string shopKey = null)
        {
            shopKey = (shopKey ?? string.Empty).Trim();
            if (shopKey.Length == 0)
            {
                Log.ErrorWithMaxCount("买家任务取消缺少唯一ShopKey，拒绝按卖家/买家昵称跨店取消。", 20);
                return;
            }
            var key = Key(shopKey, seller, buyer);
            BurstState state;
            if (_states.TryGetValue(key, out state) && state != null)
            {
                lock (state.Sync)
                {
                    state.Version++;
                    state.HardCancelVersion++;
                    state.PendingRules.Clear();
                    state.Items.Clear();
                    state.StartedAt = DateTime.MinValue;
                    try { state.DelayCancellation.Cancel(); } catch { }
                    state.DelayCancellation.Dispose();
                    state.DelayCancellation = new CancellationTokenSource();
                    DisposeActivity(state);
                }
            }
            _sessionAgent.CancelAll(seller, buyer, reason, shopKey);
            Log.Info("买家自动回复任务已因显式硬失效全部取消: seller=" + seller
                + ", buyer=" + buyer + ", reason=" + (reason ?? string.Empty));
        }

        private void FinalizeReplyOutcome(BuyerMessageBurst burst, BuyerMessageBurstLease lease)
        {
            if (burst == null || lease == null || !lease.IsCurrent) return;
            BuyerSessionAgentState generationState;
            var hasState = _sessionAgent.TryGetGenerationState(
                burst.SellerNick, burst.BuyerNick, burst.SessionGeneration, out generationState, burst.ShopKey);
            var failed = hasState && generationState == BuyerSessionAgentState.Failed;
            var returnedWithoutReady = hasState && generationState == BuyerSessionAgentState.Generating;
            if (failed)
            {
                Log.Info("回复管线返回时会话已是Failed，保留失败终态且禁止升级Completed: seller="
                    + burst.SellerNick + ", buyer=" + burst.BuyerNick
                    + ", generation=" + burst.SessionGeneration);
            }
            else if (returnedWithoutReady && burst.HasReplyableItem)
            {
                lease.MarkFailed("reply_pipeline_returned_without_ready");
                Log.Info("回复管线在答案就绪前返回，保持失败态而非误记Completed: seller="
                    + burst.SellerNick + ", buyer=" + burst.BuyerNick
                    + ", generation=" + burst.SessionGeneration);
            }
            else
            {
                lease.MarkCompleted(returnedWithoutReady
                    ? "non_replyable_media_skipped"
                    : "reply_pipeline_completed");
            }
        }

        private void CompleteMergedAwayGenerations(BuyerMessageBurst burst)
        {
            if (burst == null || burst.Items == null || burst.Items.Count < 2) return;
            foreach (var generation in burst.Items
                .Where(x => x != null && x.SessionGeneration > 0 && x.SessionGeneration != burst.SessionGeneration)
                .Select(x => x.SessionGeneration)
                .Distinct())
            {
                _sessionAgent.TryTransition(
                    burst.SellerNick, burst.BuyerNick, generation,
                    BuyerSessionAgentState.Completed,
                    "coalesced_into_generation_" + burst.SessionGeneration,
                    burst.ShopKey);
            }
        }

        private async Task DispatchScopedAsync(BuyerMessageBurst burst, BuyerMessageBurstLease lease)
        {
            ShopContext shop = null;
            try
            {
                shop = burst == null ? null : ShopContextLocator.ResolveRuntimeByShopId(burst.ShopKey);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount(
                    "买家回复未能解析唯一ShopKey，已阻断全局AI配置回退: " + Safe(ex.Message, 220), 20);
            }

            if (shop == null
                || !string.Equals((shop.SellerNick ?? string.Empty).Trim(),
                    (burst.SellerNick ?? string.Empty).Trim(), StringComparison.Ordinal))
            {
                if (lease != null) lease.MarkFailed("shop_scope_unresolved");
                return;
            }

            using (ShopSettingsScope.Enter(shop))
            {
                if (!lease.IsCurrent) return;
                var previousRecoveryContext = RecoveryDispatchContext.Value;
                RecoveryDispatchContext.Value = burst;
                try { await _handler(lease).ConfigureAwait(false); }
                finally { RecoveryDispatchContext.Value = previousRecoveryContext; }
            }
        }

        private void AttachSemanticContinuation(BuyerMessageBurstItem item)
        {
            if (item == null) return;
            // Control/handoff messages must never inherit an older unresolved question,
            // even if a future continuation classifier starts recognizing similar wording.
            if (IsNonContextualAnchorMessage(item.DisplayText))
            {
                item.SemanticContinuationContext = null;
                return;
            }
            if (!LooksLikeSemanticContinuation(item.DisplayText)) return;
            var key = Key(item.ShopKey, item.SellerNick, item.BuyerNick);
            RecentBuyerText previous;
            if (!_recentBuyerTexts.TryGetValue(key, out previous) || previous == null) return;
            var currentAt = item.ReceivedAt == default(DateTime) ? DateTime.Now : item.ReceivedAt;
            var anchorText = NormalizeSemanticText(previous.AnchorText);
            if (string.IsNullOrWhiteSpace(anchorText) || previous.AnchorReceivedAt == DateTime.MinValue) return;
            var age = currentAt - previous.AnchorReceivedAt;
            if (age < TimeSpan.Zero || age > TimeSpan.FromSeconds(SemanticContinuationWindowSeconds)) return;
            var currentText = NormalizeSemanticText(item.DisplayText);
            if (string.IsNullOrWhiteSpace(currentText)
                || string.Equals(anchorText, currentText, StringComparison.OrdinalIgnoreCase)) return;

            item.SemanticContinuationContext = anchorText;
            var supersededGeneration = previous.LatestGeneration > 0
                ? previous.LatestGeneration
                : previous.AnchorGeneration;
            if (supersededGeneration > 0 && supersededGeneration != item.SessionGeneration)
            {
                _sessionAgent.Cancel(
                    item.SellerNick, item.BuyerNick, supersededGeneration,
                    "semantic_continuation_superseded", item.ShopKey);
            }
            if (previous.LatestReceivedAt != DateTime.MinValue)
            {
                ResponseProgressTracker.MarkContextualContinuationMerged(
                    item.SellerNick, item.BuyerNick, previous.LatestReceivedAt, currentText, item.ShopKey);
            }
            Log.Info("买家省略/催问续句已关联未解决主问题: seller=" + item.SellerNick
                + ", buyer=" + item.BuyerNick
                + ", previousGeneration=" + supersededGeneration
                + ", generation=" + item.SessionGeneration
                + ", anchorAgeMs=" + Math.Max(0, (long)age.TotalMilliseconds));
        }

        private void RememberRecentBuyerText(BuyerMessageBurstItem item)
        {
            if (item == null) return;
            var text = NormalizeSemanticText(item.DisplayText);
            if (string.IsNullOrWhiteSpace(text)) return;
            var key = Key(item.ShopKey, item.SellerNick, item.BuyerNick);
            // Control/handoff messages and overlong messages cannot be safe anchors.
            // Clear the prior anchor instead of leaving it available to contaminate
            // a later short question after a new, unindexable buyer turn.
            var nonContextualAnchor = IsNonContextualAnchorMessage(text);
            if (nonContextualAnchor || text.Length > 240)
            {
                RecentBuyerText removed;
                _recentBuyerTexts.TryRemove(key, out removed);
                Log.Info("买家控制/超长消息不作为语义续问锚点: seller=" + item.SellerNick
                    + ", buyer=" + item.BuyerNick
                    + ", control=" + nonContextualAnchor
                    + ", length=" + text.Length);
                return;
            }
            var receivedAt = item.ReceivedAt == default(DateTime) ? DateTime.Now : item.ReceivedAt;
            SweepRecentBuyerTextsIfDue();
            var dependent = LooksLikeSemanticContinuation(text);
            if (dependent)
            {
                RecentBuyerText existing;
                while (_recentBuyerTexts.TryGetValue(key, out existing) && existing != null)
                {
                    if (string.IsNullOrWhiteSpace(existing.AnchorText)
                        || existing.AnchorReceivedAt == DateTime.MinValue
                        || receivedAt - existing.AnchorReceivedAt > TimeSpan.FromSeconds(SemanticContinuationWindowSeconds)) break;
                    var updated = new RecentBuyerText
                    {
                        AnchorText = existing.AnchorText,
                        AnchorReceivedAt = existing.AnchorReceivedAt,
                        AnchorGeneration = existing.AnchorGeneration,
                        LatestText = text,
                        LatestReceivedAt = receivedAt,
                        LatestGeneration = item.SessionGeneration,
                        LastTouchedUtc = DateTime.UtcNow
                    };
                    if (_recentBuyerTexts.TryUpdate(key, updated, existing)) return;
                }
                if (IsPunctuationOnlySemanticNudge(text)) return;
            }
            _recentBuyerTexts[key] = new RecentBuyerText
            {
                AnchorText = text,
                AnchorReceivedAt = receivedAt,
                AnchorGeneration = item.SessionGeneration,
                LatestText = text,
                LatestReceivedAt = receivedAt,
                LatestGeneration = item.SessionGeneration,
                LastTouchedUtc = DateTime.UtcNow
            };
        }

        private void SweepRecentBuyerTextsIfDue()
        {
            var now = DateTime.UtcNow;
            var previous = Interlocked.Read(ref _lastRecentBuyerTextSweepTicks);
            if (previous != 0 && now.Ticks - previous < RecentBuyerTextSweepInterval.Ticks)
                return;
            if (Interlocked.CompareExchange(ref _lastRecentBuyerTextSweepTicks, now.Ticks, previous)
                != previous) return;

            foreach (var pair in _recentBuyerTexts.ToArray())
            {
                var value = pair.Value;
                if (value == null) continue;
                var idle = now - value.LastTouchedUtc;
                // Never drop a live 180-second continuation anchor merely
                // because many unrelated buyers have contacted the shop.
                if (idle < RecentBuyerTextMaxIdle
                    && (_recentBuyerTexts.Count <= SoftRecentBuyerTextLimit
                        || idle < TimeSpan.FromSeconds(SemanticContinuationWindowSeconds + 60)))
                    continue;
                // Remove only the value we examined. A parallel receive may
                // have replaced it with a newer anchor while we were sweeping.
                ((ICollection<KeyValuePair<string, RecentBuyerText>>)_recentBuyerTexts)
                    .Remove(pair);
            }
        }

        private static bool IsNonContextualAnchorMessage(string value)
        {
            var compact = Regex.Replace(
                NormalizeSemanticText(value).ToLowerInvariant(),
                @"[\s，。！？!?、；;：:…~～.\-—_]+",
                string.Empty);
            if (Regex.IsMatch(compact,
                @"^(?:人工|客服|转人工|找人工|找客服|找人工客服|我想找人工|我想找客服|我需要人工客服|我要人工客服|我想要人工客服|真人客服|人工介入|人工客服介入|人工客服处理|人工客服|联系客服|联系人工|联系人工客服|联系一下客服|我要人工|我要转人工|帮我转人工|请帮我转人工|请转人工|请转接人工|麻烦转人工|转接人工|转接客服|人工服务|投诉|我要投诉|差评|举报|在吗|你好|您好|哈喽|有人吗|客服在吗|亲在吗|人工在吗|好|好的|嗯|哦|谢谢|知道了|明白了|收到|ok)$",
                RegexOptions.IgnoreCase))
                return true;

            // Recognize natural command variants even when the buyer adds a reason
            // or complaint. Avoid classifying explicit how-to questions as a handoff.
            var command = Regex.Match(compact,
                @"(?:请帮我|麻烦帮我|帮我|帮忙|请|麻烦|我要|我想|我需要|给我|能不能帮我|可以帮我)(?:.{0,12}?)(?:转接|转|联系|找|接通|安排|叫|让)(?:一下)?(?:人工客服|人工|客服)");
            if (!command.Success) return false;
            var commandText = command.Value;
            var afterCommand = compact.Substring(command.Index + command.Length);
            if (Regex.IsMatch(commandText,
                @"(知道|了解|咨询|怎么|如何|流程|教程|方法|入口|设置|条件|要求|步骤|是什么意思)"))
                return false;
            if (Regex.IsMatch(afterCommand,
                @"^(?:的)?(?:流程|教程|方法|步骤|入口|设置|条件|要求|是什么意思|怎么操作|怎么转)"))
                return false;
            return true;
        }

        private static bool LooksLikeSemanticContinuation(string value)
        {
            var text = NormalizeSemanticText(value);
            if (string.IsNullOrWhiteSpace(text) || text.Length > 32) return false;
            if (IsPunctuationOnlySemanticNudge(text)) return true;
            var compact = Regex.Replace(text.ToLowerInvariant(), @"[\s，。！？!?、；;：:…~～]", string.Empty);
            if (string.IsNullOrWhiteSpace(compact)) return true;
            var prefixes = new[] { "这个", "这款", "这种", "这个版本", "这个型号", "那个", "那款", "那种", "它", "这", "那" };
            if (prefixes.Any(x => compact.StartsWith(x, StringComparison.Ordinal)))
            {
                if (compact == "这个" || compact == "这个呢" || compact == "那个" || compact == "那个呢" || compact == "它呢") return true;
                if (Regex.IsMatch(compact, @"支持|能用|可以|可用|适用|兼容|行吗|能不能|可不可以|怎么样|咋样|有吗|吗$|呢$")) return true;
            }
            return Regex.IsMatch(compact,
                @"^(?:可以|可以吗|可以不|行|行吗|行不行|能|能吗|能用|能用吗|能不能|支持|支持吗|可用|可用吗|适用|适用吗|兼容|兼容吗|有|有吗|是吗|对吗|确定吗|真的吗|真的|好了吗|好了没|怎么样|咋样|多久|什么时候|多少钱|在哪|哪里|怎么弄|怎么用|呢)$");
        }

        private static bool IsPunctuationOnlySemanticNudge(string value)
        {
            var compact = Regex.Replace(NormalizeSemanticText(value), @"[\s，。！？!?、；;：:…~～.\-—_]+", string.Empty);
            return compact.Length == 0;
        }

        private static string NormalizeSemanticText(string value)
        {
            value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return Regex.Replace(value, @"\s+", " ");
        }

        internal static int QuietDelayMilliseconds(IEnumerable<BuyerMessageBurstItem> items, DateTime startedAt)
        {
            return QuietDelayMilliseconds(items, startedAt, DateTime.Now);
        }

        // The recovery bridge replays historical source timestamps. Supplying the simulated
        // arrival time keeps the 4-second burst cap deterministic instead of comparing an old
        // message against the current wall clock.
        internal static int QuietDelayMilliseconds(
            IEnumerable<BuyerMessageBurstItem> items,
            DateTime startedAt,
            DateTime now)
        {
            var list = (items ?? new BuyerMessageBurstItem[0]).Where(x => x != null).ToList();
            if (list.Count == 0) return 350;
            if (startedAt != DateTime.MinValue && now - startedAt >= TimeSpan.FromSeconds(4)) return 80;
            var latestItem = list.Last();
            var latest = (latestItem.DisplayText ?? string.Empty).Trim();
            var compact = Regex.Replace(latest, @"\s+", string.Empty);
            int baseline;
            AdaptiveDelayKind kind;
            if (list.Count >= 6) { baseline = 420; kind = AdaptiveDelayKind.DenseBurst; }
            else if (IncomingMessageSafety.IsMediaPlaceholder(latest)) { baseline = 700; kind = AdaptiveDelayKind.Media; }
            else if (IsGreetingOnly(compact)) { baseline = 950; kind = AdaptiveDelayKind.Greeting; }
            else if (IsOpenShortFragment(compact)) { baseline = 1200; kind = AdaptiveDelayKind.Fragment; }
            else if (!EndsLikeCompleteSentence(compact) && compact.Length <= 24) { baseline = 800; kind = AdaptiveDelayKind.Fragment; }
            else { baseline = 350; kind = AdaptiveDelayKind.Complete; }
            return AdaptiveReplyTimingService.AdjustDelay(
                latestItem.ShopKey, latestItem.SellerNick, latestItem.BuyerNick, baseline, kind);
        }

        private static bool IsGreetingOnly(string text)
        {
            return text == "在吗" || text == "你好" || text == "您好"
                || text == "有人吗" || text == "客服在吗" || text == "亲在吗";
        }

        private static bool IsOpenShortFragment(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 10) return false;
            if (EndsLikeCompleteSentence(text)) return false;
            return text != "好的" && text != "好" && text != "嗯"
                && text != "谢谢" && text != "知道了" && text != "明白了";
        }

        private static bool EndsLikeCompleteSentence(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            return "。！？!?；;".IndexOf(text[text.Length - 1]) >= 0;
        }

        private static void DisposeActivity(BurstState state)
        {
            if (state == null || state.ActivityLease == null) return;
            try { state.ActivityLease.Dispose(); } catch { }
            state.ActivityLease = null;
        }

        private static string Key(string shopKey, string seller, string buyer)
        {
            shopKey = (shopKey ?? string.Empty).Trim();
            if (shopKey.Length == 0) return string.Empty;
            return shopKey + "#" + (seller ?? string.Empty).Trim().ToLowerInvariant()
                + "#" + (buyer ?? string.Empty).Trim().ToLowerInvariant();
        }

        private static string Safe(string value, int max)
        {
            value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            while (value.Contains("  ")) value = value.Replace("  ", " ");
            return value.Length <= max ? value : value.Substring(0, max) + "...";
        }
    }
}
