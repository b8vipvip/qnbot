from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_focus_probe_is_fail_fast_and_never_queues_behind_business_cdp_work():
    source = read("src/Bot/ChromeNs/CDPClient.cs")
    probe = source.split(
        "internal Task<string> EvaluatePhysicalPageIdentityExpressionAsync(",
        1,
    )[1].split(
        "internal Task<string> EvaluateExpressionAsync(",
        1,
    )[0]
    core = source.split(
        "private async Task<string> SendExecuteAndWaitCoreAsync(",
        1,
    )[1].split(
        "// Physical sends must remain pinned",
        1,
    )[0]

    assert "failFastWhenGateBusy: true" in probe
    assert "OpportunisticProbeGateBusy" in source
    assert "failFastWhenGateBusy" in core
    assert "_executeGate.WaitAsync(0)" in core
    assert core.index("if (failFastWhenGateBusy)") < core.index("var requestCompletion = new TaskCompletionSource<string>")
    assert "return OpportunisticProbeGateBusy;" in core


def test_active_shop_coordinator_treats_busy_focus_probe_as_deferred_not_identity_failure():
    source = read("src/Bot/ChromeNs/MultiShopRuntimeSessionCoordinator.cs")
    probe = source.split(
        "private static async Task<ActiveShopProbe> ProbeOneAsync(",
        1,
    )[1]
    assert "CDPClient.OpportunisticProbeGateBusy" in probe
    assert '"probe_deferred_gate_busy"' in probe
    assert "businessLaneUnblocked=true" in probe
    assert probe.index("probe_deferred_gate_busy") < probe.index("empty_probe_result")


def test_business_ingress_recovery_yields_when_cdp_lane_is_busy_and_requeues():
    cdp = read("src/Bot/ChromeNs/CDPClient.cs")
    watchdog = read("src/Bot/ChromeNs/BulkListManagementUiBridge.cs")
    assert "InvokeOpportunisticRawAsync" in cdp
    assert "EvaluateExpressionOpportunisticAsync" in cdp
    assert "IngressConversationMapProbe" in watchdog
    assert "会话地图探测因CDP命令通道忙而延期" in watchdog
    recovery = watchdog.split(
        "private static async Task<bool> RecoverConversationAsync(",
        1,
    )[1].split(
        "private sealed class ClaimedRecoveryBatch",
        1,
    )[0]
    assert recovery.count("InvokeOpportunisticRawAsync") == 2
    assert recovery.count("return false;") >= 4
    drain = watchdog.split(
        "private static async Task DrainPendingAsync(",
        1,
    )[1].split(
        "private static async Task<bool> RecoverConversationAsync(",
        1,
    )[0]
    assert "pending.Queue.Enqueue(ccode);" in drain
    assert "if (completed)" in drain


def test_passive_conversation_reconciliation_does_not_wait_behind_cdp_business_traffic():
    source = read("src/Bot/Knowledge/KnowledgeCenterWindow.cs")
    method = source.split(
        "internal async Task<int> ReconcileActiveConversationIngressAsync(",
        1,
    )[1].split(
        "internal static class RuntimeLogNoiseFilterBootstrap",
        1,
    )[0]
    assert method.count("InvokeOpportunisticRawAsync") == 2
    assert "GetCurrentConversationID()" not in method
    assert "im.singlemsg.GetRemoteHisMsg" in method
    assert method.count("OpportunisticProbeGateBusy") == 2


def test_passive_ingress_watchdog_current_buyer_probe_yields_when_cdp_is_busy():
    source = read("src/Bot/Knowledge/KnowledgeCenterWindow.cs")
    probe = source.split(
        "private static async Task ProbeAsync(QN qn)",
        1,
    )[1].split(
        "public partial class QN",
        1,
    )[0]
    assert "InvokeOpportunisticRawAsync" in probe
    assert "im.uiutil.GetCurrentConversationID" in probe
    assert "OpportunisticProbeGateBusy" in probe
    assert "qn.GetCurrentConversationID()" not in probe
    assert "业务入站主动核对因CDP业务命令通道忙而延期" in probe
    assert "ReconcileActiveConversationIngressAsync" in probe
