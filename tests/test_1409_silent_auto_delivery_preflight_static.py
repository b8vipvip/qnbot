from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_auto_delivery_silently_queries_exact_trade_before_any_foreground_navigation():
    src = read("src/Bot/ChromeNs/VirtualGoodsAutoDelivery.cs")
    method = src[src.index("internal async Task<AutoDeliveryAttemptResult> TryExecuteVirtualGoodsAutoDeliveryAsync"):
                 src.index("private async Task<AutoDeliveryPreflightResult> TrySilentAutoDeliveryPreflightAsync")]

    preflight = method.index("TrySilentAutoDeliveryPreflightAsync(snapshot)")
    input_probe = method.index("TryGetInputboxEmptyAsync", preflight)
    buyer_probe = method.index("TryGetCurrentBuyerAsync", input_probe)
    open_chat = method.index("OpenChat(expectedBuyer)", buyer_probe)
    assert preflight < input_probe < buyer_probe < open_chat
    assert "if (preflight.Kind != AutoDeliveryPreflightKind.Candidate)" in method
    assert "不切换前台买家且绝不再次确认发货" in method


def test_silent_preflight_uses_contact_search_and_exact_trade_query_without_openchat():
    src = read("src/Bot/ChromeNs/VirtualGoodsAutoDelivery.cs")
    helper = src[src.index("private async Task<AutoDeliveryPreflightResult> TrySilentAutoDeliveryPreflightAsync"):
                 src.index("private async Task<string> ResolveAutoDeliverySecurityBuyerUidAsync")]
    identity = src[src.index("private async Task<string> ResolveAutoDeliverySecurityBuyerUidAsync"):
                   src.index("private static bool TradeContainsExactOrder")]

    assert "GetBuyerTrades(securityBuyerUid, orderId)" in helper
    assert "TradeContainsExactOrder(x, orderId)" in helper
    assert "trade.consignTime.HasValue" in helper
    assert "trade.endTime.HasValue" in helper
    assert "trade.riskOrder" in helper
    assert "x.refundStatus != 0" in helper
    assert "trade.payTime.HasValue" in helper
    assert "foregroundChanged=false" in helper
    assert "OpenChat(" not in helper
    assert "SetActiveConversationByNick(" not in helper
    assert "TryGetCurrentBuyerAsync" not in helper
    assert "TryGetInputboxEmptyAsync" not in helper

    assert "SearchBuyerUser(buyer)" in identity
    assert "EncryptAccountId" in identity
    assert "AutoDeliveryBuyerIdentityCacheTtl = TimeSpan.FromMinutes(20)" in src


def test_only_safe_candidate_commits_one_buyer_switch_then_revalidates_rendered_order():
    src = read("src/Bot/ChromeNs/VirtualGoodsAutoDelivery.cs")
    method = src[src.index("internal async Task<AutoDeliveryAttemptResult> TryExecuteVirtualGoodsAutoDeliveryAsync"):
                 src.index("private async Task<AutoDeliveryPreflightResult> TrySilentAutoDeliveryPreflightAsync")]

    candidate_gate = method.index("preflight.Kind != AutoDeliveryPreflightKind.Candidate")
    open_chat = method.index("OpenChat(expectedBuyer)")
    rendered = method.index("WaitForOrderStateAsync(sourceClient, snapshot.OrderId, TimeSpan.FromSeconds(3))")
    click_ship = method.index("ReadOrderStateAsync(sourceClient, snapshot.OrderId, true)")
    durable_barrier = method.index("AutoDeliveryCoordinator.TryPersistConfirmationIntent")
    confirm = method.index('ReadModalStateAsync(sourceClient, "confirm", () =>')

    assert candidate_gate < open_chat < rendered < click_ship < durable_barrier < confirm
    assert method.count("OpenChat(expectedBuyer)") == 1
    assert "静默预检已命中安全候选，现仅为实际发货切换一次目标买家" in method


def test_silent_preflight_defers_only_that_record_so_other_due_orders_can_still_be_scanned():
    src = read("src/Bot/ChromeNs/VirtualGoodsAutoDelivery.cs")
    process = src[src.index("private static async Task ProcessRecordAsync"):src.index("private static bool IsSilentPreflightReason")]

    assert "SilentPreflightRetryDelay = TimeSpan.FromMinutes(2)" in src
    assert "if (IsSilentPreflightReason(result.Reason))" in process
    assert "DeferRecord(record, SilentPreflightRetryDelay, result.Reason)" in process
    assert "DeferSellerNavigationRecords(record, SilentPreflightRetryDelay" not in process
    assert "静默预检未找到准确订单，不切换聊天窗口" in src
    assert "静默预检尚未取得已付款证据，不切换聊天窗口" in src


