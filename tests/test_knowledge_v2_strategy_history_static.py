from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
REPOSITORY = (ROOT / "src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs").read_text(encoding="utf-8")
MODELS = (ROOT / "src/Bot/Knowledge/KnowledgeEngineV2.Models.cs").read_text(encoding="utf-8")
UI = (ROOT / "src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs").read_text(encoding="utf-8")


def test_strategy_history_is_registered_shop_scoped_and_immutable():
    assert "typeof(KnowledgeV2StrategyRuleHistoryRow)" in REPOSITORY
    assert "IX_KnowledgeV2StrategyRuleHistory_ShopRuleRevision" in REPOSITORY
    assert "internal sealed class KnowledgeV2StrategyRuleHistoryRow" in MODELS
    assert "PrimaryKey" in MODELS[MODELS.index("internal sealed class KnowledgeV2StrategyRuleHistoryRow"):MODELS.index("public sealed class KnowledgeV2Record")]
    start = REPOSITORY.index("internal static List<KnowledgeV2StrategyRuleHistoryRow> LoadStrategyRuleHistory")
    end = REPOSITORY.index("internal static bool TryRestoreStrategyRuleRevision", start)
    loader = REPOSITORY[start:end]
    assert "ResolveShopRequired(seller)" in loader
    assert "x.ShopId, shop.ShopId" in loader
    assert "OrderByDescending(x => x.Revision)" in loader
    assert ".Take(100)" in loader


def test_strategy_update_and_history_snapshot_commit_atomically():
    start = REPOSITORY.index("internal static bool TrySaveStrategyRule(")
    end = REPOSITORY.index("private static void EnsureV2CandidateStatesNormalized", start)
    save = REPOSITORY[start:end]
    assert "var history = new KnowledgeV2StrategyRuleHistoryRow" in save
    assert "state.Db.SaveRecordsInTransaction(new List<object> { next, history })" in save
    assert "PolicyHash = next.PolicyHash" in save
    assert "history write failure" in save


def test_strategy_rollback_verifies_snapshot_and_uses_current_revision_cas():
    start = REPOSITORY.index("internal static bool TryRestoreStrategyRuleRevision(")
    end = REPOSITORY.index("// Resolve an unsaved editor draft", start)
    restore = REPOSITORY[start:end]
    assert "snapshot.PolicyHash" in restore
    assert "AtomicHash(snapshot.PolicyJson)" in restore
    assert "policy.IsValid()" in restore
    assert "expectedCurrentRevision" in restore
    assert "TrySaveStrategyRule" in restore


def test_strategy_history_ui_requires_operator_and_creates_new_revision():
    start = UI.index('var historyButton = new Button { Content = "历史版本/回滚"')
    end = UI.index('var preview = new Button { Content = "预览生效策略"', start)
    history = UI[start:end]
    assert "LoadStrategyRuleHistory" in history
    assert "operatorRef.Text" in history
    assert "TryRestoreStrategyRuleRevision" in history
    assert "回滚会保留全部历史" in history
    assert "expectedRevision" in history


def test_disabled_strategy_revision_keeps_the_last_policy_snapshot():
    start = REPOSITORY.index("internal static bool TrySaveStrategyRule(")
    end = REPOSITORY.index("private static void EnsureV2CandidateStatesNormalized", start)
    save = REPOSITORY[start:end]
    assert "var json = policy != null ? KnowledgeV2PolicyJson.Serialize(policy) : current == null ? null : current.PolicyJson;" in save
    assert "if (string.IsNullOrWhiteSpace(json))" in save
    assert "Enabled = enabled" in save


def test_rollback_never_overwrites_an_existing_history_revision():
    start = REPOSITORY.index("internal static bool TrySaveStrategyRule(")
    end = REPOSITORY.index("private static void EnsureV2CandidateStatesNormalized", start)
    save = REPOSITORY[start:end]
    assert "actualRevision != expectedRevision" in save
    assert "Revision = actualRevision + 1" in save
    assert "Id = id + \":\" + next.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture)" in save


def test_strategy_history_controls_expose_stable_ui_automation_ids():
    assert 'SetAutomationId(historyButton, "KnowledgeV2.Strategy.History")' in UI
    assert 'SetAutomationId(historyWindow, "KnowledgeV2.Strategy.HistoryWindow")' in UI
    assert 'SetAutomationId(historyList, "KnowledgeV2.Strategy.HistoryList")' in UI
    assert 'SetAutomationId(restore, "KnowledgeV2.Strategy.Restore")' in UI
