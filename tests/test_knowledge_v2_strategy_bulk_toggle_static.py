from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
REPOSITORY = (ROOT / "src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs").read_text(encoding="utf-8")
UI = (ROOT / "src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs").read_text(encoding="utf-8")


def test_bulk_strategy_toggle_is_shop_scoped_revision_checked_and_atomic():
    start = REPOSITORY.index("internal static bool TrySetStrategyRulesEnabledBatch(")
    end = REPOSITORY.index("private static void EnsureV2CandidateStatesNormalized", start)
    method = REPOSITORY[start:end]
    assert "ResolveShopRequired(seller)" in method
    assert "rule.ShopId, shop.ShopId" in method
    assert "selected.ContainsKey(id)" in method
    assert "current.Revision != rule.Revision" in method
    assert "AtomicHash(current.PolicyJson)" in method
    assert "KnowledgeV2PolicyJson.Deserialize(current.PolicyJson)" in method
    assert "new KnowledgeV2StrategyRuleHistoryRow" in method
    assert "state.Db.SaveRecordsInTransaction(writes)" in method
    assert "updatedCount = writes.Count / 2" in method
    assert "TrySaveStrategyRule(" not in method


def test_bulk_strategy_toggle_ui_supports_multi_select_and_operator_audit():
    start = UI.index('var bulkStrategyButton = Btn("批量启用/停用策略"')
    end = UI.index('panel.Children.Add(new TextBlock { Text = "策略范围" });', start)
    section = UI[start:end]
    assert "SelectionMode.Extended" in section
    assert "bulkList.SelectedItems" in section
    assert "bulkOperator.Text" in section
    assert "KnowledgeEngineV2Repository.TrySetStrategyRulesEnabledBatch" in section
    assert "KnowledgeV2.Strategy.BulkEnable" in section
    assert "KnowledgeV2.Strategy.BulkDisable" in section
    assert "revision" in section


def test_bulk_strategy_toggle_closes_parent_only_after_child_dialog_returns():
    start = UI.index('var bulkStrategyButton = Btn("批量启用/停用策略"')
    end = UI.index('panel.Children.Add(new TextBlock { Text = "策略范围" });', start)
    section = UI[start:end]
    assert "bulkDialog.DialogResult = true;" in section
    assert "bulkDialog.ShowDialog();" in section
    assert "if (bulkDialog.DialogResult == true) dialog.DialogResult = true;" in section
