from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_background_message_recovery_never_navigates_the_native_chat_window():
    source = read("src/Bot/ChromeNs/QN.MessageRecovery.cs")
    method = source.split(
        "private async Task<bool> RecoverMissedBuyerMessagesAsync(",
        1,
    )[1].split(
        "private async Task ProcessRecoveredMessageWithKnownBuyerAsync(",
        1,
    )[0]
    assert "InvokeOpportunisticRawAsync" in method
    assert "im.uiutil.GetCurrentConversationID" in method
    assert "im.singlemsg.GetRemoteHisMsg" in method
    assert method.count("OpportunisticProbeGateBusy") >= 2
    assert "OpenChat(" not in method
    assert "SetActiveConversationByNick(" not in method
    assert "await GetCurrentConversationID()" not in method
    assert 'Invoke<JObject>("im.singlemsg.GetRemoteHisMsg"' not in method
    assert "保持会话不变并等待重试" in method


def test_direct_order_visible_panel_probe_yields_to_live_cdp_commands():
    source = read("src/Bot/ChromeNs/DirectOrderEventBridge.cs")
    method = source.split(
        "internal async Task<bool> TryRecoverVisibleOrderPanelAsync(",
        1,
    )[1].split(
        "private static string ExtractVisibleOrderPanelText(",
        1,
    )[0]
    assert method.count("InvokeOpportunisticRawAsync") == 2
    assert "EvaluateExpressionOpportunisticAsync" in method
    assert method.count("OpportunisticProbeGateBusy") == 3
    assert "GetCurrentConversationID()" not in method
    assert "EvaluateExpressionAsync(" not in method
    assert "beforeRaw" in method and "afterRaw" in method
