from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_failed_ingress_claim_can_be_released_without_stale_fifo_entry():
    source = read("src/Bot/ChromeNs/IncomingMessageSafety.cs")
    dedupe = source[source.index("internal sealed class IncomingMessageDeduplicator"):]
    release = dedupe[dedupe.index("public bool TryRelease(string key)"):]

    assert "if (!_seen.Remove(key)) return false;" in release
    assert "Where(existing => !string.Equals(existing, key, StringComparison.Ordinal))" in release
    assert "_order.Clear();" in release
    assert "foreach (var existing in retained) _order.Enqueue(existing);" in release


def test_live_receive_failure_does_not_abort_remaining_messages_in_same_payload():
    source = read("src/Bot/ChromeNs/QN.cs")
    method = source[
        source.index("private async void Cdp_EvRecieveNewMessage"):
        source.index("private void Cdp_EvMessageNotity")
    ]
    loop = method[method.index("foreach (var message in messages)"):]

    assert "try" in loop
    assert "var processingTask = ProcessIncomingMessageAsync(message);" in loop
    assert "processingTask != null && !processingTask.IsCompleted" in loop
    assert "_ = ObserveInboundProcessingAsync(processingTask);" in loop
    assert "catch (Exception ex)" in loop
    assert "已隔离并继续处理同批次后续消息" in loop
    assert loop.index("catch (Exception ex)") < loop.index("await Task.Delay(30)")


def test_live_ingress_releases_only_a_failed_synchronous_business_claim():
    source = read("src/Bot/ChromeNs/QN.cs")
    method = source[
        source.index("private Task ProcessIncomingMessageAsync"):
        source.index("private async Task ProcessBuyerBurstAsync")
    ]

    assert "_handledBuyerMessageDeduplicator.TryAccept(businessMessageKey)" in method
    claim = method.index("_handledBuyerMessageDeduplicator.TryAccept(businessMessageKey)")
    business = method[method.index("string businessMessageKey = string.Empty;"): ]
    assert business.index("try") < claim
    assert "if (businessClaimed)" in business
    assert "_handledBuyerMessageDeduplicator.TryRelease(businessMessageKey);" in business
    assert "throw;" in business
    assert business.index("_handledBuyerMessageDeduplicator.TryRelease(businessMessageKey);") < business.index("throw;")


def test_recovered_buyer_replay_uses_exact_shop_scope_and_refreshes_timeline():
    source = read("src/Bot/ChromeNs/QN.MessageRecovery.cs")
    method = source[
        source.index("private Task ProcessRecoveredBuyerMessageAfterMissAsync"):
        source.index("private static bool IsPotentialRecoveredOrderCard")
    ]

    assert "ShopContextLocator.ResolveRuntimeBySeller(this)" in method
    assert "using (ShopSettingsScope.Enter(shop))" in method
    assert "ConversationContextStore.RefreshAndRecordForIngress(" in method
    assert "message, messageText, shopKey, true" in method
    assert method.index("ConversationContextStore.RefreshAndRecordForIngress") < method.index("OrderPlacedAutoReplyService.TryCreatePlan")
    assert "var accepted = false;" in method
    assert "if (!accepted && businessClaimed)" in method
    assert "_handledBuyerMessageDeduplicator.TryRelease(businessMessageKey);" in method
    assert "return ProcessOrderPlacedReplyAsync(orderPlan);" in method
    assert "_buyerMessageBurstCoordinator.Enqueue(new BuyerMessageBurstItem" in method


def test_failed_seller_echo_recording_releases_transport_claim_for_history_replay():
    source = read("src/Bot/ChromeNs/QN.cs")
    method = source[
        source.index("private Task ProcessIncomingMessageAsync"):
        source.index("private async Task ProcessBuyerBurstAsync")
    ]
    seller = method[
        method.index("if (IsSellerMessage(message))"):
        method.index("if (!IsBuyerMessage(message))")
    ]

    assert "_incomingMessageDeduplicator.TryAccept(messageKey)" in seller
    assert "ConversationContextStore.RefreshAndRecord(message, messageText);" in seller
    assert "RecordSellerEcho(" in seller
    assert "IncomingMessageSafety.GetSortValue(message)" in seller
    assert "_incomingMessageDeduplicator.TryRelease(messageKey);" in seller
    assert "catch (Exception ex)" in seller


