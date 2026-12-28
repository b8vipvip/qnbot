from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
KNOWLEDGE = ROOT / "src" / "Bot" / "ChromeNs" / "KnowledgeLearningService.cs"
RUNTIME_BRIDGE = ROOT / "src" / "Bot" / "ChromeNs" / "BuyerSessionAgentRuntimeBridge.cs"
DELIVERY_WATCHDOG = ROOT / "src" / "Bot" / "ChromeNs" / "SendDeliveryWatchdog.cs"


def _text(path: Path) -> str:
    return path.read_text(encoding="utf-8-sig")


def test_known_bot_seller_echo_is_rejected_before_manual_learning_side_effects():
    source = _text(KNOWLEDGE)
    start = source.index("public static void ObserveManualReplyForLearning(")
    end = source.index("public static bool TryTakeSendBlock(", start)
    method = source[start:end]

    bot_guard = method.index("IsBotAnswer(seller, buyer, sellerEcho, echoTime, shopKey, botCards)")
    manual_answer = method.index("var manualAnswer = sellerEcho;")
    register = method.index('RegisterAnswerSource(seller, buyer, question, manualAnswer, "人工回复")')
    compare = method.index("QueueManualAnswerComparison(")

    assert "BotConversationHistoryStore.TryLoadRangeComplete(" in method
    assert "ShopSettingsScope.Enter(shop)" in method
    assert "SendDeliveryWatchdog.IsKnownBotAnswer(seller, buyer, answer, shopKey)" in source
    assert bot_guard < manual_answer < register < compare
    assert "BotMessageSuffixService.IsBotAuthoredEcho(answer)" in source
    assert "ManualBypass.TryRemove(sendKey, out bypassUntil)" in method


def test_manual_learning_reuses_delivery_watchdog_bot_echo_authority():
    learning = _text(KNOWLEDGE)
    watchdog = _text(DELIVERY_WATCHDOG)
    runtime = _text(RUNTIME_BRIDGE)

    authority_call = "SendDeliveryWatchdog.IsKnownBotAnswer"
    assert authority_call in learning
    assert "public static bool IsKnownBotAnswer(" in watchdog
    assert "KnownBotAnswers[AnswerKey(seller, buyer, answer, shopKey)]" in watchdog
    # The runtime keeps Bot and human seller events distinct; the learning guard consumes
    # the same delivery ledger that establishes Bot ownership instead of duplicating heuristics.
    assert "SellerBotEcho" in runtime
    assert "SellerHumanReply" in runtime


def test_bot_echo_identity_canonicalizes_qianniu_transport_suffix_once():
    watchdog = _text(DELIVERY_WATCHDOG)
    method_start = watchdog.index("private static string Normalize(string value)")
    method = watchdog[method_start:]

    # Qianniu can expose a confirmed Bot seller echo as "... [A]" while the delivery
    # ledger records the buyer-visible body. Keep this transport normalization inside
    # the watchdog's AnswerKey authority so learning does not add another decision layer.
    strip_transport = 'Regex.Replace(value.Trim(), @"\\s*\\[A\\]\\s*$", string.Empty, RegexOptions.IgnoreCase)'
    build_key = "return ConversationKey(seller, buyer, shopKey) + \"#\" + Normalize(answer);"
    assert build_key in watchdog
    assert strip_transport in method
    assert method.index(strip_transport) < method.index('return Regex.Replace(value.Trim(), @"\\s+", string.Empty);')


