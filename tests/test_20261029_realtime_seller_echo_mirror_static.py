"""A confirmed seller message must not depend on remote history to appear in Bot panel."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def source(name):
    return (ROOT / name).read_text(encoding="utf-8-sig")


def test_seller_echo_enters_canonical_mirror_before_agent_event():
    bridge = source("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")
    store = source("src/Bot/ChromeNs/ConversationContextStore.cs")
    classify = bridge[
        bridge.index("bool botEcho;"):
        bridge.index("var result = Agent.RecordEvent(", bridge.index("bool botEcho;"))
    ]
    assert "using (ShopSettingsScope.Enter(shop))" in classify
    assert "BotMessageSuffixService.IsBotAuthoredEcho(text)" in classify
    assert "if (botEcho)\n                    SendDeliveryWatchdog.ConfirmObservedSellerEcho(seller, buyer, text, shopKey, message, receivedAt);" in classify
    mirror = bridge.index("ConversationContextStore.RecordObservedSellerMessage(")
    event = bridge.index("var result = Agent.RecordEvent(", mirror)
    assert mirror < event
    assert "seller, buyer, message, text, shopKey" in bridge
    assert "out canonicalMessageKey" in bridge
    assert "ResolveRuntimeByShopKey(shopKey)" in store
    assert "RefreshRemoteHistory" not in classify


def test_seller_echo_is_strictly_shop_scoped_and_id_deduplicated():
    store = source("src/Bot/ChromeNs/ConversationContextStore.cs")
    segment = store.split(
        "internal static bool RecordObservedSellerMessage(", 1
    )[1].split("public static bool IsPlatformSystemTip(", 1)[0]
    assert "out string canonicalMessageKey" in segment
    assert "canonicalMessageKey = RecordMessage(state, seller, buyer, message, messageText, false);" in segment
    assert "DirectOrderIdentityResolver.IdentityEquals(from, seller)" in segment
    assert "string.Equals(to, buyer, StringComparison.Ordinal)" in segment
    assert "var shop = ResolveShop(seller, shopKey);" in segment
    assert "if (shop == null) return false;" in segment
    assert "ShopSettingsScope.Enter(shop)" in segment
    assert "RecordObservedSellerMessage(" in segment
    assert "seller, buyer, message, messageText, shopKey, out ignoredCanonicalMessageKey" in segment
    assert "RequestMirrorRemoteRefresh" not in segment
    record = store.split("private static string RecordMessage(", 1)[1].split(
        "private static void MarkLastSellerTurnWithdrawn(", 1
    )[0]
    assert "IncomingMessageSafety.BuildMessageKey(message, cleanText)" in record
    assert "HasSharedNativeAlias(t.NativeAliases, aliases)" in record
    assert "precisePeers.Count == 1" in record
    assert "peers.Count == 1 && opposite.Count == 1" in record


def test_bot_echo_renders_native_card_even_without_local_reply_card():
    mirror = source("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    assert "TryExtractBotEchoAnswer(turn, out botAnswer)" in mirror
    assert "nativeBotConversation = CtlConversation.Create(" in mirror
    assert "nativeBotConversation.SetSendResult(true," in mirror
    assert 'const string marker = "[A]";' in mirror


def test_mirror_never_shows_internal_system_style_prompts():
    store = source("src/Bot/ChromeNs/ConversationContextStore.cs")
    mirror = store.split("public static List<ConversationContextTurn> GetMirrorTurns(", 1)[1].split(
        "public static void RequestMirrorRemoteRefresh(", 1
    )[0]
    assert '(t.Role == "user" || t.Role == "assistant")' in mirror
    assert "var eligible = state.Turns" in mirror


def test_unverified_seller_echo_cannot_mutate_buyer_alias_cache():
    store = source("src/Bot/ChromeNs/ConversationContextStore.cs")
    seller_echo = store.split(
        "internal static bool RecordObservedSellerMessage(", 1
    )[1].split("public static bool IsPlatformSystemTip(", 1)[0]

    # Outbound seller echoes must never teach buyer aliases. Only verified inbound
    # buyer messages are allowed to establish the ShopKey-scoped alias mapping.
    assert "BuyerIdentityAliasService.ObserveMessage(seller, message)" not in seller_echo
    sender_check = seller_echo.index("DirectOrderIdentityResolver.IdentityEquals(from, seller)")
    login_check = seller_echo.index("DirectOrderIdentityResolver.IdentityEquals(loginNick, seller)")
    stable_target_checks = seller_echo.index("if (shop.HasStableSellerId)")
    buyer_alias_match = seller_echo.index("BuyerIdentityAliasService.AreEquivalent(seller, to, buyer)")
    assert sender_check < login_check < stable_target_checks < buyer_alias_match


def test_bot_echo_rejects_replayed_source_timestamp():
    qn = source("src/Bot/ChromeNs/QN.cs")
    probe = qn.split("private bool HasRecentBotEchoLocal(", 1)[1].split("public bool HasRecentSellerEcho(", 1)[0]
    assert "echo.ReceivedAt >= cutoff" in probe
    assert "echo.SourceMessageLatestTime.Value >= cutoff" in probe
    assert "IncomingMessageSafety.TryGetMessageTimeUpperBound(message, out sourceMessageLatestTime)" in qn
    assert "SourceMessageLatestTime = sourceMessageLatestTime" in qn

def test_bot_echo_epoch_seconds_are_an_interval_not_a_precise_instant():
    safety = source("src/Bot/ChromeNs/IncomingMessageSafety.cs")
    interval = safety.split("internal static bool TryGetMessageTimeUpperBound(", 1)[1].split("private static bool TryParseTimeValue(", 1)[0]
    assert interval.index("source = message.sendTime") < interval.index("source = message.sortTimeMicrosecond")
    assert "TryParseTimeValue(source, out latestLocalTime)" in interval
    assert "raw > 1000000000L && raw <= 100000000000L" in interval
    assert "TimeSpan.TicksPerSecond - 1" in interval


def test_delivery_time_parser_keeps_provider_microseconds_without_widening_window():
    code = source("src/Bot/ChromeNs/IncomingMessageSafety.cs")
    parse = code.split("private static bool TryParseTimeValue(", 1)[1]
    micros = parse.split("if (raw > 1000000000000000L)", 1)[1].split(
        "else if (raw > 100000000000L)", 1
    )[0]
    assert micros.index("FromUnixTimeMilliseconds(raw / 1000L)") < micros.index(
        ".AddTicks((raw % 1000L) * 10L).LocalDateTime"
    )
    interval = code.split("internal static bool TryGetMessageTimeUpperBound(", 1)[1].split(
        "private static bool TryParseTimeValue(", 1
    )[0]
    assert "raw <= 100000000000L" in interval
    assert interval.count("AddTicks(") == 1
