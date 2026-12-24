from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(rel):
    return (ROOT / rel).read_text(encoding="utf-8-sig")


def test_deterministic_rule_gates_follow_generation_cancellation_with_correct_failure_policy():
    s = read("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")
    assert "await gate.WaitAsync();" not in s

    # Ordinary work-hours fixed rules must serialize for the lifetime of the current generation.
    # A timeout must not fail-open into AI while an earlier deterministic reply may still be sending.
    ordinary_gate = s.index("var generationToken = item.SessionGeneration > 0")
    offhours = s.index("private static async Task<bool> HandleOffHoursExclusiveAsync")
    ordinary_block = s[ordinary_gate:offhours]
    assert "GetCancellationToken(" in ordinary_block
    assert "AcquireKeyedGateAsync(BuyerGates, key, generationToken)" in ordinary_block
    assert "gateLease.Dispose()" in ordinary_block
    assert "WaitAsync(1800)" not in ordinary_block
    assert "已放行消息合并/AI链路" not in ordinary_block
    assert "固定规则串行等待期间generation已失效" in ordinary_block
    assert "return false;" in ordinary_block

    # Off-hours remains separately bounded + fail-closed because no Knowledge/AI answer is allowed
    # during the configured off-hours window. Its lease also releases the per-buyer entry.
    scoped = s.index("private static async Task<bool> HandleScopedBeforeMergeAsync", offhours)
    offhours_block = s[offhours:scoped]
    assert "TryAcquireKeyedGateAsync(OffHoursGates, buyerKey, 1800)" in offhours_block
    assert "gateLease == null" in offhours_block
    assert "gateLease.Dispose()" in offhours_block
    assert "fail-closed阻止Knowledge/AI链路" in offhours_block
    assert "return false;" in offhours_block


def test_forwarded_duplicate_session_cannot_be_promoted_for_commands():
    s = read("src/Bot/ChromeNs/CDPClient.cs")
    assert 'PreferRuntimeSession(sellerNick, physicalSourceSession, buyerNick, "onConversationChange")' not in s
    assert 'PreferRuntimeSessionByShopId(shopKey, sellerNick, SessionId, buyerNick, "onConversationChange")' in s


