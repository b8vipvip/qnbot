from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_v2_navigation_exposes_smart_import_and_consolidates_ai_history_under_quality():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert 'new KnowledgeV2HubTab("智能导入"' not in ui
    assert "OpenSmartImport" in records
    assert "new KnowledgeV2SmartImportPage(_owner, _seller, _shopKey)" in records
    assert 'new KnowledgeV2HubTab("历史聊天整理", "历史聊天学习", () => new KnowledgeV2ChatHistoryPage' in ui
    assert 'new KnowledgeV2HubTab("优化记录"' not in ui
    assert 'new KnowledgeV2AiOptimizationHistoryPage(_owner, _seller, _shopKey)' in ui
    assert "OpenOptimizationHistory" in ui


def test_v2_smart_import_writes_native_v2_repository_not_legacy_faq_conversion():
    service = read("src/Bot/Knowledge/KnowledgeV2SmartImportService.cs")
    assert "KnowledgeAiService.SplitTextBatches" in service
    assert "KnowledgeEngineV2Repository.HistoryImportIdentityHash(record)" in service
    assert "KnowledgeEngineV2Repository.TryAddHistoryImportRecords(" in service
    assert 'record.SourceType = "ai_smart_import"' in service
    assert "KnowledgeEngineV2Semantics.NormalizeType" in service
    assert "KnowledgeEngineV2Semantics.NormalizeIntent" in service
    assert "KnowledgeEngineV2Semantics.NormalizePredicate" in service
    assert "KnowledgeAiService.ParseAiKnowledgeResult" not in service
    assert "KnowledgeEngineV2Semantics.FromLegacy" not in service
    assert "BotFeatureStore.SaveKnowledgeBase" not in service
    assert ".ImportAsync(_data" not in service
    assert "禁止输出旧版 faqs/category/question/keywords" in service


def test_v2_smart_import_preserves_timeout_retry_vision_fallback_and_partial_progress():
    service = read("src/Bot/Knowledge/KnowledgeV2SmartImportService.cs")
    for term in [
        "CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds))",
        "正在自动重试一次",
        "IsVisionUnsupported",
        "UnsupportedImageSkipped",
        "已写入 Knowledge V2",
        "DuplicateSkipped",
    ]:
        assert term in service


def test_v2_smart_import_creates_shop_scoped_ai_audit_record():
    service = read("src/Bot/Knowledge/KnowledgeV2SmartImportService.cs")
    assert "KnowledgeEngineV2GovernanceAuditService.TryAppendAction" in service
    assert '"ai_smart_import"' in service
    assert '"knowledge_import"' in service
    assert '"schema=knowledge_v2' in service
    assert 'AppendAudit(seller, result, "success"' in service
    assert 'AppendAudit(seller, result, "failed"' in service


def test_ai_optimization_history_is_v2_audit_backed_and_includes_revision_workflow():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2AiToolsUi.cs")
    assert "KnowledgeEngineV2GovernanceAuditService.GetEntries(_seller, 800)" in ui
    for action in [
        "ai_smart_import",
        "generate_revision_candidates",
        "apply_revision",
        "reject_revision",
        "rollback_revision",
    ]:
        assert action in ui
    assert "BotFeatureStore.GetKnowledgeBase" not in ui


def test_v2_ai_sources_are_in_wpf_compile_list():
    props = read("src/Bot/Directory.Build.props")
    assert "KnowledgeV2SmartImportService.cs" in props
    assert "KnowledgeCenterV2AiToolsUi.cs" in props


def test_legacy_smart_import_and_knowledge_manager_write_paths_are_retired():
    legacy = read("src/Bot/Knowledge/KnowledgeAiService.cs")
    v2 = read("src/Bot/Knowledge/KnowledgeV2SmartImportService.cs")
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2AiToolsUi.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")

    assert not (ROOT / "src/Bot/Knowledge/KnowledgeManagerControl.cs").exists()
    assert not (ROOT / "src/Bot/Knowledge/KnowledgeEditWindow.cs").exists()
    assert not (ROOT / "src/Bot/Knowledge/KnowledgeImportControl.cs").exists()
    assert not (ROOT / "src/Bot/Knowledge/KnowledgeOptimizationService.cs").exists()
    assert not (ROOT / "src/Bot/Knowledge/KnowledgeOptimizationUi.cs").exists()
    assert "SaveDeduped(parsed.Items)" in legacy
    assert "Analysis only:" in legacy
    assert "BotFeatureStore.SaveKnowledgeBase" not in legacy
    assert "KnowledgeEngineV2Repository.TryAddHistoryImportRecords(" in v2
    assert "KnowledgeV2SmartImportService" in ui
    assert "BotFeatureStore.SaveKnowledgeBase" not in v2
    assert "MirrorOneToLegacy" not in repository




def test_smart_import_pins_exact_shop_for_all_async_batches_and_add_only_writes():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    page = read("src/Bot/Knowledge/KnowledgeCenterV2AiToolsUi.cs")
    service = read("src/Bot/Knowledge/KnowledgeV2SmartImportService.cs")
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    assert "new KnowledgeV2SmartImportPage(_owner, _seller, _shopKey)" in records
    assert "service.ImportAsync(_seller, _shopKey, _data" in page
    assert "ShopContextLocator.ResolveRuntimeByShopKey(shopKey)" in service
    assert "!shop.HasStableSellerId" in service
    assert "shop.ShopKey, shopKey, StringComparison.Ordinal" in service
    assert "DirectOrderIdentityResolver.IdentityEquals(shop.SellerNick, seller)" in service
    assert service.index("using (ShopSettingsScope.Enter(shop))") < service.index("return await ImportInShopAsync")
    assert service.index("return await ImportInShopAsync") < service.index("KnowledgeEngineV2Repository.TryAddHistoryImportRecords")
    assert "KnowledgeEngineV2Repository.Save(seller, record)" not in service
    add = repo[repo.index("internal static bool TryAddHistoryImportRecord"):repo.index("internal static bool TrySaveEditorRecord")]
    assert add.index("lock (state.Sync)") < add.index("LoadSuppressedKnowledgeRecords(state)") < add.index("state.Db.SaveRecordsInTransaction")
    assert "existingHashes.Contains(hash)" in add
    assert "existingByVariant" in add
    assert "AppendAtomicProjectionWrites(writes, record, revision)" in add
    assert "KnowledgeEngineV2Service.ReplaceSnapshot(seller, null)" in add


def test_one_line_and_batch_ai_import_are_add_only_and_share_semantic_dedup():
    operator = read("src/Bot/Knowledge/KnowledgeV2OperatorUiBridge.cs")
    smart = read("src/Bot/Knowledge/KnowledgeV2SmartImportService.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")

    assert "InjectAiCreate" not in operator
    assert "AI一句话新增" not in operator
    assert "KnowledgeV2SettingsOperationAudit.Initialize();" in operator
    assert "KnowledgeEngineV2Repository.TryAddHistoryImportRecords(" in smart
    assert "HistoryImportIdentityHash(record)" in repository
    assert "KnowledgeEngineV2Repository.HistoryImportIdentityHash(record)" in smart
    assert "InShop(() =>" in records
    assert "TryAddHistoryImportRecord(_seller, record)" in records
    assert "existingHashes.Contains(hash)" in repository
    assert "HasOverlappingSuppressedKnowledge(suppressedRecords, record)" in repository
    assert 'Btn("批量智能导入"' in records
    assert "OpenSmartImport()" in records
    assert 'Btn("更多操作"' not in records
    assert "TrySaveEditorRecord" not in operator
    assert "TrySaveEditorRecord" not in smart
