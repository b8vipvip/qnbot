from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def text(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_explicit_bot_echo_is_checked_before_human_observation():
    monitor = text("src/Bot/ChromeNs/QnRuntimeSafetyMonitor.cs")
    bridge = text("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")

    suffix = bridge.index("BotMessageSuffixService.IsBotAuthoredEcho(text)")
    delivery = bridge.index("if (botEcho)\n                    SendDeliveryWatchdog.ConfirmObservedSellerEcho(seller, buyer, text, shopKey, message, receivedAt);")
    activity = bridge.index("BotActivityCoordinator.MarkHumanInteraction(")
    mark_manual = bridge.index("ResponseProgressTracker.MarkManualIntervention")

    assert "texts.FirstOrDefault(IsExplicitBotAuthoredReply)" in monitor
    assert suffix < delivery < activity < mark_manual
    assert "ResponseProgressTracker.MarkManualIntervention" not in monitor
    assert "CancelActiveBuyerGeneration" not in monitor
    assert "ResponseProgressTracker.MarkDeliveryConfirmed" not in monitor
    assert "BuyerSessionAgent记录人工客服回复作为学习证据" in bridge
    assert "ShopContextLocator.ResolveRuntimeBySeller(qn)" in monitor
    assert "var shopKey = shop.ShopKey;" in monitor
    assert "ShopSettingsScope.Enter(shop)" in monitor


def test_bot_marker_fallback_uses_the_current_shop_suffix_and_qianniu_transport_marker():
    source = text("src/Bot/ChromeNs/QnRuntimeSafetyMonitor.cs")
    suffix = text("src/Bot/ChromeNs/ReplyModeService.cs")

    assert "BotMessageSuffixService.IsBotAuthoredEcho(value)" in source
    assert "HasConfiguredSuffix(value, GetCurrentSuffix())" in suffix
    assert "value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)" in suffix
    assert "HasQianniuTransportEchoMarker(value)" in suffix
    assert "【AI】" not in source
    assert "［AI］" not in source


def test_seller_echo_checks_original_text_and_summary_before_human_observation():
    monitor = text("src/Bot/ChromeNs/QnRuntimeSafetyMonitor.cs")
    bridge = text("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")

    extract = monitor.index("ExtractMessageTextCandidates(message)")
    delivery = monitor.index("TryConfirmBotDelivery(seller, buyer, texts, shopKey, message, receivedAt)")
    marker = monitor.index("texts.FirstOrDefault(IsExplicitBotAuthoredReply)")
    suffix = bridge.index("BotMessageSuffixService.IsBotAuthoredEcho(text)")
    bridge_delivery = bridge.index("if (botEcho)\n                    SendDeliveryWatchdog.ConfirmObservedSellerEcho(seller, buyer, text, shopKey, message, receivedAt);")
    observe = bridge.index("ResponseProgressTracker.MarkManualIntervention")

    assert extract < delivery < marker
    assert suffix < bridge_delivery < observe
    assert "ResponseProgressTracker.MarkManualIntervention" not in monitor
    assert "message.originalData.text" in monitor
    assert "message.summary" in monitor
    assert "Distinct(StringComparer.Ordinal)" in monitor
    assert "foreach (var candidate in texts)" in monitor


def test_runtime_monitor_rejects_foreign_seller_target_before_alias_or_manual_reply_learning():
    source = text("src/Bot/ChromeNs/QnRuntimeSafetyMonitor.cs")
    observe = source[
        source.index("private static void Qn_EvRecieveNewMessage"):
        source.index("private static void RecordBuyerSourceSort")
    ]

    assert "ShopContextLocator.ResolveRuntimeBySeller(qn)" in observe
    assert "DirectOrderIdentityResolver.IdentityEquals(qnSeller, seller)" in observe
    assert "DirectOrderIdentityResolver.IsMessageFromShop(message, shop)" in observe
    assert observe.index("DirectOrderIdentityResolver.IsMessageFromShop(message, shop)") < observe.index("BuyerIdentityAliasService.ObserveMessage")
    assert observe.index("if (fromIsSeller == toIsSeller) continue;") < observe.index("BuyerIdentityAliasService.ObserveMessage")
