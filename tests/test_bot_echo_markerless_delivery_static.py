from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def text(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_delivery_matching_uses_one_canonical_buyer_visible_identity():
    watchdog = text("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")

    normalize = watchdog.index("private static string Normalize(string value)")
    strip_marker = watchdog.index("BotOutboundMessageFormatter.StripAiMarker", normalize)
    strip_transport = watchdog.index('Regex.Replace(value.Trim(), @"\\s*\\[A\\]\\s*$"', strip_marker)
    whitespace = watchdog.index('return Regex.Replace(value.Trim(), @"\\s+", string.Empty);', strip_transport)
    answer_key = watchdog.index('return ConversationKey(seller, buyer, shopKey) + "#" + Normalize(answer);')

    # Bot ownership is decided by the watchdog ledger. Both the internal AI marker and
    # Qianniu's transport-only [A] echo suffix must disappear before the AnswerKey is built,
    # rather than being compensated for later in manual-learning code.
    assert normalize < strip_marker < strip_transport < whitespace
    assert answer_key >= 0


def test_rpa_registers_pending_delivery_before_real_send_action():
    rpa = text("src/Bot/ChromeNs/QNRpa.cs")

    pending = rpa.index("SendDeliveryWatchdog.EnsurePending(")
    assert "shopKey" in rpa[pending:pending + 180]
    real_send = rpa.index("TrySendTextNativeFirstAsync(", pending)

    assert pending < real_send


def test_human_observation_still_requires_bot_delivery_checks_to_fail_first():
    monitor = text("src/Bot/ChromeNs/QnRuntimeSafetyMonitor.cs")
    bridge = text("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")

    confirm = monitor.index("TryConfirmBotDelivery(seller, buyer, texts, shopKey, message, receivedAt)")
    marker = monitor.index("texts.FirstOrDefault(IsExplicitBotAuthoredReply)", confirm)
    suffix = bridge.index("BotMessageSuffixService.IsBotAuthoredEcho(text)")
    bridge_confirm = bridge.index("if (botEcho)\n                    SendDeliveryWatchdog.ConfirmObservedSellerEcho(seller, buyer, text, shopKey, message, receivedAt);")
    activity = bridge.index("BotActivityCoordinator.MarkHumanInteraction(")
    manual = bridge.index("ResponseProgressTracker.MarkManualIntervention")

    assert confirm < marker
    assert suffix < bridge_confirm < activity < manual
    assert "ResponseProgressTracker.MarkManualIntervention" not in monitor
    assert "CancelActiveBuyerGeneration" not in monitor
    assert "未取消Bot generation" in bridge


def test_first_inquiry_and_segmented_order_replies_share_the_reliable_send_path():
    deterministic = text("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")
    qn = text("src/Bot/ChromeNs/QN.cs")

    assert "FirstInquiryFixedReplyService.TryResolve" in deterministic
    assert "item.BuyerNick, answer, 3, generationToken, preSendGuard" in deterministic
    assert 'const string segmentToken = "{分段符}"' in qn
    core = qn.split("private async Task<bool> SendTextWithRetryCoreAsync(", 1)[1]
    segments = core.split('const string segmentToken = "{分段符}";', 1)[1].split(
        "text = BotMessageSuffixService.Apply(", 1
    )[0]
    assert "await SendTextWithRetryCoreAsync(buyer, segment, retryCount, cancellationToken,\n                            preSendGuard, onIndeterminate, segmentIndex == 0 ? onUiLeaseDeferred : null)" in segments

def test_legacy_fixed_reply_rechecks_manual_takeover_before_send_and_retry():
    deterministic = text("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")
    method = deterministic[
        deterministic.index("private static async Task<bool> SendFixedAsync"):
        deterministic.index("public static async Task<bool> TryHandleAsync")
    ]

    assert "Func<bool> preSendGuard = () =>" in method
    assert "Params.Robot.CanUseRobotReal" in method
    assert "Params.Robot.GetIsAutoReply()" in method
    assert method.index("Params.Robot.GetIsAutoReply()") < method.index(
        "ParallelReplyRelevanceGate.ShouldSend("
    )
    assert "ParallelReplyRelevanceGate.ShouldSend(" in method
    assert "item.ShopKey" in method
    assert "item.BuyerNick, answer, 3, generationToken, preSendGuard" in method

def test_send_watchdog_checkpoint_must_be_durable_before_any_physical_dispatch():
    watchdog = text("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    rpa = text("src/Bot/ChromeNs/QNRpa.cs")
    qn = text("src/Bot/ChromeNs/QN.cs")
    manual_resend = text("src/Bot/AssistWindow/Widget/Robot/CtlRobot.xaml.cs")

    persist = watchdog.split("private static bool PersistPending", 1)[1].split(
        "private static bool PersistTerminal", 1
    )[0]
    activate = watchdog.split("private static bool Activate", 1)[1].split(
        "public static bool ConfirmDelivery", 1
    )[0]
    ensure = watchdog.split("public static string EnsurePending", 1)[1].split(
        "public static bool MarkSubmissionAccepted", 1
    )[0]
    expectation = watchdog.split("public static bool ExpectDelivery", 1)[1].split(
        "public static string EnsurePending", 1
    )[0]
    assert "return true;" in persist and "return false;" in persist
    assert "for (var attempt = 0; attempt < 3; attempt++)" in persist
    assert "Thread.Sleep(40 * (attempt + 1))" in persist
    assert "if (!PersistPending(pending))" in activate
    assert "Interlocked.Exchange(ref pending.Started, 0)" in activate
    assert "return Activate(pending) ? pending.Id : string.Empty;" in ensure
    # An existing checkpoint must be claimed under its lock and persisted before
    # the caller can obtain a watchdog ID. A duplicate claim stays fail-closed.
    existing = ensure.split("if (pending != null)", 1)[1].split("else", 1)[0]
    assert existing.index("lock (pending.Sync)") < existing.index("|| pending.Started != 0")
    assert existing.index("|| pending.Started != 0") < existing.index("return string.Empty;")
    assert existing.index("return string.Empty;") < existing.index("Interlocked.Exchange(ref pending.Started, 1)")
    assert existing.index("Interlocked.Exchange(ref pending.Started, 1)") < existing.index("if (!PersistPending(pending))")
    failed_persist = existing.split("if (!PersistPending(pending))", 1)[1]
    assert failed_persist.index("Interlocked.Exchange(ref pending.Started, 0)") < failed_persist.index("return string.Empty;")
    fresh = ensure.split("Started = 1,", 1)[1]
    assert fresh.index("if (!PersistPending(pending))") < fresh.index("Pending.TryRemove(pending.Id, out ignored)") < fresh.index("return Activate(pending)")
    assert "Interlocked.CompareExchange(ref existing.Started, 0, 0) != 0" in expectation
    assert "var watchdogId = SendDeliveryWatchdog.EnsurePending(" in rpa
    assert "if (string.IsNullOrWhiteSpace(watchdogId))" in rpa
    assert rpa.index("if (string.IsNullOrWhiteSpace(watchdogId))") < rpa.index("TrySendTextNativeFirstAsync(", rpa.index("var watchdogId"))
    assert "var watchdogId = SendDeliveryWatchdog.ExpectDelivery(" in qn
    assert "? SendDeliveryWatchdog.EnsurePending(seller, buyer, text, shop.ShopKey)" in qn
    assert "if (string.IsNullOrWhiteSpace(watchdogId))" in qn
    assert "if (!SendDeliveryWatchdog.ExpectDelivery(" in manual_resend
    assert "force: true" in manual_resend
