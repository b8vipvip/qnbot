from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_human_reply_never_skips_first_inquiry_bot_reply():
    source = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    fixed = source[
        source.index("private static async Task<CanonicalPreMergeOutcome> SendFixedAsync"):
        source.index("private static bool TryResolveOffHours")
    ]
    gate_source = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    gate = gate_source[
        gate_source.index("public static bool ShouldSend"):
        gate_source.index("internal static class ShopScopedReplyCircuitBreaker")
    ]
    assert "HasOnlyGreetingHumanReplies" not in fixed
    assert "skipFirstInquiryGreeting" not in fixed
    assert "ParallelReplyRelevanceGate.ShouldSend" in fixed
    assert "qn.SendTextWithRetryAsync" in fixed
    assert "SellerHumanReply" not in gate
    assert 'x.Role == "user"' in gate

def test_greeting_only_human_echo_does_not_block_normal_text_ai_answer():
    source = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    gate = source[
        source.index("internal static class ParallelReplyRelevanceGate"):
        source.index("internal static class ShopScopedReplyCircuitBreaker")
    ]
    greeting_set = gate[gate.index("GreetingOnlyMessages"):gate.index("internal static bool IsGreetingOnly")]
    assert '"收到"' not in greeting_set and '"稍等"' not in greeting_set
    assert "HasOnlyGreetingHumanReplies" not in gate
    assert "humanEchoes" not in gate
    assert "SellerHumanReply" not in gate
    send_gate = gate[gate.index("public static bool ShouldSend("):]
    assert 'x.Role == "user"' in send_gate
    assert "newerBuyer.Any(x => IsSupersedingBuyerMessage(x.Text))" in send_gate

def test_ai_candidate_is_traced_before_validation_and_late_results_are_observed():
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    body = pipeline[
        pipeline.index("private static async Task ProcessTextBurstStreamingAsync"):
        pipeline.index("private static bool IsLocalKnowledgeDirectAnswerSource")
    ]
    assert body.index("RecordAnswerGenerated") < body.index("ReplyDeduplicationService.EnsureDistinct")
    assert "RecordLateAnswerDiscarded" in body
    assert "RecordAnswerSuppressed" in body
    assert "lateResultObserver(t.Result)" in pipeline
    assert "Action<T> lateResultObserver = null" in pipeline


def test_rejected_ai_draft_and_compare_only_answer_have_distinct_trace_stages():
    trace = read("src/Bot/ChromeNs/MessageProcessingTraceService.cs")
    dedup = read("src/Bot/ChromeNs/ReplyDeduplicationService.cs")
    ui = read("src/Bot/Knowledge/KnowledgeCenterWindow.cs")
    assert '"answer_generated"' in trace
    assert '"answer_validation"' in trace
    assert '"answer_suppressed"' in trace
    assert '"answer_late_discarded"' in trace
    assert "RecordAnswerValidation(" in dedup
    assert "generated_only" in ui
    assert "后台AI对照答案已生成（仅用于学习，不可发送）" in ui


def test_manual_reply_comparison_ignores_greetings_and_url_only_buyer_turns():
    source = read("src/Bot/Knowledge/KnowledgeCenterWindow.cs")
    service = source[
        source.index("internal static class AiManualReplyOptimizationService"):
        source.index("internal static class ManualReplyAiComparisonBridge")
    ]
    start = service[
        service.index("public static void StartForManualReply"):
        service.index("private static string BuildManualTurnKey")
    ]
    recent = service[
        service.index("private static string BuildRecentBuyerQuestion"):
        service.index("private static string BuildTranscriptBeforeHuman")
    ]
    assert "IsNonSubstantiveManualReply(humanAnswer)" in start
    assert "IsLinkOnlyBuyerMessage(x.Text)" in recent
    assert "rawBuyerTurns.Count > 0 && buyerTurns.Count == 0" in recent
    assert "private static bool IsNonSubstantiveManualReply" in service
    assert "欢迎您光临本店" in service
    assert "Uri.TryCreate(text, UriKind.Absolute, out uri)" in service
    assert 'seller, buyer, "failed"' in service
    assert 'seller, buyer, "completed"' in service
    assert "Regex.Replace(\n                Normalize(StripAi(answer))" in service


