from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]

def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")

def test_order_event_hub_fallback_bootstraps_from_existing_compiled_source():
    code = read("src/Bot/ChromeNs/BotActivityCoordinator.cs")
    assert "_orderEventAutoReplyFallbackBootstrap" in code; assert "OrderEventAutoReplyFallback.InitializeForApp()" in code; assert "order-event-state.json" in code; assert 'root["Events"] as JArray' in code; assert 'item["Snapshot"].ToObject<OrderSnapshot>()' in code

def test_fallback_only_consumes_fresh_created_or_paid_events():
    code = read("src/Bot/ChromeNs/BotActivityCoordinator.cs")
    assert "HubEventFreshnessWindow = TimeSpan.FromMinutes(5)" in code
    assert 'item["AcceptedAt"]' in code
    assert "acceptedAt = seenAt" in code  # legacy state compatibility
    assert "IsFreshAcceptedAt(acceptedAt, StartedAt)" in code
    assert "acceptedAt < now.Subtract(HubEventFreshnessWindow)" in code
    assert "snapshot.EventType != OrderEventType.Created" in code
    assert "snapshot.EventType != OrderEventType.Paid" in code
    assert "Scheduled.TryAdd(key, DateTime.Now)" in code
    assert "HandleAsync(snapshot, acceptedAt, key)" in code
    assert "CleanupScheduled()" in code
    assert "DateTime.Now.AddDays(-31)" in code

def test_fixed_preset_fallback_is_immediate_while_http_keeps_enrichment():
    code = read("src/Bot/ChromeNs/BotActivityCoordinator.cs")
    method = code[code.index("ProcessAcceptedOrderEventFallbackAsync"):]
    assert 'var fixedPreset = !string.Equals(mode, "调用HTTP接口", StringComparison.Ordinal);' in method
    assert "if (!fixedPreset" in method
    assert 'OrderTemplateRequiredFieldsV2.TryOwnExistingPlan(this, plan, "OrderEventHub统一兜底")' in method
    assert "固定预设进入即时发送路径，不等待交易字段补全" in method
    assert "await ProcessOrderPlacedReplyAsync(plan);" in method
    assert "await Task.Delay(1200)" not in method
    assert "BotActivityCoordinator.GetSnapshot(snapshot.Seller)" not in method

def test_fallback_resolves_exact_shop_scope_and_never_guesses_cross_shop():
    code = read("src/Bot/ChromeNs/BotActivityCoordinator.cs")
    assert "private static QN ResolveQn(string shopKey)" in code
    assert "ShopContextLocator.FindConnectedQnByShopKey(shopKey)" in code
    assert "ShopContextLocator.ResolveRuntimeByShopKey(snapshot.ShopKey)" in code
    assert "runtimeShop.ShopKey, snapshot.ShopKey" in code
    assert "using (ShopSettingsScope.Enter(shop))" in code
    assert "拒绝跨店猜测" in code

def test_accepted_hub_event_builds_plan_without_republishing_order_event():
    code = read("src/Bot/ChromeNs/BotActivityCoordinator.cs"); method = code[code.index("ProcessAcceptedOrderEventFallbackAsync"):]
    assert "_messageSafetyStartedAt.AddSeconds(-8)" in method; assert "BotFeatureStore.GetAutoReplyRules()" in method; assert "cfg.EnableOrderPlacedReply" in method; assert "BuyerIdentityAliasService.ResolveInternalNick" in method; assert "OrderGuidanceDeliveryGuard.ObserveOrder(snapshot)" in method; assert "EnqueueNewOrderAttention(snapshot)" in method; assert "new OrderPlacedReplyPlan" in method; assert "OrderEventHub.Publish(snapshot)" not in method

def test_fallback_reuses_existing_enrichment_and_mandatory_safe_send_pipeline():
    code = read("src/Bot/ChromeNs/BotActivityCoordinator.cs"); method = code[code.index("ProcessAcceptedOrderEventFallbackAsync"):]
    assert 'OrderTemplateRequiredFieldsV2.TryOwnExistingPlan(this, plan, "OrderEventHub统一兜底")' in method; assert "await ProcessOrderPlacedReplyAsync(plan);" in method
    order = read("src/Bot/ChromeNs/OrderPlacedAutoReplyService.cs")
    assert "SendMandatoryOrderTextAsync" in order; assert "KnowledgeLearningService.AllowNextManualSend(plan.Seller, plan.Buyer, text);" in order
    process = order[order.index("private async Task ProcessOrderPlacedReplyAsync"):]
    assert "ResponseProgressTracker.HasActiveManualIntervention" not in process; assert "OrderGuidanceDeliveryGuard.MarkDelivered(" in order

def test_fallback_logs_explicit_no_send_reasons_for_operator_diagnostics():
    code = read("src/Bot/ChromeNs/BotActivityCoordinator.cs")
    for text in ["未发送原因=Bot已停用", "未发送原因=本店下单自动发送关闭", "卖家身份不匹配", "缺少可验证买家身份", "Hub兜底跳过历史订单", "Hub兜底接管已确认订单"]: assert text in code
def test_fallback_execution_boundary_rejects_stale_hub_history_before_side_effects():
    code = read("src/Bot/ChromeNs/BotActivityCoordinator.cs")
    method = code[code.index("ProcessAcceptedOrderEventFallbackAsync"):]
    gate = method.index("OrderEventAutoReplyFallback.IsFreshAcceptedAt(hubSeenAt, _messageSafetyStartedAt)")
    observe = method.index("OrderGuidanceDeliveryGuard.ObserveOrder(snapshot)")
    attention = method.index("EnqueueNewOrderAttention(snapshot)")
    plan = method.index("new OrderPlacedReplyPlan")
    assert gate >= 0
    assert gate < observe < attention < plan
    assert "Hub兜底拒绝历史回放，未发送" in method
    assert "hubAcceptedAt=" in method



