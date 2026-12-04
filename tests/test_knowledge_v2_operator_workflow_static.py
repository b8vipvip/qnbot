from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(rel):
    return (ROOT / rel).read_text(encoding="utf-8-sig")



def test_knowledge_center_removes_ai_one_sentence_toolbar_and_exposes_structured_record_actions():
    ui = read("src/Bot/Knowledge/KnowledgeV2OperatorUiBridge.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    shell = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")

    assert "InjectAiCreate" not in ui
    assert "AI一句话新增" not in ui
    assert "KnowledgeV2SettingsOperationAudit.Initialize();" in ui
    assert 'Btn("新增知识"' in records
    assert 'Btn("更多操作"' not in records
    for label in ("搜索", "批量修改", "启用所选知识", "停用所选知识", "删除所选知识", "状态（仅修改状态时生效）"):
        assert label in records
    assert 'Nav("质量与治理"' in shell
    assert 'Nav("学习与质量"' not in shell
    assert 'KnowledgeV2RecordsPageMode.Learning' not in shell


def test_history_chat_organizer_is_native_v2_and_uses_evidence_gated_promotion():
    shell = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    operator = read("src/Bot/Knowledge/KnowledgeV2OperatorUiBridge.cs")
    page = read("src/Bot/Knowledge/ChatHistoryScanWindow.cs")
    importer = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")

    assert 'new KnowledgeV2HubTab("历史聊天整理", "历史聊天学习", () => new KnowledgeV2ChatHistoryPage(_owner, _seller))' in shell
    assert "new ChatHistoryScanWindow" not in operator
    assert "InjectHistoryButton" not in operator
    assert "KnowledgeV2ChatHistoryPage" in page
    assert "options.LearnKnowledge = true" in page
    assert "ScanBuyerMessagesAsync" in page
    assert "ai_auto_learned_human_evidence" in importer
    assert "chat_history_unverified_candidate" not in importer
    assert "result.Rejected++" in importer
    assert "SourceEvidenceByToken" in importer or "SourceEvidenceByToken" in read("src/Bot/Knowledge/KnowledgeAiService.cs")
    assert "pendingRecords.Add(record)" in importer
    assert "KnowledgeEngineV2Repository.TryAddHistoryImportRecords(" in importer
    assert "KnowledgeEngineV2Repository.LoadAll(seller)" not in importer
    assert "KnowledgeEngineV2Repository.TryAddHistoryImportRecord(seller, record)" not in importer
    assert "using (ShopSettingsScope.Enter(shop))" in importer
    assert "BotFeatureStore.SaveKnowledgeBase" not in importer
    assert "KnowledgeV2LegacyDeltaImportService" not in shell
    assert not (ROOT / "src/Bot/Knowledge/KnowledgeV2LegacyDeltaImportService.cs").exists()

def test_operator_bridge_is_bootstrapped():
    bootstrap = read("src/Bot/Knowledge/KnowledgeEngineV2GovernanceBootstrap.cs")
    assert "KnowledgeV2OperatorUiBridge.Initialize" in bootstrap




def test_removed_ai_one_sentence_toolbar_keeps_parser_and_add_only_repository_safety():
    ui = read("src/Bot/Knowledge/KnowledgeV2OperatorUiBridge.cs")
    service = read("src/Bot/Knowledge/KnowledgeV2NaturalLanguageService.cs")
    assert "InjectAiCreate" not in ui
    assert "AI一句话新增" not in ui
    assert "GenerateAsync" in service
    assert "TryAddHistoryImportRecord" in read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    wrapper = repository[
        repository.index("internal static bool TryAddHistoryImportRecord"):
        repository.index("internal static int TryAddHistoryImportRecords")
    ]
    batch = repository[
        repository.index("internal static int TryAddHistoryImportRecords"):
        repository.index("internal static bool TrySaveEditorRecord")
    ]
    recordsPage = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert "KnowledgeEngineV2Repository.Save(seller, record)" not in ui
    assert "TryAddHistoryImportRecord(_seller, record)" in recordsPage
    assert "ShopContextLocator.ResolveRuntimeByShopKey(_shopKey)" in recordsPage
    assert "TryAddHistoryImportRecords(seller" in wrapper
    assert "LoadSuppressedKnowledgeRecords(state)" in batch
    assert "HasOverlappingSuppressedKnowledge(suppressedRecords, record)" in batch
    assert "existingHashes.Contains(hash)" in batch
    assert "BlocksVerifiedAutoAddRecreation(existing)" in batch
    assert "HasOverlappingKnowledgeScope(existing, record)" in batch


def test_ai_one_sentence_draft_has_no_fabricated_confidence_or_verification():
    service = read("src/Bot/Knowledge/KnowledgeV2NaturalLanguageService.cs")
    construction = service[
        service.index("var record = new KnowledgeV2Record"):
        service.index("ApplySafeDefaults(record, mode, naturalLanguage)")
    ]
    defaults = service[
        service.index("private static void ApplySafeDefaults"):
        service.index("private static bool TryParseObject")
    ]
    assert 'Number(obj, "confidence", 0)' in construction
    assert "Authority = 0" in construction
    assert 'Number(obj, "authority"' not in construction
    assert "Enabled = false" in construction
    assert 'Status = "candidate"' in construction
    assert "LastVerifiedAt = DateTime.MinValue" in construction
    assert "record.Confidence = Clamp(record.Confidence)" in defaults
    assert "record.Authority = Clamp(record.Authority)" in defaults
    assert "record.Confidence <= 0 ? 0.86" not in defaults
    assert "record.Authority <= 0 ? 0.90" not in defaults
    number = service[
        service.index("private static double Number("):
        service.index("private static double Clamp(")
    ]
    assert "value >= 0 && value <= 1" in number
    assert "authority,status" not in service

def test_candidate_activation_changes_lifecycle_without_inflating_authority():
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")
    promote = bridge[
        bridge.index("public static void Promote("):
        bridge.index("private static void ApplyAutoPublished")
    ]
    assert "record.Enabled = true" in promote
    assert "record.Status = \"active\"" in promote
    assert 'record.Type = "business_fact"' in promote
    assert "record.Confidence = Math.Max" not in promote
    assert "record.Authority = Math.Max" not in promote
