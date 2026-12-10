from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_validator_has_pass_regenerate_safe_fallback_actions():
    code = read("src/Bot/ChromeNs/PreSendAnswerValidator.cs")
    assert "AnswerValidationAction" in code
    assert "Pass" in code
    assert "Regenerate" in code
    assert "SafeFallback" in code
    assert "AnswerValidationAction.Manual" not in code
    assert "BuildRegenerationInstruction" in code
    assert "secondAttempt" in code


def test_validator_checks_unsupported_claims_and_question_coverage():
    code = read("src/Bot/ChromeNs/PreSendAnswerValidator.cs")
    assert "ConcreteNumberRegex" in code
    assert "AbsolutePromisePhrases" in code
    assert "ConcreteStatusClaims" in code
    assert "HasKnowledgeContradiction" in code
    assert "询问价格" in code
    assert "询问时间/时效" in code
    assert "确认是否支持" in code
    assert "询问操作方法" in code
    assert "故障排查" in code
    assert "系统提示词" in code
    assert "语言模型" in code


def test_dedup_pipeline_uses_automatic_safe_fallback_after_validation():
    code = read("src/Bot/ChromeNs/ReplyDeduplicationService.cs")
    assert "PreSendAnswerValidator.Validate(" in code
    assert "AnswerValidationAction.SafeFallback" in code
    assert "TryBuildSafeFallback" in code
    assert "自动安全兜底" in code
    assert "发送前校验要求人工确认" not in code
    assert "建议转人工进一步核查" not in code


def test_trusted_exact_local_knowledge_does_not_trigger_extra_ai_call():
    code = read("src/Bot/ChromeNs/ReplyDeduplicationService.cs")
    guard = code.index("if (preserveTrustedAnswer)")
    validate = code.index("PreSendAnswerValidator.Validate(", guard)
    assert guard < validate
    assert 'Source = "权威知识V2"' in code[guard:validate]
    assert "return new ReplyDeduplicationResult" in code[guard:validate]
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    assert "IsV2OfflineFallbackCurrent(" in pipeline
    assert "answer, lease.CancellationToken, false," in pipeline


def test_build_targets_include_validator():
    targets = read("src/Directory.Build.targets")
    assert "PreSendAnswerValidator.cs" in targets

def test_price_faq_safe_fallback_uses_the_approved_direct_shop_reply():
    code = read("src/Bot/ChromeNs/ReplyDeduplicationService.cs")
    start = code.index("private static string BuildSafeFallback(string question)")
    end = code.index("private static bool ContainsAny", start)
    fallback = code[start:end]
    assert 'if (ContainsAny(compact, "多少钱", "价格", "价钱", "费用", "收费"))' in fallback
    assert "点击下单后可以查看对应规格的有效期和价格说明，请按需选择。" in fallback
    assert "目前无法仅凭当前消息确认具体价格" not in fallback


def test_explicit_current_question_intent_overrides_previous_conversation_topic():
    code = read("src/Bot/ChromeNs/ConversationStateService.cs")
    assert "state.BuyerGoal = ResolveBuyerGoal(currentQuestion, state.CurrentTopic);" in code
    start = code.index("private static string ResolveBuyerGoal")
    end = code.index("public static string BuildPromptAddon", start)
    resolver = code[start:end]
    assert "KnowledgeEngineV2Semantics.HasExplicitSemanticFrame(current)" in resolver
    assert "return DetectIntent(intentSource);" in resolver


def test_explicit_current_question_also_replaces_previous_conversation_topic():
    code = read("src/Bot/ChromeNs/ConversationStateService.cs")
    assert "KnowledgeEngineV2Semantics.HasExplicitSemanticFrame(current)" in code
    assert "if (IsStandaloneTopicText(current)" in code



def test_generic_ai_unavailable_message_is_not_hardcoded_in_answer_validation_fallback():
    code = read("src/Bot/ChromeNs/ReplyDeduplicationService.cs")
    assert "我暂时无法确认具体情况" not in code
    assert "我暂时无法确认具体情况，请提供商品链接" not in code
    start = code.index("private static string BuildSafeFallback(string question)")
    end = code.index("private static bool ContainsAny", start)
    fallback = code[start:end]
    assert "return string.Empty;" in fallback
    assert "点击下单后可以查看对应规格的有效期和价格说明，请按需选择。" in fallback



def test_semantic_conclusion_evidence_uses_predicate_specific_channel_state_and_procedure_matching():
    code = read("src/Bot/ChromeNs/PreSendAnswerValidator.cs")
    semantic = code[
        code.index("private static bool HasSemanticConclusionEvidence"):
        code.index("private static int CapabilityEvidencePolarity")
    ]
    assert "HasMatchingPaymentMethodEvidence(claim, candidate)" in semantic
    assert "HasMatchingInventoryEvidence(claim, candidate)" in semantic
    assert "HasMatchingProcedureEvidence(claim, candidate)" in semantic
    assert "questionPredicate" in semantic
    assert "ExtractPaymentChannels" in semantic
    assert "InventoryEvidencePolarity" in semantic
    assert "IsOrderedSubsequence" in semantic
    assert "HasNegativeProcedureAction" in semantic