def test_recovered_order_handoff_keeps_claim_after_durable_order_ledger_owns_it():
    source = read("src/Bot/ChromeNs/QN.MessageRecovery.cs")
    method = source[
        source.index("private Task ProcessRecoveredBuyerMessageAfterMissAsync"):
        source.index("private static bool IsPotentialRecoveredOrderCard")
    ]
    order = method[
        method.index("if (OrderPlacedAutoReplyService.TryCreatePlan("):
        method.index("var decision = IncomingMessageSafety.Evaluate")
    ]

    handoff = order[order.index("if (orderPlan.IsBuyerFollowUp)"): ]
    assert "accepted = true;" in order
    assert handoff.index("ResponseProgressTracker.ObserveNewBuyerTurn") < handoff.index("accepted = true;")
    assert handoff.index("accepted = true;") < handoff.index("return ProcessOrderPlacedReplyAsync(orderPlan);")
    assert "if (!accepted && businessClaimed)" in method


def test_long_order_reply_task_does_not_hold_shared_inbound_receive_gate():
    source = read("src/Bot/ChromeNs/QN.cs")
    receive = source[
        source.index("private async void Cdp_EvRecieveNewMessage"):
        source.index("private async Task ObserveInboundProcessingAsync")
    ]
    observer = source[
        source.index("private async Task ObserveInboundProcessingAsync"):
        source.index("private void Cdp_EvMessageNotity")
    ]

    assert "var processingTask = ProcessIncomingMessageAsync(message);" in receive
    assert "processingTask != null && !processingTask.IsCompleted" in receive
    assert "_ = ObserveInboundProcessingAsync(processingTask);" in receive
    assert "await processingTask;" in receive
    assert "await processingTask.ConfigureAwait(false);" in observer
    assert "catch (Exception ex)" in observer


def test_remote_history_replay_does_not_hold_liveness_gate_for_async_order_reply():
    source = read("src/Bot/ChromeNs/BusinessInboundLivenessRecoveryBridge.cs")
    method = source.split("internal async Task ProbeActiveConversationForMissedInboundAsync()", 1)[1]

    assert "processingTask != null && !processingTask.IsCompleted" in method
    assert "_ = ObserveInboundProcessingAsync(processingTask);" in method
    assert "await processingTask.ConfigureAwait(false);" in method


def test_duplicate_buyer_transport_event_does_not_advance_session_watermark():
    source = read("src/Bot/ChromeNs/BuyerSessionAgent.cs")
    method = source[
        source.index("public BuyerSessionAgentObservation ObserveBuyerMessage"):
        source.index("public BuyerSessionEventResult RecordEvent")
    ]

    duplicate = method.index("state.RecentMessageKeySet.Contains(messageKey)")
    watermark = method.index("state.LastObservedAt = observedAt")
    sort_watermark = method.index("state.LastBuyerEventSortValue = Math.Max")
    remember = method.index("RememberMessageKeyLocked(state, messageKey)")

    assert duplicate < watermark < sort_watermark < remember
    assert "A replayed copy is not a new buyer turn" in method


def test_background_recovery_bot_switches_are_read_under_the_exact_shop_scope():
    liveness = read("src/Bot/ChromeNs/BusinessInboundLivenessRecoveryBridge.cs")
    probe = liveness.split("internal async Task ProbeActiveConversationForMissedInboundAsync()", 1)[1]
    liveness_scope = probe.index("using (ShopSettingsScope.Enter(shop, false))")
    liveness_switch = probe.index("if (!Params.Robot.CanUseRobotReal) return;")
    assert liveness_scope < liveness_switch

    first = read("src/Bot/ChromeNs/FirstInquiryStreamingGuard.cs")
    schedule_first = first[
        first.index("internal void ScheduleFirstInquiryFastRecovery"):
        first.index("private bool IsFirstInquirySourceSessionCurrent")
    ]
    first_scope = schedule_first.index("using (ShopSettingsScope.Enter(shop, false))")
    first_switch = schedule_first.index("botEnabledForShop = Params.Robot.CanUseRobotReal;")
    assert first_scope < first_switch
    assert "if (!botEnabledForShop) return;" in schedule_first

    recovery = read("src/Bot/ChromeNs/QN.MessageRecovery.cs")
    schedule_recovery = recovery[
        recovery.index("private void ScheduleBackgroundMessageRecovery"):
        recovery.index("private async Task<bool> RecoverMissedBuyerMessagesAsync")
    ]
    recovery_scope = schedule_recovery.index("using (ShopSettingsScope.Enter(shop, false))")
    recovery_switch = schedule_recovery.index("botEnabledForShop = Params.Robot.CanUseRobotReal;")
    assert recovery_scope < recovery_switch
    assert "if (!botEnabledForShop) return;" in schedule_recovery


def test_order_plan_master_switch_is_resolved_from_the_plan_shop_not_global_fallback():
    source = read("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    method = source[
        source.index("public static bool TryCreatePlan"):
        source.index("private static bool TryCreateBuyerFollowUpPlan")
    ]

    resolve_shop = method.index("ShopContextLocator.ResolveRuntimeByShopId(shopKey)")
    scope = method.index("using (ShopSettingsScope.Enter(shop, false))")
    master_switch = method.index("botEnabledForShop = Params.Robot.CanUseRobotReal;")
    assert resolve_shop < scope < master_switch
    assert "if (!botEnabledForShop) return false;" in method