def test_only_post_candidate_navigation_failures_back_off_same_seller_candidates():
    src = read("src/Bot/ChromeNs/VirtualGoodsAutoDelivery.cs")
    nav = src[src.index("private static bool IsConversationNavigationChurnReason"):
              src.index("private static void DeferSellerNavigationRecords")]

    assert 'reason.IndexOf("静默预检", StringComparison.Ordinal)' not in nav
    assert "右侧订单面板尚未找到唯一准确订单卡片" in nav
    assert "无法确认已切换到订单买家会话" in nav
    assert "执行前买家会话发生变化" in nav
    assert "ConversationNavigationRetryDelay = TimeSpan.FromMinutes(2)" in src
    assert "DeferSellerNavigationRecords(record, ConversationNavigationRetryDelay, result.Reason)" in src


def test_silent_preflight_is_fail_closed_and_final_ui_revalidation_remains_authoritative():
    src = read("src/Bot/ChromeNs/VirtualGoodsAutoDelivery.cs")
    assert "paid=true, consigned=false, terminal=false, foregroundChanged=false" in src
    assert "Silent API evidence is" in src
    assert "never enough to authorize an irreversible click on its own" in src
    assert "if (!before.Pending)" in src
    assert "if (!before.ShipButton)" in src
    assert "ReadOrderStateAsync(sourceClient, snapshot.OrderId, true)" in src
    assert "AutoDeliveryCoordinator.TryPersistConfirmationIntent" in src

def test_auto_delivery_irreversible_dom_actions_are_pinned_to_the_authoritative_source_session():
    src = read("src/Bot/ChromeNs/VirtualGoodsAutoDelivery.cs")
    execute = src[
        src.index("internal async Task<AutoDeliveryAttemptResult> TryExecuteVirtualGoodsAutoDeliveryAsync"):
        src.index("private bool IsAutoDeliverySourceSessionCurrent")
    ]
    guard = src[
        src.index("private bool IsAutoDeliverySourceSessionCurrent"):
        src.index("private async Task<AutoDeliveryPreflightResult> TrySilentAutoDeliveryPreflightAsync")
    ]
    order_reader = src[
        src.index("private async Task<AutoDeliveryDomState> ReadOrderStateAsync"):
        src.index("private static T ParseEvaluationResult")
    ]

    assert "var sourceClient = cdp;" in execute
    assert "IsAutoDeliverySourceSessionCurrent(snapshot.ShopKey, sourceClient)" in execute
    assert execute.count("sourceSessionCurrent()") >= 18
    assert execute.index("sourceSessionCurrent()") < execute.index("TryPersistConfirmationIntent")
    assert execute.index("TryPersistConfirmationIntent") < execute.index('ReadModalStateAsync(sourceClient, "confirm", () =>')
    assert "server.IsAuthoritativeShopSession(shopKey, sessionId)" in guard
    assert "ReferenceEquals(cdp, sourceClient)" in guard
    assert "FindConnectedQnByShopId(shopKey, sessionId)" in guard
    assert "ReadOrderStateAsync(CDPClient sourceClient" in order_reader
    assert "ReadModalStateAsync(CDPClient sourceClient" in order_reader
    assert "sourceClient.EvaluateExpressionAsync" in order_reader
    assert "cdp.EvaluateExpressionAsync" not in order_reader

def test_auto_delivery_rechecks_message_and_recovery_gates_after_preflight_and_send_lock_wait():
    src = read("src/Bot/ChromeNs/VirtualGoodsAutoDelivery.cs")
    method = src[
        src.index("internal async Task<AutoDeliveryAttemptResult> TryExecuteVirtualGoodsAutoDeliveryAsync"):
        src.index("private bool IsAutoDeliverySourceSessionCurrent")
    ]

    preflight = method.index("TrySilentAutoDeliveryPreflightAsync(snapshot)")
    post_preflight_gate = method.index("静默预检期间消息、发送或后台恢复任务已启动")
    shop_bind = method.index("MultiShopRuntimeSessionCoordinator.EnsureShopBinding(runtimeShop)")
    assert preflight < post_preflight_gate < shop_bind

    send_wait = method.index("await _sendGate.WaitAsync().ConfigureAwait(false)")
    post_wait_gate = method.index("取得发送锁后发现消息或后台恢复任务正在处理")
    activity_lease = method.index('using (BotActivityCoordinator.Begin("虚拟商品自动发货"')
    assert send_wait < post_wait_gate < activity_lease
    assert "_sendGate.Release();" in method[send_wait:activity_lease]
    assert "BotActivityCoordinator.IsSafeToAutoFocus(seller, out activityReason, snapshot.ShopKey)" in method[send_wait:activity_lease]


def test_recovered_order_requires_exact_scope_evidence_before_reporting_completion():
    source = read("src/Bot/ChromeNs/VirtualGoodsAutoDelivery.cs")
    method = source.split("private static AutoDeliveryPreflightResult ClassifyAutoDeliveryPreflight(", 1)[1].split(
        "private async Task<string> ResolveAutoDeliverySecurityBuyerUidAsync", 1
    )[0]
    unique_trade = method.index("if (exact.Count != 1)")
    unique_item = method.index("if (!parentMatch && items.Count != 1)", unique_trade)
    exact_consign = method.index("if (parentMatch && trade.consignTime.HasValue)", unique_item)
    item_terminal = method.index("(!parentMatch && items[0].endTime.HasValue)", exact_consign)
    mismatched_parent = method.index("!parentMatch && (trade.consignTime.HasValue || trade.endTime.HasValue)", item_terminal)
    hold = method.index("return Preflight(AutoDeliveryPreflightKind.Deferred", mismatched_parent)
    assert unique_trade < unique_item < exact_consign < item_terminal < mismatched_parent < hold


