from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_send_watchdog_requires_real_shop_seller_echo_and_queues_ai_report():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    assert "HasRecentBotEcho" in source
    assert "SendFailureAnomalyService.Queue" in source
    assert "答案已经生成并进入自动发送流程" in source
    assert "VerifyDelayMilliseconds = 9000" in source
    assert "Pending.TryAdd(pending.Id, pending)" in source
    assert "public static void OnBuyerMessageObserved" in source
    observe_start = source.index("public static void OnBuyerMessageObserved")
    observe_end = source.index("public static bool ExpectDelivery", observe_start)
    assert "Pending.TryRemove" not in source[observe_start:observe_end]
    assert "pending.Shop.ShopKey" in source
    assert "FindQn(pending.Shop, pending.Seller)" in source
    assert "Pending.TryRemove(pending.Id" in source


def test_watchdog_recovery_retries_missing_shop_bindings_with_bounded_indexed_scans():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    recovery = source[
        source.index("private static void EnsureRecovered"):
        source.index("public static void InitializeForApp")
    ]
    assert "IX_SendDeliveryWatchdogPending_Active" in source
    assert "where Terminal=0 order by UpdatedAtTicks desc" in recovery
    assert "_lastRecoveryAttemptUtcTicks" in recovery
    assert "RecoveryRetryIntervalTicks" in recovery
    assert "Interlocked.CompareExchange(ref _lastRecoveryAttemptUtcTicks" in recovery
    assert "if (!unresolved) Volatile.Write(ref _recoveryLoaded, 1);" in recovery


def test_unknown_qianniu_version_cannot_fall_into_smart_tip_false_success_path():
    monitor = read("src/Bot/ChromeNs/QnRuntimeSafetyMonitor.cs")
    assert 'qn.QnVersion = "999.999.999N"' in monitor
    assert "禁止误走SendSmartTipMsg" in monitor
    assert "Version.TryParse" in monitor


def test_same_buyer_lane_keeps_one_queue_owner_but_does_not_block_new_turns_on_slow_ai():
    source = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    lane = source[source.index("private async Task RunAsync"):source.index("private async Task ProcessPreMergeAsync")]

    # One actor still owns PendingRules/Items and is the only place that creates a detached burst.
    assert "state.PendingRules.Enqueue(item)" in source
    assert "var dispatchedItems = state.Items.ToList();" in lane
    assert "state.Items.Clear();" in lane
    assert "StartOwnedDispatch(key, state, burst, lease);" in lane
    assert "await DispatchScopedAsync(burst, lease)" not in lane

    # In-flight generations are tracked by that same state instead of creating a second buyer owner.
    assert "HashSet<Task> InFlightDispatches" in source
    assert "state.InFlightDispatches.Add(task);" in source
    assert "state.InFlightDispatches.Remove(task);" in source
    assert "state.InFlightDispatches.Count == 0" in source
    assert "RetireStateLocked" in source
    assert "state.Retired" in source

    # Generation cancellation releases coordinator ownership even when an upstream task ignores cancellation.
    dispatch = source[source.index("private async Task DispatchOwnedAsync"):source.index("private void OnOwnedDispatchCompleted")]
    assert "Task.WhenAny(dispatchTask, cancelledTask)" in dispatch
    assert "底层非协作任务如继续运行也不再拥有发送/终态资格" in dispatch
    assert "FinalizeReplyOutcome(burst, lease);" in dispatch
    assert "return !state.Retired" in source
    assert "state.HardCancelVersion == capturedHardCancelVersion" in source


def test_human_seller_reply_is_observed_without_invalidating_bot_generation():
    monitor = read("src/Bot/ChromeNs/QnRuntimeSafetyMonitor.cs")
    bridge = read("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")
    agent = read("src/Bot/ChromeNs/BuyerSessionAgent.cs")
    progress = read("src/Bot/ChromeNs/ResponseProgressTracker.cs")
    learning = read("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")

    assert "ResponseProgressTracker.MarkManualIntervention(seller, buyer, text, shopKey);" in bridge
    assert "BotActivityCoordinator.MarkHumanInteraction(" in bridge
    assert "MessageProcessingTraceService.RecordManualObservation" not in learning
    assert "result.Accepted && !result.Duplicate && !result.StaleAgainstLatestBuyer" in bridge
    assert "ResponseProgressTracker.MarkManualIntervention" not in monitor
    assert "qn.CancelActiveBuyerGeneration" not in monitor
    assert "kind != BuyerSessionEventKind.SellerHumanReply" in agent
    assert "Bot仍按原任务发送" not in progress
    assert "不阻止Bot本轮自动答复" in progress
    assert "不阻止Bot继续完成本轮自动答复" in progress
    manual_start = progress.index("public static void MarkManualIntervention")
    manual_end = progress.index("public static void ObserveNewBuyerTurn", manual_start)
    assert "SendDeliveryWatchdog.CancelConversation" not in progress[manual_start:manual_end]
    assert "Entries.TryRemove" not in progress[manual_start:manual_end]
    assert "ObserveManualReplyForLearning" in learning
    gate = pipeline[
        pipeline.index("public static bool ShouldSend("):
        pipeline.index("internal static class ShopScopedReplyCircuitBreaker")
    ]
    assert "SellerHumanReply" not in gate
    assert "newerBuyer.Any(x => IsSupersedingBuyerMessage(x.Text))" in gate


def test_buyer_session_runtime_bridge_uses_send_ledger_as_only_echo_authorship_source():
    bridge = read("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")
    watchdog = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    assert "SendDeliveryWatchdog.ConfirmObservedSellerEcho(seller, buyer, text, shopKey, message, receivedAt)" in bridge
    assert "IsRecentBotEcho" not in bridge
    assert "qn.Rpa == null || string.IsNullOrWhiteSpace(qn.Rpa.LastSetPlainText)" not in bridge
    assert "SellerBotEcho" in bridge and "SellerHumanReply" in bridge
    assert "eventMessageKey" in bridge
    assert "RecordObservedSellerMessage(" in bridge
    assert "KnownBotAnswers" in watchdog
    assert "ConfirmDelivery" in watchdog
    assert "IsKnownBotAnswer" in watchdog


