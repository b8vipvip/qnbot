from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_human_seller_reply_is_observation_only_for_all_text_auto_reply_paths():
    learning = read("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    rpa = read("src/Bot/ChromeNs/QNRpa.cs")
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    gate_source = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    fixed_source = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    returning = read("src/Bot/ChromeNs/ReturningBuyerFirstReplyBridge.Send.cs")
    observer = learning[
        learning.index("public static void ObserveManualReplyForLearning("):
        learning.index("public static bool TryTakeSendBlock(")
    ]
    gate = gate_source[
        gate_source.index("public static bool ShouldSend("):
        gate_source.index("internal static class ShopScopedReplyCircuitBreaker")
    ]
    fixed = fixed_source[
        fixed_source.index("private static async Task<CanonicalPreMergeOutcome> SendFixedAsync("):
        fixed_source.index("private static bool TryResolveOffHours")
    ]
    assert "SendDeliveryWatchdog.MarkManualTakeover" not in observer
    assert "BotActivityCoordinator.MarkHumanInteraction" not in observer
    assert "不取消、不阻塞Bot自动回复" in observer
    assert "Action manualReplyObserver" in rpa
    assert "Action manualReplyObserver" in native
    assert "if (manualReplyObserver != null) manualReplyObserver();" in rpa
    assert "if (manualReplyObserver != null) manualReplyObserver();" in native
    assert "SellerHumanReply" not in gate
    assert "BotActivityCoordinator" not in gate
    assert 'x.Role == "user"' in gate
    assert "newerBuyer.Any(x => IsSupersedingBuyerMessage(x.Text))" in gate
    assert "HasOnlyGreetingHumanReplies" not in fixed
    assert "skipFirstInquiryGreeting" not in fixed
    assert "ParallelReplyRelevanceGate.ShouldSend" in fixed
    assert "人工接管" not in returning[returning.index("ParallelReplyRelevanceGate.ShouldSend"):returning.index("Func<bool> preSendGuard")]