def test_delivery_watchdog_reads_send_switches_under_resolved_shop_scope():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    method = source[
        source.index("public static bool ExpectDelivery("):
        source.index("public static string EnsurePending")
    ]

    resolve = method.index("var shop = ResolveShop(seller, shopKey);")
    scope = method.index("using (ShopSettingsScope.Enter(shop, false))")
    bot = method.index("botEnabledForShop = Params.Robot.CanUseRobotReal;")
    auto = method.index("autoReplyEnabledForShop = Params.Robot.GetIsAutoReply();")
    assert resolve < scope < bot < auto
    assert "if (!botEnabledForShop || (!force && !autoReplyEnabledForShop)) return false;" in method


def test_configured_order_template_reads_bot_switch_inside_runtime_shop_scope():
    source = read("src/Bot/ChromeNs/OrderTemplateRequiredFieldsV2.cs")
    notify = source.index("private static void OnMessageNotify")
    method = source[
        notify:
        source.index("if (!ShouldOwnConfiguredTemplate", notify)
    ]

    scope = method.index("using (ShopSettingsScope.Enter(runtimeShop, false))")
    config = method.index("cfg = BotFeatureStore.GetAutoReplyRules();")
    bot = method.index("botEnabledForShop = Params.Robot.CanUseRobotReal;")
    assert scope < config < bot


def test_order_attention_worker_checks_bot_switch_for_the_order_shop():
    source = read("src/Bot/ChromeNs/NewOrderAttentionQueue.cs")
    method = source[
        source.index("private async Task<AutoFocusCheck> CanAutoFocusOrderAsync"):
        source.index("private async Task<bool> FocusOrderBuyerAsync")
    ]

    resolve = method.index("ShopContextLocator.ResolveRuntimeByShopId(snapshot.ShopKey)")
    scope = method.index("using (ShopSettingsScope.Enter(shop, false))")
    bot = method.index("botEnabledForShop = Params.Robot.CanUseRobotReal;")
    assert resolve < scope < bot
    assert "if (!botEnabledForShop) return Denied(\"Bot当前未启用\");" in method


def test_order_event_hub_fallback_reads_bot_switch_under_validated_shop_scope():
    source = read("src/Bot/ChromeNs/BotActivityCoordinator.cs")
    start = source.index("var eventTime = snapshot.EventTime")
    end = source.index("AutoReplyRuleConfig cfg;", start)
    method = source[start:end]

    scope = method.index("using (ShopSettingsScope.Enter(runtimeShop, false))")
    bot = method.index("botEnabledForShop = Params.Robot.CanUseRobotReal;")
    assert scope < bot
    assert "if (!botEnabledForShop)" in method


def test_order_event_hub_auto_reply_diagnostic_uses_shop_scoped_value():
    source = read("src/Bot/ChromeNs/BotActivityCoordinator.cs")
    start = source.index("var eventTime = snapshot.EventTime")
    end = source.index("if (fixedPreset)", start)
    method = source[start:end]

    scope = method.index("using (ShopSettingsScope.Enter(runtimeShop, false))")
    auto_reply = method.index("autoReplyEnabledForShop = Params.Robot.GetIsAutoReply();")
    assert scope < auto_reply
    assert '", autoReply=" + autoReplyEnabledForShop' in method


def test_rich_order_payload_bot_switch_is_checked_under_resolved_shop_scope():
    source = read("src/Bot/Options/OrderPlacedReplyDelaySettings.cs")
    method = source[source.index("internal async Task ProcessRichOrderSnapshotAsync"): ]

    resolve = method.index("ShopContextLocator.ResolveRuntimeBySeller(this)")
    scope = method.index("using (ShopSettingsScope.Enter(shop, false))")
    bot = method.index("botEnabledForShop = Params.Robot.CanUseRobotReal;")
    assert resolve < scope < bot
    assert "if (!botEnabledForShop) return;" in method


def test_raw_inbound_source_survives_gate_only_while_same_shop_session_is_current():
    source = read("src/Bot/ChromeNs/QN.cs")
    receive = source.split("private async void Cdp_EvRecieveNewMessage", 1)[1].split(
        "private async Task ObserveInboundProcessingAsync", 1
    )[0]
    gate = receive.index("await _incomingMessageGate.WaitAsync();")
    capture = receive.index("var sourceClient = sender as CDPClient;")
    server = receive.index("var sourceServer = MyWebSocketServer.WSocketSvrInst;")
    check = "IsRemoteEchoSessionCurrent(sourceClient, sourceServer, shop.ShopKey)"
    assert capture < server < receive.index(check) < gate
    fanout = receive.index("observers.GetInvocationList()")
    call = receive.index("observer(this, e);")
    assert gate < receive.index(check, gate) < fanout
    assert fanout < receive.index(check, fanout) < call
    loop = receive.index("foreach (var message in messages)")
    assert loop < receive.index(check, loop) < receive.index("ProcessIncomingMessageAsync(message);")
    assert receive.index("finally") < receive.index("_incomingMessageGate.Release();")