def test_progress_cards_are_isolated_per_turn_without_cancelling_previous_generation():
    source = read("src/Bot/ChromeNs/ResponseProgressTracker.cs")
    assert "ConcurrentDictionary<string, string> CurrentTurns" in source
    assert "AsyncLocal<string> OperationTurnKey" in source
    assert "#turn:" in source
    assert "PromoteCurrentTurn" in source
    assert "ConsolidatePendingBurstEntries" in source
    assert "上一条Bot任务继续独立处理，发送前会再次检查相关性" in source
    assert "该条消息已合并到同一轮连续消息中" in source
    assert "ResolveTerminalTurnKey" in source
    assert "ScopeKey(seller, shopKey)" in source
    manual_start = source.index("public static void MarkManualIntervention")
    manual_end = source.index("public static void ObserveNewBuyerTurn", manual_start)
    assert "TryRemoveTurn" not in source[manual_start:manual_end]
    assert "RecordCancellation" not in source


def test_text_ai_pipeline_has_one_total_budget_and_terminal_trace_paths():
    source = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    trace = read("src/Bot/ChromeNs/MessageProcessingTraceService.cs")
    assert "internal const int TotalAiBudgetSeconds = 120;" in source
    assert "generationCts.CancelAfter(TimeSpan.FromSeconds(TotalAiBudgetSeconds));" in source
    assert "StreamPhaseBudgetSeconds" not in source
    assert "StructuredFallbackSeconds" not in source
    assert "timeoutCts" not in source
    assert "ResponseProgressTracker.Fail" in source
    assert "ResponseProgressTracker.Cancel" in source
    assert "RecordKnowledgeDecision" in source
    assert "RecordAiFallbackStarted" in source
    assert "knowledge_decision" in trace
    assert "ai_fallback_started" in trace
    assert "processing_cancelled" in trace