def test_generated_candidate_is_logged_when_final_validation_or_deduplication_blocks_it():
    source = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    invalid = source[
        source.index('const string invalidAfterValidation ='):
        source.index("if (!await lease.ConfirmStableAsync", source.index('const string invalidAfterValidation ='))
    ]
    assert "RecordAnswerSuppressed(" in invalid
    assert "streaming_pre_send_validation_exception" in source
    assert "RecordAnswerSuppressed(" in source[source.index("catch (Exception ex)", source.index("var deduplication")):]


def test_generic_account_word_does_not_force_the_v2_risk_handoff_for_routine_account_questions():
    source = read("src/Bot/Options/CtlRobotOptions.xaml.cs")
    assert "GetEffectiveSensitiveKeywords(question, cfg.NoAutoReplyKeywords)" in source
    assert "AccountSecurityContextKeywords" in source
    assert 'string.Equals(x, "账号", StringComparison.OrdinalIgnoreCase)' in source
    assert 'string.Equals(x, "账户", StringComparison.OrdinalIgnoreCase)' in source


def test_tv_product_variant_is_separate_from_device_compatibility_conflicts():
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    assert "private static readonly Regex ProductVariantQuestion" in semantics
    assert 'HasProductVariantToken(value) && ProductVariantQuestion.IsMatch(value)' in semantics
    assert 'if (DeviceSupportQuestion.IsMatch(value) || DeviceVersionQuestion.IsMatch(value)) return "device_support";' in semantics
    predicate = index[index.index("private static RecordPredicateCacheEntry ComputeRecordPredicateForMatching"):index.index("private static IEnumerable<string> RecordEntities")]
    assert 'string.Equals(stored, "device_support", StringComparison.OrdinalIgnoreCase)' in predicate
    assert "IsProductVariantQuestion(record.Title)" in predicate
    pair = index[index.index("private static bool IsMeaningfulConflictPair"):index.index("internal static bool AnswerFactsCompatible")]
    assert "RecordPredicateForMatching(left)" in pair
    assert "RecordPredicateForMatching(right)" in pair
    assert "RecordPredicateForMatching(best.Record)" in index
    assert "RecordPredicateForMatching(other.Record)" in index


def test_message_processing_trace_ids_are_isolated_by_buyer_turn_and_terminal_cleanup_is_exact():
    trace = read("src/Bot/ChromeNs/MessageProcessingTraceService.cs")
    progress = read("src/Bot/ChromeNs/ResponseProgressTracker.cs")
    assert "var activeKey = string.IsNullOrWhiteSpace(turnKey)" in trace
    assert 'key + "|turn:" + turnKey' in trace
    assert "Active.TryRemove(activeKey, out ignored)" in trace
    assert "((ICollection<KeyValuePair<string, ActiveTrace>>)Active).Remove(pair)" in trace
    assert "ResolveCurrentTraceTurnKey(seller, buyer, shop.ShopKey)" in trace
    assert "消息处理追踪因异步ShopKey作用域不匹配而拒绝写入" in trace
    assert "消息处理追踪无法解析精确ShopKey，拒绝写入" in trace
    assert "RecordQuestion(seller, buyer, entry.Question, shopKey, turnKey)" in progress
    assert "RecordGenerationStarted(" in progress and "combinedQuestion, queueMs, shopKey, turnKey" in progress
    assert "RecordAnswerReady(" in progress and "answer, source, responseMs, shopKey, turnKey" in progress
    assert "turnKey: hasUi ? ui.TurnKey : traceTurnKey" in progress
    assert "detail, shopKey, entry.TurnKey" in progress


