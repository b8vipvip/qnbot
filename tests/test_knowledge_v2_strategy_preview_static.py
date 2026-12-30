from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
REPOSITORY = (ROOT / "src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs").read_text(encoding="utf-8")
UI = (ROOT / "src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs").read_text(encoding="utf-8")


def test_strategy_preview_is_read_only_and_shop_scoped():
    start = REPOSITORY.index("internal static KnowledgeV2ResolvedStrategy PreviewStrategyRule(")
    end = REPOSITORY.index("// expectedRevision is the caller's last observed revision", start)
    method = REPOSITORY[start:end]
    assert "ResolveShopRequired(seller)" in method
    assert "LoadStrategyRules(seller)" in method
    assert "KnowledgeV2StrategyResolver.Resolve(shop.ShopId" in method
    assert "TrySaveStrategyRule" not in method
    assert "WriteTable" not in method
    assert "ReadTableStrict" not in method


def test_strategy_editor_preview_uses_unsaved_draft_without_persisting():
    start = UI.index('var preview = new Button { Content = "预览生效策略"')
    end = UI.index("var save = new Button { Content = \"保存策略\"", start)
    preview = UI[start:end]
    assert "KnowledgeEngineV2Repository.PreviewStrategyRule" in preview
    assert "semantic.IsChecked" in preview
    assert "context.IsChecked" in preview
    assert "autoReply.IsChecked" in preview
    assert "manual.IsChecked" in preview
    assert "只读预览（未保存、未改变运行时策略）" in preview
    assert "buttons.Children.Add(preview)" in preview