def test_manual_answer_comparison_only_upgrades_safe_high_confidence_knowledge():
    source = read("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    assert "CompareManualAnswerAsync" in source
    assert "KnowledgeEngineV2Semantics.TextSimilarity" in source
    assert "similarity >= 0.92" in source
    assert "confidence < 0.95" in source
    assert "ContainsUnsafeManualLearning" in source
    assert "KnowledgeEngineV2Repository.TrySaveReviewedDirectAnswer(" in source
    assert "TryResolveManualEvidenceMessageIds(" in source
    assert "QueueManualAnswerComparison(" in source
    assert "buyerMessageId, humanMessageId" in source
    assert "seller, question, manualAnswer" in source
    assert "should_learn" in source
    assert "人工答案优先级高于Bot，但不能因为措辞不同就修改知识" in source


def test_buyer_session_agent_keeps_parallel_generations_alive_until_explicit_invalidation():
    source = read("src/Bot/ChromeNs/BuyerSessionAgent.cs")
    burst = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    observe_start = source.index("public BuyerSessionAgentObservation ObserveBuyerMessage")
    record_start = source.index("public BuyerSessionEventResult RecordEvent", observe_start)
    observe = source[observe_start:record_start]
    assert "ActiveGenerations" in observe
    assert "previous.Cancel()" not in observe
    assert "SupersededPreviousGeneration = false" in observe
    assert 'superseded=False' in observe
    assert "independentGeneration=True" in observe
    assert "state.ActiveGenerations.TryGetValue(generation" in source
    assert "kind != BuyerSessionEventKind.SellerHumanReply" in source
    assert "public void CancelAll" in source
    assert "CompleteMergedAwayGenerations" in burst
    assert "coalesced_into_generation_" in burst
    assert "_sessionAgent.CancelAll(seller, buyer, reason, shopKey)" in burst


def test_answer_context_menu_has_copy_action():
    source = read("src/Bot/AssistWindow/Widget/Robot/CtlConversation.xaml.cs")
    assert 'new MenuItem { Header = "复制" }' in source
    assert "Clipboard.SetText(_answer ?? string.Empty);" in source


def test_all_generated_bot_text_replies_get_idempotent_ai_marker():
    formatter = read("src/Bot/ChromeNs/ReplyDeduplicationService.cs")
    qn = read("src/Bot/ChromeNs/QN.cs")
    order = read("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    flow_test = read("src/Bot/ChromeNs/BotFlowTestService.cs")

    assert 'public const string AiMarker = "[AI]";' in formatter
    assert "BotOutboundMessageFormatter.EnsureAiMarker(candidateAnswer)" in formatter
    assert "value.EndsWith(AiMarker, StringComparison.OrdinalIgnoreCase)" in formatter
    assert "BotOutboundMessageFormatter.StripAiMarker(value)" in formatter
    assert qn.count("ReplyDeduplicationService.EnsureDistinct(") >= 2
    assert "BotMessageSuffixService.Apply(plan.Seller, outboundText)" in order
    assert "BotOutboundMessageFormatter.EnsureAiMarker(" in flow_test


def test_control_plane_runtime_guard_is_installed_and_packaged():
    bootstrap = read("services/api-control-plane/bootstrap.py")
    dockerfile = read("services/api-control-plane/Dockerfile")
    guard = read("services/api-control-plane/runtime_routing_guard.py")
    assert "runtime_routing_guard.install(control_plane)" in bootstrap
    assert "runtime_routing_guard.py" in dockerfile
    assert "RUNTIME_TOTAL_BUDGET_SECONDS" in guard
    assert "RUNTIME_ATTEMPT_TIMEOUT_SECONDS" in guard
    assert "Interleave providers, models and protocols" in guard
    assert "for provider, models, protocols_by_model in prepared" in guard

def test_manual_reply_is_observed_without_blocking_auto_send_or_other_buyer_generations():
    agent = read("src/Bot/ChromeNs/BuyerSessionAgent.cs")
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    learning = read("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    gate = pipeline[
        pipeline.index("public static bool ShouldSend("):
        pipeline.index("internal static class ShopScopedReplyCircuitBreaker")
    ]
    record = agent[
        agent.index("public BuyerSessionEventResult RecordEvent"):
        agent.index("public void Cancel(", agent.index("public BuyerSessionEventResult RecordEvent"))
    ]

    assert "kind != BuyerSessionEventKind.SellerHumanReply" in record
    assert "cancelCurrentGeneration" in record
    assert "SellerHumanReply" not in gate
    assert "newerHuman" not in gate
    assert "humanEchoes" not in gate
    assert "newerBuyer.Any(x => IsSupersedingBuyerMessage(x.Text))" in gate
    assert "TryBlockForManualReply" not in learning
    assert "SendDeliveryWatchdog.MarkManualTakeover" not in learning


def test_manual_takeover_is_rechecked_at_each_last_mile_send_path():
    qnrpa = read("src/Bot/ChromeNs/QNRpa.cs")
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    open_send = qnrpa[qnrpa.index("private async Task<bool> OpenAndSendText"):]
    native_method = native[
        native.index("private async Task<bool> TrySendTextNativeFirstAsync"):
        native.index("private bool TryStopForLateSellerEchoBeforeFallback")
    ]

    assert "Action manualReplyObserver = () =>" in open_send
    assert "manualReplyObserver();" in open_send
    assert "sendResult = await TrySendTextNativeFirstAsync(\n                    buyer, text, sendStart, shopKey, watchdogId, manualReplyObserver, mayWrite, recordPhysicalAttempt, cancellationToken)" in open_send
    guard = open_send.split("Func<bool> mayWrite = () =>", 1)[1].split("Action manualReplyObserver", 1)[0]
    assert "cancellationToken.IsCancellationRequested" in guard
    assert "return VerifyAnswerFreshness(" in guard
    assert '"发送前答案时效检查", preSendGuard' in guard
    assert "Action manualReplyObserver, Func<bool> preSendGuard" in native_method
    assert "TryTriggerSendViaCdpDomAsync(" in native_method and "preSendGuard" in native_method
    assert "physicalSendGuard, buyer, text, shopKey, watchdogId, attempt => { hwndAttempt = attempt; recordPhysicalAttempt?.Invoke(attempt); },\n                    cancellationToken)" in native_method
    assert "TryInvokeCachedSendButtonNow(physicalSendGuard, currentShopKey =>" in native_method
    assert "manualTakeoverCheck" not in native_method
    assert "manualTakeoverCheck" not in open_send


def test_manual_takeover_marks_pending_delivery_and_suppresses_only_unsubmitted_failure_alerts():
    watchdog = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    method = watchdog[
        watchdog.index("public static int MarkManualTakeover"):
        watchdog.index("public static int CancelConversation")
    ]
    activation = watchdog[
        watchdog.index("private static bool Activate"):
        watchdog.index("public static bool ConfirmDelivery")
    ]

    assert "public int SupersededByManual;" in watchdog
    assert "Interlocked.Exchange(ref pending.SupersededByManual, 1);" in method
    assert method.index("Interlocked.Exchange(ref pending.SupersededByManual, 1);") < method.index("lock (pending.Sync)")
    assert "If the watchdog has not yet sampled terminal state" in method
    assert "if (!PersistPending(pending))" in method
    assert "SchedulePendingPersistenceRetry(pending);" in method
    assert "人工接管已在内存中生效，但持久化尚未确认" in method
    assert "人工接管状态检查点多次持久化失败" in watchdog
    assert "ManualTakeoverPersisted = row.SupersededByManual != 0 ? 1 : 0" in watchdog
    assert "Interlocked.Exchange(ref pending.ManualTakeoverPersisted, 0);" in method
    assert "Interlocked.Exchange(ref pending.ManualTakeoverPersisted, 1);" in watchdog
    assert "supersededByManual && !manualTakeoverPersisted" in activation
    assert "deferDelay = 1500;" in activation
    suppressed = activation.index("submissionTicks <= 0")
    assert "supersededByManual = Interlocked.CompareExchange(ref pending.SupersededByManual, 0, 0) != 0;" in activation
    assert "&& supersededByManual && !manualTakeoverPersisted)" in activation[suppressed:suppressed + 500]
    assert suppressed < activation.index("if (supersededByManual)")
    assert "if (delivered || submissionTicks > 0)" not in activation


def test_manual_takeover_bypass_is_consumed_once_and_shared_across_final_send_checks():
    learning = read("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    qnrpa = read("src/Bot/ChromeNs/QNRpa.cs")
    observer = learning[
        learning.index("public static void ObserveManualReplyForLearning("):
        learning.index("public static bool TryTakeSendBlock(")
    ]
    assert "ManualBypass.TryRemove(sendKey, out bypassUntil)" in observer
    assert "AllowNextManualSend(string seller, string buyer, string answer)" in learning
    assert "ManualBypass[SendKey(seller, buyer, answer)]" in learning
    assert "ObserveManualReplyForLearning(_qn, buyer, text, shopKey)" in qnrpa
    assert "TryCancelForManualTakeover" not in qnrpa


def test_final_reply_relevance_gate_fails_closed_when_timeline_or_event_read_fails():
    source = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    method = source[
        source.index("public static bool ShouldSend("):
        source.index("internal static class ShopScopedReplyCircuitBreaker")
    ]
    catch = method[method.index("catch (Exception)"):]

    assert "ConversationContextStore.GetRecentTurns" in method
    assert "new BuyerSessionAgent().GetSnapshot" not in method
    assert "GetConfiguredSuffixForGate(seller, shopKey)" not in method
    assert "发送前无法确认买家最新消息状态，已阻止可能过期的自动回复" in catch
    assert "Log.ErrorWithMaxCount" in catch
    assert "return false;" in catch
    assert "return true;" not in catch


def test_text_reply_rechecks_buyer_turn_supersession_after_delay_immediately_before_send():
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    start = pipeline.index("private static async Task ProcessTextBurstStreamingAsync")
    end = pipeline.index("private static bool IsLocalKnowledgeDirectAnswerSource", start)
    method = pipeline[start:end]
    delay_gate = method.index("await Task.Delay(TimeSpan.FromSeconds(directDelaySeconds)")
    final_gate = method.index("ParallelReplyRelevanceGate.ShouldSend(", delay_gate)
    assert delay_gate < final_gate
    assert final_gate < method.index('lease.MarkSending("streaming_send_started")')
    assert method.index('lease.MarkSending("streaming_send_started")') < method.index("qn.SendTextWithRetryAsync(")
    assert "streaming_final_relevance_suppressed" in method


def test_vision_reply_rechecks_buyer_turn_supersession_and_records_send_terminal_state():
    qn = read("src/Bot/ChromeNs/QN.cs")
    start = qn.index("private async Task ProcessVisionBurstAsync")
    end = qn.index("private void AddSkippedConversation", start)
    method = qn[start:end]
    assert "ParallelReplyRelevanceGate.ShouldSend(" in method
    send_call = method.index("SendTextWithRetryAsync(")
    assert method.index("ParallelReplyRelevanceGate.ShouldSend(") < method.index(
        'lease.MarkSending("vision_send_started")'
    ) < send_call
    assert "burst.BuyerNick, answer, 1, lease.CancellationToken, visionPreSendGuard" in method[
        send_call:method.index(");", send_call) + 2
    ]
    assert "vision_final_relevance_suppressed" in method
    assert 'lease.MarkCompleted("vision_send_completed")' in method
    assert 'lease.MarkFailed("vision_send_failed")' in method


def test_qn_rechecks_business_guard_after_send_lock_and_before_each_physical_attempt():
    qn = read("src/Bot/ChromeNs/QN.cs")
    start = qn.index("public async Task<bool> SendTextWithRetryAsync(")
    end = qn.index("private bool IsPreSendGuardSatisfied", start)
    method = qn[start:end]

    assert "Func<bool> preSendGuard = null" in method
    assert "SendTextWithRetryCoreAsync(buyer, segment, retryCount, cancellationToken,\n                            preSendGuard, onIndeterminate, segmentIndex == 0 ? onUiLeaseDeferred : null)" in method
    assert method.count("SendTextCoreAsync(buyer, text, preSendGuard, cancellationToken, bindDeliveryProof)") >= 2
    assert "await _sendGate.WaitAsync(cancellationToken)" in method
    assert method.index("EnsureActiveBuyerForSendAsync(buyer, cancellationToken)") < method.index(
        'IsPreSendGuardSatisfied(preSendGuard, "首次发送")'
    ) < method.index("var ok = await SendTextCoreAsync(buyer, text, preSendGuard, cancellationToken, bindDeliveryProof)")
    retry_start = method.index("var retry =")
    assert method.index("EnsureActiveBuyerForSendAsync(buyer, cancellationToken)", retry_start) < method.index(
        'IsPreSendGuardSatisfied(preSendGuard, "重试发送")', retry_start
    ) < method.index("ok = await SendTextCoreAsync(buyer, text, preSendGuard, cancellationToken, bindDeliveryProof)", retry_start)
    assert "复核发生异常，已按安全策略阻止发送" in qn


def test_text_and_vision_pipelines_pass_final_guards_into_the_serialized_send_path():
    text_pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    vision_pipeline = read("src/Bot/ChromeNs/VisionWithdrawalAwarePipeline.cs")

    text_send = text_pipeline[
        text_pipeline.index("Func<bool> preSendGuard = () =>"):
        text_pipeline.index("bool sendOk;", text_pipeline.index("Func<bool> preSendGuard = () =>"))
    ]
    assert "lease.IsCurrent" in text_send
    assert "ParallelReplyRelevanceGate.ShouldSend(" in text_send
    assert "ReceptionWorkflowRuntimeService.IsDecisionCurrent(workflowDecision)" in text_send
    assert "lease.CancellationToken, preSendGuard" in text_pipeline

    vision_send = vision_pipeline[
        vision_pipeline.index("Func<bool> preSendGuard = () =>"):
        vision_pipeline.index("bool sendOk;", vision_pipeline.index("Func<bool> preSendGuard = () =>"))
    ]
    assert "lifecycleLease.IsCurrent" in vision_send
    assert "VisionImageCacheService.IsWithdrawn(" in vision_send
    assert "latestWithdrawn && !hasFollowUpText" in vision_send
    assert "ParallelReplyRelevanceGate.ShouldSend(" in vision_send
    assert "ReceptionWorkflowRuntimeService.IsDecisionCurrent(workflowDecision)" in vision_send
    assert "lifecycleLease.CancellationToken, preSendGuard" in vision_pipeline


def test_final_guard_is_carried_to_the_last_moment_of_each_qianniu_physical_send_path():
    qn = read("src/Bot/ChromeNs/QN.cs")
    qnrpa = read("src/Bot/ChromeNs/QNRpa.cs")
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")

    assert "SendTextAsync(string buyer, string text, Func<bool> preSendGuard = null," in qn
    assert "return await rpa.SendTextWithDeliveryProofAsync(buyer, text, preSendGuard, cancellationToken, bindDeliveryProof)" in qn
    assert 'IsPreSendGuardSatisfied(preSendGuard, "旧版接口发送")' in qn
    assert "SendTextCoreAsync(buyer, text, preSendGuard, cancellationToken, bindDeliveryProof)" in qn
    assert "SendTextAsync(string buyer, string text, Func<bool> preSendGuard = null," in qnrpa
    assert "OpenAndSendText(buyer, text, shopKey, preSendGuard, cancellationToken, recordPhysicalAttempt)" in qnrpa
    assert "Action manualReplyObserver, Func<bool> preSendGuard" in native
    assert "CreatePhysicalSendFence(preSendGuard" in native
    assert "DispatchPhysicalSend(preSendGuard" in native
    assert "physicalSendGuard, buyer, text, shopKey, watchdogId, attempt => { hwndAttempt = attempt; recordPhysicalAttempt?.Invoke(attempt); },\n                    cancellationToken)" in native
    assert "TryInvokeCachedSendButtonNow(physicalSendGuard, currentShopKey =>" in native
    assert "MarkPhysicalSendStarted(" not in qnrpa
    assert "SellerNick, buyer, text, shopKey, watchdogId, out captured" in qnrpa
    assert "MarkPhysicalSendRejected(" not in native


def test_premerge_fixed_replies_recheck_buyer_turn_without_human_reply_suppression():
    source = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    fixed = source[
        source.index("private static async Task<CanonicalPreMergeOutcome> SendFixedAsync"):
        source.index("private static bool TryResolveOffHours")
    ]
    assert "ParallelReplyRelevanceGate.ShouldSend" in fixed
    assert "HasOnlyGreetingHumanReplies" not in fixed
    assert "skipFirstInquiryGreeting" not in fixed
    assert "qn.SendTextWithRetryAsync" in fixed

def test_failed_or_throwing_pre_send_guard_is_terminal_and_never_retried_as_transport_failure():
    qn = read("src/Bot/ChromeNs/QN.cs")
    helper = qn[
        qn.index("private bool IsPreSendGuardSatisfied"):
        qn.index("private bool IsCurrentShopScopeValidForSend")
    ]
    assert helper.count("rpa.SetSendCancellation(") == 2
    assert "会话或业务证据在" in helper
    assert "复核发生异常，已按安全策略阻止发送" in helper
    retry = qn[qn.index("public async Task<bool> SendTextWithRetryAsync"):qn.index("private bool IsPreSendGuardSatisfied")]
    assert 'IsPreSendGuardSatisfied(preSendGuard, "重试发送")' in retry
    assert "LastSendWasCancelled" in retry


def test_fixed_reply_guard_cancellation_is_not_reported_as_transport_failure():
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    method = coordinator[
        coordinator.index("private static async Task<CanonicalPreMergeOutcome> SendFixedAsync"):
        coordinator.index("private static bool TryResolveOffHours")
    ]
    assert "sendCancelled = !ok && qn.Rpa != null && qn.Rpa.LastSendWasCancelled;" in method
    assert "skipFirstInquiryGreeting" not in method
    assert "HasOnlyGreetingHumanReplies" not in method
    assert "ResponseProgressTracker.SuppressDeliveryExpectationKeepTurn(" not in method
    assert "固定回复发送前会话状态门禁取消" in method
    assert "CanonicalPreMergeOutcome.Cancelled" in coordinator
    assert "return ok\n                    ? CanonicalPreMergeOutcome.Consumed" in method

def test_canonical_premerge_cancelled_outcome_terminates_the_current_buyer_generation():
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    process = coordinator[
        coordinator.index("private async Task ProcessPreMergeAsync"):
        coordinator.index("private bool HasPendingBuyerMessages")
    ]
    assert "if (outcome == CanonicalPreMergeOutcome.Cancelled)" in process
    assert "BuyerSessionAgentState.Cancelled" in process
    assert '"canonical_pre_merge_cancelled"' in process

def test_legacy_qn_text_and_vision_fallback_paths_keep_last_mile_shop_scoped_guards():
    qn = read("src/Bot/ChromeNs/QN.cs")
    text_path = qn[
        qn.index("private async Task ProcessTextBurstAsync"):
        qn.index("private async Task ProcessVisionBurstAsync")
    ]
    vision_path = qn[
        qn.index("private async Task ProcessVisionBurstAsync"):
        qn.index("private void AddSkippedConversation")
    ]

    for region in (text_path, vision_path):
        assert "Func<bool>" in region
        assert "ParallelReplyRelevanceGate.ShouldSend(" in region
        assert "out latestReason, false, burst.ShopKey" in region
        assert "lease.CancellationToken, " in region
        assert "rpa.LastSendWasCancelled" in region
        assert "ResponseProgressTracker.Cancel(" in region
    assert "lease.MarkSending(\"legacy_text_send_started\")" in text_path
    assert "RememberDelivered(burst.SellerNick,burst.BuyerNick,answer,burst.ShopKey)" in "".join(qn.split())



def test_send_echo_confirmation_reads_replacement_qn_for_the_exact_shopkey():
    qn = read("src/Bot/ChromeNs/QN.cs")
    method = qn[qn.index("public bool HasRecentSellerEcho("):qn.index("internal DateTime LastSellerEchoTimeForShop")]
    assert "ShopSettingsScope.Current" in method
    assert "FindAuthoritativeShopSendOwner(shopKey)" in method
    assert "owner.HasRecentSellerEchoLocal(buyerNick, text, since, shopKey)" in method
    assert "HasRecentSellerEchoLocal(buyerNick, text, since, shopKey)" in method
    assert "echo.ShopKey, expectedShopKey, StringComparison.Ordinal" in method
    assert "QN.CurQN" not in method


def test_ambiguous_physical_send_is_non_retryable_and_keeps_delivery_watchdog():
    reliable = read("src/Bot/ChromeNs/QNRpa.ReliableSend.cs")
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    platform = read("src/Bot/ChromeNs/QNRpa.PlatformSendGuard.cs")
    qn = read("src/Bot/ChromeNs/QN.cs")

    assert "LastSendWasIndeterminate" in reliable
    assert "internal void SetSendIndeterminate(" in reliable
    assert "LastSendWasIndeterminate = false" in reliable
    assert "LastSendWasIndeterminate = true" in reliable
    assert "SetSendIndeterminate(\"CDP页面发送后会话复核\"" in native
    assert "SetSendIndeterminate(\"CDP页面发送按钮后确认\"" in native
    assert "SetSendIndeterminate(\"HWND安全消息后确认\"" in native
    assert "SetSendIndeterminate(\"安全UIA调用后确认\"" in native

    verify = platform[
        platform.index("private async Task<bool> WaitForTextSubmissionAcceptedAsync"):
        platform.index("private void ArmLateServiceAttitudeContinuationWatch")
    ]
    assert "SetSendIndeterminate(\"提交后店铺身份确认\"" in verify
    assert "SetSendIndeterminate(\"提交后会话确认\"" in verify
    assert "SendDeliveryWatchdog.CancelPending" not in verify

    send = qn[
        qn.index("public async Task<bool> SendTextWithRetryAsync"):
        qn.index("private async Task<bool> WaitForSellerEchoGraceAsync")
    ]
    initial = send.index("var ok = await SendTextCoreAsync(buyer, text, preSendGuard, cancellationToken, bindDeliveryProof);")
    initial_indeterminate = send.index("if (!ok && rpa.LastSendWasIndeterminate)", initial)
    retry_loop = send.index("for (var i = 0; !ok && i < retry; i++)", initial)
    retry_send = send.index("ok = await SendTextCoreAsync(buyer, text, preSendGuard, cancellationToken, bindDeliveryProof);", retry_loop)
    retry_indeterminate = send.index("if (!ok && rpa.LastSendWasIndeterminate)", retry_send)
    assert initial < initial_indeterminate < retry_loop
    assert retry_send < retry_indeterminate
    assert "WaitForSellerEchoGraceAsync(hasDeliveryProof, 2800, cancellationToken)" in send
    assert "保留SendDeliveryWatchdog等待提交/回显核验" in send


def test_legacy_text_send_failure_is_not_reported_as_completed_progress():
    qn = read("src/Bot/ChromeNs/QN.cs")
    method = qn.split("private async Task ProcessTextBurstAsync", 1)[1].split(
        "private async Task ProcessVisionBurstAsync", 1
    )[0]
    send = method.index("var sendOk = await SendTextWithRetryAsync(")
    terminal = method[method.index("if (sendCancelled)", send):]
    assert "else if (sendOk)" in terminal
    assert "ResponseProgressTracker.Complete(" in terminal
    assert "ResponseProgressTracker.Fail(" in terminal
    assert "文本答案已生成，但实际发送未确认：" in terminal
    assert terminal.index("else if (sendOk)") < terminal.index("ResponseProgressTracker.Complete(")
    assert terminal.index("ResponseProgressTracker.Complete(") < terminal.index("ResponseProgressTracker.Fail(")
    assert "var sendFailureReason = rpa == null" in method


def test_legacy_vision_send_failure_is_not_reported_as_completed_progress():
    qn = read("src/Bot/ChromeNs/QN.cs")
    method = qn.split("private async Task ProcessVisionBurstAsync", 1)[1].split(
        "private void AddSkippedConversation", 1
    )[0]
    send = method.index("sendOk = await SendTextWithRetryAsync(")
    terminal = method[method.index("if (sendCancelled)", send):]
    assert "else if (sendOk)" in terminal
    assert "ResponseProgressTracker.Complete(" in terminal
    assert "ResponseProgressTracker.Fail(" in terminal
    assert "视觉答案已生成，但实际发送未确认：" in terminal
    assert terminal.index("else if (sendOk)") < terminal.index("ResponseProgressTracker.Complete(")
    assert terminal.index("ResponseProgressTracker.Complete(") < terminal.index("ResponseProgressTracker.Fail(")
    assert "var sendFailureReason = rpa == null" in method


def test_active_streaming_smart_reply_does_not_mark_failed_send_as_completed():
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    start = pipeline.index("var sendCancelled = !sendOk && qn.Rpa != null && qn.Rpa.LastSendWasCancelled;")
    end = pipeline.index("private static bool IsLocalKnowledgeDirectAnswerSource", start)
    terminal = pipeline[start:end]
    assert "if (sendCancelled)" in terminal
    assert "ResponseProgressTracker.Cancel(" in terminal
    assert "if (sendOk)" in terminal
    assert "ResponseProgressTracker.Complete(" in terminal
    assert "ResponseProgressTracker.Fail(" in terminal
    assert "Smart Reply答案已生成，但实际发送未确认：" in terminal
    assert "var sendFailureReason = qn.Rpa == null" in terminal
    assert terminal.index("if (sendOk)") < terminal.index("ResponseProgressTracker.Complete(")
    assert terminal.index("ResponseProgressTracker.Complete(") < terminal.index("ResponseProgressTracker.Fail(")


def test_specialized_knowledge_and_vision_send_failures_do_not_complete_progress_cards():
    assert not (ROOT / "src/Bot/ChromeNs/KnowledgeMemoryEngine.cs").exists()
    v2 = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    vision = read("src/Bot/ChromeNs/VisionWithdrawalAwarePipeline.cs")

    v2_terminal = v2.split("var sendCancelled = !sendOk && qn.Rpa != null && qn.Rpa.LastSendWasCancelled;", 1)[1]
    assert "else if (sendOk)" in v2_terminal
    assert "ResponseProgressTracker.Fail(" in v2_terminal
    assert "Knowledge Engine V2答案已生成，但实际发送未确认：" in v2_terminal

    vision_main = vision.split("var sendCancelled = !sendOk && qn.Rpa != null && qn.Rpa.LastSendWasCancelled;", 1)[1].split(
        "private static async Task SendCacheMissFallbackAsync", 1
    )[0]
    assert "ResponseProgressTracker.Cancel(" in vision_main
    assert "if (sendOk)" in vision_main
    assert "ResponseProgressTracker.Complete(" in vision_main
    assert "ResponseProgressTracker.Fail(" in vision_main
    assert "图片撤回保护视觉答案已生成，但实际发送未确认：" in vision_main

    vision_fallback = vision.split("var sendCancelled = !sent && qn.Rpa != null && qn.Rpa.LastSendWasCancelled;", 1)[1].split(
        "private static bool TryRebindRecentCachedImage", 1
    )[0]
    assert "else if (sent)" in vision_fallback
    assert "ResponseProgressTracker.Fail(" in vision_fallback
    assert "图片缓存兜底回复发送未确认：" in vision_fallback


def test_withdrawn_image_vision_invalid_answer_fails_and_stale_sends_cancel_progress():
    vision = read("src/Bot/ChromeNs/VisionWithdrawalAwarePipeline.cs")
    invalid = vision.split('if (string.IsNullOrWhiteSpace(answer) || answer.StartsWith("错误：", StringComparison.Ordinal))', 1)[1].split(
        "if (!lifecycleLease.IsCurrent)", 1
    )[0]
    assert "ResponseProgressTracker.Fail(" in invalid
    assert "ResponseProgressTracker.Complete(" not in invalid

    primary_cancel = vision.split('if (lifecycleLease.IsCurrent) lifecycleLease.MarkFailed("vision_send_cancelled");', 1)[1].split(
        "var sendCancelled = !sendOk", 1
    )[0]
    assert "ResponseProgressTracker.Cancel(" in primary_cancel

    fallback_cancel = vision.split('if (lifecycleLease.IsCurrent) lifecycleLease.MarkFailed("vision_cache_miss_fallback_cancelled");', 1)[1].split(
        "var sendCancelled = !sent", 1
    )[0]
    assert "ResponseProgressTracker.Cancel(" in fallback_cancel


def test_bot_flow_test_generation_and_send_failures_are_not_marked_completed():
    source = read("src/Bot/ChromeNs/BotFlowTestService.cs")
    generation = source.split('if (string.IsNullOrWhiteSpace(generated)', 1)[1].split(
        'var outgoing = BotOutboundMessageFormatter.EnsureAiMarker', 1
    )[0]
    assert "ResponseProgressTracker.Fail(" in generation
    assert "ResponseProgressTracker.Complete(" not in generation
    assert "Bot真实流程测试答案生成失败：" in generation

    terminal = source.split("var sendCancelled = !sent && (sendException is OperationCanceledException", 1)[1].split(
        "Log.Info(\"Bot真实流程测试完成", 1
    )[0]
    assert "if (sendCancelled)" in terminal
    assert "ResponseProgressTracker.Cancel(" in terminal
    assert "else if (sent)" in terminal
    assert "ResponseProgressTracker.Complete(" in terminal
    assert "ResponseProgressTracker.Fail(" in terminal
    assert "Bot真实流程测试答案已生成，但实际发送未确认：" in terminal
    assert "var sendFailureReason = sendException != null" in terminal


def test_bot_flow_test_runs_generation_and_send_inside_the_verified_shop_scope_and_contains_exceptions():
    source = read("src/Bot/ChromeNs/BotFlowTestService.cs")
    generation = source.split("string generated;", 1)[1].split(
        "if (string.IsNullOrWhiteSpace(generated)", 1
    )[0]
    assert "using (ShopSettingsScope.Enter(shop))" in generation
    assert "await Task.Run(() => MyOpenAI.GetAnswer(" in generation
    assert "catch (Exception ex)" in generation
    assert "ResponseProgressTracker.Fail(" in generation

    send = source.split("var sent = false;", 1)[1].split(
        "var detail = sent", 1
    )[0]
    assert "using (ShopSettingsScope.Enter(shop))" in send
    assert "await qn.SendTextWithRetryAsync(candidate.Buyer, outgoing, 1)" in send
    assert "catch (Exception ex)" in send
    assert "sendException is OperationCanceledException" in send
    assert "sendFailureReason = sendException != null" in send


def test_bot_flow_test_reads_bot_master_switch_only_after_entering_verified_shop_scope():
    source = read("src/Bot/ChromeNs/BotFlowTestService.cs")
    shop = source.index("var qn = QN.FindExistingByShopKey(shopKey);")
    scope = source.index("using (ShopSettingsScope.Enter(shop, false))", shop)
    master = source.index("Params.Robot.CanUseRobotReal", scope)
    generation = source.index("using (ShopSettingsScope.Enter(shop))", master)
    assert shop < scope < master < generation
    assert "if (!Params.Robot.CanUseRobotReal)" in source
    assert "目标店铺的Bot总开关已停用" in source


def test_corpus_fence_rechecks_at_physical_dispatch_after_cdp_queue():
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    create = repo.split("internal static Func<Action, bool> CreateSendDispatchFence", 1)[1].split("internal static long GetCorpusVersion", 1)[0]
    assert create.index("Interlocked.Read(ref state.CorpusVersion)") < create.index("if (!validate())")
    assert create.index("Monitor.TryEnter(state.Sync, 250)") < create.index("state.CorpusVersion != version") < create.index("dispatch();", create.index("state.CorpusVersion != version"))
    assert "finally { Monitor.Exit(state.Sync); }" in create
    cdp = read("src/Bot/ChromeNs/CDPClient.cs")
    core = cdp.split("private async Task<string> SendExecuteAndWaitCoreAsync(", 1)[1].split("internal Task<string> EvaluateExpressionAsync", 1)[0]
    assert core.index("_executeGate.WaitAsync") < core.index("dispatchFence(send)") < core.index("Task.WhenAny")
    assert "__QNBOT_SEND_FENCE_REJECTED__" in core
    assert "return SendExecuteAndWaitCoreAsync(expression, description, dispatchFence: dispatchFence)" in core
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    assert "if (!domTriggered && (LastSendWasCancelled || LastSendWasIndeterminate || LastSendWasDeferred)) return false;" in native
    assert 'response.IndexOf("__QNBOT_DOM_SEND__:not_found"' in native


def test_rejected_dom_or_hwnd_attempt_must_persist_marker_reset_before_safe_fallback():
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    dom = native.split("if (!SendDeliveryWatchdog.TryResetRejectedPhysicalSend(physicalAttempt))", 1)[1].split(
        "Log.Info(\"CDP页面未发现可验证的独立发送按钮", 1
    )[0]
    hwnd = native.split("else if (!SendDeliveryWatchdog.TryResetRejectedPhysicalSend(physicalAttempt))", 1)[1].split(
        "Log.Info(\"HWND安全发送被Windows拒绝/失败", 1
    )[0]
    assert "SetSendIndeterminate(\"CDP页面未点击检查点撤销失败\"" in dom
    assert "禁止继续HWND/UIA回退" in dom
    assert "SetSendIndeterminate(\"HWND未投递检查点撤销失败\"" in hwnd
    assert "禁止UIA回退" in hwnd


def test_each_native_send_fallback_requires_durable_no_submission_proof():
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    dom = native.split('SetSendIndeterminate("CDP页面发送按钮后确认"', 1)[1].split(
        "var hwndPosted", 1
    )[0]
    hwnd = native.split('SetSendIndeterminate("HWND安全消息后确认"', 1)[1].split(
        "var safeUiaInvoked", 1
    )[0]
    uia = native.split('SetSendIndeterminate("安全UIA调用后确认"', 1)[1].split(
        "var uiResult", 1
    )[0]
    for branch, reset in ((dom, "TryResetRejectedPhysicalSend(domAttempt)"),
                          (hwnd, "TryResetRejectedPhysicalSend(hwndAttempt)"),
                          (uia, "TryResetRejectedPhysicalSend(uiaAttempt)")):
        assert "if (!SendDeliveryWatchdog." + reset + ")" in branch
        assert "SetSendIndeterminate(" in branch
        assert "ResetSendFailure();" in branch
        assert branch.index(reset) < branch.index("ResetSendFailure")


def test_late_seller_echo_is_rechecked_before_every_native_fallback():
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    helper = native.split("private bool TryStopForLateSellerEchoBeforeFallback(", 1)[1].split(
        "private bool IsExpectedShopSessionCurrent", 1
    )[0]
    assert "_qn.HasRecentBotEcho(buyer, text, sendStart)" in helper
    assert "TryAcceptCapturedSellerDelivery(attempt, buyer, stage)" in helper
    assert "MarkSubmissionAccepted(" not in helper
    assert "SetSendIndeterminate(" in helper
    assert "禁止继续物理回退" in helper
    for stage, reset in (("CDP页面发送回退前", "TryResetRejectedPhysicalSend(domAttempt)"),
                         ("HWND发送回退前", "TryResetRejectedPhysicalSend(hwndAttempt)"),
                         ("原生UIA发送回退前", "TryResetRejectedPhysicalSend(uiaAttempt)")):
        assert native.index(stage) < native.index(reset, native.index(stage))


def test_watchdog_recovery_activates_outside_store_lock_to_avoid_manual_takeover_deadlock():
    watchdog = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    recovery = watchdog[
        watchdog.index("private static void EnsureRecovered"):
        watchdog.index("public static void InitializeForApp")
    ]
    assert "var recoveries = new List<Tuple<PendingDelivery, int>>();" in recovery
    assert "recoveries.Add(Tuple.Create(pending, remaining));" in recovery
    assert "// Activate outside StoreSync" in recovery
    assert "foreach (var recovery in recoveries)" in recovery
    assert "if (Activate(recovery.Item1, recovery.Item2)) continue;" in recovery
    assert recovery.index("lock (StoreSync)") < recovery.index("// Activate outside StoreSync")
    assert "lock (pending.Sync)" in watchdog[watchdog.index("private static bool Activate"):watchdog.index("public static bool ConfirmDelivery")]



def test_stale_seller_echo_before_latest_buyer_turn_does_not_block_current_bot_send():
    qn = read("src/Bot/ChromeNs/QN.cs")
    learning = read("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    echo_lookup = qn[
        qn.index("internal bool TryGetRecentSellerEchoForLearning"):
        qn.index("private bool IsBuyerMessage", qn.index("internal bool TryGetRecentSellerEchoForLearning"))
    ]
    observer = learning[
        learning.index("public static void ObserveManualReplyForLearning("):
        learning.index("public static bool TryTakeSendBlock(")
    ]
    gate = pipeline[
        pipeline.index("public static bool ShouldSend("):
        pipeline.index("internal static class ShopScopedReplyCircuitBreaker")
    ]

    assert "public long SortValue;" in qn
    assert "SortValue = sourceSortValue" in qn
    assert "IncomingMessageSafety.GetSortValue(message)" in qn
    assert "out DateTime receivedAt, out long sourceSortValue" in qn
    assert "OrderByDescending(x => x.SortValue)" in echo_lookup
    assert "latestBuyerSnapshot.LastBuyerEventSortValue > sellerEchoSortValue" in observer
    assert "早于当前买家回合" in observer
    assert "SellerHumanReply" not in gate
    assert "newerBuyer.Any(x => IsSupersedingBuyerMessage(x.Text))" in gate
    assert "return true;" in gate


def test_current_human_seller_reply_is_observed_but_does_not_block_exact_pending_send():
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    gate = pipeline[
        pipeline.index("public static bool ShouldSend("):
        pipeline.index("internal static class ShopScopedReplyCircuitBreaker")
    ]
    assert "BuyerSessionEventKind.SellerHumanReply" not in gate
    assert "newerHuman" not in gate
    assert "humanEchoes" not in gate
    assert "人工客服已在本轮作出实质回复或无法确认仅为接待语，禁止重复回复" not in gate
    assert "newerBuyer.Any(x => IsSupersedingBuyerMessage(x.Text))" in gate
    assert "return true;" in gate




def test_live_and_recovered_buyer_ingress_share_one_shop_scoped_canonical_identity():
    context = read("src/Bot/ChromeNs/ConversationContextStore.cs")
    qn = read("src/Bot/ChromeNs/QN.cs")
    recovery = read("src/Bot/ChromeNs/QN.MessageRecovery.cs")
    agent = read("src/Bot/ChromeNs/BuyerSessionAgent.cs")
    bridge = read("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")
    tracker = read("src/Bot/ChromeNs/ResponseProgressTracker.cs")

    helper = context[
        context.index("internal static string RefreshAndRecordForIngress"):
        context.index("internal static bool RecordObservedSellerMessage")
    ]
    assert "RecordMessage(state, seller, buyer, message, messageText, fromHistory)" in helper
    assert "canonicalMessageKey = RecordMessage" in helper
    assert "if (!fromHistory && !string.IsNullOrWhiteSpace(ccode))" in helper

    live = qn[qn.index("var sellerNick = message.toid.nick;"):
              qn.index("private async Task ProcessBuyerBurstAsync")]
    recovered = recovery[
        recovery.index("var messageKey = IncomingMessageSafety.BuildMessageKey(message, messageText);"):
        recovery.index("private static bool IsPotentialRecoveredOrderCard")
    ]
    assert "RefreshAndRecordForIngress(" in live and "shopKey, false" in live
    assert "RefreshAndRecordForIngress(" in recovered and "shopKey, true" in recovered
    assert "MessageKey = businessMessageKey" in live
    assert "MessageKey = businessMessageKey" in recovered
    assert "private static readonly IncomingMessageDeduplicator _handledBuyerMessageDeduplicator" in qn
    assert "new IncomingMessageDeduplicator(40000)" in qn
    assert "TryGetMessageTime(message, out detectedAt)" in live
    assert "TryGetMessageTime(message, out detectedAt)" in recovered
    assert "RecordQuestion(seller, buyer, entry.Question, shopKey, turnKey);" in tracker

    assert "string contentFingerprint = null" in agent
    assert '":sort-content:"' in agent
    assert "false,\n                    shopKey,\n                    display);" in bridge
    assert 'source + ":raw_buyer_event", false, shopKey, display' in bridge


def test_recovered_timeline_copy_is_not_misclassified_as_a_new_live_message():
    context = read("src/Bot/ChromeNs/ConversationContextStore.cs")
    helper = context[
        context.index("internal static string RefreshAndRecordForIngress"):
        context.index("internal static bool RecordObservedSellerMessage")
    ]
    assert "RecordMessage(state, seller, buyer, message, messageText, fromHistory)" in helper
    assert "recovered item already came from remote history" in helper
    assert "if (!fromHistory && !string.IsNullOrWhiteSpace(ccode))" in helper


def test_any_newer_buyer_correction_supersedes_even_when_a_later_turn_is_unrelated():
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    gate = pipeline[
        pipeline.index("internal static class ParallelReplyRelevanceGate"):
        pipeline.index("internal static class ShopScopedReplyCircuitBreaker")
    ]
    assert "newerBuyer.Any(x => IsSupersedingBuyerMessage(x.Text))" in gate
    assert "private static bool IsSupersedingBuyerMessage(string message)" in gate
    assert "SupersedeRegex.IsMatch(value)" in gate
    assert "SupersedePrefixRegex.IsMatch(value)" in gate
    assert '@"^(?:不是|不对|说错了|我说的是|我问的是|我不是|改一下|改成' in gate
    assert "SupersedeRegex.IsMatch(latest)" not in gate


def test_legacy_text_uia_uses_its_original_watchdog_for_both_actions():
    qnrpa = read("src/Bot/ChromeNs/QNRpa.cs")
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    compat = qnrpa.split("private async Task<bool> TrySendTextViaUiaAsync", 1)[1].split(
        "public async Task SendImageAsync", 1
    )[0]
    capture = compat.index("Func<string, bool> captureAttempt")
    scoped = compat.index("string.Equals(currentShopKey, shopKey, StringComparison.Ordinal)", capture)
    claim = compat.index("SellerNick, buyer, text, shopKey, watchdogId, out captured", scoped)
    assert claim < compat.index("TryClickCachedSendButtonNow(preSendGuard, captureAttempt, cancellationToken, () => legacyAttempt)", claim)
    assert claim < compat.index("TryInvokeCachedSendButtonNow(preSendGuard, captureAttempt, cancellationToken, () => legacyAttempt)", claim)
    assert "buyer, text, sendStart, shopKey, watchdogId, manualReplyObserver, physicalSendGuard" in native
    fence = qnrpa.split("private Func<Action, bool> CreatePhysicalSendFence", 1)[1].split(
        "private bool DispatchPhysicalSend", 1
    )[0]
    assert fence.index("!captureAttempt(shopKey)") < fence.index("dispatch();")
    assert "MarkPhysicalSendStarted(" not in fence
    image = qnrpa.split("private async Task<bool> OpenAndSendImageAsync", 1)[1].split(
        "private bool SetImage", 1
    )[0]
    assert "() => TryClickCachedSendButtonNow()" in image


def test_buyer_burst_correlation_id_follows_text_and_vision_reply_stages():
    burst = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    qn = read("src/Bot/ChromeNs/QN.cs")
    assert "public string CorrelationId { get; private set; }" in burst
    assert 'CorrelationId = Guid.NewGuid().ToString("N");' in burst
    assert "买家消息批次开始: trace=" in qn
    assert "文本回复开始: trace=" in qn
    assert "文本AI处理返回: trace=" in qn
    assert "文本答案已生成: trace=" in qn
    assert "文本物理发送开始: trace=" in qn
    assert "文本真实流程完成: trace=" in qn
    assert "视觉AI处理开始: trace=" in qn
    assert "视觉AI处理返回: trace=" in qn
    assert "视觉答案已生成: trace=" in qn
    assert 'DiagnosticRef("shop", burst.ShopKey)' in qn
    assert 'DiagnosticRef("message", visionItem.MessageKey)' in qn
