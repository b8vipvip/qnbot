from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def text(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_message_menu_has_resend_and_edit():
    source = text("src/Bot/AssistWindow/Widget/Robot/CtlConversation.xaml.cs")
    assert 'Header = "重发"' in source
    assert 'Header = "修改"' in source
    assert "EditRequested" in source


def test_local_first_and_source_labels():
    source = text("src/Bot/ChromeNs/MyOpenAI.cs")
    runtime = text("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    pipeline = text("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    assert "var v2Decision = KnowledgeEngineV2Service.Resolve(seller, buyer, question);" in source
    assert "v2Decision.CanDirectReply" in source
    assert "KnowledgeEngineV2RuntimeBridge.TryHandleWithContextAsync(qn, lease)" in pipeline
    assert '"AI生成"' in source
    assert '"AI生成（Knowledge V2上下文）"' in source
    assert "KnowledgeEngineV2Service.Resolve(" in runtime
    assert "TryFindLocalAnswer" not in source

def test_manual_reply_comparison_learning_is_shop_scoped_and_final_send_guard_prevents_duplicates():
    bridge = text("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")
    service = text("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    pipeline = text("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    observer = service[
        service.index("public static void ObserveManualReplyForLearning("):
        service.index("public static bool TryTakeSendBlock(")
    ]
    gate = pipeline[
        pipeline.index("public static bool ShouldSend("):
        pipeline.index("internal static class ShopScopedReplyCircuitBreaker")
    ]
    assert "ObserveManualReplyForLearning" in text("src/Bot/ChromeNs/QNRpa.cs")
    assert "TryBlockForManualReply" not in service
    assert "IsBotAnswer(seller, buyer, sellerEcho, echoTime, shopKey, botCards)" in observer
    assert "ParallelReplyRelevanceGate.IsGreetingOnly(sellerEcho)" in observer
    assert "QueueManualAnswerComparison" in observer
    assert "ManualBypass.TryRemove(sendKey, out bypassUntil)" in observer
    assert "ShopSettingsScope.Enter(shop)" in observer
    assert "SellerHumanReply" not in gate
    assert "newerBuyer.Any(x => IsSupersedingBuyerMessage(x.Text))" in gate
    assert "BotActivityCoordinator.MarkHumanInteraction(" in bridge


def test_learning_dedup_sensitive_redaction_and_per_shop_save_lock():
    source = text("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    assert "ManualComparisons" in source
    assert "var comparisonKey = shopKey + \"|\"" in source
    assert "ManualComparisons.TryRemove(comparisonKey" in source
    assert "ShopContextLocator.ResolveRuntimeByShopId(shopKey)" in source
    assert "ShopSettingsScope.Enter(shop)" in source
    assert "[手机号]" in source
    assert "[API_KEY]" in source
    assert "confidence < 0.95" in source
    assert "KnowledgeEngineV2Repository.TrySaveReviewedDirectAnswer(" in source
    assert "BotFeatureStore.GetKnowledgeBase" not in source
    assert "BotFeatureStore.SaveKnowledgeBase" not in source

def test_knowledge_manager_refreshes_after_learning():
    repository = text("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    incremental = text("src/Bot/Knowledge/KnowledgeEngineV2.Service.Incremental.cs")
    page = text("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert "KnowledgeEngineV2Service.ApplyRecordUpdate(seller, record)" in repository
    assert "internal static void ApplyRecordUpdate" in incremental
    assert "PublishSnapshot(snapshot)" in incremental
    assert "public void RefreshView()" in page
    assert "KnowledgeEngineV2Repository.LoadAll(_seller)" in page

def test_unavailable_session_history_refresh_is_retried():
    source = text("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    section = source.split("if (historyCoverage == null || !historyCoverage.IsComplete)", 1)[1].split(
        "if (turns.Count(x => x.Role == \"user\"", 1)[0]
    assert 'historyCoverage == null' in section
    assert '"history_refresh_unavailable"' in section
    assert "historyErrorCode != \"missing_conversation_scope\"" in section
    assert "historyErrorCode != \"invalid_session_window\"" in section
    assert "historyErrorCode != \"missing_conversation_code\"" in section
    assert "session.HistoryRetryCount < 3" in section
    assert 'report.Error = "history_coverage_incomplete:" + historyErrorCode;' in section



def test_manual_reply_progress_trace_is_written_by_the_canonical_message_observer_only():
    service = text("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    progress = text("src/Bot/ChromeNs/ResponseProgressTracker.cs")
    bridge = text("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")
    trace = text("src/Bot/ChromeNs/MessageProcessingTraceService.cs")

    observer = service[
        service.index("public static void ObserveManualReplyForLearning("):
        service.index("public static bool TryTakeSendBlock(")
    ]
    observation = progress[
        progress.index("public static void MarkManualIntervention("):
        progress.index("public static void ObserveNewBuyerTurn(", progress.index("public static void MarkManualIntervention("))
    ]
    assert "MessageProcessingTraceService.RecordManualObservation" not in observer
    assert "ResponseProgressTracker.MarkManualIntervention(seller, buyer, text, shopKey);" in bridge
    assert "BotActivityCoordinator.MarkHumanInteraction(" in bridge
    assert "MessageProcessingTraceService.RecordManualObservation(seller, buyer, observationDetail, shopKey);" in observation
    assert "string detail, string shopKey = null" in trace
    assert "MessageProcessingTraceService.RecordFailure(seller, buyer, detail, shopKey, entry.TurnKey);" in progress
    assert "MessageProcessingTraceService.RecordCancelled(seller, buyer, detail, shopKey, entry.TurnKey);" in progress



def test_manual_comparison_requires_real_ai_or_knowledge_v2_answer_provenance():
    source = text("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    observer = source[
        source.index("public static void ObserveManualReplyForLearning("):
        source.index("public static bool TryTakeSendBlock(")
    ]
    helper = source.split("private static bool IsComparableBotAnswerSource(", 1)[1].split(
        "public static bool TryTakeSendBlock(", 1
    )[0]
    assert "ResolveAnswerSource(seller, buyer, question, candidateAnswer)" in observer
    assert "IsComparableBotAnswerSource(candidateSource)" in observer
    assert "if (!sameAsCandidate && comparableBotSource)" in observer
    assert "if (!comparableBotSource)" in observer
    assert '"AI生成"' in helper
    assert '"Knowledge V2直答"' in helper
    assert '"首条咨询固定回复"' not in helper
    assert '"短语直答"' not in helper
    assert '"下单后自动回复"' not in helper