def test_live_qianniu_ingress_has_privacy_safe_stage_diagnostics():
    qn = read("src/Bot/ChromeNs/QN.cs")
    helper = qn.split("private static void LogInboundStage(", 1)[1].split(
        "private async void Cdp_EvRecieveNewMessage", 1
    )[0]
    receive = qn.split("private async void Cdp_EvRecieveNewMessage", 1)[1].split(
        "private async Task ObserveInboundProcessingAsync", 1
    )[0]
    ingress = qn.split("private Task ProcessIncomingMessageAsync", 1)[1].split(
        "private async Task ProcessBuyerBurstAsync", 1
    )[0]

    assert "DiagnosticRef(\"shop\", shopId)" in helper
    assert "DiagnosticRef(\"seller\", seller)" in helper
    assert "DiagnosticRef(\"buyer\", buyer)" in helper
    assert "event-source-rejected" in receive
    assert "shop-resolution-failed" in receive
    assert "authority-rejected" in receive
    assert "authority-expired-after-gate" in receive
    assert "payload-parse-failed" in receive
    assert "payload-parsed" in receive
    assert "message-dispatched" in receive
    assert "message-not-buyer" in ingress
    assert "buyer-classified" in ingress
    assert "timeline-recorded-and-dedup-claimed" in ingress
    assert "burst-enqueued" in ingress


def test_raw_message_observer_exception_cannot_abort_core_ingress():
    source = read("src/Bot/ChromeNs/QN.cs")
    receive = source.split("private async void Cdp_EvRecieveNewMessage", 1)[1].split(
        "private async Task ObserveInboundProcessingAsync", 1
    )[0]
    fanout = receive.index("foreach (EventHandler<RecieveNewMessageEventArgs> observer")
    call = receive.index("observer(this, e);", fanout)
    caught = receive.index("catch (Exception observerError)", call)
    isolated = receive.index('"observer-failed"', caught)
    parse = receive.index("JsonConvert.DeserializeObject<ChatResponse>(e.Message)", isolated)
    assert fanout < call < caught < isolated < parse
    assert "已隔离并继续核心入站处理" in receive
    assert "observerError.GetType().Name" in receive
    assert "observerError.Message" not in receive


def test_incomplete_buyer_identity_is_rejected_before_alias_timeline_or_reply_claims():
    source = read("src/Bot/ChromeNs/QN.cs")
    method = source[
        source.index("private Task ProcessIncomingMessageAsync"):
        source.index("private async Task ProcessBuyerBurstAsync")
    ]

    buyer = method[
        method.index("if (!IsBuyerMessage(message))"):
        method.index("DateTime detectedAt;")
    ]
    assert "var sellerNick = (message.toid.nick ?? string.Empty).Trim();" in buyer
    assert "var buyerNick = (message.fromid.nick ?? string.Empty).Trim();" in buyer
    assert '"buyer-identity-incomplete"' in buyer
    assert "return Task.CompletedTask;" in buyer
    assert buyer.index("buyer-identity-incomplete") < buyer.index("BuyerIdentityAliasService.ObserveMessage")
    buyer_alias = method.index(
        "BuyerIdentityAliasService.ObserveMessage",
        method.index("if (!IsBuyerMessage(message))")
    )
    timeline = method.index("ConversationContextStore.RefreshAndRecordForIngress")
    assert buyer_alias < timeline
    assert "string.IsNullOrWhiteSpace(message.fromid.nick)" in method
    assert '"seller-echo-identity-incomplete"' in method

    recovery = read("src/Bot/ChromeNs/QN.MessageRecovery.cs")
    recovered = recovery[
        recovery.index("private Task ProcessRecoveredBuyerMessageAfterMissAsync"):
        recovery.index("private static bool IsPotentialRecoveredOrderCard")
    ]
    assert "var senderBuyer = message.fromid == null" in recovered
    assert "senderBuyer.Length == 0" in recovered
    assert "AreBuyerAliasesEquivalentInShop(normalizedSeller, senderBuyer, normalizedBuyer)" in recovered
    assert "后台补偿买家消息身份不完整或不匹配" in recovered
    assert recovered.index("senderBuyer.Length == 0") < recovered.index(
        "ConversationContextStore.RefreshAndRecordForIngress"
    )