def test_ai_generated_and_late_answer_events_keep_their_originating_trace_turn():
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    trace = read("src/Bot/ChromeNs/MessageProcessingTraceService.cs")
    progress = read("src/Bot/ChromeNs/ResponseProgressTracker.cs")
    assert "ResponseProgressTracker.GetTraceTurnKey(" in pipeline
    assert pipeline.count("ResponseProgressTracker.GetTraceTurnKey(") == 2
    assert "burst.SellerNick, burst.BuyerNick, detectedAt, burst.ShopKey));" in pipeline
    assert "string turnKey = null" in trace[trace.index("public static void RecordAnswerGenerated"):trace.index("public static void RecordAnswerValidation")]
    assert "string turnKey = null" in trace[trace.index("public static void RecordLateAnswerDiscarded"):trace.index("public static void RecordDelivery")]
    assert "var expectedTurnPrefix = shop.ShopKey + \"#\" + seller + \"#\" + buyer + \"#turn:\";" in trace
    assert "if (terminal && !hasTurnScope)" in trace
    assert "private const int MaxActiveTraces = 50000;" in trace
    assert "public bool Terminal;" in trace
    assert ".Where(x => x.Value != null && x.Value.Terminal)" in trace
    assert "等待其生命周期完成" in trace
    assert "GetTraceTurnKey(string seller, string buyer, DateTime detectedAt" in progress


def test_delivery_echo_uses_exact_turn_checkpoint_when_source_timestamp_is_available():
    progress = read("src/Bot/ChromeNs/ResponseProgressTracker.cs")
    watchdog = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    assert "DeliveryUi[DeliveryKey(seller, buyer, answer, shopKey, turnKey)] = deliveryUi;" in progress
    assert "DeliveryUi[DeliveryKey(seller, buyer, answer, shopKey)] = deliveryUi;" in progress
    assert "GetTraceTurnKey(seller, buyer, detectedAt, shopKey)" in progress
    assert "DeliveryKey(seller, buyer, answer, shopKey, traceTurnKey)" in progress
    assert "turnKey: hasUi ? ui.TurnKey : traceTurnKey" in progress
    assert "pending.DetectedAt);" in watchdog
    assert "removed.DetectedAt);" in watchdog
    assert "((ICollection<KeyValuePair<string, DeliveryUiEntry>>)DeliveryUi).Remove(pair)" in progress
    cleanup = progress[progress.index("private static void CleanupDeliveryUi()"):progress.index("internal static void CleanupForMaintenance()")]
    assert "lock (entry.Sync)" in cleanup
    assert "if (entry.ExpiresAt >= now) continue;" in cleanup


def test_composer_write_send_and_cleanup_share_the_same_ui_mutation_exclusion():
    source = read("src/Bot/ChromeNs/QNRpa.cs")
    write = source[
        source.index("private async Task<bool> TrySetPlainTextByCdpAsync"):
        source.index("private async Task<bool> OpenAndSendText")
    ]
    dispatch = source[
        source.index("private bool DispatchPhysicalSend("):
        source.index("private bool IsPreSendGuardSatisfied")
    ]
    assert "client.InsertPinnedTextAsync(buyer, text, dispatch =>" in write
    write_fence = write.split("client.InsertPinnedTextAsync(buyer, text, dispatch =>", 1)[1]
    lock = write_fence.index("lock (_uiMutationLock)")
    lease = write_fence.index('CanStartComposerMutation("CDP写入派发门禁")', lock)
    reserve = write_fence.index("_cdpComposerWriteInProgress = true;", lease)
    dispatch = write_fence.index("dispatch();", reserve)
    release = write_fence.index("_cdpComposerWriteInProgress = false;", dispatch)
    assert lock < lease < reserve < dispatch < release
    assert "finally" in write_fence[dispatch:release]
    assert "if (reservedWrite)" in write_fence[dispatch:release]
    cleanup = source.split("private async Task ClearExpectedDraftIfSafeAsync", 1)[1].split(
        "private async Task RestoreBuyerConversationAsync", 1
    )[0]
    assert "RunUiMutationAsync(() =>" in cleanup
    assert "lock (_uiMutationLock)" in dispatch
    assert "_activeUiMutationTask != null && !_activeUiMutationTask.IsCompleted" in dispatch
    assert "输入框仍有写入/清理任务持有UI修改租约" in dispatch


