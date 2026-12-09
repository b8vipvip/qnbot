# Regression coverage for the per-shop configurable Bot message suffix.
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_message_strategy_removes_redundant_inner_heading_and_adds_suffix_field():
    source = read("src/Bot/Options/FeatureSettingsOptionsControl.cs")
    assert 'result.Add(MakeSectionTitle("消息策略"));' not in source
    assert 'private TextBox _botMessageSuffix;' in source
    assert '"Bot消息后缀"' in source
    assert 'BotMessageSuffixService.GetSuffix(Seller)' in source
    assert 'BotMessageSuffixService.Save(effectiveSeller, _botMessageSuffix.Text ?? string.Empty)' in source


def test_suffix_setting_is_shop_scoped_and_defaults_to_ai_marker():
    source = read("src/Bot/ChromeNs/ReplyModeService.cs")
    assert 'SettingsKey = "message.bot_message_suffix"' in source
    assert 'DefaultSuffix = "[AI]"' in source
    assert 'MaxSuffixLength = 32' in source
    assert 'store.SetString(SettingsKey, normalized)' in source
    assert 'if (store == null || !store.TryGetString(SettingsKey, out value)) return DefaultSuffix;' in source


def test_final_send_path_applies_suffix_before_echo_tracking_and_retry():
    source = read("src/Bot/ChromeNs/QN.cs")
    start = source.index("public async Task<bool> SendTextWithRetryAsync")
    end = source.index("private bool IsPreSendGuardSatisfied", start)
    block = source[start:end]
    apply_pos = block.index("BotMessageSuffixService.Apply(")
    gate_pos = block.index("await _sendGate.WaitAsync(cancellationToken)")
    send_pos = block.index("var ok = await SendTextAsync(buyer, text, preSendGuard)")
    assert apply_pos < gate_pos < send_pos
    assert "HasRecentBotEcho(buyer, text, sendStartedAt)" in block


def test_formatter_and_guard_understand_configured_suffix():
    formatter = read("src/Bot/ChromeNs/ReplyDeduplicationService.cs")
    guard = read("src/Bot/ChromeNs/BuyerReplyOutputGuard.cs")
    assert 'var suffix = BotMessageSuffixService.GetCurrentSuffix();' in formatter
    assert 'var configuredSuffix = BotMessageSuffixService.GetCurrentSuffix();' in formatter
    assert 'BotMessageSuffixService.StripConfiguredSuffixAndTransportMarker(value)' in guard
    workflow = read(".github/workflows/windows-build.yml")
    assert ".\\tests\\windows\\test-bot-message-suffix.ps1" in workflow


