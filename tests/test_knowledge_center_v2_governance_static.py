from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SERVICE = (ROOT / "src/Bot/Knowledge/KnowledgeEngineV2GovernanceService.cs").read_text(encoding="utf-8")
REVISIONS = (ROOT / "src/Bot/Knowledge/KnowledgeEngineV2RevisionService.cs").read_text(encoding="utf-8")
REPOSITORY = (ROOT / "src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs").read_text(encoding="utf-8")
AUDIT = (ROOT / "src/Bot/Knowledge/KnowledgeEngineV2GovernanceAuditService.cs").read_text(encoding="utf-8")
UI = (ROOT / "src/Bot/Knowledge/KnowledgeCenterV2GovernanceUi.cs").read_text(encoding="utf-8")
BOOTSTRAP = (ROOT / "src/Bot/Knowledge/KnowledgeEngineV2GovernanceBootstrap.cs").read_text(encoding="utf-8")
PROPS = (ROOT / "src/Bot/Directory.Build.props").read_text(encoding="utf-8")


def test_governance_scan_covers_priority_issue_classes():
    assert '"rollback_recommended"' in SERVICE
    assert '"conflict"' in SERVICE
    assert '"low_quality"' in SERVICE
    assert '"multiple_pending_revision"' in SERVICE
    assert '"pending_revision"' in SERVICE
    assert '"verification_due"' in SERVICE
    assert '"unused_stale"' in SERVICE
    assert '"stale_revision"' in SERVICE


def test_governance_uses_stricter_verification_for_high_risk_knowledge():
    assert "DefaultNormalVerificationDays = 180" in AUDIT
    assert "DefaultHighRiskVerificationDays = 60" in AUDIT
    assert "KnowledgeEngineV2GovernanceAuditService.GetSettings(seller)" in SERVICE
    assert "governanceSettings.HighRiskVerificationDays" in SERVICE
    assert "governanceSettings.NormalVerificationDays" in SERVICE


def test_revision_effect_comparison_uses_real_feedback_windows():
    assert "ImpactWindowDays = 30" in SERVICE
    assert "KnowledgeEngineV2FeedbackService.GetRecentEvents" in SERVICE
    assert 'CountType(before, "sent")' in SERVICE
    assert 'CountType(after, "sent")' in SERVICE
    assert "CountNegative(before)" in SERVICE
    assert "CountNegative(after)" in SERVICE
    assert "AfterNegativeRate >= Math.Max(0.25, item.BeforeNegativeRate + 0.15)" in SERVICE
    assert "item.AfterNegative >= 2" in SERVICE
    assert "item.AfterSent < 3" in SERVICE


def test_rollback_is_human_triggered_and_refuses_to_overwrite_later_edits():
    assert "public static bool RollbackRevision" in SERVICE
    assert "NormalizeComparable(record.Answer)" in SERVICE
    assert "NormalizeComparable(candidate.ProposedAnswer)" in SERVICE
    assert 'IsLatestRevisionFromSource(' in SERVICE
    assert '"revision-candidate:" + candidate.Id' in SERVICE
    latest_source = REPOSITORY.split("internal static bool IsLatestRevisionFromSource(", 1)[1]
    latest_source = latest_source.split("internal static bool IsCommittedGovernanceRollback(", 1)[0]
    assert "latest[0].CreatedAtTicks == latest[1].CreatedAtTicks" in latest_source
    assert "return false;" in latest_source
    assert "latest[0].MessageRecordId ?? string.Empty, expectedSource, StringComparison.Ordinal" in latest_source
    assert "为避免覆盖后续修改，已拒绝回滚" in SERVICE
    assert "record.Answer = candidate.OriginalAnswer.Trim();" in SERVICE
    assert "MessageBoxButton.YesNo" in UI
    assert "回滚所选修订" in UI


