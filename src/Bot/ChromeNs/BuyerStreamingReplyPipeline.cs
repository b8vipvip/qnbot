using Bot.Automation.ChatDeskNs;
using Bot.Knowledge;
using Bot.ShopScope;
using BotLib;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Bot.ChromeNs
{
    internal static class BuyerStreamingReplyPipeline
    {
        // AI generation has its own 120s budget. The send stage starts only after answer
        // materialization and uses QN.ReliableSendBudgetSeconds independently; expiring the AI
        // budget must never consume the time reserved for validation and physical delivery.
        internal const int TotalAiBudgetSeconds = 120;
        internal const int PreSendValidationBudgetSeconds = 30;
        private static readonly ConcurrentDictionary<int, bool> PatchedCoordinators =
            new ConcurrentDictionary<int, bool>();
        private static Timer _patchTimer;
        private static int _initialized;
        // A synchronous fallback can outlive cancellation even after the buyer
        // generation is finalized. Track such work rather than blocking reply
        // dispatch or pretending it was physically terminated.
        private static int _unfinishedAnswerTasksAfterCancel;
        private static long _answerTasksOutlivedCancellation;
        internal static int UnfinishedAnswerTasksAfterCancel
        {
            get { return Volatile.Read(ref _unfinishedAnswerTasksAfterCancel); }
        }
        internal static long AnswerTasksOutlivedCancellation
        {
            get { return Interlocked.Read(ref _answerTasksOutlivedCancellation); }
        }

        public static void Initialize()
        {
            if (Interlocked.Exchange(ref _initialized, 1) != 0) return;
            PatchExisting();
            _patchTimer = new Timer(_ => PatchExisting(), null, 100, 300);
            Log.Info("买家文本回复流式管线已启动：回复模式支持AI优先/本地优先；本地优先只在高置信知识命中时免AI直答，新消息可并发处理；普通后续消息和人工回复不取消已派发AI，只有显式硬失效才取消。" );
        }

        private static void PatchExisting()
        {
            try
            {
                QN[] qns;
                try
                {
                    qns = QN.QNSet == null ? new QN[0] : QN.QNSet.ToArray();
                }
                catch
                {
                    return;
                }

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
                    if (PatchedCoordinators.ContainsKey(key)) continue;

                    var original = handlerField.GetValue(coordinator) as Func<BuyerMessageBurstLease, Task>;
                    if (original == null) continue;
                    Func<BuyerMessageBurstLease, Task> wrapped = lease => HandleAsync(qn, original, lease);
                    handlerField.SetValue(coordinator, wrapped);
                    PatchedCoordinators[key] = true;
                    Log.Info("已为客服实例启用并发Smart Reply流式管线: seller="
                        + (qn.Seller == null ? string.Empty : qn.Seller.Nick));
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("安装Smart Reply流式管线失败，将继续使用原回复流程：" + ex.Message, 10);
            }
        }

        private static async Task HandleAsync(
            QN qn,
            Func<BuyerMessageBurstLease, Task> original,
            BuyerMessageBurstLease lease)
        {
            var burst = lease == null ? null : lease.Burst;
            if (qn == null
                || burst == null
                || burst.Items.Count < 1
                || burst.InputOverflow
                || !burst.HasReplyableItem
                || burst.LatestVisionItem != null)
            {
                await original(lease);
                return;
            }

            await ProcessTextBurstStreamingAsync(qn, lease);
        }

        private static async Task ProcessTextBurstStreamingAsync(QN qn, BuyerMessageBurstLease lease)
        {
            var burst = lease.Burst;
            var workflowDecision = ReceptionWorkflowRuntimeService.EvaluateText(burst);
            if (workflowDecision != null && workflowDecision.SuppressReply)
            {
                var workflowDetectedAt = burst.Items.Min(x => x.ReceivedAt);
                var workflowCtl = ResponseProgressTracker.BeginAnswer(
                    burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion,
                    workflowDetectedAt, burst.ShopKey);
                lease.MarkCompleted("reception_workflow_" + (workflowDecision.Action ?? "wait").ToLowerInvariant());
                if (workflowCtl != null) workflowCtl.SetSkipped(workflowDecision.Reason);
                ResponseProgressTracker.Complete(burst.SellerNick, burst.BuyerNick, burst.ShopKey);
                Log.Info("Reception Agent状态机抑制普通AI回复: seller=" + burst.SellerNick
                    + ", buyer=" + burst.BuyerNick + ", flow=" + workflowDecision.FlowId
                    + ", action=" + workflowDecision.Action);
                return;
            }

            // Preserve approved V2 context matches when V2 cannot safely direct-reply.
            KnowledgeV2RuntimeResult knowledgeV2Result = null;
            if (workflowDecision == null)
            {
                knowledgeV2Result = await KnowledgeEngineV2RuntimeBridge.TryHandleWithContextAsync(qn, lease);
                if (knowledgeV2Result != null && knowledgeV2Result.Handled) return;
            }
            var sourceClient = qn.CDP;
            var sourceSessionId = sourceClient == null ? string.Empty : sourceClient.SessionId;
            var detectedAt = burst.Items.Min(x => x.ReceivedAt);
            var autoSend = Params.Robot.GetIsAutoReply();
            var conversationCtl = ResponseProgressTracker.BeginAnswer(
                burst.SellerNick,
                burst.BuyerNick,
                burst.CombinedQuestion,
                detectedAt,
                burst.ShopKey);
            if (!lease.MarkGenerating("streaming_answer_started"))
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                ResponseProgressTracker.Cancel(burst.SellerNick, burst.BuyerNick,
                    "generation已失效，未进入答案生成", burst.ShopKey);
                return;
            }
            var aiStartedAt = DateTime.Now;
            // BuyerSessionAgent owns generation lifetime. Link the AI budget directly to that
            // canonical token instead of polling lease.IsCurrent in a second lifecycle loop.
            var generationCts = CancellationTokenSource.CreateLinkedTokenSource(lease.CancellationToken);
            generationCts.CancelAfter(TimeSpan.FromSeconds(TotalAiBudgetSeconds));

            string answer = string.Empty;
            var offlineFallbackUsed = false;
            var aiUnavailableFallbackUsed = false;
            var requiresFinalFactValidation = false;
            try
            {
                if (workflowDecision != null && workflowDecision.RequiresSend)
                {
                    answer = workflowDecision.ReplyText;
                    if (conversationCtl != null) conversationCtl.SetProcessing("Reception Agent已匹配已发布流程");
                }
                else
                {
                    var answerTask = StreamingBuyerAnswerService.GetAnswerAsync(
                        burst.SellerNick,
                        burst.BuyerNick,
                        string.IsNullOrWhiteSpace(burst.ModelQuestion) ? burst.CombinedQuestion : burst.ModelQuestion,
                        generationCts.Token,
                        partial =>
                        {
                            if (conversationCtl == null || !lease.IsCurrent) return;
                            var preview = CompactPreview(partial, 110);
                            if (!string.IsNullOrWhiteSpace(preview))
                            {
                                conversationCtl.SetProcessing("正在流式生成答案：" + preview);
                            }
                        },
                        burst.ShopKey,
                        knowledgeV2Result == null ? null : knowledgeV2Result.ContextPromptAddon,
                        knowledgeV2Result == null ? null : knowledgeV2Result.OfflineFallbackDecision,
                        () => offlineFallbackUsed = true,
                        () => aiUnavailableFallbackUsed = true,
                        () => requiresFinalFactValidation = true, burst.CombinedQuestion);
                    // Legacy synchronous fallbacks may run inside Task.Run and cannot always be force-stopped
                    // after they begin. Race the whole answer task only against the canonical generation
                    // budget. Provider/control-plane timeouts remain upstream concerns and must not be
                    // pre-empted by a second shorter Windows timer.
                    answer = await AwaitWithCancellationAsync(answerTask, generationCts.Token, lateAnswer =>
                    {
                        var late = ReplyTranscriptSanitizer.Sanitize(lateAnswer);
                        if (string.IsNullOrWhiteSpace(late)
                            || late.StartsWith("错误：", StringComparison.Ordinal)
                            || late.StartsWith(ReceptionFlowPolicy.SilentMarker, StringComparison.Ordinal))
                            return;
                        MessageProcessingTraceService.RecordLateAnswerDiscarded(
                            burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, late,
                            "当前generation已取消/失效后上游AI才返回；迟到结果禁止发送",
                            burst.ShopKey,
                            ResponseProgressTracker.GetTraceTurnKey(
                                burst.SellerNick, burst.BuyerNick, detectedAt, burst.ShopKey));
                    });
                }
            }
            catch (OperationCanceledException)
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                // Only the local 120-second budget may fall back. Explicit generation
                // cancellation or a newer buyer turn must never produce a late message.
                if (lease.IsCurrent && !lease.CancellationToken.IsCancellationRequested
                    && generationCts.IsCancellationRequested)
                {
                    var timeoutQuestion = burst.CombinedQuestion;
                    answer = StreamingBuyerAnswerService.TryResolveAiUnavailableFallback(
                        burst.SellerNick, burst.BuyerNick, timeoutQuestion, burst.ShopKey,
                        knowledgeV2Result == null ? null : knowledgeV2Result.OfflineFallbackDecision,
                        "ai_total_budget_exhausted",
                        () => offlineFallbackUsed = true,
                        () => aiUnavailableFallbackUsed = true);
                    if (string.IsNullOrWhiteSpace(answer))
                    {
                        var timeout = "错误：AI接口在" + TotalAiBudgetSeconds + "秒总超时预算内未返回有效答案。";
                        if (conversationCtl != null)
                        {
                            conversationCtl.SetProcessing("AI总超时预算已耗尽");
                            conversationCtl.SetStatus(timeout, false);
                        }
                        lease.MarkFailed("streaming_ai_budget_exhausted");
                        ResponseProgressTracker.Fail(burst.SellerNick, burst.BuyerNick, timeout, burst.ShopKey);
                        Log.Info("文本AI流总预算超时且无合格兜底: buyer=" + burst.BuyerNick
                            + ", budgetSeconds=" + TotalAiBudgetSeconds);
                        return;
                    }
                    if (conversationCtl != null) conversationCtl.SetProcessing("AI总超时，已切换到当前店铺安全兜底回复");
                    Log.Info("文本AI流总预算超时，已选择经过条件校验的兜底回复: buyer=" + burst.BuyerNick
                        + ", source=" + (offlineFallbackUsed ? "KnowledgeV2" : "configured_ai_unavailable"));
                }
                else
                {
                    const string cancelled = "当前回复任务已被显式失效，答案不会发送";
                    if (conversationCtl != null)
                    {
                        conversationCtl.SetProcessing(cancelled);
                        conversationCtl.SetStatus(cancelled, false);
                    }
                    ResponseProgressTracker.Cancel(burst.SellerNick, burst.BuyerNick, cancelled, burst.ShopKey);
                    Log.Info("文本AI流已取消: buyer=" + burst.BuyerNick + ", hardInvalidated=True");
                    return;
                }
            }
            catch (Exception ex)
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                offlineFallbackUsed = false;
                aiUnavailableFallbackUsed = false;
                answer = "错误：流式AI调用失败：" + ex.Message;
                Log.Info("文本接待管线异常（非已确认的AI上游故障），不触发店铺兜底: buyer="
                    + burst.BuyerNick + ", errorType=" + ex.GetType().Name);
            }
            finally
            {
                generationCts.Dispose();
            }

            var traceAnswer = ReplyTranscriptSanitizer.Sanitize(answer);
            var traceableAnswer = !string.IsNullOrWhiteSpace(traceAnswer)
                && !traceAnswer.StartsWith("错误：", StringComparison.Ordinal)
                && !traceAnswer.StartsWith(ReceptionFlowPolicy.SilentMarker, StringComparison.Ordinal);
            if (traceableAnswer)
            {
                var traceSource = workflowDecision != null && workflowDecision.RequiresSend
                    ? "Reception Agent"
                    : offlineFallbackUsed ? "Knowledge V2故障兜底"
                    : aiUnavailableFallbackUsed ? "AI不可用店铺配置兜底"
                    : "AI自动答复";
                MessageProcessingTraceService.RecordAnswerGenerated(
                    burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, traceAnswer,
                    traceSource, Math.Max(0, (long)(DateTime.Now - aiStartedAt).TotalMilliseconds),
                    burst.ShopKey,
                    ResponseProgressTracker.GetTraceTurnKey(
                        burst.SellerNick, burst.BuyerNick, detectedAt, burst.ShopKey));
            }

            if (!lease.IsCurrent)
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                const string stale = "当前回复任务已被显式失效，AI结果已丢弃";
                if (traceableAnswer)
                    MessageProcessingTraceService.RecordAnswerSuppressed(
                        burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, traceAnswer,
                        stale, burst.ShopKey);
                if (conversationCtl != null)
                {
                    conversationCtl.SetProcessing(stale);
                    conversationCtl.SetStatus(stale, false);
                }
                ResponseProgressTracker.Cancel(burst.SellerNick, burst.BuyerNick, stale, burst.ShopKey);
                return;
            }

            // A deliberate workflow wait is a successful no-send decision, not an AI failure.
            // Never expose the internal marker to buyers or to the knowledge-learning lane.
            if (!string.IsNullOrWhiteSpace(answer)
                && answer.StartsWith(ReceptionFlowPolicy.SilentMarker, StringComparison.Ordinal))
            {
                var why = answer.Substring(ReceptionFlowPolicy.SilentMarker.Length);
                lease.MarkCompleted("reception_wait_for_evidence");
                if (conversationCtl != null) conversationCtl.SetSkipped(why);
                ResponseProgressTracker.Complete(burst.SellerNick, burst.BuyerNick, burst.ShopKey);
                Log.Info("接待流程决定暂不回复: seller=" + burst.SellerNick
                    + ", buyer=" + burst.BuyerNick + ", reason=" + why);
                return;
            }

            var sanitizedAnswer = ReplyTranscriptSanitizer.Sanitize(answer);
            if (!string.Equals(sanitizedAnswer, answer, StringComparison.Ordinal))
            {
                Log.Info("已移除AI回复中的内部时间线前缀: buyer=" + burst.BuyerNick
                    + ", before=" + CompactPreview(answer, 120)
                    + ", after=" + CompactPreview(sanitizedAnswer, 120));
                answer = sanitizedAnswer;
            }

            if (string.IsNullOrWhiteSpace(answer)
                || answer.StartsWith("错误：", StringComparison.Ordinal))
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                var failure = string.IsNullOrWhiteSpace(answer)
                    ? "错误：AI未返回有效答案。"
                    : answer;
                if (conversationCtl != null)
                {
                    conversationCtl.SetProcessing("AI未生成可用答案");
                    conversationCtl.SetStatus(failure, false);
                }
                lease.MarkFailed("streaming_answer_invalid");
                ResponseProgressTracker.Fail(
                    burst.SellerNick,
                    burst.BuyerNick,
                    failure,
                    burst.ShopKey);
                Log.Info("流式文本AI失败，保持失败态且不进入答案就绪/完成: buyer="
                    + burst.BuyerNick + ", reason=" + CompactPreview(failure, 180));
                return;
            }

            try
            {
                var deduplication = workflowDecision != null && workflowDecision.RequiresSend
                    ? ReplyDeduplicationService.EnsureWorkflowReplyDistinct(
                        burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion,
                        answer, burst.ShopKey, lease.CancellationToken)
                    : aiUnavailableFallbackUsed
                        ? ReplyDeduplicationService.ValidateConfiguredOutageFallback(
                            burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, answer,
                            burst.ShopKey, lease.CancellationToken,
                            knowledgeV2Result == null ? string.Empty : knowledgeV2Result.ContextPromptAddon)
                    : ReplyDeduplicationService.EnsureDistinct(
                        burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion,
                        answer, lease.CancellationToken, false,
                        knowledgeV2Result == null ? string.Empty : knowledgeV2Result.ContextPromptAddon,
                        knowledgeV2Result == null ? null : knowledgeV2Result.ContextDecision);
                answer = deduplication.Answer;
                if (deduplication.Regenerated)
                {
                    offlineFallbackUsed = false;
                    // A safe, topic-specific replacement is still an outage fallback;
                    // keep the cooldown marker until the final send result is known.
                    if (workflowDecision == null) requiresFinalFactValidation = true;
                }
            }
            catch (OperationCanceledException)
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                const string cancelledDuringValidation = "generation在发送前答案校验/去重期间已失效";
                MessageProcessingTraceService.RecordAnswerSuppressed(
                    burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, answer,
                    cancelledDuringValidation, burst.ShopKey);
                if (conversationCtl != null) conversationCtl.SetStatus(cancelledDuringValidation, false);
                ResponseProgressTracker.Cancel(
                    burst.SellerNick, burst.BuyerNick, cancelledDuringValidation, burst.ShopKey);
                return;
            }
            catch (Exception ex)
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                var validationFailure = "发送前答案校验/去重异常，已阻止自动发送：" + CompactPreview(ex.Message, 180);
                if (traceableAnswer)
                    MessageProcessingTraceService.RecordAnswerSuppressed(
                        burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, traceAnswer,
                        validationFailure, burst.ShopKey);
                lease.MarkFailed("streaming_pre_send_validation_exception");
                if (conversationCtl != null) conversationCtl.SetStatus(validationFailure, false);
                ResponseProgressTracker.Fail(
                    burst.SellerNick, burst.BuyerNick, validationFailure, burst.ShopKey);
                Log.ErrorWithMaxCount("发送前答案校验/去重异常: buyer=" + burst.BuyerNick
                    + ", error=" + CompactPreview(ex.Message, 180), 10);
                return;
            }

            if (string.IsNullOrWhiteSpace(answer)
                || answer.StartsWith("错误：", StringComparison.Ordinal))
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                const string invalidAfterValidation = "发送前答案校验未通过，已阻止自动发送";
                if (traceableAnswer)
                    MessageProcessingTraceService.RecordAnswerSuppressed(
                        burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, traceAnswer,
                        invalidAfterValidation, burst.ShopKey);
                lease.MarkFailed("streaming_pre_send_validation_failed");
                if (conversationCtl != null) conversationCtl.SetStatus(invalidAfterValidation, false);
                ResponseProgressTracker.Fail(burst.SellerNick, burst.BuyerNick, invalidAfterValidation, burst.ShopKey);
                return;
            }

            if (!await lease.ConfirmStableAsync(180))
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                const string unstable = "发送前任务发生显式失效，答案已取消";
                MessageProcessingTraceService.RecordAnswerSuppressed(
                    burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, answer,
                    unstable, burst.ShopKey);
                if (conversationCtl != null) conversationCtl.SetStatus(unstable, false);
                ResponseProgressTracker.Cancel(burst.SellerNick, burst.BuyerNick, unstable, burst.ShopKey);
                return;
            }

            string relevanceReason;
            if (!ParallelReplyRelevanceGate.ShouldSend(
                burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, detectedAt, out relevanceReason,
                false, burst.ShopKey))
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                var suppressed = "并发旧答案已抑制：" + relevanceReason;
                MessageProcessingTraceService.RecordAnswerSuppressed(
                    burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, answer,
                    suppressed, burst.ShopKey);
                lease.MarkCompleted("streaming_relevance_suppressed");
                if (conversationCtl != null) conversationCtl.SetStatus(suppressed, false);
                ResponseProgressTracker.Cancel(burst.SellerNick, burst.BuyerNick, suppressed, burst.ShopKey);
                Log.Info("并发旧答案已抑制: buyer=" + burst.BuyerNick + ", reason=" + relevanceReason);
                return;
            }

            string businessBlock;
            var businessBlocked = workflowDecision != null
                ? ShopReceptionPolicy.BlockOutgoing(
                    burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, answer, out businessBlock, burst.ShopKey)
                : ShopReceptionPolicy.BlockOutgoing(
                    burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, answer, out businessBlock);
            if (businessBlocked)
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                lease.MarkCompleted("reception_business_guard_suppressed");
                MessageProcessingTraceService.RecordAnswerSuppressed(
                    burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, answer,
                    businessBlock, burst.ShopKey);
                if (conversationCtl != null) conversationCtl.SetSkipped(businessBlock);
                ResponseProgressTracker.Complete(burst.SellerNick, burst.BuyerNick, burst.ShopKey);
                return;
            }

            if (!lease.MarkReady("streaming_answer_materialized"))
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                const string invalidAtReady = "generation在答案发布前已终止，迟到答案已丢弃";
                MessageProcessingTraceService.RecordAnswerSuppressed(
                    burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, answer,
                    invalidAtReady, burst.ShopKey);
                if (conversationCtl != null) conversationCtl.SetStatus(invalidAtReady, false);
                ResponseProgressTracker.Cancel(burst.SellerNick, burst.BuyerNick, invalidAtReady, burst.ShopKey);
                return;
            }

            var answerReadyAt = DateTime.Now;
            var answerSource = workflowDecision != null && workflowDecision.RequiresSend
                ? "Reception Agent"
                : offlineFallbackUsed ? "Knowledge V2 AI故障兜底"
                : aiUnavailableFallbackUsed ? "AI不可用-店铺配置兜底"
                : KnowledgeLearningService.ResolveAnswerSource(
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
            Log.Info("流式文本答案已生成: buyer=" + burst.BuyerNick
                + ", aiMs=" + Math.Max(0, (long)(answerReadyAt - aiStartedAt).TotalMilliseconds)
                + ", totalToAnswerMs=" + Math.Max(0, (long)(answerReadyAt - detectedAt).TotalMilliseconds));

            if (!autoSend)
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                lease.MarkCompleted("streaming_answer_generated_only");
                if (conversationCtl != null) conversationCtl.SetStatus("仅生成答案", true);
                ResponseProgressTracker.Complete(burst.SellerNick, burst.BuyerNick, burst.ShopKey);
                return;
            }

            if (IsLocalKnowledgeDirectAnswerSource(answerSource))
            {
                var replyRules = BotFeatureStore.GetAutoReplyRules();
                var directDelaySeconds = Math.Max(0, Math.Min(300,
                    replyRules == null ? 3 : replyRules.KnowledgeDirectReplyDelaySeconds));
                if (directDelaySeconds > 0)
                {
                    var sourceServer = MyWebSocketServer.WSocketSvrInst;
                    if (sourceClient == null || sourceClient.IsInvalidated || sourceClient.IsShopIdentityRetired
                        || !string.Equals(sourceClient.ShopKey, burst.ShopKey, StringComparison.Ordinal)
                        || sourceSessionId.Length == 0 || sourceServer == null
                        || !sourceServer.IsAuthoritativeShopSession(burst.ShopKey, sourceSessionId))
                    {
                        const string invalidSourceSession = "未发送：本地知识直答来源CDP不是当前店铺权威会话";
                        if (conversationCtl != null) conversationCtl.SetSendResult(false, invalidSourceSession);
                        ResponseProgressTracker.Cancel(burst.SellerNick, burst.BuyerNick, invalidSourceSession, burst.ShopKey);
                        return;
                    }
                    if (conversationCtl != null)
                        conversationCtl.SetProcessing("本地知识直答已生成，等待" + directDelaySeconds + "秒发送");
                    Log.Info("Smart Reply本地知识直答等待配置延迟: seller=" + burst.SellerNick
                        + ", buyer=" + burst.BuyerNick + ", source=" + answerSource
                        + ", delaySeconds=" + directDelaySeconds);
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(directDelaySeconds), lease.CancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        const string cancelledDuringDelay = "未发送：知识直答延迟期间本轮已失效";
                        if (conversationCtl != null) conversationCtl.SetSendResult(false, cancelledDuringDelay);
                        ResponseProgressTracker.Cancel(burst.SellerNick, burst.BuyerNick, cancelledDuringDelay, burst.ShopKey);
                        return;
                    }
                    if (!Params.Robot.CanUseRobotReal || !Params.Robot.GetIsAutoReply())
                    {
                        if (conversationCtl != null) conversationCtl.SetSendResult(false, "未发送：延迟期间Bot或自动回复开关已关闭");
                        lease.MarkCompleted("streaming_knowledge_direct_disabled_during_delay");
                        ResponseProgressTracker.Complete(burst.SellerNick, burst.BuyerNick, burst.ShopKey);
                        return;
                    }
                    var currentClient = qn.CDP;
                    var currentServer = MyWebSocketServer.WSocketSvrInst;
                    if (currentClient == null || !ReferenceEquals(currentClient, sourceClient)
                        || currentClient.IsInvalidated || currentClient.IsShopIdentityRetired
                        || !string.Equals(currentClient.ShopKey, burst.ShopKey, StringComparison.Ordinal)
                        || !string.Equals(currentClient.SessionId, sourceSessionId, StringComparison.Ordinal)
                        || currentServer == null
                        || !currentServer.IsAuthoritativeShopSession(burst.ShopKey, sourceSessionId))
                    {
                        const string changedSourceSession = "未发送：延迟期间本地知识直答原CDP会话已失效或被替换";
                        if (conversationCtl != null) conversationCtl.SetSendResult(false, changedSourceSession);
                        ResponseProgressTracker.Cancel(burst.SellerNick, burst.BuyerNick, changedSourceSession, burst.ShopKey);
                        return;
                    }
                    if (!lease.IsCurrent || lease.CancellationToken.IsCancellationRequested
                        || !await lease.ConfirmStableAsync(80).ConfigureAwait(false))
                    {
                        const string unstableAfterDelay = "未发送：延迟结束后generation或会话稳定性校验失败";
                        if (conversationCtl != null) conversationCtl.SetSendResult(false, unstableAfterDelay);
                        ResponseProgressTracker.Cancel(burst.SellerNick, burst.BuyerNick, unstableAfterDelay, burst.ShopKey);
                        return;
                    }
                }
            }

            // Revalidate after the configured delay, even when the original answer was
            // generated from a differently formatted ModelQuestion.
            if (offlineFallbackUsed && !StreamingBuyerAnswerService.IsV2OfflineFallbackCurrent(
                burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, burst.ShopKey,
                knowledgeV2Result == null ? null : knowledgeV2Result.OfflineFallbackDecision, answer))
            {
                const string staleKnowledge = "未发送：Knowledge V2兜底答案在等待期间已修改、删除或不再适用";
                lease.MarkCompleted("streaming_v2_fallback_stale");
                if (conversationCtl != null) conversationCtl.SetSendResult(false, staleKnowledge);
                ResponseProgressTracker.Cancel(burst.SellerNick, burst.BuyerNick, staleKnowledge, burst.ShopKey);
                return;
            }

            // Human seller replies are learning/context evidence only and never block
            // this Bot answer. Recheck newer buyer corrections/withdrawals and turn validity
            // after any configured delay immediately before the irreversible send path.
            string finalRelevanceReason;
            if (!ParallelReplyRelevanceGate.ShouldSend(
                burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, detectedAt,
                out finalRelevanceReason, false, burst.ShopKey))
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                var finalSuppression = "发送前检测到买家问题已变化，已阻止旧回复：" + finalRelevanceReason;
                lease.MarkCompleted("streaming_final_relevance_suppressed");
                if (conversationCtl != null) conversationCtl.SetSendResult(false, finalSuppression);
                ResponseProgressTracker.Cancel(
                    burst.SellerNick, burst.BuyerNick, finalSuppression, burst.ShopKey);
                Log.Info("文本自动回复最终发送门禁阻止迟到回复: buyer=" + burst.BuyerNick
                    + ", reason=" + finalRelevanceReason);
                return;
            }

            if (workflowDecision != null && workflowDecision.RequiresSend
                && !ReceptionWorkflowRuntimeService.IsDecisionCurrent(workflowDecision))
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                lease.MarkCompleted("reception_workflow_revision_changed_before_send");
                const string staleWorkflow = "未发送：接待流程在发送前已更新或回滚，旧版本回复已取消";
                if (conversationCtl != null) conversationCtl.SetSendResult(false, staleWorkflow);
                ResponseProgressTracker.Cancel(burst.SellerNick, burst.BuyerNick, staleWorkflow, burst.ShopKey);
                return;
            }

            if (!lease.MarkSending("streaming_send_started"))
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                const string invalidBeforeSend = "未发送：generation在发送前已失效";
                if (conversationCtl != null) conversationCtl.SetSendResult(false, invalidBeforeSend);
                ResponseProgressTracker.Cancel(burst.SellerNick, burst.BuyerNick, invalidBeforeSend, burst.ShopKey);
                return;
            }

            AiUnavailableFallbackThrottleService.Reservation aiUnavailableFallbackReservation = null;
            if (aiUnavailableFallbackUsed)
            {
                TimeSpan fallbackRemaining = TimeSpan.Zero;
                string fallbackThrottleReason = "shop_scope_unavailable";
                if (!AiUnavailableFallbackThrottleService.TryReserveForShopKey(
                    burst.ShopKey, burst.SellerNick, burst.BuyerNick,
                    out aiUnavailableFallbackReservation, out fallbackRemaining, out fallbackThrottleReason))
                {
                    var suppression = string.Equals(fallbackThrottleReason, "cooldown", StringComparison.Ordinal)
                        ? "AI不可用兜底间隔尚未结束，剩余约" + Math.Ceiling(fallbackRemaining.TotalSeconds) + "秒，已抑制重复发送"
                        : "AI不可用兜底发送状态无法安全确认，已抑制本次发送（" + fallbackThrottleReason + "）";
                    ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                    MessageProcessingTraceService.RecordAnswerSuppressed(
                        burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, answer,
                        suppression, burst.ShopKey);
                    lease.MarkCompleted("streaming_ai_unavailable_fallback_cooldown_suppressed");
                    if (conversationCtl != null) conversationCtl.SetSkipped(suppression);
                    ResponseProgressTracker.Complete(burst.SellerNick, burst.BuyerNick, burst.ShopKey);
                    Log.Info("AI不可用兜底发送被间隔/持久化门禁抑制: buyerRef="
                        + MyWebSocketServer.DiagnosticRef("buyer", burst.BuyerNick)
                        + ", reason=" + fallbackThrottleReason
                        + ", remainingSeconds=" + Math.Ceiling(fallbackRemaining.TotalSeconds));
                    return;
                }
            }

            Func<bool> preSendGuard = () =>
            {
                if (!lease.IsCurrent || lease.CancellationToken.IsCancellationRequested)
                    return false;
                if (aiUnavailableFallbackUsed
                    && (!StreamingBuyerAnswerService.IsConfiguredOutageFallbackCurrent(
                        burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, burst.ShopKey, answer)
                        || !AiUnavailableFallbackThrottleService.Renew(aiUnavailableFallbackReservation)))
                    return false;
                string latestRelevanceReason;
                if (!ParallelReplyRelevanceGate.ShouldSend(
                    burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, detectedAt,
                    out latestRelevanceReason, false, burst.ShopKey))
                {
                    Log.Info("文本回复等待发送资源期间会话相关性发生变化，已阻止发送: reason="
                        + latestRelevanceReason);
                    return false;
                }
                if (offlineFallbackUsed && !StreamingBuyerAnswerService.IsV2OfflineFallbackCurrent(
                    burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, burst.ShopKey,
                    knowledgeV2Result == null ? null : knowledgeV2Result.OfflineFallbackDecision, answer))
                    return false;
                try
                {
                    // The sender may have waited for an exclusive UI resource.
                    // Re-read the exact shop's business policy and current facts
                    // before each irreversible send attempt, without another AI call.
                    string latestBusinessBlock;
                    if (ShopReceptionPolicy.BlockOutgoing(
                        burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, answer,
                        out latestBusinessBlock, burst.ShopKey, workflowDecision != null))
                    {
                        Log.Info("文本回复最终业务门禁阻止发送: " + latestBusinessBlock);
                        return false;
                    }
                    if (aiUnavailableFallbackUsed)
                    {
                        var noticeValidation = PreSendAnswerValidator.Validate(
                            burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, answer, true,
                            knowledgeV2Result == null ? null : knowledgeV2Result.ContextPromptAddon,
                            knowledgeV2Result == null ? null : knowledgeV2Result.ContextDecision, true);
                        if (noticeValidation.Action != AnswerValidationAction.Pass)
                        {
                            Log.Info("文本回复最终发送前AI不可用兜底复核未通过，阻止发送: generation="
                                + burst.SessionGeneration + ", action=" + noticeValidation.Action
                                + ", reason=" + CompactPreview(noticeValidation.Reason, 360));
                            return false;
                        }
                    }
                    if (requiresFinalFactValidation)
                    {
                        if (!KnowledgeEngineV2RuntimeBridge.IsContextKnowledgeCurrent(
                            burst.SellerNick, burst.ShopKey, knowledgeV2Result))
                        {
                            Log.Info("AI上下文使用的Knowledge V2记录已变更，阻止发送旧答案");
                            return false;
                        }
                        if (!PreSendAnswerValidator.AllowsUnresolvedKnowledgeReply(
                            knowledgeV2Result == null ? null : knowledgeV2Result.ContextDecision, answer))
                        {
                            Log.Info("文本回复最终知识冲突门禁未通过，阻止发送: generation="
                                + burst.SessionGeneration + ", reason=unresolved_knowledge_reply");
                            return false;
                        }
                        string safeText, outputReason;
                        if (!BuyerReplyOutputGuard.TryNormalizeForBuyer(answer, out safeText, out outputReason))
                        {
                            Log.Info("文本回复最终输出规范化未通过，阻止发送: generation="
                                + burst.SessionGeneration + ", reason=" + CompactPreview(outputReason, 240));
                            return false;
                        }
                        var validation = PreSendAnswerValidator.Validate(
                            burst.SellerNick, burst.BuyerNick, burst.CombinedQuestion, answer, true,
                            knowledgeV2Result == null ? null : knowledgeV2Result.ContextPromptAddon,
                            knowledgeV2Result == null ? null : knowledgeV2Result.ContextDecision);
                        if (validation.Action != AnswerValidationAction.Pass)
                        {
                            Log.Info("文本回复最终发送前语义事实校验未通过，阻止发送（本门禁不替换答案）: generation="
                                + burst.SessionGeneration + ", action=" + validation.Action
                                + ", reason=" + CompactPreview(validation.Reason, 360));
                            return false;
                        }
                        if (!KnowledgeEngineV2RuntimeBridge.IsContextKnowledgeCurrent(
                            burst.SellerNick, burst.ShopKey, knowledgeV2Result))
                        {
                            Log.Info("文本回复语义事实校验后Knowledge V2记录发生变化，阻止发送: generation="
                                + burst.SessionGeneration + ", reason=context_knowledge_changed_after_validation");
                            return false;
                        }
                    }
                    return workflowDecision == null || !workflowDecision.RequiresSend
                        || ReceptionWorkflowRuntimeService.IsDecisionCurrent(workflowDecision);
                }
                catch (Exception ex)
                {
                    Log.Info("文本回复最终事实门禁无法确认，已阻止发送: " + ex.GetType().Name);
                    return false;
                }
            };

            bool sendOk;
            try
            {
                sendOk = await qn.SendTextWithRetryAsync(
                    burst.BuyerNick, answer, 1, lease.CancellationToken, preSendGuard);
            }
            catch (OperationCanceledException)
            {
                AiUnavailableFallbackThrottleService.Complete(
                    aiUnavailableFallbackReservation, false,
                    qn.Rpa != null && qn.Rpa.LastSendWasIndeterminate);
                ReceptionWorkflowRuntimeService.CompleteDecision(workflowDecision, false);
                const string cancelledDuringSend = "未发送：generation在等待发送资源/会话确认期间已失效";
                if (conversationCtl != null) conversationCtl.SetSendResult(false, cancelledDuringSend);
                ResponseProgressTracker.Cancel(burst.SellerNick, burst.BuyerNick, cancelledDuringSend, burst.ShopKey);
                Log.Info("Smart Reply发送期间generation硬失效，已停止后续UI发送副作用: buyer="
                    + burst.BuyerNick);
                return;
            }
            catch (Exception ex)
            {
                AiUnavailableFallbackThrottleService.Complete(
                    aiUnavailableFallbackReservation, false,
                    qn.Rpa != null && qn.Rpa.LastSendWasIndeterminate);
                ReceptionWorkflowRuntimeService.CompleteDecision(workflowDecision, false);
                var sendException = "发送异常，未能确认实际送达状态：" + CompactPreview(ex.Message, 180);
                lease.MarkFailed("streaming_send_exception");
                if (conversationCtl != null) conversationCtl.SetSendResult(false, sendException);
                ResponseProgressTracker.Fail(
                    burst.SellerNick, burst.BuyerNick, sendException, burst.ShopKey);
                Log.ErrorWithMaxCount("Smart Reply文本发送异常: buyer=" + burst.BuyerNick
                    + ", error=" + CompactPreview(ex.Message, 180), 10);
                return;
            }
            var sendIndeterminate = !sendOk && qn.Rpa != null && qn.Rpa.LastSendWasIndeterminate;
            AiUnavailableFallbackThrottleService.Complete(
                aiUnavailableFallbackReservation, sendOk, sendIndeterminate);
            var sendCancelled = !sendOk && qn.Rpa != null && qn.Rpa.LastSendWasCancelled;
            var sendFailureReason = qn.Rpa == null
                ? "发送器不可用，未能确认实际送达状态"
                : qn.Rpa.GetSendFailureReason();
            if (sendCancelled)
            {
                ReceptionWorkflowRuntimeService.CancelDecision(workflowDecision);
                lease.MarkCompleted("streaming_send_cancelled");
                if (conversationCtl != null)
                    conversationCtl.SetSendResult(false, "未发送：发送前会话状态门禁已取消旧回复");
                ResponseProgressTracker.Cancel(
                    burst.SellerNick, burst.BuyerNick, "Smart Reply发送前会话门禁取消", burst.ShopKey);
                return;
            }
            ReceptionWorkflowRuntimeService.CompleteDecision(workflowDecision, sendOk);
            if (sendOk)
            {
                if (workflowDecision != null && workflowDecision.RequiresSend)
                    ReplyDeduplicationService.RememberDelivered(
                        burst.SellerNick, burst.BuyerNick, answer, burst.ShopKey);
                else
                    ReplyDeduplicationService.RememberDelivered(
                        burst.SellerNick, burst.BuyerNick, answer, burst.ShopKey);
            }
            if (sendOk)
                lease.MarkCompleted("streaming_send_completed");
            else
                lease.MarkFailed("streaming_send_failed");
            if (conversationCtl != null)
            {
                conversationCtl.SetSendResult(
                    sendOk,
                    sendOk
                        ? "已发送（Smart Reply Router，合并本轮买家消息）"
                        : "发送失败：" + sendFailureReason);
            }
            Log.Info("Smart Reply文本真实流程完成: buyer=" + burst.BuyerNick + ", success=" + sendOk
                + ", totalMs=" + Math.Max(0, (long)(DateTime.Now - detectedAt).TotalMilliseconds));
            if (sendOk)
                ResponseProgressTracker.Complete(burst.SellerNick, burst.BuyerNick, burst.ShopKey);
            else
                ResponseProgressTracker.Fail(
                    burst.SellerNick, burst.BuyerNick,
                    "Smart Reply答案已生成，但实际发送未确认：" + sendFailureReason, burst.ShopKey);
        }

        private static bool IsLocalKnowledgeDirectAnswerSource(string source)
        {
            return string.Equals(source, "Knowledge V2 AI故障兜底", StringComparison.Ordinal);
        }

        private static async Task<T> AwaitWithCancellationAsync<T>(
            Task<T> task, CancellationToken token, Action<T> lateResultObserver = null)
        {
            if (task == null) throw new ArgumentNullException("task");
            if (task.IsCompleted) return await task.ConfigureAwait(false);

            var cancelled = Task.Delay(Timeout.Infinite, token);
            var completed = await Task.WhenAny(task, cancelled).ConfigureAwait(false);
            if (completed != task)
            {
                // Never block buyer cancellation on non-cooperative legacy work.
                // Count any unfinished provider task until its natural completion,
                // including faulted/cancelled outcomes, and observe late faults.
                Interlocked.Increment(ref _unfinishedAnswerTasksAfterCancel);
                Interlocked.Increment(ref _answerTasksOutlivedCancellation);
                task.ContinueWith(
                    t =>
                    {
                        try
                        {
                            if (t.Status == TaskStatus.RanToCompletion && lateResultObserver != null)
                                lateResultObserver(t.Result);
                            var observed = t.Exception;
                        }
                        catch (Exception ex)
                        {
                            Log.ErrorWithMaxCount("AI任务取消后迟到结果追踪失败: " + ex.Message, 10);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref _unfinishedAnswerTasksAfterCancel);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                token.ThrowIfCancellationRequested();
            }
            return await task.ConfigureAwait(false);
        }

        private static string CompactPreview(string value, int max)
        {
            value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            while (value.Contains("  ")) value = value.Replace("  ", " ");
            return value.Length <= max ? value : "…" + value.Substring(value.Length - max);
        }
    }


    /// <summary>
    /// Conservative reception workflow guard. It uses the actual ordered seller/buyer
    /// timeline, not a global keyword match: a phone number is meaningful only when
    /// the most recent seller instruction is waiting for a TV account screenshot.
    /// Device-specific tutorials and recharge eligibility must come from confirmed
    /// knowledge or image evidence, never from this rule.
    /// </summary>
    internal static class ReceptionFlowPolicy
    {
        internal const string SilentMarker = "__QNBOT_RECEPTION_WAIT__:";
        private static readonly Regex MobileOnly = new Regex(
            @"^(?:\+?86[- ]?)?1[3-9]\d{9}$", RegexOptions.Compiled);

        internal static bool TryChooseSilence(
            string seller, string buyer, string question, out string reason)
        {
            reason = string.Empty;
            if (ShopReceptionPolicy.TryWaitForEvidence(seller, buyer, question, out reason))
                return true;
            if (!ShopReceptionPolicy.Applies(seller)
                || !ShopReceptionConfigService.GetConfig(seller).EnablePhoneWait)
                return false;
            var input = (question ?? string.Empty).Trim();
            if (!MobileOnly.IsMatch(input)) return false;
            var recent = ConversationContextStore.GetRecentTurns(seller, buyer, string.Empty, 24);
            var lastSeller = recent.LastOrDefault(x => x != null
                && x.Role == "assistant" && !x.Withdrawn && !string.IsNullOrWhiteSpace(x.Text));
            if (lastSeller == null || lastSeller.Timestamp == DateTime.MinValue
                || lastSeller.Timestamp < DateTime.Now.AddHours(-2)) return false;
            var instruction = lastSeller.Text ?? string.Empty;
            var config = ShopReceptionConfigService.GetConfig(seller);
            if (!RecentVisualContextService.LooksLikeConfiguredPhotoGuidance(instruction, config))
                return false;
            // A later instruction to send a phone number is a different workflow step.
            if (instruction.IndexOf("手机号", StringComparison.Ordinal) >= 0) return false;
            reason = "等待买家发送目标应用账号界面图片；仅收到手机号，不重复提问或发送无关答案";
            return true;
        }

        internal static string BuildPromptAddon(string seller, string buyer, string question)
        {
            return "\n\n【接待步骤与证据优先】\n"
                + "先根据当前买家消息、最近客服指令、订单阶段、已核验的图片语义和店铺知识库判断本轮步骤。"
                + "如果前面要求拍目标应用账号界面，买家提供图片或追问‘是这个界面吗’，优先核对图片是否真正展示目标账号及绑定状态；"
                + "不能因为商品名称含会员就回答‘包含会员’，也不能把识别到电视品牌当作已经完成账号绑定。"
                + "无法读到可靠的图像证据时不得猜测已绑定或支持充值，应要求清晰的指定页面或保持人工核验。"
                + "有设备专属绑定教程时只能从本店知识库中选取与已确认设备型号一致的教程链接；不能编造教程链接。"
                + "人工客服回复仅作为上下文参考，不得仅因检测到人工回复而取消或抑制Bot本轮自动答复；仍需针对当前买家消息判断待回答内容，并依据可核实证据正常回复，避免机械重复人工原句。\n";
        }
    }

    internal static class ParallelReplyRelevanceGate
    {
        private static readonly Regex SupersedeRegex = new Regex(
            @"(?:^|\s)(?:不是|不对|说错了|我说的是|我问的是|改一下|改成|算了|不用了|不用|不需要|不要了|取消|撤回|别回|不要回复|前面错了)(?:$|[，。！？\s])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // Common Chinese corrections are written as a prefix with no punctuation,
        // e.g. "不是电视端" or "改成手机端". Keep this separate from the
        // boundary-aware expression so ordinary in-sentence wording is not overmatched.
        private static readonly Regex SupersedePrefixRegex = new Regex(
            @"^(?:不是|不对|说错了|我说的是|我问的是|我不是|改一下|改成|算了|不用了|不用|不需要|不要了|取消|撤回|别回|不要回复|前面错了)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly System.Collections.Generic.HashSet<string> GreetingOnlyMessages =
            new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "在的", "在的亲", "在的亲亲", "您好", "你好", "亲", "在吗",
                "欢迎", "欢迎您", "欢迎光临", "欢迎光临本店", "欢迎您光临", "欢迎您光临本店",
                "欢迎来到本店", "欢迎进店", "欢迎光临我们店", "欢迎光临我们店铺",
                "亲欢迎光临本店"
            };

        internal static bool IsGreetingOnly(string message)
        {
            var value = Regex.Replace(
                (message ?? string.Empty).Trim().ToLowerInvariant(),
                @"[\s，。！？、；：,.!?:;~～]+",
                string.Empty);
            return value.Length > 0 && GreetingOnlyMessages.Contains(value);
        }

        private static bool IsSupersedingBuyerMessage(string message)
        {
            var value = (message ?? string.Empty).Trim();
            return value.Length > 0
                && (SupersedeRegex.IsMatch(value) || SupersedePrefixRegex.IsMatch(value));
        }

        public static bool ShouldSend(string seller, string buyer, string originalQuestion, DateTime dispatchedAt, out string reason, bool trustedReviewedImageAnswer = false, string shopKey = null)
        {
            reason = string.Empty;
            try
            {
                // Human seller replies are observational context only. They must never
                // suppress an automatic answer or invalidate an in-flight generation.
                // Only a newer buyer correction/withdrawal may supersede this turn.
                var recent = ConversationContextStore.GetRecentTurns(seller, buyer, string.Empty, 24, shopKey);
                var newerBuyer = recent
                    .Where(x => x != null
                        && x.Role == "user"
                        && !x.Withdrawn
                        && x.Timestamp != DateTime.MinValue
                        && x.Timestamp > dispatchedAt.AddMilliseconds(120)
                        && !string.IsNullOrWhiteSpace(x.Text))
                    .OrderBy(x => x.Timestamp)
                    .ToList();
                if (newerBuyer.Count == 0)
                {
                    reason = "没有更新的买家消息，允许当前自动答复发送";
                    return true;
                }

                // Do not inspect only the latest turn: a later unrelated message must
                // not hide an earlier correction/cancellation in the same pending sequence.
                if (newerBuyer.Any(x => IsSupersedingBuyerMessage(x.Text)))
                {
                    reason = "买家后续消息明确纠正/取消了前一问题";
                    return false;
                }

                reason = "买家有后续消息，但未明确否定前一问题，允许作为补充答案发送";
                return true;
            }
            catch (Exception)
            {
                reason = "发送前无法确认买家最新消息状态，已阻止可能过期的自动回复";
                Log.ErrorWithMaxCount("自动回复最后买家消息相关性校验失败；因无法确认买家最新消息状态而安全抑制发送。", 20);
                return false;
            }
        }
    }

    internal static class ShopScopedReplyCircuitBreaker
    {
        internal const int FailureThreshold = 3;
        internal const int OpenSeconds = 30;

        internal sealed class Permit
        {
            public string ShopKey;
            public long Epoch;
            public bool Allowed;
            public bool HalfOpenProbe;
        }

        private sealed class State
        {
            public readonly object SyncRoot = new object();
            public int ConsecutiveFailures;
            public DateTime OpenUntilUtc = DateTime.MinValue;
            public bool ProbeInFlight;
            public long Epoch;
        }

        private static readonly ConcurrentDictionary<string, State> States =
            new ConcurrentDictionary<string, State>(StringComparer.Ordinal);

        public static Permit TryEnter(string shopKey)
        {
            shopKey = (shopKey ?? string.Empty).Trim();
            if (shopKey.Length == 0)
                return new Permit { Allowed = true, ShopKey = string.Empty };

            var state = States.GetOrAdd(shopKey, _ => new State());
            lock (state.SyncRoot)
            {
                var now = DateTime.UtcNow;
                if (state.OpenUntilUtc > now)
                    return new Permit { Allowed = false, ShopKey = shopKey, Epoch = state.Epoch };
                if (state.OpenUntilUtc != DateTime.MinValue)
                {
                    if (state.ProbeInFlight)
                        return new Permit { Allowed = false, ShopKey = shopKey, Epoch = state.Epoch };
                    state.ProbeInFlight = true;
                    return new Permit
                    {
                        Allowed = true,
                        ShopKey = shopKey,
                        Epoch = state.Epoch,
                        HalfOpenProbe = true
                    };
                }
                return new Permit { Allowed = true, ShopKey = shopKey, Epoch = state.Epoch };
            }
        }

        public static void RecordSuccess(Permit permit)
        {
            State state;
            if (permit == null || !permit.Allowed || string.IsNullOrWhiteSpace(permit.ShopKey)
                || !States.TryGetValue(permit.ShopKey, out state)) return;
            lock (state.SyncRoot)
            {
                if (permit.Epoch != state.Epoch) return;
                state.ConsecutiveFailures = 0;
                if (permit.HalfOpenProbe)
                {
                    state.OpenUntilUtc = DateTime.MinValue;
                    state.ProbeInFlight = false;
                    state.Epoch++;
                    Log.Info("Smart Reply店铺AI熔断探测成功，已关闭熔断: shopRef="
                        + MyWebSocketServer.DiagnosticRef("shop", permit.ShopKey));
                }
            }
        }

        public static void RecordFailure(Permit permit)
        {
            State state;
            if (permit == null || !permit.Allowed || string.IsNullOrWhiteSpace(permit.ShopKey)
                || !States.TryGetValue(permit.ShopKey, out state)) return;
            lock (state.SyncRoot)
            {
                if (permit.Epoch != state.Epoch || state.OpenUntilUtc > DateTime.UtcNow) return;
                state.ConsecutiveFailures++;
                if (permit.HalfOpenProbe || state.ConsecutiveFailures >= FailureThreshold)
                {
                    state.ConsecutiveFailures = FailureThreshold;
                    state.OpenUntilUtc = DateTime.UtcNow.AddSeconds(OpenSeconds);
                    state.ProbeInFlight = false;
                    state.Epoch++;
                    Log.Info("Smart Reply店铺AI连续失败，已开启安全熔断: shopRef="
                        + MyWebSocketServer.DiagnosticRef("shop", permit.ShopKey)
                        + ", cooldownSeconds=" + OpenSeconds);
                }
            }
        }

        public static void ReleaseProbe(Permit permit)
        {
            State state;
            if (permit == null || !permit.HalfOpenProbe || string.IsNullOrWhiteSpace(permit.ShopKey)
                || !States.TryGetValue(permit.ShopKey, out state)) return;
            lock (state.SyncRoot)
            {
                if (permit.Epoch == state.Epoch) state.ProbeInFlight = false;
            }
        }
    }

    internal static class ReplyTranscriptSanitizer
    {
        internal const string PromptGuard =
            "\n\n输出格式硬规则：历史消息中的 [yyyy-MM-dd HH:mm:ss 客服]、[yyyy-MM-dd HH:mm:ss 买家]、[当前消息 ...] 等内容只是内部时间线标签，不属于回复正文。最终只输出真正要发给买家的正文，禁止把内部日期、时间、客服/买家/assistant/user 说话人标签复制到回复开头，也不要输出‘[当前消息 ...]’。如果买家问题本身确实需要日期或时间，可以在正文中正常回答，但不要使用内部时间线格式。";

        private static readonly Regex BracketedTimelinePrefix = new Regex(
            @"^\s*[\[【［]\s*(?:当前消息\s*)?(?:(?:20\d{2}[-/]\d{1,2}[-/]\d{1,2}|时间未知)\s*)?(?:(?:[01]?\d|2[0-3]):[0-5]\d(?::[0-5]\d)?\s*)?(?:客服|买家|assistant|user)\s*[\]】］]\s*[:：\-—]?\s*",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex PlainTimelinePrefix = new Regex(
            @"^\s*(?:(?:20\d{2}[-/]\d{1,2}[-/]\d{1,2}|时间未知)\s+)?(?:(?:[01]?\d|2[0-3]):[0-5]\d(?::[0-5]\d)?\s+)(?:客服|买家|assistant|user)\s*[:：\-—]\s*",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        internal static string Sanitize(string value)
        {
            value = (value ?? string.Empty).Trim();
            if (value.Length == 0) return value;

            for (var i = 0; i < 3; i++)
            {
                var next = BracketedTimelinePrefix.Replace(value, string.Empty, 1).TrimStart();
                if (string.Equals(next, value, StringComparison.Ordinal))
                {
                    next = PlainTimelinePrefix.Replace(value, string.Empty, 1).TrimStart();
                }
                if (string.Equals(next, value, StringComparison.Ordinal)) break;
                value = next;
            }
            return value.Trim();
        }
    }

    internal static class StreamingBuyerAnswerService
    {
        // One buyer generation owns one client-side cancellation deadline. The upstream control plane
        // owns provider-specific attempt/failover timeouts. A shorter stream-phase or per-endpoint
        // timer here previously cut chat2api off before its legitimate browser-bridge budget elapsed.

        private sealed class StreamResult
        {
            public bool Success;
            public string Answer;
            public string Error;
            public long LatencyMs;
            public int InputTokens;
            public int OutputTokens;
        }

        private static readonly HttpClient Http = CreateHttpClient();
        private static readonly MethodInfo BuildSystemPromptMethod = typeof(MyOpenAI).GetMethod(
            "BuildSystemPrompt",
            BindingFlags.Static | BindingFlags.NonPublic);

        public static async Task<string> GetAnswerAsync(
            string seller,
            string buyer,
            string question,
            CancellationToken token,
            Action<string> partial,
            string shopKey = null,
            string knowledgeV2ContextAddon = null,
            KnowledgeV2Decision offlineFallbackDecision = null,
            Action onOfflineFallbackUsed = null,
            Action onAiUnavailableFallbackUsed = null,
            Action onAiGenerated = null,
            string fallbackQuestion = null)
        {
            token.ThrowIfCancellationRequested();

            // A receptionist decides whether to reply BEFORE consulting a matching answer.
            // Silent/wait decisions must not create AI calls or send generic knowledge.
            string silentReason;
            if (ReceptionFlowPolicy.TryChooseSilence(seller, buyer, question, out silentReason))
            {
                return ReceptionFlowPolicy.SilentMarker + silentReason;
            }

            string presetReply;
            if (ConversationContextStore.TryTakeProductLinkReply(seller, buyer, question, out presetReply))
            {
                if (ConversationContextStore.IsWithdrawnAnswer(seller, buyer, presetReply))
                {
                    return "错误：该预设回复已被客服撤回，未再次发送。";
                }
                KnowledgeLearningService.RegisterAnswerSource(seller, buyer, question, presetReply,
                    BotReplyPresetService.ResolveSourceLabel(seller, presetReply, shopKey));
                MessageProcessingTraceService.RecordKnowledgeDecision(
                    seller, buyer, "命中本地预设回复", "来源=商品链接/预设回复", 0, shopKey);
                return presetReply;
            }

            if (string.IsNullOrWhiteSpace(question)) return "错误：买家消息为空，未调用AI。";

            var manualDecision = BotFeatureStore.EvaluateAutoReplyRule(question);
            if (manualDecision.Matched)
            {
                HandoffNotificationService.QueueNotify(seller, buyer, question, manualDecision);
                if (!manualDecision.UseAiReply)
                {
                    var fixedReply = BotFeatureStore.ApplyOutputPolicy(manualDecision.ReplyText);
                    KnowledgeLearningService.RegisterAnswerSource(seller, buyer, question, fixedReply, "自动规则固定答复");
                    MessageProcessingTraceService.RecordKnowledgeDecision(
                        seller, buyer, "命中自动规则固定答复", manualDecision.Reason, 0, shopKey);
                    return fixedReply;
                }

                MessageProcessingTraceService.RecordAiFallbackStarted(
                    seller, buyer, "命中风险关键词自动处理规则，继续Knowledge V2与常规AI答复；不等待人工审批。", shopKey);
            }

            var routeStarted = Stopwatch.StartNew();
            var plan = await SmartReplyRouterService.BuildPlanAsync(seller, buyer, question, token);
            routeStarted.Stop();
            var replyMode = ReplyModeService.GetMode(seller);

            MessageProcessingTraceService.RecordKnowledgeDecision(
                seller,
                buyer,
                plan.Route == SmartReplyRouteKind.ContextualKnowledge
                    ? "知识库作为上下文，不直接回答"
                    : "知识库未满足直接回答条件",
                "route=" + plan.Route
                    + "；candidates=" + (plan.Candidates == null ? 0 : plan.Candidates.Count)
                    + "；contextDependency=" + plan.ContextDependencyScore.ToString("0.00")
                    + "；reason=" + plan.Reason,
                routeStarted.ElapsedMilliseconds, shopKey);

            var endpoints = AiEndpointStore.GetEnabledEndpoints();
            if (endpoints == null || endpoints.Count < 1)
            {
                var offline = TryResolveV2OfflineFallback(
                    seller, buyer, question, shopKey, offlineFallbackDecision, "no_enabled_ai_endpoint");
                if (!string.IsNullOrWhiteSpace(offline))
                {
                    if (onOfflineFallbackUsed != null) onOfflineFallbackUsed();
                    return offline;
                }
                var ruleFallback = TryResolveAutoRuleFallback(
                    seller, buyer, fallbackQuestion ?? question, shopKey, manualDecision, "no_enabled_ai_endpoint", onAiUnavailableFallbackUsed);
                return string.IsNullOrWhiteSpace(ruleFallback)
                    ? "错误：没有可用的AI接口；Knowledge V2 未提供通过实时复核的批准答案，已阻止旧知识库离线兜底。"
                    : ruleFallback;
            }

            MessageProcessingTraceService.RecordAiFallbackStarted(
                seller,
                buyer,
                "replyMode=" + ReplyModeService.GetDisplayName(replyMode)
                    + "；route=" + plan.Route
                    + "；reason=" + plan.Reason
                    + "；总预算=" + BuyerStreamingReplyPipeline.TotalAiBudgetSeconds + "秒", shopKey);

            var primary = endpoints.First();
            var configuredPrompt = string.IsNullOrWhiteSpace(primary.SystemPrompt)
                ? Params.Robot.GetSystemPrompt()
                : primary.SystemPrompt;
            var dynamicSystemPrompt = BuildSystemPrompt(configuredPrompt);
            dynamicSystemPrompt += StorePromptProfileService.BuildPromptAddon();
            dynamicSystemPrompt += ConversationSessionLearningService.BuildReplyStylePromptAddon(seller);

            var contextForRules = new StringBuilder(question);
            foreach (var turn in plan.RecentTurns ?? new List<ConversationContextTurn>())
            {
                if (turn == null || string.IsNullOrWhiteSpace(turn.Text)) continue;
                if (contextForRules.Length > 2200) break;
                contextForRules.Append(' ').Append(turn.Text);
            }
            dynamicSystemPrompt += BotFeatureStore.BuildPromptAddon(
                contextForRules.ToString());
            dynamicSystemPrompt += SmartReplyRouterService.BuildPromptAddon(plan);
            dynamicSystemPrompt += knowledgeV2ContextAddon ?? string.Empty;
            dynamicSystemPrompt += ReceptionFlowPolicy.BuildPromptAddon(seller, buyer, question);
            dynamicSystemPrompt += ShopReceptionPolicy.BuildPromptAddon(seller, buyer);
            dynamicSystemPrompt += ReplyTranscriptSanitizer.PromptGuard;

            var messages = new JArray { Message("system", dynamicSystemPrompt) };
            if (!string.IsNullOrWhiteSpace(plan.ContextDigest))
            {
                messages.Add(Message(
                    "system",
                    "【较早会话压缩摘要】以下仅用于保持上下文连续，不代表新的店铺事实：" + plan.ContextDigest));
            }

            foreach (var turn in plan.RecentTurns ?? new List<ConversationContextTurn>())
            {
                if (turn == null || string.IsNullOrWhiteSpace(turn.Text)) continue;
                if (turn.Role != "assistant" && turn.Role != "user") continue;
                var time = turn.Timestamp == DateTime.MinValue
                    ? "时间未知"
                    : turn.Timestamp.ToString("yyyy-MM-dd HH:mm:ss");
                var speaker = turn.Role == "assistant" ? "客服" : "买家";
                messages.Add(Message(turn.Role, "[" + time + " " + speaker + "] " + turn.Text));
            }
            messages.Add(Message("user", "[当前消息 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " 买家] " + question));

            Log.Info("Smart Reply Router选择: buyer=" + buyer
                + ", replyMode=" + ReplyModeService.GetDisplayName(replyMode)
                + ", route=" + plan.Route
                + ", contextDependency=" + plan.ContextDependencyScore.ToString("0.00")
                + ", candidates=" + (plan.Candidates == null ? 0 : plan.Candidates.Count)
                + ", reason=" + plan.Reason);

            var permit = ShopScopedReplyCircuitBreaker.TryEnter(shopKey);
            if (!permit.Allowed)
            {
                var offline = TryResolveV2OfflineFallback(
                    seller, buyer, question, shopKey, offlineFallbackDecision, "shop_ai_circuit_open");
                if (!string.IsNullOrWhiteSpace(offline))
                {
                    if (onOfflineFallbackUsed != null) onOfflineFallbackUsed();
                    return offline;
                }
                var ruleFallback = TryResolveAutoRuleFallback(
                    seller, buyer, fallbackQuestion ?? question, shopKey, manualDecision, "shop_ai_circuit_open", onAiUnavailableFallbackUsed);
                return string.IsNullOrWhiteSpace(ruleFallback)
                    ? "错误：当前店铺AI上游处于熔断保护期，Knowledge V2 未提供通过实时复核的批准答案，已阻止旧知识库离线兜底。"
                    : ruleFallback;
            }

            string answer = string.Empty;
            try
            {
                answer = await StreamMessagesAsync(messages, token, partial);
                if (string.IsNullOrWhiteSpace(answer) || answer.StartsWith("错误：", StringComparison.Ordinal))
                    ShopScopedReplyCircuitBreaker.RecordFailure(permit);
                else
                    ShopScopedReplyCircuitBreaker.RecordSuccess(permit);
            }
            catch (OperationCanceledException)
            {
                ShopScopedReplyCircuitBreaker.ReleaseProbe(permit);
                throw;
            }
            catch (Exception ex)
            {
                ShopScopedReplyCircuitBreaker.RecordFailure(permit);
                Log.Info("Smart Reply AI生成异常，进入安全兜底：" + ex.GetType().Name);
            }

            if (string.IsNullOrWhiteSpace(answer) || answer.StartsWith("错误：", StringComparison.Ordinal))
            {
                var offline = TryResolveV2OfflineFallback(
                    seller, buyer, question, shopKey, offlineFallbackDecision, "ai_upstream_exhausted");
                if (!string.IsNullOrWhiteSpace(offline))
                {
                    if (onOfflineFallbackUsed != null) onOfflineFallbackUsed();
                    return offline;
                }
                var ruleFallback = TryResolveAutoRuleFallback(
                    seller, buyer, fallbackQuestion ?? question, shopKey, manualDecision, "ai_upstream_exhausted", onAiUnavailableFallbackUsed);
                return string.IsNullOrWhiteSpace(ruleFallback)
                    ? "错误：所有AI接口均未返回有效答案；Knowledge V2 未提供通过实时复核的批准答案，已阻止旧知识库兜底。"
                    : ruleFallback;
            }
            answer = ReplyTranscriptSanitizer.Sanitize(answer);
            answer = BotFeatureStore.ApplyOutputPolicy(answer);
            if (ConversationContextStore.IsWithdrawnAnswer(seller, buyer, answer))
            {
                return "错误：该回复已被客服撤回，已阻止再次发送。";
            }

            var source = string.IsNullOrWhiteSpace(knowledgeV2ContextAddon)
                ? "AI生成"
                : "AI生成（Knowledge V2上下文）";
            KnowledgeLearningService.RegisterAnswerSource(seller, buyer, question, answer, source);
            if (onAiGenerated != null) onAiGenerated();
            return answer;
        }

        internal static string TryResolveAiUnavailableFallback(
            string seller,
            string buyer,
            string question,
            string shopKey,
            KnowledgeV2Decision approvedDecision,
            string reason,
            Action onOfflineFallbackUsed,
            Action onAiUnavailableFallbackUsed)
        {
            var offline = TryResolveV2OfflineFallback(
                seller, buyer, question, shopKey, approvedDecision, reason);
            if (!string.IsNullOrWhiteSpace(offline))
            {
                if (onOfflineFallbackUsed != null) onOfflineFallbackUsed();
                return offline;
            }
            return TryResolveAutoRuleFallback(
                seller, buyer, question, shopKey, null, reason, onAiUnavailableFallbackUsed);
        }

        private static readonly HashSet<string> NonSubstantiveAiUnavailableFallbackMessages =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "好", "好的", "好哒", "好的呢", "好哦", "好吧", "行", "行的", "行呢", "行吧",
                "可以", "可以的", "没问题", "嗯", "嗯嗯", "嗯呢", "哦", "哦哦",
                "收到", "收到啦", "知道了", "明白", "明白了", "谢谢", "谢谢啦",
                "感谢", "辛苦了", "哈哈", "哈哈哈", "ok", "okay", "okk",
                "好了", "可以了", "解决了", "能用了", "正常了", "已经好了", "已经解决了",
                "已下单", "已经下单了", "下单了", "已付款", "已经付款了", "付款了",
                "收到货了", "已经到账了", "到账了", "不用了", "不需要了", "再见",
                "谢谢你", "谢谢您", "好的谢谢", "收到谢谢", "明白了谢谢", "没事了"
            };

        private static readonly string[] AiUnavailableFallbackInquiryCues =
        {
            "?", "？", "吗", "么", "怎么", "如何", "为什么", "什么", "多少", "多少钱",
            "多久", "什么时候", "哪里", "哪儿", "哪个", "哪种", "能不能", "可不可以", "是否",
            "是不是", "有没有", "支持", "电视端", "能用", "可以用", "怎么办", "怎么弄", "怎么操作",
            "请问", "想问", "问下", "问一下", "咨询", "麻烦", "帮我", "帮忙", "打不开", "进不去",
            "登录", "登陆", "报错", "异常", "失败", "不行", "不能", "不支持", "没法", "退款",
            "退货", "售后", "投诉", "订单", "物流", "发货", "到账", "进度", "安装", "设置",
            "价格", "费用", "设备", "型号", "会员", "绑定", "充值", "购买", "下单", "怎么拍",
            "怎么买", "怎么购买", "想买", "想要", "我要"
        };

        private static bool IsEligibleForAiUnavailableFallback(
            string question,
            AutoReplyRuleDecision decision)
        {
            // CombinedQuestion is the buyer's text, unlike ModelQuestion which
            // contains instructional headers and reconstructed historical questions.
            // Evaluate separate messages independently so "好的\n谢谢" is not a new inquiry.
            question = (question ?? string.Empty).Trim();
            if (question.IndexOf('\n') >= 0)
                return question.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Any(line => IsEligibleForAiUnavailableFallback(line, BotFeatureStore.EvaluateAutoReplyRule(line)));
            if (question.Length == 0
                || ParallelReplyRelevanceGate.IsGreetingOnly(question)
                || Regex.IsMatch(question, @"^[\s\p{P}\p{S}\d]+$"))
                return false;

            var compact = Regex.Replace(
                question.ToLowerInvariant(), @"[\s\p{P}\p{S}]+", string.Empty);
            if (compact.Length < 2
                || NonSubstantiveAiUnavailableFallbackMessages.Contains(compact)
                || Regex.IsMatch(compact, @"^(?:(?:好[的呀哦呢吧]?|嗯+|哦+|收到[啦了]?|谢谢[你您啦]?|明白[了]?|知道了|辛苦了|ok|okay))+$", RegexOptions.IgnoreCase))
                return false;

            if (AiUnavailableFallbackInquiryCues.Any(cue =>
                question.IndexOf(cue, StringComparison.OrdinalIgnoreCase) >= 0))
                return true;

            return decision != null && decision.Matched;
        }

        private static string TryResolveAutoRuleFallback(
            string seller,
            string buyer,
            string question,
            string shopKey,
            AutoReplyRuleDecision decision,
            string reason,
            Action onAiUnavailableFallbackUsed,
            bool recordProvenance = true)
        {
            if (string.IsNullOrWhiteSpace(shopKey) || string.IsNullOrWhiteSpace(buyer)) return string.Empty;
            try
            {
                var shop = ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
                if (shop == null || !shop.HasStableSellerId
                    || !string.Equals(shop.ShopKey, shopKey.Trim(), StringComparison.Ordinal)
                    || !string.Equals(shop.SellerNick, (seller ?? string.Empty).Trim(), StringComparison.Ordinal))
                    return string.Empty;

                using (ShopSettingsScope.Enter(shop))
                {
                    // Re-read this exact ShopKey's current rules. A configured manual
                    // fixed reply must never be replaced by the generic outage message.
                    // Only the current buyer text may select a rule; discard a decision
                    // derived from model-only prompt metadata.
                    decision = BotFeatureStore.EvaluateAutoReplyRule(question);
                    string silentReason;
                    if (ReceptionFlowPolicy.TryChooseSilence(seller, buyer, question, out silentReason))
                        return string.Empty;
                    if (decision != null && decision.Matched && !decision.UseAiReply)
                        return string.Empty;
                    if (!IsEligibleForAiUnavailableFallback(question, decision))
                    {
                        MessageProcessingTraceService.RecordKnowledgeDecision(
                            seller, buyer, "AI不可用，但当前消息不是需要兜底答复的有效咨询，已跳过",
                            (decision != null && decision.Matched ? decision.Reason + "；" : string.Empty) + reason,
                            0, shopKey);
                        return string.Empty;
                    }

                    var cfg = BotFeatureStore.GetAutoReplyRules() ?? AutoReplyRuleConfig.Default();
                    var fallback = ReplyTranscriptSanitizer.Sanitize(
                        cfg.AiUnavailableFallbackText ?? string.Empty);
                    fallback = BotFeatureStore.ApplyOutputPolicy(fallback);
                    fallback = (fallback ?? string.Empty).Trim();

                    // An explicitly empty setting disables the automatic outage reply.
                    // Never substitute a second hard-coded generic message here.
                    if (string.IsNullOrWhiteSpace(fallback)
                        || fallback.StartsWith("错误：", StringComparison.Ordinal)
                        || fallback.IndexOf(BotOutboundMessageFormatter.StreamAbortMarker, StringComparison.Ordinal) >= 0)
                    {
                        MessageProcessingTraceService.RecordKnowledgeDecision(
                            seller, buyer, "AI不可用且当前店铺未配置可发送的兜底话术",
                            (decision != null && decision.Matched ? decision.Reason + "；" : string.Empty) + reason,
                            0, shopKey);
                        return string.Empty;
                    }

                    if (ConversationContextStore.IsWithdrawnAnswer(seller, buyer, fallback))
                        return string.Empty;

                    if (!recordProvenance) return fallback;
                    // Keep the configured Bot answer in the source ledger so it cannot
                    // later be mistaken for a human correction during Knowledge V2 learning.
                    KnowledgeLearningService.RegisterAnswerSource(
                        seller, buyer, question, fallback, "AI上游不可用-店铺配置兜底话术");
                    MessageProcessingTraceService.RecordKnowledgeDecision(
                        seller, buyer, "AI上游不可用，使用当前ShopKey配置的兜底话术",
                        (decision != null && decision.Matched ? decision.Reason + "；" : string.Empty) + reason,
                        0, shopKey);
                    if (onAiUnavailableFallbackUsed != null) onAiUnavailableFallbackUsed();
                    return fallback;
                }
            }
            catch (Exception ex)
            {
                Log.Info("读取当前店铺AI不可用兜底话术失败，已阻止跨店或未配置回复：" + ex.GetType().Name);
                return string.Empty;
            }
        }

        internal static bool IsConfiguredOutageFallbackCurrent(
            string seller, string buyer, string question, string shopKey, string expectedAnswer)
        {
            var latest = TryResolveAutoRuleFallback(seller, buyer, question, shopKey,
                null, "final_send_recheck", null, false);
            return !string.IsNullOrWhiteSpace(latest)
                && string.Equals(BotOutboundMessageFormatter.StripAiMarker(latest),
                    BotOutboundMessageFormatter.StripAiMarker(expectedAnswer), StringComparison.Ordinal);
        }

        internal static bool IsV2OfflineFallbackCurrent(
            string seller, string buyer, string question, string shopKey,
            KnowledgeV2Decision approvedDecision, string expectedAnswer)
        {
            var latest = TryResolveV2OfflineFallback(seller, buyer, question, shopKey,
                approvedDecision, "final_send_recheck", false);
            return !string.IsNullOrWhiteSpace(latest)
                && string.Equals(BotOutboundMessageFormatter.EnsureAiMarker(latest),
                    BotOutboundMessageFormatter.EnsureAiMarker(expectedAnswer), StringComparison.Ordinal);
        }

        private static string TryResolveV2OfflineFallback(
            string seller,
            string buyer,
            string question,
            string shopKey,
            KnowledgeV2Decision approvedDecision,
            string reason,
            bool recordProvenance = true)
        {
            // This fallback is deliberately V2-only and never opens another
            // knowledge store. It is available only when the V2 runtime
            // already authorized a direct answer before the AI call began.
            if (approvedDecision == null || !approvedDecision.CanDirectReply
                || string.IsNullOrWhiteSpace(approvedDecision.Answer)
                || !string.IsNullOrWhiteSpace(approvedDecision.ConditionalAdviceKey)
                || string.IsNullOrWhiteSpace(shopKey))
                return string.Empty;

            try
            {
                var shop = ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
                if (shop == null || !shop.HasStableSellerId
                    || !string.Equals(shop.ShopKey, shopKey.Trim(), StringComparison.Ordinal)
                    || !string.Equals(shop.SellerNick, (seller ?? string.Empty).Trim(), StringComparison.Ordinal))
                    return string.Empty;

                using (ShopSettingsScope.Enter(shop))
                {
                    if (!KnowledgeEngineV2Service.IsEnabled(seller)
                        || !KnowledgeEngineV2Service.IsSnapshotReady(seller))
                        return string.Empty;

                    // A reception step may have advanced since the original decision.
                    var authority = CommerceReplyAuthorityService.Evaluate(seller, buyer, question, shopKey);
                    if (!authority.AllowLocalTerminalReply
                        || ConversationProgressGuardService.RequiresContextualHandling(authority.ConversationState))
                        return string.Empty;

                    var priorMatch = approvedDecision.SelectedMatch;
                    if (priorMatch == null || priorMatch.Record == null
                        || string.IsNullOrWhiteSpace(priorMatch.Record.Id))
                        return string.Empty;

                    // Re-run the exact same V2 query after the outage is known. Use
                    // the original V2 query text rather than the AI-normalized prompt
                    // question, so the same approved alias/intent is evaluated again.
                    var v2Question = approvedDecision.Query == null
                        || string.IsNullOrWhiteSpace(approvedDecision.Query.Original)
                            ? question
                            : approvedDecision.Query.Original;
                    var latest = KnowledgeEngineV2Service.Resolve(seller, buyer, v2Question);
                    if (latest == null || !latest.CanDirectReply
                        || !string.IsNullOrWhiteSpace(latest.ConditionalAdviceKey)
                        || !string.Equals(latest.Answer, approvedDecision.Answer, StringComparison.Ordinal))
                        return string.Empty;
                    var latestMatch = latest.SelectedMatch;
                    if (latestMatch == null || latestMatch.Record == null
                        || !string.Equals(latestMatch.Record.Id, priorMatch.Record.Id, StringComparison.Ordinal))
                        return string.Empty;

                    var persisted = KnowledgeEngineV2Repository.LoadCommittedRecord(seller, latestMatch.Record.Id);
                    if (persisted == null || !KnowledgeV2AuthorityPolicy.IsProductionApproved(persisted)
                        || !string.Equals(persisted.Answer, latest.Answer, StringComparison.Ordinal)
                        || !KnowledgeEngineV2RuntimeBridge.IsSelectedKnowledgeCurrent(seller, shopKey, latest))
                        return string.Empty;

                    var answer = ReplyTranscriptSanitizer.Sanitize(latest.Answer);
                    answer = BotFeatureStore.ApplyOutputPolicy(answer);
                    if (string.IsNullOrWhiteSpace(answer)
                        || answer.StartsWith("错误：", StringComparison.Ordinal)
                        || ConversationContextStore.IsWithdrawnAnswer(seller, buyer, answer))
                        return string.Empty;

                    answer = BotMessageSuffixService.Apply(seller, answer);
                    if (!recordProvenance) return answer;
                    KnowledgeLearningService.RegisterAnswerSource(
                        seller, buyer, question, answer, "Knowledge V2 AI故障兜底");
                    MessageProcessingTraceService.RecordKnowledgeDecision(
                        seller, buyer, "AI上游不可用，使用已复核的Knowledge V2答案",
                        "source=KnowledgeV2; reason=" + (reason ?? string.Empty)
                            + "; knowledgeId=" + latestMatch.Record.Id,
                        latest.TotalMs, shopKey);
                    Log.Info("Knowledge V2 AI故障兜底成功: seller=" + seller
                        + ", buyer=" + buyer + ", reason=" + (reason ?? string.Empty)
                        + ", knowledgeId=" + latestMatch.Record.Id);
                    return answer;
                }
            }
            catch (Exception ex)
            {
                Log.Info("Knowledge V2 AI故障兜底未通过实时复核: seller=" + seller
                    + ", buyer=" + buyer + ", reason=" + (reason ?? string.Empty)
                    + ", error=" + ex.GetType().Name);
                return string.Empty;
            }
        }

        private static bool IsWorkerUnavailableError(string error)
        {
            error = (error ?? string.Empty).ToLowerInvariant();
            return error.Contains("no eligible worker")
                || error.Contains("no chrome extension is online")
                || error.Contains("no chrome extension online")
                || error.Contains("no worker is online")
                || error.Contains("no available worker")
                || error.Contains("worker unavailable")
                || error.Contains("worker not available")
                || error.Contains("worker capacity")
                || error.Contains("worker is disabled")
                || error.Contains("没有可用worker")
                || error.Contains("没有可用 worker")
                || error.Contains("没有可用的工作设备");
        }

        private static bool IsRetryableStreamError(string error)
        {
            error = (error ?? string.Empty).ToLowerInvariant();
            return IsWorkerUnavailableError(error)
                || error.Contains("http 408") || error.Contains("http 425")
                || error.Contains("http 429") || error.Contains("http 500")
                || error.Contains("http 502") || error.Contains("http 503")
                || error.Contains("http 504") || error.Contains("timeout")
                || error.Contains("timed out") || error.Contains("network")
                || error.Contains("connection") || error.Contains("temporarily")
                || error.Contains("socket") || error.Contains("远程主机")
                || error.Contains("网络") || error.Contains("连接");
        }

        private static async Task<string> StreamMessagesAsync(
            JArray messages,
            CancellationToken token,
            Action<string> partial)
        {
            var endpoints = AiEndpointStore.GetEnabledEndpoints();
            var errors = new List<string>();
            foreach (var endpoint in endpoints ?? new List<AiEndpointConfig>())
            {
                if (endpoint == null) continue;
                token.ThrowIfCancellationRequested();
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var result = await StreamOneAsync(endpoint, messages, token, partial);
                    BotRuntimeStats.RecordAiCall(
                        endpoint,
                        result.InputTokens,
                        result.OutputTokens,
                        result.Success,
                        result.LatencyMs,
                        result.Success ? "流式成功" : result.Error);
                    endpoint.LastLatencyMs = result.LatencyMs;
                    endpoint.LastStatus = result.Success ? "可用" : "失败：" + result.Error;
                    if (result.Success && !string.IsNullOrWhiteSpace(result.Answer))
                    {
                        var sanitized = ReplyTranscriptSanitizer.Sanitize(result.Answer);
                        if (!string.IsNullOrWhiteSpace(sanitized)) return sanitized;
                        errors.Add((endpoint.Name ?? "接口") + "：模型仅返回了内部时间线标签，已丢弃");
                        break;
                    }

                    var error = result.Error ?? "未知流式错误";
                    if (attempt < 2 && IsRetryableStreamError(error)
                        && (attempt == 0 || IsWorkerUnavailableError(error)))
                    {
                        var delayMs = attempt == 0 ? 450 : 8000;
                        Log.Info("Smart Reply上游瞬时错误，进行有界恢复重试: endpoint="
                            + (endpoint.Name ?? "接口") + ", attempt=" + (attempt + 2) + "/3"
                            + ", delayMs=" + delayMs + ", error=" + error);
                        await Task.Delay(TimeSpan.FromMilliseconds(delayMs), token).ConfigureAwait(false);
                        continue;
                    }
                    errors.Add((endpoint.Name ?? "接口") + "：" + error);
                    break;
                }
            }

            token.ThrowIfCancellationRequested();
            try
            {
                StructuredChatResult fallback = null;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    // The linked generation token remains the real deadline. Passing the same total
                    // budget here prevents CallStructuredChat from creating a shorter second window;
                    // whatever time was already spent streaming is automatically subtracted by token.
                    fallback = await Task.Run(
                        () => MyOpenAI.CallStructuredChat(
                            messages,
                            220,
                            0.15,
                            BuyerStreamingReplyPipeline.TotalAiBudgetSeconds,
                            token,
                            true),
                        token);
                    if (fallback != null && fallback.Success && !string.IsNullOrWhiteSpace(fallback.Answer))
                    {
                        var sanitized = ReplyTranscriptSanitizer.Sanitize(fallback.Answer);
                        if (!string.IsNullOrWhiteSpace(sanitized)) return sanitized;
                        errors.Add("非流式兜底仅返回了内部时间线标签，已丢弃");
                        break;
                    }
                    var fallbackError = fallback == null ? "非流式兜底无结果" : fallback.Error;
                    if (attempt < 2 && IsRetryableStreamError(fallbackError)
                        && (attempt == 0 || IsWorkerUnavailableError(fallbackError)))
                    {
                        errors.Add("非流式兜底：" + fallbackError);
                        var delayMs = attempt == 0 ? 450 : 8000;
                        Log.Info("非流式兜底检测到上游容量暂不可用，等待后再次尝试: attempt="
                            + (attempt + 2) + "/3, delayMs=" + delayMs + ", error=" + fallbackError);
                        await Task.Delay(TimeSpan.FromMilliseconds(delayMs), token).ConfigureAwait(false);
                        continue;
                    }
                    if (!string.IsNullOrWhiteSpace(fallbackError)) errors.Add(fallbackError);
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }

            Log.Error("流式AI接口全部失败：" + string.Join("；", errors));
            return string.Empty;
        }

        private static async Task<StreamResult> StreamOneAsync(
            AiEndpointConfig endpoint,
            JArray messages,
            CancellationToken token,
            Action<string> partial)
        {
            var sw = Stopwatch.StartNew();
            var payload = new JObject
            {
                ["model"] = endpoint.TextModel,
                ["messages"] = messages,
                ["temperature"] = 0.15,
                ["max_tokens"] = 220,
                ["stream"] = true,
                // The proxy uses this budget to select the provider-specific stream deadline.
                ["timeout_seconds"] = BuyerStreamingReplyPipeline.TotalAiBudgetSeconds
            };
            var payloadText = payload.ToString(Newtonsoft.Json.Formatting.None);

            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Post, NormalizeUrl(endpoint.BaseUrl)))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.ApiKey);
                    request.Headers.TryAddWithoutValidation("Accept", "text/event-stream, application/json");
                    request.Headers.TryAddWithoutValidation("User-Agent", "qianniu-bot/" + Bot.UpdateNs.BotUpdateService.CurrentVersion);
                    request.Content = new StringContent(payloadText, Encoding.UTF8, "application/json");

                    using (var response = await Http.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        token))
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            var failedBody = await ReadResponseBodyAsync(response.Content, token);
                            return Fail(sw, payloadText, "HTTP " + (int)response.StatusCode + " " + Short(failedBody, 300));
                        }

                        var mediaType = response.Content.Headers.ContentType == null
                            ? string.Empty
                            : (response.Content.Headers.ContentType.MediaType ?? string.Empty);
                        if (mediaType.IndexOf("text/event-stream", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            var body = await ReadResponseBodyAsync(response.Content, token);
                            var answer = ExtractNormalAnswer(body);
                            if (string.IsNullOrWhiteSpace(answer))
                            {
                                return Fail(sw, payloadText, "接口未返回可解析的流式或普通答案");
                            }
                            return Ok(sw, payloadText, answer);
                        }

                        using (var stream = await response.Content.ReadAsStreamAsync())
                        using (var reader = new StreamReader(stream, Encoding.UTF8))
                        {
                            var buffer = new StringBuilder();
                            Task<string> pendingRead = null;
                            // One cancellation waiter for the entire stream. The old
                            // 120ms polling allocated a new timer/task roughly 500x
                            // per minute per stalled stream, even with no SSE input.
                            var cancelled = Task.Delay(Timeout.Infinite, token);
                            var lastPreviewAt = DateTime.MinValue;
                            var lastPreviewLength = 0;

                            while (true)
                            {
                                token.ThrowIfCancellationRequested();
                                if (pendingRead == null) pendingRead = reader.ReadLineAsync();
                                var completed = await Task.WhenAny(pendingRead, cancelled);
                                if (completed != pendingRead)
                                {
                                    token.ThrowIfCancellationRequested();
                                    throw new OperationCanceledException(token);
                                }

                                var line = await pendingRead;
                                pendingRead = null;
                                if (line == null) break;
                                line = line.Trim();
                                if (line.Length == 0 || !line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                                var data = line.Substring(5).Trim();
                                if (data == "[DONE]") break;

                                string delta;
                                if (!TryExtractDelta(data, out delta) || string.IsNullOrEmpty(delta)) continue;
                                buffer.Append(delta);
                                if (partial != null
                                    && (buffer.Length - lastPreviewLength >= 8
                                        || DateTime.Now - lastPreviewAt >= TimeSpan.FromMilliseconds(180)))
                                {
                                    lastPreviewAt = DateTime.Now;
                                    lastPreviewLength = buffer.Length;
                                    partial(buffer.ToString());
                                }
                            }

                            var answer = buffer.ToString().Trim();
                            if (string.IsNullOrWhiteSpace(answer))
                            {
                                return Fail(sw, payloadText, "流已结束但没有收到文本内容");
                            }
                            if (partial != null) partial(answer);
                            return Ok(sw, payloadText, answer);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The caller's generation token is the only client-side timeout owner.
                throw;
            }
            catch (Exception ex)
            {
                return Fail(sw, payloadText, ex.Message);
            }
        }

        private static async Task<string> ReadResponseBodyAsync(HttpContent content, CancellationToken token)
        {
            if (content == null) return string.Empty;
            token.ThrowIfCancellationRequested();
            using (var stream = await content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                var result = new StringBuilder();
                var buffer = new char[4096];
                Task<int> pendingRead = null;
                var cancelled = Task.Delay(Timeout.Infinite, token);
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (pendingRead == null) pendingRead = reader.ReadAsync(buffer, 0, buffer.Length);
                    var completed = await Task.WhenAny(pendingRead, cancelled).ConfigureAwait(false);
                    if (completed != pendingRead)
                    {
                        token.ThrowIfCancellationRequested();
                        throw new OperationCanceledException(token);
                    }

                    var read = await pendingRead.ConfigureAwait(false);
                    pendingRead = null;
                    if (read <= 0) break;
                    result.Append(buffer, 0, read);
                }
                return result.ToString();
            }
        }

        private static bool TryExtractDelta(string data, out string delta)
        {
            delta = string.Empty;
            try
            {
                var json = JObject.Parse(data);
                var token = json["choices"]?[0]?["delta"]?["content"]
                    ?? json["choices"]?[0]?["text"]
                    ?? json["choices"]?[0]?["message"]?["content"];
                if (token == null) return false;
                delta = token.Type == JTokenType.String
                    ? token.ToString()
                    : token.ToString(Newtonsoft.Json.Formatting.None);
                return !string.IsNullOrEmpty(delta);
            }
            catch
            {
                return false;
            }
        }

        private static string ExtractNormalAnswer(string body)
        {
            try
            {
                var json = JObject.Parse(body ?? string.Empty);
                var token = json["choices"]?[0]?["message"]?["content"]
                    ?? json["choices"]?[0]?["text"];
                return token == null ? string.Empty : token.ToString().Trim();
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string BuildSystemPrompt(string configured)
        {
            try
            {
                if (BuildSystemPromptMethod != null)
                {
                    var value = BuildSystemPromptMethod.Invoke(null, new object[] { configured });
                    if (value != null) return Convert.ToString(value);
                }
            }
            catch
            {
            }
            return string.IsNullOrWhiteSpace(configured)
                ? "你是淘宝店铺客服助手。只回复买家当前问题，语气简短自然，不得编造价格、库存、物流、订单状态。"
                : configured.Trim();
        }

        private static JObject Message(string role, string content)
        {
            return new JObject
            {
                ["role"] = role,
                ["content"] = content ?? string.Empty
            };
        }

        private static HttpClient CreateHttpClient()
        {
            var http = new HttpClient();
            http.Timeout = Timeout.InfiniteTimeSpan;
            return http;
        }

        private static string NormalizeUrl(string baseUrl)
        {
            baseUrl = (baseUrl ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = "https://api.openai.com/v1";
            baseUrl = baseUrl.TrimEnd('/');
            return baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                ? baseUrl
                : baseUrl + "/chat/completions";
        }

        private static StreamResult Ok(Stopwatch sw, string payload, string answer)
        {
            sw.Stop();
            return new StreamResult
            {
                Success = true,
                Answer = answer,
                LatencyMs = sw.ElapsedMilliseconds,
                InputTokens = EstimateTokens(payload),
                OutputTokens = EstimateTokens(answer)
            };
        }

        private static StreamResult Fail(Stopwatch sw, string payload, string error)
        {
            sw.Stop();
            return new StreamResult
            {
                Success = false,
                Error = Short(error, 500),
                LatencyMs = sw.ElapsedMilliseconds,
                InputTokens = EstimateTokens(payload)
            };
        }

        private static int EstimateTokens(string value)
        {
            return string.IsNullOrEmpty(value) ? 0 : Math.Max(1, value.Length / 2);
        }

        private static string Short(string value, int max)
        {
            value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return value.Length <= max ? value : value.Substring(0, max) + "...";
        }
    }
}