def test_unpersisted_draft_owner_checkpoint_fails_closed_before_dispatch():
    source = read("src/Bot/ChromeNs/QNRpa.cs")
    persist = source[
        source.index("private bool PersistOwnedDraft()"):
        source.index("private bool TryRestoreOwnedDraft")
    ]
    remember = source[
        source.index("private bool RememberOwnedDraft"):
        source.index("private void ForgetOwnedDraft")
    ]
    write = source[
        source.index("private async Task<bool> TrySetPlainTextByCdpAsync"):
        source.index("private async Task<bool> OpenAndSendText")
    ]
    assert "return false;" in persist
    assert "if (text.Length > 0 && !PersistOwnedDraft())" in remember
    assert "SetSendCancellation(\"草稿所有权检查点\"" in remember
    checkpoint = write.index("if (client == null || !RememberOwnedDraft(buyer, text))")
    fail = write.index("return false;", checkpoint)
    send = write.index("client.InsertPinnedTextAsync(buyer, text, dispatch =>", fail)
    assert checkpoint < fail < send


def test_draft_recovery_durable_checkpoint_precedes_owner_release_and_uses_current_shop_send_gate():
    rpa = read("src/Bot/ChromeNs/QNRpa.cs")
    qn = read("src/Bot/ChromeNs/QN.cs")
    clear = rpa[rpa.index("private async Task ClearExpectedDraftIfSafeAsync"):
                rpa.index("private async Task<string> ReadCurrentBuyerForDraftCleanupAsync")]
    assert "SaveRecordsInTransaction(new System.Collections.Generic.List<object> { row, recovery })" in rpa
    assert "create table if not exists BotDraftRecoveryRow" in rpa
    assert clear.index("cdpReadBack.IsEmpty") < clear.index('PersistDraftRecovery(recovery, "cleanup_verified"')
    assert clear.index('PersistDraftRecovery(recovery, "cleanup_verified"') < clear.index("ForgetOwnedDraft();")
    assert "SameDraftOwner(ReadDraftOwner(owner.Id), recovery)" in clear
    assert "ReferenceEquals(_ownedDraftCheckpoint, owner)" in clear
    assert "await _sendGate.WaitAsync(0)" in qn
    assert "ReferenceEquals(FindAuthoritativeShopSendOwner(row.ShopKey), this)" in qn
    assert "InitializeDraftRecoveryMonitor()" in qn
    assert "where NextAttemptAtTicks>0 and NextAttemptAtTicks<=?" in rpa
    assert "cleanup_expired" in rpa and "recovery_expired" in rpa


