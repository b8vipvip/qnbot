"""Every confirmed physical Bot text send gets an independent durable server trace."""
from pathlib import Path
ROOT = Path(__file__).resolve().parents[1]
def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")

def test_confirmed_watchdog_ledger_is_the_durable_outbox():
    s = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    assert "ReplyTraceUploaded integer not null default 0" in s
    assert "where Terminal<>0 and Delivered<>0 and ReplyTraceUploaded=0 and PhysicalAttemptStarted<>0" in s
    assert "where ShopKey=? and Seller=? and Terminal<>0 and Delivered<>0 and ReplyTraceUploaded=0" in s
    assert "(Delivered=0 or ReplyTraceUploaded<>0)" in s
    assert "set ReplyTraceUploaded=1 where ShopKey=? and Id=?" in s
    confirm = s.split("public static bool ConfirmDelivery", 1)[1].split("public static bool IsKnownBotAnswer", 1)[0]
    assert confirm.index("PersistTerminal(pending, true)") < confirm.index("Pending.TryRemove(pair.Key, out removed)")
    assert "SchedulePendingPersistenceRetry(pending)" in confirm

def test_offline_and_restart_replay_uses_stable_ids_not_text_dedup():
    s = read("src/Bot/ChromeNs/MessageProcessingTraceService.cs")
    assert "ReadUnuploadedReplyShops()" in s
    assert "ReadUnuploadedReplies(uploadShop.ShopKey, uploadShop.SellerNick, 100)" in s
    assert 'EventId = "bot-send-" + row.Id + "-" + i' in s
    assert 'TraceId = "bot-send-" + row.Id' in s
    assert 'Stage = i == 0 ? "bot_reply_sent" : "bot_reply_content_part"' in s
    assert 'Status = i == 0 ? "success" : "detail"' in s
    assert "batch.Concat(durableEvents).Select(ToJson)" in s
    assert s.index("if (!response.IsSuccessStatusCode)") < s.index("AcknowledgeReplyTraces(uploadShop.ShopKey, durableIds)")
    assert 'acknowledgement.Value<string>("shop_key")' in s
    assert "char.IsHighSurrogate" in s