def test_governance_actions_do_not_delete_knowledge():
    assert "public static bool MarkVerified" in SERVICE
    assert "record.LastVerifiedAt = DateTime.Now;" in SERVICE
    assert "public static bool DisableKnowledge" in SERVICE
    assert "record.Enabled = false;" in SERVICE
    assert "record.Status = \"disabled\";" in SERVICE
    assert "KnowledgeEngineV2Repository.Delete" not in SERVICE


def test_governance_dashboard_exposes_queue_revision_effects_and_safe_actions():
    assert 'Text = "Knowledge V2 自适应知识治理"' in UI
    assert 'Header = "治理队列"' in UI
    assert 'Header = "修订效果"' in UI
    assert 'Header = "治理历史"' in UI
    assert 'Header = "治理设置"' in UI
    assert 'Btn("管理修订候选", 118)' in UI
    assert 'Btn("生成修订候选"' not in UI
    assert 'Btn("打开修订"' not in UI
    assert 'Btn("确认仍有效"' in UI
    assert 'Btn("停用所选"' in UI
    assert 'Btn("回滚所选修订"' in UI
    assert "KnowledgeV2RevisionWindow" in UI



def test_rollback_moves_candidate_to_terminal_rolled_back_state_and_recovers_after_crash():
    service = SERVICE
    revisions = REVISIONS
    repository = REPOSITORY
    rollback = service.split("public static bool RollbackRevision", 1)[1].split(
        "private static KnowledgeV2GovernanceIssue BuildIssue", 1
    )[0]
    recovery = revisions.split("private static void RecoverCommittedCandidates", 1)[1].split(
        "private static KnowledgeV2RevisionCandidateRow FindRow", 1
    )[0]
    assert "KnowledgeEngineV2RevisionService.MarkRolledBack(seller, candidate.Id" in rollback
    assert 'case "rolled_back": return "已回滚";' in revisions
    assert 'row.Status = "rolled_back";' in revisions
    assert "KnowledgeEngineV2Repository.GetCommittedRevisionCandidateReceipts(seller)" in recovery
    assert "internal static Dictionary<string, long> GetCommittedRevisionCandidateReceipts(string seller)" in repository
    assert "IsCommittedGovernanceRollback(" in recovery
    assert "governance-rollback:" in repository
    assert "revision.PreviousJson" in repository
    assert "revision.CurrentJson" in repository
    assert "AtomicFactVersion(current), AtomicFactVersion(restored)" in repository
    assert "IX_KnowledgeV2ManualEditRevision_KnowledgeOrder" in repository


def test_only_active_operator_ui_bridge_is_bootstrapped():
    assert "KnowledgeV2OperatorUiBridge.Initialize()" in BOOTSTRAP
    assert "KnowledgeV2RevisionUiBridge" not in BOOTSTRAP
    assert "KnowledgeV2GovernanceUiBridge" not in BOOTSTRAP
    assert "InitializeForApp()" in BOOTSTRAP


def test_governance_has_one_persistent_refresh_and_one_revision_management_entry():
    assert 'Btn("刷新数据", 88)' in UI
    assert UI.count('Btn("刷新数据", 88)') == 1
    assert 'Btn("管理修订候选", 118)' in UI
    assert 'Btn("生成修订候选"' not in UI
    assert 'Btn("打开修订"' not in UI
    assert 'Btn("刷新效果"' not in UI
    assert 'Btn("刷新历史"' not in UI
    assert "KnowledgeV2RevisionWindow" in UI


def test_legacy_msbuild_and_wpf_temp_projects_receive_governance_sources():
    assert "..\\Directory.Build.props" in PROPS
    assert "Knowledge\\KnowledgeEngineV2GovernanceService.cs" in PROPS
    assert "Knowledge\\KnowledgeEngineV2GovernanceAuditService.cs" in PROPS
    assert "Knowledge\\KnowledgeCenterV2GovernanceUi.cs" in PROPS
    assert "Knowledge\\KnowledgeEngineV2GovernanceBootstrap.cs" in PROPS
    assert not (ROOT / "src/Bot/Directory.Build.targets").exists()