def test_recovery_reenters_complete_latest_burst_only_without_physical_delivery_evidence():
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    agent = read("src/Bot/ChromeNs/BuyerSessionAgent.cs")
    watchdog = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    recover = coordinator[coordinator.index("internal string RecoverLatestAfterVerifiedDraftCleanup"):
                          coordinator.index("internal BuyerSessionAgent SessionAgent")]
    assert "JsonConvert.SerializeObject(burst.Items, RecoveryJsonSettings)" in coordinator
    assert "CheckpointAccepted(item)" in coordinator
    assert "CheckpointDispatched(burst)" in coordinator
    assert "row.ProcessEpoch != GenerationRecoveryEpoch" in recover
    assert "snapshot.Generation != row.Generation" in recover
    assert "draftOwnerUpdatedAtTicks > cleanupVerifiedAtTicks" in recover
    assert "row.AcceptedAtTicks > cleanupVerifiedAtTicks" in recover
    assert "TryGetPhysicalEvidenceSince(shopKey, seller, buyer, draftOwnerUpdatedAtTicks, out physicalEvidence)" in recover
    assert 'row.State == "completed" || row.State == "cancelled"' in recover
    assert "TryGetPhysicalEvidenceSince" in recover
    assert "row.OwnerUpdatedAtTicks, row.CleanupVerifiedAtTicks" in read("src/Bot/ChromeNs/QNRpa.cs")
    assert "PhysicalAttemptStarted<>0 or Delivered<>0 or SubmissionAcceptedTicks>0" in watchdog
    assert recover.index("TryGetPhysicalEvidenceSince") < recover.index("_sessionAgent.ObserveBuyerMessage")
    assert recover.index('row.State = "recovery_claimed"') < recover.index("_sessionAgent.ObserveBuyerMessage")
    assert 'row.MessageKey = "draft-recovery|" + row.Id + "|" + row.Attempts' in recover
    assert "snapshotOwnsRecoveryEvent" in recover
    assert "snapshot.LastMessageKey, row.MessageKey" in recover
    assert "duplicateSnapshot.LastMessageKey, recoveryEventKey" in recover
    assert '(row.State == "recovery_claimed" || row.State == "processing")' in recover
    assert "row.Attempts >= 3 && needsNewRecoveryAttempt" in recover
    assert "Guid.NewGuid().ToString(\"N\")" not in recover
    assert "new BuyerMessageBurst(seller, buyer, items, 0)" in recover
    assert "DispatchOwnedAsync(burst, lease)" in recover
    assert "current.Generation == burst.SessionGeneration" in recover
    assert "row.Attempts >= 3" in recover
    assert "CheckpointGenerationTerminal" in agent


def test_unknown_matching_manual_text_is_never_adopted_and_timeout_callback_cannot_clear_new_owner():
    rpa = read("src/Bot/ChromeNs/QNRpa.cs")
    write = rpa[rpa.index("private async Task<bool> TrySetPlainTextByCdpAsync"):
                rpa.index("private async Task<bool> OpenAndSendText")]
    timeout = rpa[rpa.index("private async Task<bool> RunUiMutationAsync"):
                  rpa.index("private async Task<bool> HasExpectedDraftFastAsync")]
    assert "CanReuseOwnedDraft(buyer, text)" in write
    assert "var exactExisting" not in write
    assert "var exactAfterClear" not in write
    assert "owner.Generation == generation" in rpa
    assert "ClearExpectedDraftIfSafeAsync(" not in timeout
    assert "var buyer = _lastOwnedDraftBuyer" not in timeout


def test_stale_draft_monitor_cannot_reopen_terminal_delivery_or_reuse_previous_process_owner():
    rpa = read("src/Bot/ChromeNs/QNRpa.cs")
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    persist = rpa[rpa.index("private static bool PersistDraftRecovery"):rpa.index("internal static void InitializeDraftRecoveryMonitor")]
    assert 'current.NextAttemptAtTicks <= 0 && state != "delivered"' in persist
    assert "requireSnapshot && (current.UpdatedAtTicks != row.UpdatedAtTicks" in persist
    resume = rpa[rpa.index("internal async Task ResumePersistedDraftAsync"):rpa.index("private static string BuildDraftOwnershipId")]
    assert resume.index("row = ReadDraftRecovery(row.Id)") < resume.index('row.State == "cleanup_verified"')
    assert "row.NextAttemptAtTicks <= 0" in resume
    assert "ReferenceEquals(owner, _reusableDraftCheckpoint)" in rpa
    assert "_reusableDraftCheckpoint = row;" in rpa
    checkpoint = coordinator[coordinator.index("private static bool CheckpointDispatched"):coordinator.index("internal static void CheckpointGenerationTerminal")]
    assert 'row.State != "accepted" && row.State != "processing"' in checkpoint


