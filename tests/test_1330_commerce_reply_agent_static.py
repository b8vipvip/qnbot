from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_commerce_services_are_compiled_for_wpf_and_main_project():
    targets = read("src/Directory.Build.targets")
    assert "ChromeNs\\CommerceContextService.cs" in targets
    assert "ChromeNs\\CommerceReplyAuthorityService.cs" in targets
    assert "ChromeNs\\CommerceKnowledgeLearningBridge.cs" in targets


def test_structured_order_context_is_final_conversation_enrichment():
    text = read("src/Bot/ChromeNs/ConversationStateService.cs")
    assert "public CommerceContextSnapshot CommerceContext" in text
    progress = text.index("ConversationProgressGuardService.EnrichState(")
    commerce = text.index("CommerceContextService.EnrichState(")
    assert commerce > progress
    assert "CommerceContextService.BuildPromptAddon(state.CommerceContext)" in text


def test_commerce_context_prefers_verified_order_over_text_fallback():
    text = read("src/Bot/ChromeNs/CommerceContextService.cs")
    structured = text.index("SelectRelevantOrderSnapshot(")
    fallback = text.index("ApplyConversationFallback(result")
    assert structured < fallback
    build = text[text.index("public static CommerceContextSnapshot Build"):text.index("public static void EnrichState")]
    assert "TryGetLatestOrderSnapshot" not in build
    assert "ApplyOrder(result, order);" in build
    assert "result.SelectionReason = selectionReason;" in build
    assert 'SetPhase(target, "paid", "已付款/待履约")' in text
    assert 'SetPhase(target, "unpaid", "已下单/待付款")' in text
    assert 'SetPhase(target, "after_sale", "售后/退款处理中")' in text


def test_scenario_scope_is_atomic_and_excludes_customer_or_order_identity():
    text = read("src/Bot/ChromeNs/CommerceContextService.cs")
    assert "BuildPolicyScopeToken" in text
    assert '"commerce_scope[phase="' in text
    assert '"|fulfillment="' in text
    assert '"|item="' in text
    assert '"|sku="' in text
    assert '"|category="' in text
    method = text[text.index("public static string BuildPolicyScopeToken"):text.index("public static List<string> BuildScopeTerms")]
    assert "OrderId" not in method
    assert "Buyer" not in method


def test_order_context_query_is_read_only_clone_boundary():
    text = read("src/Bot/ChromeNs/OrderGuidanceDeliveryGuard.cs")
    assert "public static bool TryGetLatestOrderSnapshot" in text
    method = text[text.index("public static bool TryGetLatestOrderSnapshot"):text.index("public static bool CanCreateFollowUp")]
    assert "FindLatestInternal" in method
    assert "CloneSnapshot(record.Snapshot)" in method
    assert "SaveInternal" not in method
    assert "MarkDelivered" not in method


def test_terminal_order_events_can_refresh_commerce_truth_without_reopening_guidance():
    text = read("src/Bot/ChromeNs/OrderGuidanceDeliveryGuard.cs")
    observe = text[text.index("public static void ObserveOrder"):text.index("public static bool IsExplicitBuyerFollowUp")]
    assert "snapshot.EventType != OrderEventType.Created" not in observe
    assert "MergeSnapshot(record.Snapshot, snapshot)" in observe
    merge = text[text.index("private static void MergeSnapshot"):text.index("private static bool IsGuidanceTerminal")]
    assert "incomingTerminal || !targetTerminal" in merge
    assert "target.EventType = incoming.EventType" in merge
    terminal = text[text.index("private static bool IsGuidanceTerminal"):text.index("private static string Hash")]
    assert "OrderEventType.Closed" in terminal
    assert "OrderEventType.RefundRequested" in terminal
    followup = text[text.index("public static bool CanCreateFollowUp"):text.index("public static bool ShouldSuppressBeforeSend")]
    assert "IsGuidanceTerminal(record.Snapshot)" in followup


def test_single_commerce_reply_authority_owns_terminal_vs_contextual_decision():
    authority = read("src/Bot/ChromeNs/CommerceReplyAuthorityService.cs")
    assert "internal static class CommerceReplyAuthorityService" in authority
    assert "commerce.HasStructuredOrder" in authority
    assert "commerce.PurchasePhase" in authority
    assert '"post_order_unverified"' in authority
    assert "RequiresContextualAgent = true" in authority
    assert "SendTextWithRetryAsync" not in authority
    assert "KnowledgeEngineV2Service.Resolve" not in authority

    progress = read("src/Bot/ChromeNs/ConversationProgressGuardService.cs")
    method = progress[progress.index("public static bool RequiresContextualHandling"):progress.index("public static void AddValidationIssues")]
    assert "CommerceReplyAuthorityService.Evaluate(state)" in method
    assert "commerce.HasStructuredOrder" not in method
    assert "post_order_unverified" not in method


