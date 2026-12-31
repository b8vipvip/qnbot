from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "src" / "Bot" / "Knowledge" / "KnowledgeCenterV2RecordsPage.cs"


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def source_text() -> str:
    return SOURCE.read_text(encoding="utf-8-sig")


def test_v2_records_page_has_search_and_count():
    text = source_text()
    assert "var query = (_globalSearch ?? string.Empty).Trim();" in text
    assert "当前显示 " in text
    assert "ApplyGlobalSearch(string text)" in text
    assert "private void SearchRecords()" in text
    assert "System.Windows.Input.Key.Enter" in text


def test_v2_search_covers_knowledge_and_policy_fields():
    text = source_text()
    search = text[text.index("private static bool MatchesQuery"):text.index("private void NewRecord")]
    for field in ("item.Id", "item.Title", "item.Intent", "item.Entities", "item.Aliases",
                  "item.Conditions", "item.Exclusions", "item.RequiredContext", "item.Answer",
                  "item.ShortAnswer", "item.Type", "item.SourceType", "item.SourceId",
                  "item.ProductIds", "item.Status", "item.RiskLevel"):
        assert field in search


def test_v2_search_normalizes_question_punctuation_without_selecting_unrelated_entries():
    text = source_text()
    assert "var compactHaystack = KnowledgeEngineV2Semantics.Compact(haystack)" in text
    assert "var compactTerm = KnowledgeEngineV2Semantics.Compact(term)" in text
    assert "compactHaystack.IndexOf(compactTerm, StringComparison.OrdinalIgnoreCase) < 0" in text


def test_v2_exact_record_navigation_does_not_guess_from_similar_answers():
    text = source_text()
    assert "string.Equals(x.Id, targetId, StringComparison.Ordinal)" in text
    assert "_grid.SelectedItem = exact;" in text
    assert "_grid.ScrollIntoView(exact);" in text
    assert "不会自动选择相似条目" in text
    assert 'Col("状态", "Status", 80)' in text
    assert 'Col("适用商品", "ProductIds", 132)' in text
    assert 'Col("更新", "UpdatedAtText", 126)' not in text


def test_v2_editor_rejects_stale_writes_and_does_not_mutate_selected_record():
    text = source_text()
    repository = (ROOT / "src" / "Bot" / "Knowledge" / "KnowledgeEngineV2.Repository.cs").read_text(encoding="utf-8-sig")
    editor = text[text.index("private void LoadEditor"):text.index("private void BulkEditCurrentResults")]
    assert "_selectedFingerprint =" in editor
    assert "KnowledgeEngineV2Repository.EditorRecordFingerprint(item)" in editor
    assert "selected == null ? string.Empty : _selectedFingerprint" in editor
    assert "JsonConvert.DeserializeObject<KnowledgeV2Record>" in editor
    assert 'TrySaveEditorRecord(_seller, record, expectedFingerprint, _editorRevisionSource)' in editor
    assert '_editorRevisionSource = "knowledge-center-editor"' in text
    method = repository[repository.index("internal static bool TrySaveEditorRecord"):repository.index("internal static string EditorRecordFingerprint")]
    assert method.index("lock (state.Sync)") < method.index("ReadOneRecordStrict<KnowledgeV2RecordRow>") < method.index("state.Db.SaveRecordsInTransaction(writes)")
    assert "EditorRecordFingerprint(previous)" in method
    assert 'string.Equals(previous.Status, "deleted"' in method
    assert "if (!string.IsNullOrEmpty(expectedFingerprint) || !string.IsNullOrEmpty(operationReceipt))" in method
    assert 'Action = previous == null ? "create" : "apply"' in method
    assert "BuildAtomicFactRows(record, editRevision.Id, editRevision.MessageRecordId)" in method
    assert "state.Db.SaveOneRecord" not in method
    assert "string.IsNullOrWhiteSpace(revisionSource)" in method
    assert "KnowledgeEngineV2Service.ApplyRecordUpdate(seller, record)" in method


def test_manual_editor_and_candidate_promotion_create_immutable_revisions_and_atoms():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    save = page[page.index("private void SaveCurrent()"):page.index("private void BulkEditCurrentResults")]
    assert 'TrySaveEditorRecord(_seller, record, expectedFingerprint, _editorRevisionSource)' in save
    assert 'page._editorRevisionSource = "manual-direct:"' in page

    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    promote = public[public.index("internal static bool TryPromoteCandidate"):public.index("\n    }\n}")]
    assert '"candidate-promotion:" + id' in promote
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    editor = repository[
        repository.index("internal static bool TrySaveEditorRecord"):
        repository.index("internal static string EditorRecordFingerprint")
    ]
    assert "BuildAtomicFactRows(record, editRevision.Id, editRevision.MessageRecordId)" in editor
    assert "state.Db.SaveRecordsInTransaction(writes)" in editor