def test_bot_echo_recognition_uses_the_exact_configured_suffix_not_legacy_ai_spellings():
    suffix = read("src/Bot/ChromeNs/ReplyModeService.cs")
    runtime = read("src/Bot/ChromeNs/QnRuntimeSafetyMonitor.cs")
    manual_visual = read("src/Bot/ChromeNs/ManualVisualReplyLearningService.cs")
    learning = read("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    assert "HasConfiguredSuffix(string value, string configuredSuffix)" in suffix
    assert "IsBotAuthoredEcho(string value, string configuredSuffix)" in suffix
    assert "return HasConfiguredSuffix(value, configuredSuffix)" in suffix
    assert "|| HasQianniuTransportEchoMarker(value)" in suffix
    assert "BotMessageSuffixService.IsBotAuthoredEcho(value)" in runtime
    assert "BotMessageSuffixService.IsBotAuthoredEcho(text)" in manual_visual
    assert "BotMessageSuffixService.IsBotAuthoredEcho(answer)" in learning
    assert 'EndsWith("【AI】"' not in runtime
    assert 'EndsWith("［AI］"' not in runtime


def test_custom_suffix_is_checked_before_optional_qianniu_transport_echo_marker():
    suffix = read("src/Bot/ChromeNs/ReplyModeService.cs")
    assert "if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return true;" in suffix
    assert "value = value.Substring(0, value.Length - 3).TrimEnd();" in suffix
    assert "return value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);" in suffix
    assert "return StripConfiguredSuffixAndTransportMarker(value, GetCurrentSuffix());" in suffix

def test_final_relevance_gate_uses_the_exact_shop_configured_bot_suffix():
    source = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    gate_start = source.index("internal static class ParallelReplyRelevanceGate")
    gate_end = source.index("internal static class ShopScopedReplyCircuitBreaker", gate_start)
    gate = source[gate_start:gate_end]
    resolver_start = gate.index("private static string GetConfiguredSuffixForGate")
    resolver_end = gate.index("internal static bool HasOnlyGreetingHumanReplies", resolver_start)
    resolver = gate[resolver_start:resolver_end]
    assert "ShopContextLocator.ResolveRuntimeByShopKey(shopKey.Trim())" in resolver
    assert "ShopSettingsScope.Enter(shop)" in resolver
    assert "BotMessageSuffixService.GetCurrentSuffix()" in resolver
    assert "BotMessageSuffixService.GetSuffix(seller)" in resolver
    assert "BotMessageSuffixService.IsBotAuthoredEcho(x.Text, configuredSuffix)" in gate
    assert 'EndsWith("[A]"' not in gate


def test_remaining_reply_gates_use_the_exact_shop_suffix_not_legacy_a_only():
    burst = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    section = burst.split("private static bool HasNewerSubstantiveConversationTurn", 1)[1].split(
        "private static bool IsNonSubstantiveSellerGreeting", 1
    )[0]
    assert "using (ShopSettingsScope.Enter(shop, false))" in section
    assert "BotMessageSuffixService.IsBotAuthoredEcho(x.Text)" in section
    assert 'EndsWith("[A]"' not in section

    feedback = read("src/Bot/ChromeNs/KnowledgeEngineV2FeedbackBridge.cs")
    withdrawal = feedback.split("if (isWithdrawal)", 1)[1].split(
        "if (ConversationContextStore.IsPlatformSystemTip", 1
    )[0]
    assert "BotMessageSuffixService.IsBotAuthoredEcho(text)" in withdrawal
    assert 'EndsWith("[A]"' not in withdrawal


def test_preset_answer_validation_strips_the_current_shop_suffix():
    source = read("src/Bot/ChromeNs/BotReplyPresetService.cs")
    find = source.split("public static bool TryFindPreset", 1)[1].split(
        "private static bool TryFindPresetInCurrentShop", 1
    )[0]
    normalize = source.split("public static string NormalizeReply", 1)[1].split(
        "private static ShopScopedSettingsStore CreateStore", 1
    )[0]
    assert "ShopContextLocator.ResolveCurrentOrBySellerNick(seller)" in find
    assert "ShopSettingsScope.Enter(shop)" in find
    assert "NormalizeReply(answer)" in source
    assert "BotMessageSuffixService.StripConfiguredSuffixAndTransportMarker(answer)" in normalize

def test_knowledge_writes_and_bot_echo_source_stamps_strip_the_configured_shop_suffix():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    reviewed = repository.split(
        "public static bool TrySaveReviewedDirectAnswer(string seller, string question,", 1
    )[1].split("public static bool TryApplyCommerceScenarioScope", 1)[0]
    correction = repository.split(
        "public static bool TryCorrectBotAnswer(", 1
    )[1].split("public static bool TryApplyVerifiedSessionCorrection", 1)[0]
    strip = "BotMessageSuffixService.StripConfiguredSuffixAndTransportMarker("
    assert strip in reviewed and "BotMessageSuffixService.GetSuffix(seller)" in reviewed
    assert strip in correction and "BotMessageSuffixService.GetSuffix(seller)" in correction
    assert 'EndsWith("[A]"' not in reviewed
    assert 'EndsWith("[A]"' not in correction

    history = read("src/Bot/ChromeNs/BotConversationHistoryStore.cs")
    assert "NormalizeSourceValue(string value, string configuredSuffix)" in history
    assert strip in history and "BotMessageSuffixService.GetSuffix(seller)" in history
    assert "NormalizeSourceValue(answer, configuredSuffix)" in history
    assert 'EndsWith("[A]"' not in history

def test_bot_echo_history_normalization_resolves_suffix_once_outside_candidate_scan():
    source = read("src/Bot/ChromeNs/BotConversationHistoryStore.cs")
    echo = source.split("public static string RecordBotEcho(", 1)[1].split(
        "public static string BuildBotEchoEntityId(", 1
    )[0]
    assert "var configuredSuffix = BotMessageSuffixService.GetSuffix(seller);" in echo
    assert "NormalizeSourceValue(x.Answer, configuredSuffix)" in echo
    assert "NormalizeSourceValue(seller, x.Answer)" not in echo
    assert "BuildLegacyBotEchoEntityId(" in echo and "configuredSuffix" in echo