def test_order_segments_preserve_source_and_manual_commands_are_not_bot_sends():
    order = read("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    assert "plan.ShopKey, plan.Seller, plan.Buyer, BuildPlanQuestion(plan), resolution.Source" in order
    assert "SendDeliveryWatchdog.ReconcileVerifiedOrderDelivery(" in order
    assert "plan.Seller, plan.Buyer, text, plan.ShopKey, sendStartedAt" in order
    assert "Web控制台人工回复" in read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    assert "企业微信人工回复" in read("src/Bot/ChromeNs/WeComAppBridgeClient.cs")
    assert "IsOperatorSource(pending.Source) ? 1 : 0" in read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")

def test_control_plane_supports_new_stages_and_preserves_multiline_reply_text():
    s = read("services/api-control-plane/message_processing_traces.py")
    assert 'if event.stage in ("bot_reply_sent", "bot_reply_content_part")' in s
    assert "INSERT OR IGNORE" in s
    js = read("services/api-control-plane/static/message-traces.js")
    assert 'bot_reply_sent:"Bot实际发送回复"' in js
    assert "white-space:pre-wrap;overflow-wrap:anywhere" in js

def test_segment_source_and_remote_order_reconciliation_are_scoped():
    watchdog = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    assert "BeginSegmentTraceSource(" in read("src/Bot/ChromeNs/QN.cs")
    assert "pending.Question, pending.Source" in watchdog
    assert "matches.Count != 1 || matches[0].Delivered != 0" in watchdog
    assert "WatchStartedAtTicks>=?" in watchdog
    assert 'pending.SubmissionEvidence = "卖家消息回显确认";' in watchdog
    assert "SubmissionEvidence=?,SubmissionAcceptedTicks=?" in watchdog
    assert "首条咨询固定回复-10分钟回访" in read("src/Bot/ChromeNs/ReturningBuyerFirstReplyBridge.Send.cs")
    assert "代充接待安全规则" in read("src/Bot/ChromeNs/ManualRechargeAssistantService.cs")


def test_trace_limits_and_physical_send_time_are_stable():
    trace = read("src/Bot/ChromeNs/MessageProcessingTraceService.cs")
    assert "Math.Min(3600000, durationMs)" in trace
    assert "Math.Max(0, max - 3)" in trace
    assert "new DateTime(row.WatchStartedAtTicks)" in trace
    assert "var uploadShop = state.Shop;" in trace
    legacy = read("src/Bot/ChromeNs/QN.cs").split("public async Task<bool> SendTextAsync", 1)[1].split("public Task<bool> SendTextWithRetryAsync", 1)[0]
    assert legacy.index("EnsurePending(seller, buyer, text, shop.ShopKey)") < legacy.index("client.SendPinnedTimiMsgAsync")
    assert legacy.index("TryCapturePhysicalSendStarted(") < legacy.index("dispatch();")
    assert 'response == "__QNBOT_SEND_FENCE_REJECTED__"' in legacy
    assert "TryCancelRejectedPhysicalSend(physicalAttempt)" in legacy
    assert "MarkSubmissionAccepted(" not in legacy
    assert "HasRecentBotEcho(" not in legacy
    assert "IsCapturedPhysicalSendDelivered(physicalAttempt)" in legacy


def test_legacy_send_grace_never_reassigns_cached_text_to_a_physical_attempt():
    qn = read("src/Bot/ChromeNs/QN.cs")
    watchdog = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    legacy = qn.split("private async Task<bool> SendTextCoreAsync(", 1)[1].split("public Task<bool> SendTextWithRetryAsync", 1)[0]
    assert legacy.index("bindDeliveryProof?.Invoke(hasDeliveryProof)") < legacy.index("client.SendPinnedTimiMsgAsync")
    assert legacy.index("physicalAttempt = captured;") < legacy.index("dispatch();")
    assert "HasRecentBotEcho(" not in legacy
    assert "ConfirmDelivery(" not in legacy

    retry = qn.split("private async Task<bool> SendTextWithRetryCoreAsync(", 1)[1].split("private QN FindAuthoritativeShopSendOwner", 1)[0]
    assert "currentDeliveryProof != null && currentDeliveryProof()" in retry
    assert "currentDeliveryProof = null;\n                    ok = await SendTextCoreAsync" in retry
    assert "HasRecentBotEcho(" not in retry
    assert retry.count("StopForUnattributedSellerEcho(") == 3
    assert retry.count("WaitForSellerEchoGraceAsync(hasDeliveryProof,") == 5
    proof = watchdog.split("internal static bool IsCapturedPhysicalSendDelivered(", 1)[1].split("internal static bool MarkSubmissionAccepted(CapturedPhysicalSend", 1)[0]
    assert "attempt.PendingIdentity as PendingDelivery" in proof
    assert "lock (pending.Sync)" in proof
    assert "pending.PhysicalAttemptGeneration == attempt.Generation" in proof
    assert "pending.Terminal != 0" in proof
    assert "pending.TerminalDelivered" in proof


def test_modern_retry_reads_only_the_physical_capture_of_its_current_invocation():
    qn = read("src/Bot/ChromeNs/QN.cs")
    rpa = read("src/Bot/ChromeNs/QNRpa.cs")
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    modern = rpa.split("internal async Task<bool> SendTextWithDeliveryProofAsync", 1)[1].split("private string SellerNick", 1)[0]
    assert "IsCapturedPhysicalSendDelivered(Volatile.Read(ref currentAttempt))" in modern
    assert "Interlocked.Exchange(ref currentAttempt, attempt)" in modern
    assert "OpenAndSendText(buyer, text, shopKey, preSendGuard, cancellationToken, recordPhysicalAttempt)" in modern
    assert "domAttempt = attempt; recordPhysicalAttempt?.Invoke(attempt)" in native
    assert "hwndAttempt = attempt; recordPhysicalAttempt?.Invoke(attempt)" in native
    assert "uiaAttempt = captured;\n                    recordPhysicalAttempt?.Invoke(captured)" in native
    assert "legacyAttempt = captured;\n                recordPhysicalAttempt?.Invoke(captured)" in rpa

    ambiguous = qn.split("private bool StopForUnattributedSellerEcho", 1)[1].split("private async Task<bool> WaitForSellerEchoGraceAsync", 1)[0]
    assert "!HasRecentBotEcho(buyer, text, since)" in ambiguous
    assert "SetSendIndeterminate(" in ambiguous
    first = qn.index('IsPreSendGuardSatisfied(preSendGuard, "首次发送")')
    start_retry = qn.index("for (var i = 0; !ok && i < retry; i++)", first)
    retry_dispatch = qn.index("ok = await SendTextCoreAsync", start_retry)
    assert qn[start_retry:retry_dispatch].count("if (StopForUnattributedSellerEcho(") == 2


def test_legacy_send_checks_cancellation_on_both_sides_of_physical_checkpoint():
    qn = read("src/Bot/ChromeNs/QN.cs")
    start = qn.index("var response = await client.SendPinnedTimiMsgAsync(")
    sentinel = qn.index('response == "__QNBOT_SEND_FENCE_REJECTED__"', start)
    dispatch = qn[start:sentinel].split("var allowed = dispatchFence(() =>", 1)[1]
    cancel = "if (cancellationToken.IsCancellationRequested) return;"
    assert dispatch.count(cancel) == 2
    checkpoint = dispatch.index("TryCapturePhysicalSendStarted(")
    assert dispatch.index(cancel) < checkpoint
    assert checkpoint < dispatch.index("physicalAttempt = captured;") < dispatch.rindex(cancel)
    assert dispatch.rindex(cancel) < dispatch.index("dispatch();")
    rejection = qn[sentinel:qn.index("catch (Exception ex)", sentinel)]
    assert "TryCancelRejectedPhysicalSend(physicalAttempt)" in rejection
    assert 'SetSendIndeterminate("旧版接口发送检查点"' in rejection
    assert "CancelPending(seller, buyer, text" in rejection