def test_real_human_reply_path_remains_available_after_bot_echo_guard():
    source = _text(KNOWLEDGE)
    start = source.index("public static void ObserveManualReplyForLearning(")
    end = source.index("public static bool TryTakeSendBlock(", start)
    method = source[start:end]
    bridge = _text(ROOT / "src" / "Bot" / "ChromeNs" / "BuyerSessionAgentRuntimeBridge.cs")

    guard_end = method.index("var manualAnswer = sellerEcho;")
    human_tail = method[guard_end:]
    assert 'RegisterAnswerSource(seller, buyer, question, manualAnswer, "人工回复")' in human_tail
    assert "TryResolveManualEvidenceMessageIds(" in human_tail
    assert "QueueManualAnswerComparison(" in human_tail
    assert "buyerMessageId, humanMessageId" in human_tail
    assert "SendDeliveryWatchdog.MarkManualTakeover" not in method
    assert "BotActivityCoordinator.MarkHumanInteraction" not in method
    assert "BotActivityCoordinator.MarkHumanInteraction(" in bridge
    assert "ResponseProgressTracker.MarkManualIntervention(seller, buyer, text, shopKey);" in bridge


def test_same_human_answer_as_bot_candidate_is_learned_without_blocking_auto_send():
    learning = _text(KNOWLEDGE)
    method = learning[
        learning.index("public static void ObserveManualReplyForLearning("):
        learning.index("public static bool TryTakeSendBlock(")
    ]
    pipeline = _text(ROOT / "src" / "Bot" / "ChromeNs" / "BuyerStreamingReplyPipeline.cs")
    gate = pipeline[
        pipeline.index("public static bool ShouldSend("):
        pipeline.index("internal static class ShopScopedReplyCircuitBreaker")
    ]

    assert "var sameAsCandidate =" in method
    assert "if (!sameAsCandidate && comparableBotSource)" in method
    assert "IsComparableBotAnswerSource(candidateSource)" in method
    assert "QueueManualAnswerComparison(" in method
    assert 'RegisterAnswerSource(seller, buyer, question, manualAnswer, "人工回复")' in method
    assert "SellerHumanReply" not in gate
    assert "人工客服已在本轮作出实质回复或无法确认仅为接待语，禁止重复回复" not in gate
    assert "newerBuyer.Any(x => IsSupersedingBuyerMessage(x.Text))" in gate


def test_manual_learning_uses_one_reliable_bot_history_snapshot_for_all_seller_turns():
    source = _text(KNOWLEDGE)
    resolver = source[
        source.index("private static bool TryResolveManualEvidenceMessageIds("):
        source.index("private static void QueueManualAnswerComparison(")
    ]
    bot_classifier = source[
        source.index("private static bool IsBotAnswer("):
        source.index("private static bool TryResolveManualEvidenceMessageIds(")
    ]

    assert "IList<BotConversationHistoryEntity> botCards" in resolver
    assert "!IsBotAnswer(seller, buyer, x.Text, x.Timestamp, shopKey, botCards)" in resolver
    assert "botCards == null || answerAt == DateTime.MinValue" in bot_classifier
    assert "card.AnswerReadyAtTicks" in bot_classifier
    assert "return true;" in bot_classifier


def test_ambiguous_seller_echo_is_not_promoted_to_human_learning_evidence():
    learning = _text(KNOWLEDGE)
    qn = _text(ROOT / "src" / "Bot" / "ChromeNs" / "QN.cs")
    method = learning[
        learning.index("public static void ObserveManualReplyForLearning("):
        learning.index("public static bool TryTakeSendBlock(")
    ]
    echo_lookup = qn[
        qn.index("internal bool TryGetRecentSellerEchoForLearning"):
        qn.index("private bool IsBuyerMessage", qn.index("internal bool TryGetRecentSellerEchoForLearning"))
    ]

    assert "sellerEchoSortValue <= 0" in method
    assert "latestBuyerSnapshot.LastBuyerEventSortValue > sellerEchoSortValue" in method
    assert "仅跳过人工学习，不阻止Bot自动发送" in method
    assert "OrderByDescending(x => x.SortValue)" in echo_lookup
    assert "latestUnknown.ReceivedAt >= latestKnown.ReceivedAt" in echo_lookup
    assert "SendDeliveryWatchdog.MarkManualTakeover" not in method

