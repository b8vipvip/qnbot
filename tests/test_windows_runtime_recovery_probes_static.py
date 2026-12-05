from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_windows_workflow_runs_runtime_recovery_probes_after_x64_build():
    workflow = read(".github/workflows/windows-build.yml")
    build = workflow.index("- name: Build Bot solution x64")
    auto_reply = workflow.index("- name: Run auto-reply multi-buyer concurrency runtime tests")
    delivery = workflow.index("- name: Run auto-delivery cross-process crash and restart runtime tests")
    image = workflow.index("- name: Run visual image knowledge lifecycle runtime tests")
    assert build < auto_reply < delivery < image
    for script in (
        "tests\\windows\\test-auto-reply-concurrency.ps1",
        "tests\\windows\\test-auto-delivery-cross-process-recovery.ps1",
        "tests\\windows\\test-visual-image-knowledge-lifecycle.ps1",
    ):
        assert script in workflow
    parser = workflow[workflow.index("- name: Validate read-only acceptance diagnostics with Windows PowerShell 5.1 parser"):build]
    assert "test-auto-reply-concurrency.ps1" in parser
    assert "test-auto-delivery-cross-process-recovery.ps1" in parser
    assert "test-visual-image-knowledge-lifecycle.ps1" in parser


def test_auto_delivery_runtime_probe_uses_real_cross_process_atomic_store_and_crash_restart():
    script = read("tests/windows/test-auto-delivery-cross-process-recovery.ps1")
    assert "CrossProcessAtomicStateFile" in script
    assert "AutoDeliveryConfirmationLedger" in script
    assert "Start-Process" in script
    assert "crash-after-commit" in script
    assert "uncertain-order" in script
    assert "after-restart-order" in script
    assert "Abandoned" not in script  # abandoned mutex recovery is exercised by a fresh process
    assert "WriteAllTextAtomic" in script
    assert "duplicate.ExitCode -ne 10" in script
    assert "finalRecords.Count -ne 18" in script


def test_auto_reply_runtime_probe_exercises_parallel_buyers_turns_and_human_takeover():
    script = read("tests/windows/test-auto-reply-concurrency.ps1")
    assert "Parallel.For(0, buyerCount" in script
    assert "buyerCount, int turns" in script
    assert "BuyerSessionEventKind.SellerHumanReply" in script
    assert "BuyerSessionEventKind.BuyerWithdrawal" in script
    assert "CancellationToken.IsCancellationRequested" in script
    assert "BotActivityCoordinator" in script
    assert "GetHumanInteractionVersion" in script
    assert "IsSafeToAutoFocus" in script
    assert "buyers=8; turnsPerBuyer=12" in script


def test_knowledge_v2_sqlite_recovery_probe_covers_three_device_recursive_merge_and_tombstones():
    script = read("tests/windows/test-knowledge-v2-sqlite-recovery.ps1")
    assert "$mergeDbC = Open-Db" in script
    assert "$threeProofABC = Invoke-AtomicHistoryMerge" in script
    assert "$threeProofABC.SourceRevisionIds.Count -eq 3" in script
    assert "Third device adopts the persisted delete tombstone" in script
    assert "Third device cannot resurrect a stale active snapshot" in script


def test_image_knowledge_runtime_probe_covers_ocr_lease_attachment_withdrawal_and_cloud_restore():
    script = read("tests/windows/test-visual-image-knowledge-lifecycle.ps1")
    for required in (
        "RecoverStaleProcessing",
        "TryMarkProcessing",
        "SaveAutomatic",
        "RecordKnowledgeLink",
        "RecordSourceAttachmentReference",
        "BuildOcrFallbackHitInfo",
        "MarkObservationWithdrawn",
        "DisableKnowledgeByWithdrawnImageEvidence",
        "Delete",
        "BuildCloudSyncRequest",
        "ApplyCloudSyncResponse",
        "ReconcilePendingEvidenceRevocations",
        "EvidenceRevocationPending",
        "base_revision",
        "revision'] = 6",
    ):
        assert required in script
    assert "Expired OCR worker cannot commit" in script
    assert "Original source attachment bytes are deleted" in script
    assert "Stale cloud upsert cannot resurrect" in script
    assert "Restoring image bytes never silently re-enables facts" in script
