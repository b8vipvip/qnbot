from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]

def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")

def test_v2_record_operations_pin_shop_and_bulk_delete_commits_only_after_all_cas_checks():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    assert "ShopContextLocator.ResolveRuntimeByShopKey(_shopKey)" in page
    assert "using (ShopSettingsScope.Enter(RequireShop())) return action();" in page
    assert "InShop(() => KnowledgeEngineV2Repository.LoadAll(_seller))" in page
    assert "InShop(() => KnowledgeEngineV2Repository.TrySaveEditorRecord" in page
    assert "TryDeleteEditorRecords(_seller, expected)" in page
    assert "var changed = await Task.Run(() => InShop(() =>" in page
    assert "SelectionMode = DataGridSelectionMode.Single" in page
    assert "BulkEditCurrentResults" in page
    method = repo.split("internal static bool TryDeleteEditorRecords(", 1)[1].split("public static bool Delete(", 1)[0]
    assert method.index("lock (state.Sync)") < method.index("EditorRecordFingerprint(record), pair.Value") < method.index("state.Db.SaveRecordsInTransaction(writes)")
    assert 'record.Status = "deleted"' in method
    assert "PreviousJson = before" in method
    assert method.index("state.Db.SaveRecordsInTransaction(writes)") < method.index("ReplaceSnapshot(seller, null)")

def test_candidate_approval_changes_authority_and_rejects_stale_or_deleted_records():
    code = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    method = code.split("internal static bool TryPromoteCandidate(", 1)[1]
    assert "LoadCommittedRecord(seller, id)" in method
    assert 'string.Equals(record.Status, "candidate", StringComparison.OrdinalIgnoreCase)' in method
    assert "EditorRecordFingerprint(record), expectedFingerprint" in method
    assert 'record.SourceType = "manual_confirmed"' not in method
    assert "KnowledgeV2AuthorityPolicy.Promote(record)" in method
    assert "record.Enabled = true" in method
    assert 'TrySaveEditorRecord(seller, record, expectedFingerprint, "candidate-promotion:" + id, null, out failureReason)' in method
    assert "KnowledgeEngineV2Repository.Save(" not in method

def test_v2_records_show_native_reliability_statistics():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    for name in ("UseCount", "AcceptedCount", "CorrectionCount", "WithdrawCount"):
        assert "item." + name in page
    assert "历史使用 " in page
    assert "被采纳 " in page
    assert "被纠正 " in page
    assert "被撤回 " in page



def test_activation_changes_lifecycle_without_fabricating_confidence_or_human_provenance():
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")
    promote = bridge[
        bridge.index("public static void Promote("):
        bridge.index("private static void ApplyAutoPublished")
    ]
    assert "record.Enabled = true" in promote
    assert 'record.Status = "active"' in promote
    assert 'record.Type = "business_fact"' in promote
    assert "record.Authority = Math.Max" not in promote
    assert "record.Confidence = Math.Max" not in promote

    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    promote_candidate = service[
        service.index("internal static bool TryPromoteCandidate"):
        service.index("\n    }\n}")
    ]
    assert 'record.SourceType = "manual_confirmed"' not in promote_candidate
    assert "record.Enabled = true" in promote_candidate
    assert "KnowledgeV2AuthorityPolicy.Promote(record)" in promote_candidate
    assert 'TrySaveEditorRecord(seller, record, expectedFingerprint, "candidate-promotion:" + id, null, out failureReason)' in promote_candidate


def test_bulk_status_activation_uses_visible_results_and_accepts_legacy_candidates():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert "批量确认并入库" not in page
    assert "BulkPromoteCandidates" not in page
    bulk = page.split("private void BulkEditCurrentResults()", 1)[1].split(
        "private static void AddBulkOption", 1
    )[0]
    assert "IEnumerable<KnowledgeV2Record> scope = _view.AsEnumerable();" in bulk
    assert "hasSearch" not in bulk
    assert 'AddBulkOption(recordStatus, "正常使用", "active");' in bulk
    assert 'AddBulkOption(recordStatus, "待确认", "candidate");' not in bulk

    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    update = repository.split("internal static bool TryUpdateEditorRecords(", 1)[1].split(
        "internal static string EditorRecordFingerprint(", 1
    )[0]
    assert 'var allowedStatuses = new HashSet<string>(new[] { "active", "disabled" }' in update
    assert "KnowledgeV2AuthorityPolicy.Promote(record)" in update
    assert "HasCurrentImageEvidence" in update
    assert "EditorRecordFingerprint(record)" in update
    assert "SaveRecordsInTransaction(writes)" in update

    enabled = repository.split("internal static bool TrySetEditorRecordsEnabled(", 1)[1].split(
        "public static bool Delete(", 1
    )[0]
    assert "KnowledgeV2AuthorityPolicy.IsCandidate(record)" in enabled
    assert 'record.Status = enabled ? "active" : "disabled";' in enabled


    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    detailed_save = repository.split(
        "internal static bool TrySaveEditorRecord(string seller, KnowledgeV2Record record, string expectedFingerprint,",
        2
    )[2].split("// Atomic all-or-nothing bulk metadata edits", 1)[0]
    assert "记录版本已变化或记录已删除" in detailed_save
    assert "图片证据已失效或无法验证" in detailed_save
    assert "SaveRecordsInTransaction(writes)" in detailed_save
