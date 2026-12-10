from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_product_link_preset_is_consumed_by_canonical_owner_before_first_inquiry_or_ai():
    source = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    canonical = source[source.index("internal static class CanonicalPreMergeDecisionService"):source.index("internal sealed class BuyerMessageBurstCoordinator")]

    offhours = canonical.index("TryResolveOffHours(out offHoursReply)")
    product = canonical.index("ConversationContextStore.TryTakeProductLinkReply(")
    manual = canonical.index("var manualDecision = BotFeatureStore.EvaluateAutoReplyRule(question)")
    local = canonical.index("LocalShortReplyService.TryResolve(")
    first = canonical.index("FirstInquiryFixedReplyService.TryResolve(")
    assert offhours < product < manual < local < first
    assert "BotReplyPresetService.ResolveSourceLabel(item.SellerNick, productLinkReply, item.ShopKey)" in canonical[product:manual]
    assert "CanonicalPreMergeOutcome.Consumed" in canonical[product:manual]
    assert "aiCalled=false" in canonical[product:manual]


def test_one_buyer_queue_owner_tracks_parallel_dispatched_generations_without_head_of_line_blocking():
    source = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    lane = source[source.index("private async Task RunAsync"):source.index("private async Task ProcessPreMergeAsync")]
    owned = source[source.index("private void StartOwnedDispatch"):source.index("private async Task ProcessPreMergeAsync")]

    assert "StartOwnedDispatch(key, state, burst, lease);" in lane
    assert "await DispatchScopedAsync(burst, lease)" not in lane
    assert "HashSet<Task> InFlightDispatches" in source
    assert "Task.WhenAny(dispatchTask, cancelledTask)" in owned
    assert "RetireStateLocked" in owned
    assert "state.Retired" in source


def test_local_short_rule_allows_standalone_ack_while_an_older_generation_is_in_flight():
    source = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    premerge = source[source.index("private async Task ProcessPreMergeAsync"):source.index("private bool HasPendingBuyerMessages")]
    assert "state.InFlightDispatches.Count == 0" not in premerge
    assert "allowLocalShortReply = pendingRulesCount == 0 && mergeItemsCount == 0;" in premerge
    assert '", inFlightDispatches="' in premerge


def test_cancelled_non_cooperative_provider_task_loses_owner_immediately():
    source = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    dispatch = source[source.index("private async Task DispatchOwnedAsync"):source.index("private void OnOwnedDispatchCompleted")]
    assert "Task.Delay(Timeout.Infinite, lease.CancellationToken)" in dispatch
    assert "Task.WhenAny(dispatchTask, cancelledTask)" in dispatch
    assert "return;" in dispatch
    assert "底层非协作任务如继续运行也不再拥有发送/终态资格" in dispatch


def test_product_link_preset_is_suppressed_after_newer_buyer_or_human_turn():
    source = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    canonical = source[source.index("internal static class CanonicalPreMergeDecisionService"):source.index("internal sealed class BuyerMessageBurstCoordinator")]
    assert "HasNewerSubstantiveConversationTurn(item, question, out supersededReason)" in canonical
    assert "商品链接预设已被后续买家消息或人工客服指令取代" in canonical
    assert "ConversationContextStore.GetRecentTurns" in canonical
    assert 'x.Role == "assistant"' in canonical
    assert "买家已发送更新消息" in canonical


def test_product_link_supersede_check_is_shop_scoped():
    source = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    helper = source[source.index("private static bool HasNewerSubstantiveConversationTurn"):source.index("private static bool IsNonSubstantiveSellerGreeting")]
    assert "ResolveRuntimeByShopKey(item.ShopKey)" in helper
    assert "ShopSettingsScope.Enter(shop, false)" in helper
