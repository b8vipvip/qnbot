from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_text_ai_budget_finishes_before_absolute_generation_watchdog():
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    agent = read("src/Bot/ChromeNs/BuyerSessionAgent.cs")
    watchdog = read("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")

    assert "internal const int TotalAiBudgetSeconds = 120" in pipeline
    assert "generationCts.CancelAfter(TimeSpan.FromSeconds(TotalAiBudgetSeconds))" in pipeline
    assert "StreamPhaseBudgetSeconds" not in pipeline
    assert "StreamAttemptDefaultSeconds" not in pipeline
    assert "StreamAttemptMaxSeconds" not in pipeline
    assert "StructuredFallbackSeconds" not in pipeline
    assert "timeoutCts" not in pipeline
    assert "The caller's generation token is the only client-side timeout owner." in pipeline
    assert "TryResolveV2OfflineFallback(" in pipeline
    assert "Knowledge V2 AI故障兜底" in pipeline
    assert "SmartReplyRouterService.CanUseOfflineKnowledgeFallback(plan)" not in pipeline
    budget = " ".join(agent.split("AbsoluteGenerationAgeSeconds =", 1)[1].split(";", 1)[0].split())
    assert budget == ("BuyerStreamingReplyPipeline.TotalAiBudgetSeconds "
                      "+ BuyerStreamingReplyPipeline.PreSendValidationBudgetSeconds "
                      "+ QN.ReliableSendBudgetSeconds * 3 "
                      "+ QN.UiLeaseRecoveryBudgetSeconds + 10")
    assert "BuyerSessionAgent.AbsoluteGenerationAgeSeconds" in watchdog


def test_bot_web_sync_404_is_deployment_skew_not_five_second_error_storm():
    sync = read("src/Bot/ChromeNs/BotWebAutoReplyRulesSyncService.cs")

    assert "UnsupportedEndpointBackoffMinutes = 15" in sync
    assert "AuthFailureBackoffMinutes = 5" in sync
    assert "TransientBackoffBaseSeconds = 15" in sync
    assert "TransientBackoffMaxSeconds = 300" in sync
    assert "response.StatusCode == HttpStatusCode.NotFound" in sync
    assert "response.StatusCode == HttpStatusCode.MethodNotAllowed" in sync
    assert "保留Windows本地规则并降频探测" in sync
    assert "ScheduleTransientBackoff(state)" in sync
    assert "state.UnsupportedEndpointLogged = false" in sync