from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_new_order_attention_current_buyer_reads_are_fail_fast_not_orphaned_tasks():
    source = read("src/Bot/ChromeNs/NewOrderAttentionQueue.cs")
    method = source.split(
        "private async Task<string> TryGetCurrentBuyerAsync()",
        1,
    )[1].split(
        "private async Task<InputboxCheck> TryGetInputboxEmptyAsync()",
        1,
    )[0]
    assert "InvokeOpportunisticRawAsync" in method
    assert "OpportunisticProbeGateBusy" in method
    assert "Task.WhenAny" not in method
    assert "GetCurrentConversationID()" not in method
    assert "JObject.Parse(raw)" in method


def test_new_order_auto_focus_never_opens_chat_when_cdp_probe_was_deferred():
    source = read("src/Bot/ChromeNs/NewOrderAttentionQueue.cs")
    can_focus = source.split(
        "private async Task<AutoFocusCheck> CanAutoFocusOrderAsync(",
        1,
    )[1].split(
        "private async Task<bool> FocusOrderBuyerAsync(",
        1,
    )[0]
    focus = source.split(
        "private async Task<bool> FocusOrderBuyerAsync(",
        1,
    )[1].split(
        "private bool TryRefreshOrderAttentionSource(",
        1,
    )[0]
    assert can_focus.index("OpportunisticProbeGateBusy") < can_focus.index("ObserveVisibleBuyer")
    assert focus.index("OpportunisticProbeGateBusy") < focus.index("OpenChat(snapshot.Buyer)")
    assert "CDP业务命令通道忙，延后新订单自动切换探测" in can_focus
    assert "不启动后台openChat" in focus
    assert "IsOrderAttentionSourceCurrent(item)" in focus
