from pathlib import Path

SOURCE = (Path(__file__).resolve().parents[1] / "src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs").read_text(encoding="utf-8")


def test_bulk_policy_preview_is_read_only_and_reports_scope_and_gaps():
    start = SOURCE.index('var previewBulkPolicy = Btn("预览批量影响"')
    end = SOURCE.index('var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };', start)
    preview = SOURCE[start:end]
    assert "bulkPolicy.ValidateInputs(true" in preview
    assert "bulkPolicy.Read(true)" in preview
    assert "targetRecords.Select(record" in preview
    assert "GetConfigurationWarnings(record, previewPolicy)" in preview
    assert "scopeLabel" in preview
    assert "只读预览（未保存、未修改任何知识）" in preview
    assert "TryUpdateEditorRecordPolicies" not in preview
    assert "TrySaveStrategyRule" not in preview
    assert 'buttons.Children.Add(previewBulkPolicy)' in SOURCE