def test_delivered_or_physically_attempted_draft_is_never_re_adopted_after_restart():
    rpa = read("src/Bot/ChromeNs/QNRpa.cs")
    restore = rpa[rpa.index("private bool TryRestoreOwnedDraft"):rpa.index("private void DeletePersistedOwnedDraft")]
    assert "ReadDraftRecovery(RecoveryId(row))" in restore
    assert "SameDraftOwner(row, recovery)" in restore
    assert 'recovery.State != "draft_written" && recovery.State != "cleanup_pending"' in restore
    assert 'recovery.State != "cleanup_failed"' in restore
    assert "TryGetPhysicalEvidenceSince(" in restore
    assert "|| physicalEvidence" in restore
    send_start = rpa.index("if (sendResult)", rpa.index("private async Task<bool> OpenAndSendText"))
    send_end = rpa.index("\n                else\n                {", send_start)
    send = rpa[send_start:send_end]
    assert 'PersistDraftRecovery(recovery, "delivered"' in send
    assert 'committed.State == "delivered"' in send
    assert "ForgetOwnedDraft();" in send
    assert "维持发送成功" in send


def test_physical_delivery_evidence_uses_physical_attempt_timestamp_not_inbound_message_timestamp():
    watchdog = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    method = watchdog[watchdog.index("internal static bool TryGetPhysicalEvidenceSince"):watchdog.index("public static bool IsKnownBotAnswer")]
    assert "physicalAttemptSinceTicks" in method
    assert "WatchStartedAtTicks>=?" in method
    assert "DetectedAtTicks>=?" not in method
    assert "PhysicalAttemptStarted<>0 or Delivered<>0 or SubmissionAcceptedTicks>0" in method
    rpa = read("src/Bot/ChromeNs/QNRpa.cs")
    restore = rpa[rpa.index("private bool TryRestoreOwnedDraft"):rpa.index("private void DeletePersistedOwnedDraft")]
    assert "row.UpdatedAtTicks, out physicalEvidence" in restore


def test_verified_draft_cleanup_requires_durable_recovery_checkpoint_before_releasing_owner():
    rpa = read("src/Bot/ChromeNs/QNRpa.cs")
    persist = rpa[rpa.index("private static bool PersistDraftRecovery"):rpa.index("internal static void InitializeDraftRecoveryMonitor")]
    assert "var persisted = ReadDraftRecovery(current.Id)" in persist
    assert "persisted.UpdatedAtTicks == current.UpdatedAtTicks" in persist
    assert "persisted.NextAttemptAtTicks == current.NextAttemptAtTicks" in persist
    assert "persisted.CleanupVerifiedAtTicks > 0" in persist
    cleanup = rpa[rpa.index("private async Task ClearExpectedDraftIfSafeAsync"):rpa.index("private async Task<string> ReadCurrentBuyerForDraftCleanupAsync")]
    assert cleanup.index('if (!PersistDraftRecovery(recovery, "cleanup_verified"') < cleanup.index("ForgetOwnedDraft();")
    stale = rpa[rpa.index("private async Task<bool> ClearStaleComposerBeforeNewDraftAsync"):rpa.index("private async Task<bool> OpenAndSendText")]
    assert "BuildDraftRecovery(persistedOwner)" in stale
    assert "SameDraftOwner(persistedOwner, recovery)" in stale
    assert "PersistDraftRecovery(recovery, \"cleanup_verified\"" in stale
    assert stale.index("PersistDraftRecovery(recovery, \"cleanup_verified\"") < stale.index("ForgetOwnedDraft();")
    assert "cleanupCheckpointPersisted" in stale


