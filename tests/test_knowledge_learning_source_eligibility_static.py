from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def method_body(source: str, signature: str, next_signature: str) -> str:
    start = source.index(signature)
    end = source.index(next_signature, start)
    return source[start:end]


def test_only_real_bot_answer_sources_are_eligible_for_human_comparison():
    source = read("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    method = method_body(
        source,
        "private static bool IsComparableBotAnswerSource(",
        "public static bool TryTakeSendBlock(",
    )

    allowed = (
        '"AI生成"',
        'source.StartsWith("AI生成（"',
        '"Knowledge V2直答"',
        'source.StartsWith("本地知识V2"',
        '"视觉分类辅助AI"',
        '"图片知识辅助AI"',
    )
    for marker in allowed:
        assert marker in method

    excluded = (
        "首条咨询固定回复",
        "首条咨询固定回复-10分钟回访",
        "自动规则固定答复",
        "商品链接预设回复",
        "订单",
        "未知",
    )
    for marker in excluded:
        assert marker not in method
    assert 'string.Equals(source, "本地", StringComparison.Ordinal)' not in method


def test_manual_comparison_requires_eligible_bot_provenance_and_native_message_ids():
    source = read("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    observe = method_body(
        source,
        "public static void ObserveManualReplyForLearning(",
        "private static bool IsComparableBotAnswerSource(",
    )

    assert "var candidateSource = ResolveAnswerSource(seller, buyer, question, candidateAnswer);" in observe
    assert "var comparableBotSource = IsComparableBotAnswerSource(candidateSource);" in observe
    assert "if (!sameAsCandidate && comparableBotSource)" in observe
    assert "TryResolveManualEvidenceMessageIds(" in observe
    assert "QueueManualAnswerComparison(" in observe
    assert "else if (!comparableBotSource)" in observe
    assert "上一条Bot答案来源不具备问答学习资格" in observe


def test_first_inquiry_fixed_reply_is_provenance_only_not_a_comparison_candidate():
    qn = read("src/Bot/ChromeNs/QN.cs")
    fixed_start = qn.index("if (usedFirstInquiryFixedReply)")
    fixed_end = qn.index("else", fixed_start)
    fixed = qn[fixed_start:fixed_end]

    assert '"首条咨询固定回复"' in fixed
    assert "KnowledgeLearningService.RegisterAnswerSource(" in fixed
    assert "QueueManualAnswerComparison(" not in fixed
    assert "QueueLearn(" not in fixed

    returning = read("src/Bot/ChromeNs/ReturningBuyerFirstReplyBridge.Send.cs")
    assert '"首条咨询固定回复-10分钟回访"' in returning
