from pathlib import Path

ROOT = Path(__file__).resolve().parents[1] / "src" / "Bot" / "ChromeNs"

def read(name):
    return (ROOT / name).read_text(encoding="utf-8-sig")

def test_premerge_owned_generation_and_cancellation_fence():
    code = read("BuyerMessageBurstCoordinator.cs")
    assert "PreMergeDispatchContext.Value = item;" in code
    assert "finally { PreMergeDispatchContext.Value = previousPreMerge; }" in code
    assert "? item.SessionGeneration : 0;" in code
    assert "if (cancellationToken.IsCancellationRequested) return false;" in code
    rpa = read("QNRpa.cs")
    start = rpa.index("private bool VerifyAnswerFreshness(")
    end = rpa.index("private bool IsExpectedBuyer", start)
    body = rpa[start:end]
    assert body.index("IsPreSendGuardSatisfied(preSendGuard, stage)") < body.index("CurrentDispatchGeneration(") < body.index("HasBuyerMessageAfter(")
    assert "SetSendCancellation(stage," in body
    assert '"实际写入前门禁", preSendGuard)' in rpa

def test_send_settle_and_probe_yield():
    qn = read("QN.cs")
    assert "ReliableSendSettleMs = 300" in qn
    assert "if (sendSucceeded && sendGateHeld)" in qn
    assert "finally { ReleaseSendGate(ref sendGateHeld" in qn
    assert "if (qn.IsReliableSendBusy) return;" in read("QnRuntimeSafetyMonitor.cs")
    probe = read("BusinessInboundLivenessRecoveryBridge.cs")
    assert "if (IsReliableSendBusy) return; // defer without advancing the durable checkpoint" in probe

def test_system_metrics_are_system_wide_and_non_reentrant():
    code = read("QnRuntimeSafetyMonitor.cs")
    for marker in ("GlobalMemoryStatusEx", "GetSystemTimes", "timerLagMs=", "availablePhysicalMiB=", "availableCommitMiB=", "threadPoolBusy=", "Interlocked.Exchange(ref _systemResourceSampling, 1)", "Volatile.Write(ref _systemResourceSampling, 0)"):
        assert marker in code
    assert "GC.Collect(" not in code

def test_order_hub_wakes_only_after_persistence_and_retries_unchanged_file():
    hub = read("OrderEventHub.cs")
    consumer = read("BotActivityCoordinator.cs")
    assert hub.index("var persisted = SaveInternal(path);") < hub.index("OrderEventAutoReplyFallback.NotifyPersistedEvent();")
    assert "Task.Run(() => Tick());" in consumer
    assert consumer.index("JObject.Parse(File.ReadAllText(path, Encoding.UTF8))") < consumer.index("Volatile.Write(ref _lastFileStamp, stamp);")
    assert "RetryOrderConsumerAsync(key, seenAt)" in consumer
    assert "Interlocked.Exchange(ref _lastFileStamp, string.Empty);" in consumer
    assert "if (!IsFreshAcceptedAt(acceptedAt, StartedAt)) return;" in consumer
    assert "schedulingMs=" in consumer and "qnAndScopeResolveMs=" in consumer