def test_generation_batch_must_be_durably_checkpointed_before_ai_dispatch():
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    save = coordinator[coordinator.index("private static bool SaveGenerationRecovery"):coordinator.index("private static void CheckpointAccepted")]
    assert "for (var attempt = 0; attempt < 3; attempt++)" in save
    assert "SaveRecordsInTransaction" in save
    assert "DbHelper.Db.Select(typeof(BuyerGenerationRecoveryRow)" in save
    assert "persisted.UpdatedAtTicks == row.UpdatedAtTicks" in save
    dispatched = coordinator[coordinator.index("private static bool CheckpointDispatched"):coordinator.index("internal static void CheckpointGenerationTerminal")]
    assert "dispatch_checkpoint_recovered_from_complete_batch" in dispatched
    assert "return SaveGenerationRecovery(row);" in dispatched
    run = coordinator[coordinator.index("private async Task RunAsync"):coordinator.index("private async Task ProcessPreMergeAsync")]
    assert run.index("if (!CheckpointDispatched(burst))") < run.index("StartOwnedDispatch(key, state, burst, lease)")
    assert 'lease.MarkFailed("generation_checkpoint_unavailable")' in run


def test_bot_owned_composer_text_requires_same_buyer_recovery_and_no_physical_send_evidence():
    rpa = read("src/Bot/ChromeNs/QNRpa.cs")
    same = rpa[rpa.index("private static bool SameDraftOwner"):rpa.index("private static BotDraftRecoveryRow BuildDraftRecovery")]
    for field in ["ShopKey", "Seller", "SellerRef", "Buyer", "InputIdentity", "ContentHash"]:
        assert f"owner.{field}" in same and f"row.{field}" in same
    owner = rpa[rpa.index("private bool IsOwnedDraftForBuyer"):rpa.index("internal bool IsKnownBotOwnedDraftText")]
    assert "ReadDraftRecovery(RecoveryId(persisted))" in owner
    assert "SameDraftOwner(persisted, recovery)" in owner
    assert "recovery.NextAttemptAtTicks <= 0" in owner
    assert 'recovery.State != "draft_written" && recovery.State != "cleanup_pending"' in owner
    assert "TryGetPhysicalEvidenceSince(" in owner
    async_check = rpa[rpa.index("internal async Task<bool> IsKnownBotOwnedDraftAsync"):rpa.index("private async Task<CdpInputboxProbe> ProbeInputboxEmptyAsync")]
    assert "ReadCurrentBuyerNickAsync()" in async_check
    assert "IsOwnedDraftForBuyer(buyer, current)" in async_check


def test_legacy_physical_send_rows_with_unknown_start_time_fail_closed_during_draft_recovery():
    watchdog = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    method = watchdog[watchdog.index("internal static bool TryGetPhysicalEvidenceSince"):watchdog.index("public static bool IsKnownBotAnswer")]
    assert "(WatchStartedAtTicks>=? or WatchStartedAtTicks<=0)" in method
    assert "PhysicalAttemptStarted<>0 or Delivered<>0 or SubmissionAcceptedTicks>0" in method
    migration = watchdog[watchdog.index("private static void EnsureStoreInitialized"):watchdog.index("private static DateTime SafeTicks")]
    assert "Existing rows with Started=1 predate the physical-attempt field" in migration
    assert "add column PhysicalAttemptStarted integer not null default 1" in migration


def test_draft_recovery_terminal_is_reported_only_after_durable_persistence():
    rpa = read("src/Bot/ChromeNs/QNRpa.cs")
    resume = rpa[
        rpa.index("internal async Task ResumePersistedDraftAsync"):
        rpa.index("private static string BuildDraftOwnershipId")
    ]
    terminal_start = resume.index("var terminalPersisted = PersistDraftRecovery(row, result, result, 0);")
    terminal_end = resume.index("\n                return;", terminal_start)
    terminal = resume[terminal_start:terminal_end]
    assert "if (!terminalPersisted)" in terminal
    assert "latest = ReadDraftRecovery(row.Id)" in terminal
    assert "latest.NextAttemptAtTicks <= 0" in terminal
    assert "PersistDraftRecovery(row, \"recovery_waiting\"" in terminal
    assert terminal.index("if (!terminalPersisted)") < terminal.index('Log.Info("草稿恢复监控终态:')
    assert "retryScheduled=" in terminal
