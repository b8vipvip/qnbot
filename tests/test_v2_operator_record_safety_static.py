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
    assert 'record.SourceType = "manual_confirmed"' in method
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



def test_explicit_operator_promotion_supplies_missing_ai_draft_authority():
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")
    promote = bridge[
        bridge.index("public static void Promote("):
        bridge.index("private static void ApplyAutoPublished")
    ]
    assert "record.Authority = Math.Max(record.Authority, 0.90)" in promote
    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    promote_candidate = service[
        service.index("internal static bool TryPromoteCandidate"):
        service.index("\n    }\n}")
    ]
    assert 'record.SourceType = "manual_confirmed"' in promote_candidate
    assert "record.Enabled = true" in promote_candidate
    assert "KnowledgeV2AuthorityPolicy.Promote(record)" in promote_candidate
    assert 'TrySaveEditorRecord(seller, record, expectedFingerprint, "candidate-promotion:" + id, null, out failureReason)' in promote_candidate


def test_bulk_candidate_approval_reuses_single_record_promotion_with_independent_results():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    bulk = page.split("private async void BulkPromoteCandidates()", 1)[1].split(
        "private void BulkEditCurrentResults()", 1
    )[0]
    assert 'Btn("批量确认并入库", 144)' in page
    assert "_view" in bulk
    assert "IsPendingCandidateForPromotion" in bulk
    assert "KnowledgeEngineV2Service.TryPromoteCandidate(" in bulk
    assert "out failureReason" in bulk
    assert "catch (Exception ex)" in bulk
    assert "output.Add(Tuple.Create" in bulk
    assert "单条失败不会阻止其他记录继续处理" in bulk
    assert "expected[candidate.Id]" in bulk

    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    promote = service.split(
        "internal static bool TryPromoteCandidate(string seller, string id, string expectedFingerprint,",
        1
    )[1].split("internal static bool TryPromoteCandidate(string seller, string id, string expectedFingerprint)", 1)[0]
    assert "LoadCommittedRecord(seller, id)" in promote
    assert "KnowledgeV2AuthorityPolicy.IsCandidate(record)" in promote
    assert "EditorRecordFingerprint(record)" in promote
    assert 'record.SourceType = "manual_confirmed"' in promote
    assert "KnowledgeV2AuthorityPolicy.Promote(record)" in promote
    assert '"candidate-promotion:" + id' in promote
    assert "out failureReason" in promote

    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    detailed_save = repository.split(
        "internal static bool TrySaveEditorRecord(string seller, KnowledgeV2Record record, string expectedFingerprint,",
        2
    )[2].split("// Atomic all-or-nothing bulk metadata edits", 1)[0]
    assert "记录版本已变化或记录已删除" in detailed_save
    assert "图片证据已失效或无法验证" in detailed_save
    assert "SaveRecordsInTransaction(writes)" in detailed_save
