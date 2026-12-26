"""Reception Agent autonomous publishing must remain shop-scoped and reversible."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def source(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_catalog_is_v2_shop_scoped_and_requires_stable_shop_identity():
    service = source("src/Bot/ChromeNs/ReceptionWorkflowCatalogService.cs")
    scope = service[
        service.index("private static ShopContext ResolveShopContext"):
        service.index("private static string PathForShop")
    ]

    assert 'qnbot.reception-workflows.v2' in service
    assert 'reception-workflow-catalog.json' in service
    assert "ShopContextLocator.ResolveRuntimeByShopKey(shopKey)" in scope
    assert "string.Equals(shop.ShopId, shopKey, StringComparison.Ordinal)" in scope
    assert "resolvedSeller.Length > 0" in scope
    assert "string.Equals(resolvedSeller, seller, StringComparison.OrdinalIgnoreCase)" in scope
    assert "string.IsNullOrWhiteSpace(shop.ShopId)" in scope
    assert "!shop.HasStableSellerId" in scope
    assert "ShopSettingsScope.Enter(shop)" in scope
    assert "private static string PathForShop(ShopContext shop)" in service
    assert "private static string LegacyPathForShop(ShopContext shop)" in service
    assert "private static string HistoryDirectoryForShop(ShopContext shop)" in service
    assert "private static void EnsureLegacyDraftMigrated(ShopContext shop)" in service
    assert "private static void SaveHistorySnapshot(ShopContext shop, JObject catalog)" in service
    assert "ShopReceptionPolicy.ResolveShopForSeller" not in service
    assert "public static string GetActiveJson(string seller, string shopKey)" in service
    assert "public static string GetActiveFlowJson(string seller, string flowId, string shopKey)" in service


def test_legacy_drafts_migrate_to_active_catalog_without_admin_approval():
    service = source("src/Bot/ChromeNs/ReceptionWorkflowCatalogService.cs")
    migration = service[
        service.index("private static void EnsureLegacyDraftMigrated"):
        service.index("public static string GetActiveJson")
    ]

    assert 'qnbot.reception-workflow-drafts.v1' in service
    assert 'reception-workflow-drafts.json' in service
    assert "Validate(legacyJson)" in migration
    assert 'migrated["publication_mode"] = "autonomous-migration"' in migration
    assert 'migrated["published_revision"] = newRevision' in migration
    assert "WriteCatalog(path, migrated)" in migration


def test_validated_agent_publish_is_immediate_and_has_no_admin_approval_gate():
    service = source("src/Bot/ChromeNs/ReceptionWorkflowCatalogService.cs")
    publish = service[
        service.index("public static string Publish"):
        service.index("public static string RollbackToPreviousPublished")
    ]

    assert "public static string Publish(string seller, string json, string shopKey)" in publish
    assert "var candidate = Validate(json)" in publish
    assert 'candidate["publication_mode"] = "autonomous"' in publish
    assert 'candidate["published_revision"] = nextRevision' in publish
    assert 'candidate["published_at_utc"]' in publish
    assert "WriteCatalog(path, candidate)" in publish
    assert "无需管理员审批" in service
    assert "approval_token" not in service.lower()
    assert "trusted_approver" not in service.lower()


def test_published_workflows_keep_high_risk_business_actions_out_of_catalog_authority():
    service = source("src/Bot/ChromeNs/ReceptionWorkflowCatalogService.cs")
    actions = service[
        service.index("private static readonly HashSet<string> AllowedActions"):
        service.index("private static readonly HashSet<string> AllowedEvidence")
    ]

    for allowed in ('"WAIT"', '"ASK_EVIDENCE"', '"HANDOFF"', '"READ_ONLY_TOOL"', '"REPLY"'):
        assert allowed in actions
    for forbidden in ('"PAYMENT"', '"RECHARGE"', '"REFUND"', '"FULFILL"', '"CHANGE_ACCOUNT"'):
        assert forbidden not in actions
    assert "付款、充值、退款、账号修改和实际履约动作不允许由流程目录授权" in service


def test_publish_uses_shop_scoped_cas_and_monotonic_flow_versions():
    service = source("src/Bot/ChromeNs/ReceptionWorkflowCatalogService.cs")
    publish = service[
        service.index("public static string Publish"):
        service.index("public static string RollbackToPreviousPublished")
    ]

    assert 'CrossProcessAtomicStateFile.Acquire(path, "ReceptionWorkflowPublish", 3000)' in publish
    assert "expectedRevision != currentRevision" in publish
    assert "currentRevision == long.MaxValue" in publish
    assert "SaveHistorySnapshot(shop, current)" in publish
    assert "BumpFlowVersions(candidate, current)" in publish
    assert 'candidate["catalog_revision"] = nextRevision' in publish
    assert "WriteCatalog(path, candidate)" in publish


def test_rollback_restores_previous_valid_published_snapshot_as_new_revision():
    service = source("src/Bot/ChromeNs/ReceptionWorkflowCatalogService.cs")
    rollback = service[
        service.index("public static string RollbackToPreviousPublished"):
        service.rindex("\n    }\n}")
    ]

    assert "public static string RollbackToPreviousPublished(string seller, string shopKey)" in rollback
    assert '"revision-*.json"' in rollback
    assert "OrderByDescending(item => item.Revision)" in rollback
    assert "Validate(contents)" in rollback
    assert "SaveHistorySnapshot(shop, current)" in rollback
    assert "BumpFlowVersions(restored, current)" in rollback
    assert 'restored["catalog_revision"] = restoredRevision' in rollback
    assert 'restored["publication_mode"] = "autonomous-rollback"' in rollback
    assert "WriteCatalog(path, restored)" in rollback
    assert "当前生效版本未修改" in rollback


def test_history_snapshots_are_immutable_and_keep_revision_identity():
    service = source("src/Bot/ChromeNs/ReceptionWorkflowCatalogService.cs")
    history_path = service[
        service.index("private static string HistoryPath"):
        service.index("private static void SaveHistorySnapshot")
    ]
    history = service[
        service.index("private static void SaveHistorySnapshot"):
        service.index("private static void WriteCatalog")
    ]

    assert '"revision-" + revision.ToString("D10"' in history_path
    assert "HistoryDirectoryForShop(shop)" in history
    assert "if (!IsMissing(path)) return;" in history
    assert "CrossProcessAtomicStateFile.WriteAllTextAtomic" in history


def test_reception_agent_manual_workflow_editor_is_advanced_and_explicitly_warns_about_overrides():
    page = source("src/Bot/Knowledge/KnowledgeV2WorkflowDraftPage.cs")
    navigation = source("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    build = source("src/Directory.Build.targets")

    assert "KnowledgeV2WorkflowDraftPage(string seller, string shopKey)" in page
    assert "private readonly string _shopKey;" in page
    assert 'Text = "高级流程覆盖"' in page
    assert 'ActionButton("发布人工覆盖", 104)' in page
    assert "覆盖 Agent 已学习的同店铺流程版本" in page
    assert 'ActionButton("回滚上一发布版本", 124)' in page
    assert "ReceptionWorkflowCatalogService.GetActiveJson(_seller, _shopKey)" in page
    assert "ReceptionWorkflowCatalogService.Publish(_seller, _editor.Text, _shopKey)" in page
    assert "ReceptionWorkflowCatalogService.RollbackToPreviousPublished(_seller, _shopKey)" in page
    assert 'new KnowledgeV2HubTab("Agent 自动接待", "Agent 自动接待", () => new KnowledgeV2ReceptionRulesPage(_seller, _shopId))' in navigation
    assert 'new KnowledgeV2HubTab("Reception Agent 接待流程"' not in navigation
    assert "ReceptionWorkflowCatalogService.cs" in build
    assert "KnowledgeV2WorkflowDraftPage.cs" in build


def test_status_document_distinguishes_autonomous_publication_from_business_authority():
    status = source("docs/RECEPTION_WORKFLOW_STATUS.md")

    assert "autonomous publication" in status.lower()
    assert "No administrator approval" in status
    assert "active-version pointer" in status
    assert "atomic rollback" in status
    assert "high-risk business actions" in status
    assert "runtime state recovery" in status

def test_workflow_editor_shows_publish_actions_only_when_edited_and_moves_rollback_to_advanced_mode():
    page = source("src/Bot/Knowledge/KnowledgeV2WorkflowDraftPage.cs")
    toolbar = page[page.index("_editActions = new WrapPanel"):
                   page.index("header.Children.Add(_editActions);")]
    advanced = page[page.index("var advancedPanel = new StackPanel"):
                    page.index("advanced.Content = advancedPanel;")]
    assert 'Visibility = Visibility.Collapsed' in toolbar
    assert 'ActionButton("发布人工覆盖", 104)' in toolbar
    assert 'ActionButton("放弃修改", 88)' in toolbar
    assert 'ActionButton("回滚上一发布版本", 124)' in advanced
    assert "private void MarkDirty()" in page
    assert "private void SetClean()" in page
    assert "private void DiscardChanges()" in page
    assert "当前有尚未发布的人工修改" in page
    for label in ['ActionButton("新增流程"', 'ActionButton("删除流程"',
                  'ActionButton("新增步骤"', 'ActionButton("删除步骤"']:
        assert label not in toolbar
    assert 'Header = "新增流程"' in page
    assert 'Header = "删除当前流程…"' in page
    assert 'Header = "新增步骤"' in page
    assert 'Header = "删除当前步骤…"' in page
    assert 'ItemsControl.ContainerFromElement(_steps, source)' in page
    assert 'deleteStep.IsEnabled = _currentStep != null && steps != null && steps.Count > 1;' in page


def test_workflow_editor_does_not_offer_the_reserved_read_only_tool_placeholder():
    page = source("src/Bot/Knowledge/KnowledgeV2WorkflowDraftPage.cs")
    action_choices = page[page.index("private static ComboBox ActionCombo"):
                          page.index("private static void SetAction")]
    assert '"READ_ONLY_TOOL"' not in action_choices
    assert 'case "READ_ONLY_TOOL": return "旧配置动作（不可发布）";' in page
    assert '旧配置动作（不可发布）' in page
    assert 'if (action == "READ_ONLY_TOOL"' in page



def test_workflow_editor_requires_explicit_discard_for_unpublished_changes():
    page = source("src/Bot/Knowledge/KnowledgeV2WorkflowDraftPage.cs")
    assert 'ActionButton("放弃修改", 88)' in page
    assert "private void DiscardChanges()" in page
    assert "当前有尚未发布的人工修改" in page
    assert "generation != _loadGeneration" in page


def test_reception_rules_editor_validates_canonical_shop_id():
    page = source("src/Bot/Knowledge/KnowledgeV2ReceptionRulesPage.cs")
    assert "string.Equals(shop.ShopId, _shopKey, StringComparison.Ordinal)" in page
    assert "string.Equals(shop.ShopKey, _shopKey, StringComparison.Ordinal)" not in page
