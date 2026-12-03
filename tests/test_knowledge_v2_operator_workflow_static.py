from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(rel):
    return (ROOT / rel).read_text(encoding="utf-8-sig")



def test_manual_new_knowledge_is_one_sentence_ai_generated():
    svc = read("src/Bot/Knowledge/KnowledgeV2NaturalLanguageService.cs")
    ui = read("src/Bot/Knowledge/KnowledgeV2OperatorUiBridge.cs")
    assert "AI一句话新增" in ui
    assert "legacyAdd.Visibility = Visibility.Collapsed" in ui
    assert "MyOpenAI.CallStructuredChat" in svc
    for field in ["title", "type", "intent", "subject", "predicate", "entities", "aliases", "answer", "conditions", "exclusions", "required_context", "product_ids", "risk_level", "confidence"]:
        assert '"' + field + '"' in svc
    assert '"authority"' not in svc
    assert "Authority = 0" in svc
    assert 'SourceType = "manual_ai_generated"' in svc
    assert "page.TryAddAiCreatedRecord(record)" in ui
    assert "ConfirmDiscardBeforeAction" in ui
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert "TryAddHistoryImportRecord(_seller, record)" in records
    assert "KnowledgeEngineV2Repository.Save(seller, record)" not in ui
    assert "此前已被人工删除" in ui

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
    assert "chat_history_unverified_candidate" in importer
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




def test_ai_one_sentence_add_uses_add_only_repository_and_respects_deletion_ledger():
    ui = read("src/Bot/Knowledge/KnowledgeV2OperatorUiBridge.cs")
    write = ui[ui.index("KnowledgeV2 AI一句话新增生成成功，准备写库"):
               ui.index("KnowledgeV2 AI一句话新增写库成功")]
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
    assert "page.TryAddAiCreatedRecord(record)" in write
    assert "KnowledgeEngineV2Repository.Save(seller, record)" not in write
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

def test_only_explicit_candidate_promotion_assigns_production_authority():
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")
    promote = bridge[
        bridge.index("public static void Promote("):
        bridge.index("private static void ApplyAutoPublished")
    ]
    assert "record.Confidence = Math.Max(record.Confidence, 0.82)" in promote
    assert "record.Authority = Math.Max(record.Authority, 0.90)" in promote
    assert "record.Status = \"active\"" in promote
