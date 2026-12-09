from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_ai_unavailable_fallback_cooldown_is_shop_configured_and_defaults_to_five_minutes():
    settings = read("src/Bot/Options/CtlRobotOptions.xaml.cs")
    assert "AiUnavailableFallbackCooldownMinutes" in settings
    assert "DefaultAiUnavailableFallbackCooldownMinutes = 5" in settings
    assert "AiUnavailableFallbackCooldownMinutes = DefaultAiUnavailableFallbackCooldownMinutes" in settings
    assert "Math.Max(0, Math.Min(1440, aiUnavailableFallbackCooldown))" in settings
    assert '"AI不可用兜底发送间隔(分钟)"' in settings
    assert "0表示不限制发送间隔" in settings


def test_ai_unavailable_fallback_only_replies_to_substantive_buyer_inquiries():
    source = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    helper = source[
        source.index("private static bool IsEligibleForAiUnavailableFallback"):
        source.index("private static string TryResolveAutoRuleFallback")
    ]
    assert "ParallelReplyRelevanceGate.IsGreetingOnly(question)" in helper
    assert "NonSubstantiveAiUnavailableFallbackMessages.Contains(compact)" in helper
    assert r'Regex.IsMatch(question, @"^[\s\p{P}\p{S}\d]+$")' in helper
    assert "AiUnavailableFallbackInquiryCues.Any" in helper
    assert "return decision != null && decision.Matched;" in helper
    fallback = source[
        source.index("private static string TryResolveAutoRuleFallback"):
        source.index("internal static bool IsV2OfflineFallbackCurrent")
    ]
    assert "IsEligibleForAiUnavailableFallback(question, decision)" in fallback
    assert "当前消息不是需要兜底答复的有效咨询，已跳过" in fallback


def test_cooldown_is_per_shop_buyer_durable_and_committed_only_after_delivery_or_indeterminate_send():
    service = read("src/Bot/ChromeNs/AiUnavailableFallbackThrottleService.cs")
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    vision = read("src/Bot/ChromeNs/VisionWithdrawalAwarePipeline.cs")
    assert 'GetStateRoot(shop)' in service
    assert 'CrossProcessAtomicStateFile.Acquire(' in service
    assert 'ai-unavailable-fallback-cooldowns.json' in service
    assert 'LastSentUtcTicks' in service
    assert 'NormalizeIdentity(seller)' in service
    assert 'NormalizeIdentity(buyer)' in service
    assert 'if (delivered || indeterminate)' in service
    assert 'if (aiUnavailableFallbackUsed)' in pipeline
    assert 'AiUnavailableFallbackThrottleService.TryReserveForShopKey(' in pipeline
    assert 'AiUnavailableFallbackThrottleService.Complete(' in pipeline
    assert 'sendOk, sendIndeterminate' in pipeline
    assert 'aiUnavailableFallbackUsed = false;' in pipeline
    assert 'AiUnavailableFallbackThrottleService.TryReserveForShopKey(' in vision
    assert 'AiUnavailableFallbackThrottleService.Complete(' in vision


def test_ai_budget_timeout_and_pipeline_exceptions_use_fallback_but_explicit_cancellation_does_not():
    source = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    assert '"ai_total_budget_exhausted"' in source
    assert '"ai_pipeline_exception"' in source
    timeout = source[
        source.index('catch (OperationCanceledException)', source.index('var answerTask = StreamingBuyerAnswerService.GetAnswerAsync')):
        source.index('catch (Exception ex)', source.index('var answerTask = StreamingBuyerAnswerService.GetAnswerAsync'))
    ]
    assert 'lease.IsCurrent && !lease.CancellationToken.IsCancellationRequested' in timeout
    assert 'TryResolveAiUnavailableFallback(' in timeout
    assert '当前回复任务已被显式失效，答案不会发送' in timeout
    vision = read("src/Bot/ChromeNs/VisionWithdrawalAwarePipeline.cs")
    assert '"vision_ai_pipeline_exception"' in vision