def test_every_fresh_order_event_is_dispatched_to_reception_workflow_before_auto_reply_filter():
    code = read("src/Bot/ChromeNs/BotActivityCoordinator.cs")
    tick = code[
        code.index("private static void Tick()"):
        code.index("private static async Task HandleWorkflowEventAsync")
    ]
    handler = code[
        code.index("private static async Task HandleWorkflowEventAsync"):
        code.index("private static async Task HandleAsync")
    ]

    schedule = tick.index("WorkflowScheduled.TryAdd(workflowKey, DateTime.Now)")
    auto_reply_filter = tick.index("if (snapshot.EventType != OrderEventType.Created")
    assert schedule < auto_reply_filter
    assert "HandleWorkflowEventAsync(snapshot, acceptedAt, seenAt, workflowKey)" in tick
    assert "ResolveRuntimeByShopKey(snapshot.ShopKey)" in handler
    assert "ReceptionWorkflowRuntimeService.EvaluateOrderEvent(snapshot, acceptedAt)" in handler
    assert "ScheduleWorkflowRetry(key)" in handler
    assert "private static void ScheduleWorkflowRetry(string key)" in code
    assert "WorkflowScheduled.TryRemove(key, out ignored)" in code
    assert "DirectOrderIdentityResolver.IdentityEquals(shop.SellerNick, snapshot.Seller)" in handler


def test_order_event_workflow_dedupe_is_bounded_and_separate_from_auto_reply_ledger():
    code = read("src/Bot/ChromeNs/BotActivityCoordinator.cs")
    assert "ConcurrentDictionary<string, DateTime> WorkflowScheduled" in code
    cleanup = code[
        code.index("private static void CleanupScheduled"):
        code.index("public partial class QN")
    ]
    assert "foreach (var pair in WorkflowScheduled)" in cleanup
    assert "WorkflowScheduled.TryRemove(pair.Key, out ignored)" in cleanup
    assert "Scheduled.TryAdd(key, DateTime.Now)" in code
    assert "WorkflowScheduled.TryAdd(workflowKey, DateTime.Now)" in code



def test_workflow_event_consumer_rechecks_fresh_status_updates_without_rearming_auto_reply():
    code = read("src/Bot/ChromeNs/BotActivityCoordinator.cs")
    tick = code[
        code.index("private static void Tick()"):
        code.index("private static async Task HandleWorkflowEventAsync")
    ]
    freshness = code[
        code.index("internal static bool IsFreshWorkflowEvent"):
        code.index("private static void CleanupScheduled")
    ]

    assert "IsFreshWorkflowEvent(snapshot, acceptedAt, seenAt)" in tick
    assert "IsFreshWorkflowEvent(snapshot, acceptedAt, seenAt)" in code
    assert "BuildWorkflowKey(snapshot, acceptedAt)" in tick
    assert "if (!IsFreshAcceptedAt(acceptedAt, StartedAt)) continue" in tick
    assert "eventTime < cutoff" in freshness
    assert "process restart" in freshness
    assert "recentlyObserved(acceptedAt) || recentlyObserved(seenAt)" in freshness
    assert "snapshot.TradeStatus" in freshness or "snapshot.TradeStatus" in code
    assert "snapshot.IsPaid" in code


def test_order_event_hub_merges_newer_status_and_never_regresses_terminal_order():
    hub = read("src/Bot/ChromeNs/OrderEventHub.cs")
    merge = hub[
        hub.index("private static void Merge(OrderSnapshot target"):
        hub.index("private static void EnsureLoaded")
    ]

    assert "var targetTime" in merge and "var incomingTime" in merge
    assert "var targetTerminal = IsTerminalOrderEvent(target)" in merge
    assert "var incomingTerminal = IsTerminalOrderEvent(incoming)" in merge
    assert "incomingTerminal\n                ? (!targetTerminal || targetTime == DateTime.MinValue || incomingTime >= targetTime)" in merge
    assert ": (!targetTerminal && (targetTime == DateTime.MinValue || incomingTime >= targetTime))" in merge
    assert "target.TradeStatus = incoming.TradeStatus" in merge
    assert "target.IsPaid = incoming.IsPaid" in merge
    assert "OrderEventType.Closed" in merge
    assert "OrderEventType.RefundRequested" in merge



def test_transient_seller_shop_identity_mismatch_keeps_durable_workflow_event_retryable():
    code = read("src/Bot/ChromeNs/BotActivityCoordinator.cs")
    handler = code[
        code.index("private static async Task HandleWorkflowEventAsync"):
        code.index("private static async Task HandleAsync")
    ]
    mismatch = handler.split("if (!shop.HasStableSellerId", 1)[1].split(
        "using (ShopSettingsScope.Enter(shop, false))", 1
    )[0]

    assert "ScheduleWorkflowRetry(key);" in mismatch
    assert "退避后等待身份恢复重试" in mismatch
    assert "WorkflowRetryAfter[key] = DateTime.Now.Add(WorkflowRetryBackoff)" in code
    assert "if (retryAt > DateTime.Now) canScheduleWorkflow = false;" in code
    assert "WorkflowScheduled.TryRemove(key, out ignored)" in code
    assert "WorkflowRetryBackoff = TimeSpan.FromMinutes(1)" in code
    assert "private static void CleanupScheduled" in code