def test_commerce_scoped_knowledge_has_one_central_policy_authority():
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    applicable = semantics.split("public static bool IsApplicable", 1)[1].split("public static string FactKey", 1)[0]
    assert "CommerceScopes(record.Exclusions)" in applicable
    assert "CommerceScopes(record.RequiredContext)" in applicable
    assert "CommerceScopes(record.Conditions)" in applicable
    assert "string.IsNullOrWhiteSpace(query.VerifiedCommerceScope)" in applicable
    assert "电商场景键不匹配" in applicable
    scope_match = semantics.split("private static bool ScopeTermMatches", 1)[1]
    assert scope_match.index("if (IsCommerceScope(term))") < scope_match.index("var lower =")
    assert "string.Equals(term, query.VerifiedCommerceScope, StringComparison.OrdinalIgnoreCase)" in scope_match
    assert "commerce != null && commerce.HasStructuredOrder" in service
    assert "query.VerifiedCommerceScope = CommerceContextService.BuildPolicyScopeToken(commerce)" in service
    assert "ResolveWithCommerceContext(" in runtime
    assert "contextualDecision.CanDirectReply = false" in runtime


def test_v2_direct_reply_obeys_shared_commerce_authority_before_resolve():
    text = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    gate = text.index("CommerceReplyAuthorityService.Evaluate")
    resolve = text.index("KnowledgeEngineV2Service.Resolve")
    assert gate < resolve
    assert "commerceAuthority.AllowLocalTerminalReply" in text[gate:resolve]
    assert "Knowledge Engine V2已让出终态直答权" in text
    contextual = text[resolve:text.index("KnowledgeV2Decision decision;", resolve)]
    assert "contextualDecision.CanDirectReply = false" in contextual
    assert "return KnowledgeV2RuntimeResult.Continue(commercePrompt).WithContextDecision(contextualDecision);" in contextual
    assert "OrderGuidanceDeliveryGuard.TryGetLatestOrderSnapshot" not in text[gate:resolve]


def test_validator_only_promotes_verified_order_context_to_authoritative_evidence():
    text = read("src/Bot/ChromeNs/PreSendAnswerValidator.cs")
    validate = text[text.index("public static AnswerValidationResult Validate"):text.index("public static string BuildEvidenceText")]
    assert validate.index("BuildState(seller, buyer, question)") < validate.index("BuildAuthoritativeEvidence(state, approvedV2ContextEvidence)")
    evidence = text[text.index("private static string BuildAuthoritativeEvidence"):text.index("private static ConversationStateSnapshot BuildState")]
    assert "commerce != null && commerce.HasStructuredOrder" in evidence
    assert "购买阶段" in evidence
    assert "订单状态" in evidence
    assert "付款状态" in evidence
    assert "ConversationContextStore" not in evidence
    assert "post_order_unverified" not in evidence


def test_human_correction_preserves_old_answer_and_scopes_new_answer():
    bridge = read("src/Bot/ChromeNs/CommerceKnowledgeLearningBridge.cs")
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    assert "ConversationSessionLearningService.ReportsChanged += OnReportsChanged" in bridge
    session = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    assert "report.CommercePolicyScopeToken ?? string.Empty" in bridge
    assert "CommerceContextService.BuildPolicyScopeToken(commerce)" in session
    assert "KnowledgeEngineV2Repository.TryApplyCommerceScenarioScope(" in bridge
    assert 'preserved.SourceType = "commerce_scenario_preserved"' in repo
    assert "preserved.Answer = oldAnswer" in repo
    assert "preserved.Exclusions = NormalizeList(" in repo
    assert "currentUpdated.Conditions = NormalizeList(" in repo
    assert "currentUpdated.RequiredContext = NormalizeList(" in repo
    assert "new[] { scopeToken }.Concat" in repo
    assert repo.count(".Where(x => !KnowledgeEngineV2Semantics.IsCommerceScope(x))") >= 2
    assert "currentUpdated.Confidence = Math.Max(currentUpdated.Confidence, 0.94)" in repo
    assert "state.Db.SaveRecordsInTransaction(rowsToSave)" in repo


def test_style_and_business_facts_remain_separate_learning_concerns():
    session = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    commerce = read("src/Bot/ChromeNs/CommerceKnowledgeLearningBridge.cs")
    assert "SaveStyleProfile" in session
    assert "reply_style_profile" in session
    assert "人工客服最终有效回复优先级最高" in session
    assert "StoreReplyStyleProfileEntity" not in commerce