def test_order_retry_requires_remote_delivery_verification():
    order = read("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    verifier = read("src/Bot/ChromeNs/QN.DeliveryVerification.cs")
    assert "VerifySellerEchoInRemoteHistoryAsync" in order
    assert "RemoteSellerEchoVerification.Unavailable" in order
    assert "MarkDeliveryUncertain" in order
    assert "action_delivery_uncertain" in order
    assert '"im.singlemsg.GetRemoteHisMsg"' in verifier
    assert "RemoteSellerEchoVerification.Delivered" in verifier


def test_recovered_buyer_media_uses_verified_conversation_plus_buyer_alias():
    s = read("src/Bot/ChromeNs/QN.MessageRecovery.cs")
    assert "IsRecoveredBuyerMessageForTarget" in s
    assert "AreBuyerAliasesEquivalentInShop(seller, message.fromid.nick, buyer)" in s


def test_raw_receive_payload_is_not_logged():
    s = read("src/Bot/ChromeNs/QN.cs")
    assert 'Log.Info("收到千牛新消息事件: " + e.Message)' not in s
    assert 'Log.Error("收到新消息但无法解析: " + e.Message)' not in s
    assert "收到千牛新消息事件: payloadLength=" in s


def test_manual_comparison_cancellation_is_not_generic_failure():
    files = list((ROOT / "src").rglob("*.cs"))
    sources = [p.read_text(encoding="utf-8-sig") for p in files]
    assert any("人工答案对比学习任务已取消" in s and "catch (OperationCanceledException)" in s for s in sources)


def test_order_delivery_uncertain_does_not_become_long_delivered_reservation():
    s = read("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    assert 'string.Equals(actionReason, "action_already_delivered", StringComparison.Ordinal)' in s
    assert 'OrderPlacedAutoReplyService.Complete(plan, true);' in s
    assert 'else if (!string.Equals(actionReason, "action_inflight", StringComparison.Ordinal))' in s
    assert '!string.Equals(actionReason, "precision_risk_order_id", StringComparison.Ordinal)' not in s


def test_order_action_identity_canonicalizes_buyer_aliases():
    s = read("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    assert "private static string NormalizeBuyer(string seller, string buyer)" in s
    assert "BuyerIdentityAliasService.ResolveInternalNick" in s
    assert 'NormalizeBuyer(record.Seller, record.Buyer) == NormalizeBuyer(plan.Seller, plan.Buyer)' in s
    assert 'Normalize(seller) + "#" + NormalizeBuyer(seller, buyer)' in s


def test_buyer_business_dedupe_is_claimed_only_after_role_classification():
    s = read("src/Bot/ChromeNs/QN.cs")
    method = s[s.index("private Task ProcessIncomingMessageAsync"):s.index("private async Task ProcessBuyerBurstAsync")]
    seller_pos = method.index("if (IsSellerMessage(message))")
    buyer_pos = method.index("if (!IsBuyerMessage(message))")
    ingress_identity = method.index("ConversationContextStore.RefreshAndRecordForIngress(")
    handled_pos = method.index("_handledBuyerMessageDeduplicator.TryAccept(businessMessageKey)")
    transport_pos = method.index("_incomingMessageDeduplicator.TryAccept(messageKey)")
    assert seller_pos < transport_pos < buyer_pos < ingress_identity < handled_pos
    assert method.count("_incomingMessageDeduplicator.TryAccept(messageKey)") == 1
    assert "canonicalMessageKey = ConversationContextStore.RefreshAndRecordForIngress" in method


def test_legacy_text_path_cannot_complete_an_ai_error():
    s = read("src/Bot/ChromeNs/QN.cs")
    method = s[s.index("private async Task ProcessTextBurstAsync"):s.index("private async Task ProcessBuyerBurstAsync") if False else s.index("private async Task ProcessVisionBurstAsync")]
    failure_check = 'if (string.IsNullOrWhiteSpace(answer) || answer.StartsWith("错误：", StringComparison.Ordinal))'
    assert failure_check in method
    assert method.index(failure_check) < method.index("ResponseProgressTracker.SetAnswerReady(")
    failure_block = method[method.index(failure_check):method.index("var answerReadyAt = DateTime.Now;")]
    assert "ResponseProgressTracker.Fail" in failure_block
    assert "ResponseProgressTracker.Complete" not in failure_block


def test_streaming_timeout_is_terminal_failure_not_completed():
    s = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    catch_start = s.index("catch (OperationCanceledException)")
    catch_end = s.index("catch (Exception ex)", catch_start)
    block = s[catch_start:catch_end]
    assert "ResponseProgressTracker.Fail" in block
    assert "return;" in block
    assert "ResponseProgressTracker.Complete" not in block


def test_wecom_reason_is_bounded_below_control_plane_limit():
    s = read("src/Bot/ChromeNs/WeComAppBridgeClient.cs")
    assert '["reason"] = SafePayload(rawReason, 480)' in s
    assert "schema limits reason to 500" in s


def test_central_log_redaction_covers_colons_and_json_identity_fields():
    s = read("src/BotLib/Log.cs")
    assert "(?:=|:|：)" in s
    assert "RuntimeIdentityJsonFieldRegex" in s
    for key in ("seller", "buyer", "session", "客服", "买家"):
        assert key in s


def test_websocket_diagnostics_distinguish_page_channels_from_business_cdp():
    s = read("src/Bot/ChromeNs/MyWebSocketServer.cs")
    assert '"已连接｜业务CDP=" + authoritativeCdpSessionCount + "｜页面通道=" + wsSessionCount' in s
    assert "RecordAuthoritativeCdpSessionCount" in s


def test_raw_order_id_literal_wins_before_json_numeric_rounding():
    direct = read("src/Bot/ChromeNs/DirectOrderEventBridge.cs")
    order = read("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    assert "RawOrderIdKeyRegex" in direct
    assert "internal static string ExtractExactOrderIdFromRaw(string raw)" in direct
    envelope = direct[direct.index("private static NotificationEnvelope BuildEnvelope"):direct.index("private static List<FlatValue> Flatten")]
    assert envelope.index("ExtractExactOrderIdFromRaw(raw)") < envelope.index("FindValue(flat, OrderIdKeys)")
    assert "string exactOrderIdHint = null" in direct
    assert "string exactOrderIdHint = null" in order
    plan = order[order.index("public static bool TryCreatePlan"):order.index("private static bool TryCreateBuyerFollowUpPlan")]
    assert plan.index("snapshot.OrderId = exactOrderId;") < plan.index("OrderEventHub.Publish(snapshot)")


def test_regression_order_id_above_js_safe_integer_is_kept_as_string_literal():
    direct = read("src/Bot/ChromeNs/DirectOrderEventBridge.cs")
    sample = "5127395078262028714"
    assert "2^53" in direct
    assert "\\d{8,40}" in direct
    # Guard the exact production incident shape: no code should hard-code a rounded replacement.
    assert sample.replace("8714", "8000") not in direct


def test_delivery_verification_partial_is_included_in_legacy_msbuild_and_wpf_tmp_projects():
    targets = read("src/Directory.Build.targets")
    assert "QN.DeliveryVerification.cs" in targets
    assert '<Compile Include="$(MSBuildProjectDirectory)\\ChromeNs\\QN.DeliveryVerification.cs" />' in targets

def test_order_history_missing_message_array_is_uncertain_not_absent():
    verifier = read("src/Bot/ChromeNs/QN.DeliveryVerification.cs")
    assert 'var messageArray = (history?["result"] as JObject)?["msgs"] as JArray;' in verifier
    missing = verifier.split("if (messageArray == null)", 1)[1].split("var messages", 1)[0]
    assert "return RemoteSellerEchoVerification.Unavailable;" in missing
    assert "?? new List<QNChatMessage>()" not in verifier
    order = read("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    verify = order.split("private async Task<bool> SendMandatoryOrderTextAsync", 1)[1].split(
        "private async Task<bool> IsOrderPresetSegmentAlreadySatisfiedAsync", 1
    )[0]
    unknown = verify.split("if (remote == RemoteSellerEchoVerification.Unavailable || sendIndeterminate)", 1)[1].split(
        "if (attempt == 0)", 1
    )[0]
    assert "plan.DeliveryUncertain = true;" in unknown
    assert "return false;" in unknown


def test_post_send_history_requires_source_time_without_changing_preset_lookup():
    order = read("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    post_send, preset = order.split("private async Task<bool> SendMandatoryOrderTextAsync(", 1)[1].split(
        "private async Task<bool> IsOrderPresetSegmentAlreadySatisfiedAsync(", 1
    )
    preset = preset.split("private async Task<", 1)[0]
    assert "requirePostAttemptSourceTime: true" in post_send
    assert "VerifySellerEchoInRemoteHistoryAsync(" in preset
    assert "requirePostAttemptSourceTime" not in preset

    verifier = read("src/Bot/ChromeNs/QN.DeliveryVerification.cs")
    assert "bool requirePostAttemptSourceTime = false" in verifier
    strict = verifier.split("DateTime sourceTime;", 1)[1].split("catch (Exception", 1)[0]
    assert "IncomingMessageSafety.TryGetMessageTime(message, out sourceTime)" in strict
    assert "IncomingMessageSafety.TryGetMessageTimeUpperBound(message, out sourceUpperBound)" in strict
    assert "if (sourceUpperBound < threshold) continue;" in strict
    assert "if (sourceTime >= notBefore) return RemoteSellerEchoVerification.Delivered;" in strict
    assert "return uncertainMatch ? RemoteSellerEchoVerification.Unavailable : RemoteSellerEchoVerification.Absent;" in strict


def test_order_history_is_bound_to_plan_shop_and_to_one_authoritative_cdp_session():
    verifier = read("src/Bot/ChromeNs/QN.DeliveryVerification.cs")
    order = read("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    method = verifier.split("internal async Task<RemoteSellerEchoVerification>", 1)[1].split(
        "private bool IsRemoteEchoSessionCurrent", 1
    )[0]
    check = "IsRemoteEchoSessionCurrent(client, server, shopKey)"
    capture = method.index("var client = CDP;")
    first_check = method.index(check, capture)
    conversation = method.index("await client.GetCurrentConversationID()", first_check)
    next_check = method.index(check, conversation)
    history = method.index('await client.Invoke<JObject>("im.singlemsg.GetRemoteHisMsg"', next_check)
    last_check = method.index(check, history)
    parse = method.index("EvaluateRemoteSellerEcho", last_check)
    assert parse < method.index(check, parse)
    assert "ccode = current.Ccode.Trim()" in method
    assert 'cdp.Invoke<JObject>' not in method
    ownership = verifier.split("private bool IsRemoteEchoSessionCurrent", 1)[1].split(
        "private static RemoteSellerEchoVerification EvaluateRemoteSellerEcho", 1
    )[0]
    assert "ReferenceEquals(CDP, client)" in ownership
    assert "!client.IsInvalidated && !client.IsShopIdentityRetired" in ownership
    assert "string.Equals(client.ShopKey, shopKey, StringComparison.Ordinal)" in ownership
    assert "server.IsAuthoritativeShopSession(shopKey, client.SessionId)" in ownership
    post_send, preset = order.split("private async Task<bool> SendMandatoryOrderTextAsync(", 1)[1].split(
        "private async Task<bool> IsOrderPresetSegmentAlreadySatisfiedAsync(", 1
    )
    for route in (post_send, preset):
        call = route.split("VerifySellerEchoInRemoteHistoryAsync(", 1)[1].split("ConfigureAwait", 1)[0]
        assert "plan.ShopKey," in call



def test_post_send_history_cannot_confirm_or_retry_on_contradictory_conversation():
    verifier = read("src/Bot/ChromeNs/QN.DeliveryVerification.cs")
    assert "EvaluateRemoteSellerEcho(history, seller, expectedText, ccode," in verifier
    evaluate = verifier.split("private static RemoteSellerEchoVerification EvaluateRemoteSellerEcho", 1)[1]
    assert "requirePostAttemptSourceTime && messages.Any" in evaluate
    assert "message?.cid?.ccode" in evaluate
    assert "!string.IsNullOrWhiteSpace(rowConversation)" in evaluate
    assert "string.Equals(rowConversation.Trim(), expectedConversation, StringComparison.Ordinal)" in evaluate
    assert "var uncertainMatch = conflictingConversation;" in evaluate
    row_guard = evaluate.index("message.cid?.ccode?.Trim(), expectedConversation, StringComparison.Ordinal")
    assert row_guard < evaluate.index("if (message.fromid == null")
    assert "return uncertainMatch ? RemoteSellerEchoVerification.Unavailable : RemoteSellerEchoVerification.Absent;" in evaluate


def test_order_history_receipt_candidate_requires_explicit_scoped_unambiguous_native_id():
    source = read("src/Bot/ChromeNs/QN.DeliveryVerification.cs")
    verify = source.split("internal async Task<RemoteSellerEchoVerification> VerifySellerEchoInRemoteHistoryAsync", 1)[1].split(
        "private bool IsRemoteEchoSessionCurrent", 1
    )[0]
    assert "inspectReceipt != null && requirePostAttemptSourceTime" in verify
    evaluate = verify.index("SelectScopedRemoteSellerReceipt")
    assert evaluate < verify.index("IsRemoteEchoSessionCurrent(client, server, shopKey)", evaluate) < verify.index("inspectReceipt(receipt)")
    select = source.split("private static RemoteSellerEchoReceipt SelectScopedRemoteSellerReceipt", 1)[1].split(
        "private static string ExtractDeliveryText", 1
    )[0]
    assert "message.cid?.ccode?.Trim()" in select
    assert "sourceTime < notBefore || !string.Equals(rowConversation, expectedConversation, StringComparison.Ordinal)" in select
    assert "var messageId = message.mcode?.messageId;" in select
    assert "message.ext" not in select and "message.mcode?.clientId" not in select
    assert "selected.TransportMessageId, messageId, StringComparison.Ordinal" in select
    assert "selected.SourceTime != sourceTime" in select
    assert "new RemoteSellerEchoReceipt(shopKey, expectedConversation, messageId, sourceTime)" in select


def test_order_history_placeholders_cannot_authorize_retry_or_exclusive_claim():
    source = read("src/Bot/ChromeNs/QN.DeliveryVerification.cs")
    classify = source.split("private static RemoteSellerEchoVerification EvaluateRemoteSellerEcho", 1)[1].split(
        "private static RemoteSellerEchoReceipt SelectScopedRemoteSellerReceipt", 1
    )[0]
    assert classify.index("sourceTime >= notBefore") < classify.index("HasIncompleteHistoryRows(messageArray)")
    assert classify.index("HasIncompleteHistoryRows(messageArray)") < classify.index("RemoteSellerEchoVerification.Absent;")
    assert "if (requirePostAttemptSourceTime && (HasIncompleteHistoryRows(messageArray)" in classify
    select, definition = source.split("private static RemoteSellerEchoReceipt SelectScopedRemoteSellerReceipt", 1)[1].split(
        "private static bool HasIncompleteHistoryRows(JArray messageArray)", 1
    )
    assert select.index("if (HasIncompleteHistoryRows(messageArray)) return null;") < select.index("new RemoteSellerEchoReceipt")
    assert "messageArray.Any(row => !(row is JObject message) || !message.HasValues)" in definition


def test_claim_candidate_checks_same_id_rows_outside_content_filter():
    source = read("src/Bot/ChromeNs/QN.DeliveryVerification.cs")
    claim = source.split("private static RemoteSellerEchoReceipt SelectScopedRemoteSellerReceipt", 1)[1].split(
        "private static bool HasIncompleteHistoryRows", 1
    )[0]
    preselection, collision_check = claim.split("if (selected == null) return null;", 1)
    assert "new RemoteSellerEchoReceipt" in preselection
    assert collision_check.index("selected.TransportMessageId") < collision_check.index("ExtractDeliveryText(message)")
    assert "continue; // An explicit foreign conversation has its own namespace." in collision_check
    assert "EquivalentSellerNick(message.fromid.nick, seller)" in collision_check
    assert "sourceTime != selected.SourceTime)" in collision_check
    assert collision_check.index("return null;") < collision_check.index("return selected;")


def test_bounded_history_page_with_more_rows_never_authorizes_retry_or_unique_claim():
    source = read("src/Bot/ChromeNs/QN.DeliveryVerification.cs")
    verify, selector = source.split("private static RemoteSellerEchoReceipt SelectScopedRemoteSellerReceipt", 1)
    assert verify.index("sourceTime >= notBefore") < verify.index("RemoteHistoryMayHaveMoreRows(history, messageArray.Count)")
    assert "if (RemoteHistoryMayHaveMoreRows(history, messageArray.Count)) return null;" in selector
    coverage = selector.split("private static bool RemoteHistoryMayHaveMoreRows", 1)[1].split(
        "private static bool HasIncompleteHistoryRows", 1
    )[0]
    assert '?["hasMore"]' in coverage
    assert "if (hasMore == null) return rowCount >= RemoteOrderHistoryPageSize;" in coverage
    assert "hasMore.Type == JTokenType.Boolean" in coverage and 'return flag != "0";' in coverage