def test_fulfillment_buyer_identity_never_uses_a_cross_shop_cache_entry():
    source = read("src/Bot/ChromeNs/VirtualGoodsAutoDelivery.cs")
    preflight = source.split("private async Task<AutoDeliveryPreflightResult> TrySilentAutoDeliveryPreflightAsync", 1)[1].split(
        "private static AutoDeliveryPreflightResult ClassifyAutoDeliveryPreflight", 1
    )[0]
    assert "snapshot.ShopKey" in preflight
    assert "if (shopKey.Length == 0 ||" in preflight
    assert "ResolveAutoDeliverySecurityBuyerUidAsync(shopKey, seller, buyer)" in preflight
    cache = source.split("private async Task<string> ResolveAutoDeliverySecurityBuyerUidAsync", 1)[1].split(
        "private static bool TradeContainsExactOrder", 1
    )[0]
    key = cache.index("BuildAutoDeliveryBuyerIdentityCacheKey(shopKey, seller, buyer)")
    missing = cache.index("if (key == null) return string.Empty;", key)
    lookup = cache.index("AutoDeliveryBuyerIdentityCache.TryGetValue(key", missing)
    update = cache.index("AutoDeliveryBuyerIdentityCache[key] =", lookup)
    authority = cache.index("IsAutoDeliverySourceSessionCurrent(shopKey, sourceClient)", missing)
    search = cache.index("await sourceClient.SearchBuyerUser(buyer)", lookup)
    recheck = cache.index("IsAutoDeliverySourceSessionCurrent(shopKey, sourceClient)", search)
    assert key < missing < authority < lookup < search < recheck < update
    assert "return Tuple.Create(shopKey, seller, buyer);" in cache


def test_fulfillment_buyer_identity_cache_bounds_retained_ids_and_keeps_fresh_entries():
    source = read("src/Bot/ChromeNs/VirtualGoodsAutoDelivery.cs")
    cache = source.split("private async Task<string> ResolveAutoDeliverySecurityBuyerUidAsync", 1)[1].split(
        "private static Tuple<string, string, string> BuildAutoDeliveryBuyerIdentityCacheKey", 1
    )[0]
    observe, maintenance = cache.split("private static void SweepExpiredAutoDeliveryBuyerIdentities", 1)
    sweep, admit = maintenance.split("private static void RememberAutoDeliveryBuyerIdentity", 1)
    assert observe.index("SweepExpiredAutoDeliveryBuyerIdentities(utcNow)") < observe.index("AutoDeliveryBuyerIdentityCache.TryGetValue")
    assert observe.index("RememberAutoDeliveryBuyerIdentity(key, secureIds[0]") < observe.index("return secureIds[0];")
    assert "AutoDeliveryBuyerIdentityCacheMaxEntries = 4096" in source
    assert "AutoDeliveryBuyerIdentityCacheSweepInterval = TimeSpan.FromMinutes(1)" in source
    assert sweep.index("lock (AutoDeliveryBuyerIdentityCacheSync)") < sweep.index("pair.Value.ExpiresAtUtc <= utcNow") < sweep.index("TryRemove(pair.Key")
    cap = admit.index("AutoDeliveryBuyerIdentityCache.Count >= AutoDeliveryBuyerIdentityCacheMaxEntries")
    assert admit.index("lock (AutoDeliveryBuyerIdentityCacheSync)") < cap < admit.index("AutoDeliveryBuyerIdentityCache[key] =")
    assert "!AutoDeliveryBuyerIdentityCache.ContainsKey(key)) return;" in admit


def test_auto_delivery_buyer_identity_resolution_emits_privacy_safe_cardinality_diagnostics():
    src = read("src/Bot/ChromeNs/VirtualGoodsAutoDelivery.cs")
    identity = src[src.index("private async Task<string> ResolveAutoDeliverySecurityBuyerUidAsync"):
                   src.index("private static void SweepExpiredAutoDeliveryBuyerIdentities")]

    assert "虚拟商品自动发货买家身份解析暂缓" in identity
    assert "虚拟商品自动发货买家身份解析成功" in identity
    assert "searchAccounts=" in identity
    assert "aliasMatches=" in identity
    assert "distinctEncryptedIds=" in identity
    assert "no-unique-encrypted-id" in identity
    assert "ambiguous-encrypted-id" in identity
    assert "DiagnosticRef(\"shop\", shopKey)" in identity
    assert "DiagnosticRef(\"seller\", seller)" in identity
    assert "DiagnosticRef(\"buyer\", buyer)" in identity
    assert "EncryptAccountId" in identity
    assert "secureIds[0]" in identity