def test_commerce_change_does_not_touch_reliable_send_implementation():
    context = read("src/Bot/ChromeNs/CommerceContextService.cs")
    authority = read("src/Bot/ChromeNs/CommerceReplyAuthorityService.cs")
    learning = read("src/Bot/ChromeNs/CommerceKnowledgeLearningBridge.cs")
    joined = context + authority + learning
    assert "SendTextWithRetryAsync" not in joined
    assert "QNRpa" not in joined
    assert "CDPClient" not in joined



def test_order_reply_partial_or_exception_send_is_held_for_manual_review():
    code = read("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    assert "public bool DeliveryUncertain { get; set; }" in code

    mark = code[
        code.index("internal static void MarkDeliveryUncertain"):
        code.index("internal static bool FinishExecution")
    ]
    finish = code[
        code.index("internal static bool FinishExecution"):
        code.index("private static void ObserveCanonicalOrderId")
    ]
    send = code[
        code.index("private async Task<bool> SendMandatoryOrderTextAsync"):
        code.index("private async Task<bool> IsOrderPresetSegmentAlreadySatisfiedAsync")
    ]
    process = code[
        code.index("private async Task ProcessOrderPlacedReplyInShopScopeAsync"):
        code.index("private static string BuildPlanQuestion")
    ]

    assert "plan.DeliveryUncertain = true;" in mark
    assert "existing.Until = DateTime.Now.AddHours(720);" in mark
    assert "30天" in mark
    assert "plan.DeliveryUncertain = true;" in send
    assert "sentSegments > 0 || plan.DeliveryUncertain" in finish
    assert "existing.Until = now.AddHours(720);" in finish
    assert "existing.DeliveryUncertain = true;" in finish
    assert "return SaveActionStateLocked(path);" in finish
    assert "var sendAttemptStarted = false;" in process
    assert "sendAttemptStarted = true;" in process
    assert "exception_after_send_attempt:" in process
    assert "OrderPlacedAutoReplyService.FinishExecution(plan, false, 0);" in process
    assert "if (!finishPersisted && (sendOk || sentSegments > 0 || plan.DeliveryUncertain))" in process
    assert "30天内禁止自动重发" in process



def test_commerce_knowledge_postprocessing_uses_the_reports_authoritative_shopkey():
    bridge = read("src/Bot/ChromeNs/CommerceKnowledgeLearningBridge.cs")
    process = bridge[bridge.index("private static bool ProcessReport"):bridge.index("private static bool ApplyScenarioScope")]
    assert "ShopContextLocator.ResolveRuntimeByShopKey(report.ShopKey)" in process
    assert "using (ShopSettingsScope.Enter(shop))" in process
    assert "report.CommercePolicyScopeToken ?? string.Empty" in process
    assert "ConversationContextStore.GetRecentTurns" not in process
    assert "CommerceContextService.BuildPolicyScopeToken(commerce)" not in process



def test_commerce_learning_does_not_drop_report_notifications_while_processing():
    source = read("src/Bot/ChromeNs/CommerceKnowledgeLearningBridge.cs")
    changed = source[source.index("private static void OnReportsChanged()"):source.index("private static void ProcessLatest()")]
    latest = source[source.index("private static void ProcessLatest()"):source.index("private static bool ProcessReport(")]

    assert "Interlocked.Exchange(ref _pendingUpdates, 1)" in changed
    assert "Interlocked.CompareExchange(ref _processing, 1, 0)" in changed
    assert "Interlocked.Exchange(ref _pendingUpdates, 0)" in changed
    assert "Interlocked.CompareExchange(ref _pendingUpdates, 0, 1)" in changed
    assert "Interlocked.Exchange(ref _processing, 0)" in changed
    assert "OnReportsChanged();" in changed
    assert "ConversationSessionLearningService.GetPendingCommerceReports(" in latest
    assert "ConversationSessionLearningService.MaxReports" in latest
    assert "TryMarkCommerceScenarioProcessed(" in latest


def test_commerce_learning_retries_unavailable_shop_without_consuming_report():
    source = read("src/Bot/ChromeNs/CommerceKnowledgeLearningBridge.cs")
    init = source[source.index("public static object InitializeForApp()"):source.index("private static void OnReportsChanged()")]
    latest = source[source.index("private static void ProcessLatest()"):source.index("private static bool ProcessReport(")]
    process = source[source.index("private static bool ProcessReport("):source.index("private static bool ApplyScenarioScope(")]

    assert "_retryTimer = new Timer(_ => OnReportsChanged()" in init
    assert "TimeSpan.FromMinutes(1)" in init
    assert "if (!ProcessReport(report)) continue;" in latest
    assert "TryMarkCommerceScenarioProcessed(" in latest
    assert "if (shop == null) return false;" in process
    assert "if (string.IsNullOrWhiteSpace(report.ShopKey)) return true;" in process
    assert "return true;" in process



def test_commerce_learning_uses_a_durable_marker_for_restart_recovery():
    source = read("src/Bot/ChromeNs/CommerceKnowledgeLearningBridge.cs")
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    latest = source[source.index("private static void ProcessLatest()"):source.index("private static bool ProcessReport(")]
    pending = service[service.index("public static List<ConversationSessionLearningReportView> GetPendingCommerceReports"):service.index("public static List<ConversationSessionLearningReportView> GetReportsForShop")]

    assert "GetPendingCommerceReports(" in latest
    assert "TryMarkCommerceScenarioProcessed(" in latest
    assert "CommerceScenarioProcessedAtTicks" in service
    assert "CommerceScenarioProcessedAtTicks <= 0" in pending
    assert "order by UpdatedAtTicks desc limit" in pending
    assert "CommerceScenarioProcessedAtTicks integer not null default 0" in service
    assert "StartedAt" not in source
    assert "OrderBy(x => x.CompletedAt)" in latest


def test_commerce_report_retention_never_deletes_pending_postprocessing_work():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    cleanup = service[service.index("private static void CleanupReports()"):service.index("private static void EnsureSchema()")]
    assert cleanup.count("CommerceScenarioProcessedAtTicks > 0") == 3
    assert cleanup.count("coalesce(Status,'') != '学习完成'") == 3
    assert "commerceScenarioMarkerAdded" in service
    assert "set CommerceScenarioProcessedAtTicks = CompletedAtTicks where CompletedAtTicks > 0" in service



def test_completed_legacy_report_without_shopkey_can_be_terminally_marked_without_guessing():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    bridge = read("src/Bot/ChromeNs/CommerceKnowledgeLearningBridge.cs")
    marker = service[service.index("public static bool TryMarkCommerceScenarioProcessed"):service.index("public static List<ConversationSessionLearningReportView> GetReportsForShop")]
    process = bridge[bridge.index("private static bool ProcessReport"):bridge.index("private static bool ApplyScenarioScope")]

    assert "if (reportId.Length == 0) return false;" in marker
    assert "(report.ShopKey ?? string.Empty).Trim(), shopKey, StringComparison.Ordinal" in marker
    assert "if (string.IsNullOrWhiteSpace(report.ShopKey)) return true;" in process
    assert "ResolveRuntimeBySellerNick(report.Seller)" not in process


def test_structured_order_only_routes_order_dependent_questions_to_commerce_context():
    authority = read("src/Bot/ChromeNs/CommerceReplyAuthorityService.cs")
    state = read("src/Bot/ChromeNs/ConversationStateService.cs")
    commerce = read("src/Bot/ChromeNs/CommerceContextService.cs")
    assert "IsOrderDependentQuestion(currentQuestion)" in authority
    assert "当前问题不依赖订单状态，不注入订单证据" in authority
    assert "当前问题明确涉及订单/支付/履约/售后" in authority
    assert "public string CurrentQuestion { get; set; }" in state
    assert "CurrentQuestion = (currentQuestion ?? string.Empty).Trim()" in state
    enrich = commerce[
        commerce.index("public static void EnrichState"):
        commerce.index("public static string BuildPromptAddon")
    ]
    assert "IsOrderDependentQuestion(routingQuestion)" in enrich
    assert enrich.index("IsOrderDependentQuestion(routingQuestion)") < enrich.index("var commerce = Build(")
    assert 'Source = "not_required"' in enrich
    assert 'context.Source, "not_required"' in commerce
    assert "设备|电视|会员|充值" not in authority



def test_current_semantic_question_does_not_inherit_a_stale_order_topic():
    authority = read("src/Bot/ChromeNs/CommerceReplyAuthorityService.cs")
    method = authority[
        authority.index("public static CommerceReplyAuthorityDecision Evaluate(ConversationStateSnapshot state)"):
        authority.index("\n        }\n    }\n}", authority.index("public static CommerceReplyAuthorityDecision Evaluate(ConversationStateSnapshot state)"))
    ]
    assert "var currentQuestion = (state.CurrentQuestion ?? string.Empty).Trim();" in method
    assert "var orderDependent = IsOrderDependentQuestion(currentQuestion);" in method
    assert "if (!orderDependent" in method
    assert "KnowledgeEngineV2Semantics.HasExplicitSemanticFrame(currentQuestion)" in method
    assert "inheritedConversationContext" in method
