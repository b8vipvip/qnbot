from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_v2_uses_sqlite_repository_and_structured_indexes():
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    models = read("src/Bot/Knowledge/KnowledgeEngineV2.Models.cs")
    assert 'knowledge-center-v2.db' in repo
    assert 'SQLiteHelper' in repo
    assert 'Dictionary<string, HashSet<int>> Exact' in read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert 'Dictionary<string, HashSet<int>> Predicate' in read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert 'snapshot.Ngram' in index
    assert 'public string Predicate { get; set; }' in models
    assert 'public string Subject { get; set; }' in models


def test_v2_query_does_not_periodically_rebuild_full_index():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert 'ExpiresAt' not in public.split('private sealed class Snapshot', 1)[1].split('}', 1)[0]
    assert 'Snapshots.TryGetValue(shop.ShopKey' in index
    assert 'DateTime.Now.AddMinutes(10)' not in index
    assert 'Recall(seller, snapshot, query)' in public


def test_buyer_runtime_builds_a_cold_v2_snapshot_instead_of_skipping_retrieval():
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")

    assert "public static bool IsSnapshotReady" in public
    assert "PrepareSeller(burst.ShopKey, burst.SellerNick);" in runtime
    assert "QueueWarm(shopKey, seller)" in runtime
    assert "KnowledgeEngineV2Service.Resolve(" in runtime
    assert "sourceObservedAt, originalBuyerMessage" in runtime
    assert "if (!KnowledgeEngineV2Service.IsSnapshotReady(burst.SellerNick))" not in runtime
    assert "builds the exact ShopKey snapshot under its per-shop build lock when cold" in runtime
    assert "return KnowledgeV2RuntimeResult.Continue(warmContext);" not in runtime

def test_v2_edits_use_atomic_incremental_snapshot_updates():
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    incremental = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Incremental.cs")
    assert 'KnowledgeEngineV2Service.ApplyRecordUpdate(seller, record)' in repo
    assert 'internal static void ApplyRecordUpdate' in incremental
    assert 'CloneSnapshot(current)' in incremental
    assert 'ReplaceRecordInIndexes(next, previous, replacement, index)' in incremental
    assert 'before.Where(x => !after.Contains(x))' in incremental
    assert 'after.Where(x => !before.Contains(x))' in incremental
    assert 'RemoveRecordFromIndexes' in incremental
    assert 'AddRecordToIndexes' in incremental
    assert 'TryPublishSnapshotAtVersion' in incremental
    assert '() => PublishSnapshot(next)' in incremental
    refresh = incremental[incremental.index("private static void RefreshCommittedRecord"):incremental.index("internal static void ApplyRecordDelete")]
    assert refresh.index("using (EnterShopLock(BuildLocks, shopKey))") < refresh.index("KnowledgeEngineV2Repository.LoadCommittedRecordForSnapshot(seller, id, out version, out mutationId)") < refresh.index("TryPublishSnapshotAtVersion")
    assert "KnowledgeV2AuthorityPolicy.NormalizeForRead(record)" in refresh
    assert "RefreshCommittedRecord(seller, shop.ShopKey, record.Id)" in incremental
    assert "internal static KnowledgeV2Record LoadCommittedRecord" in repo


def test_incremental_snapshot_shares_unchanged_index_maps_and_copies_only_mutated_maps():
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    incremental = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Incremental.cs")
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    snapshot = public.split("private sealed class Snapshot", 1)[1].split("private sealed class RuntimeSettings", 1)[0]
    clone = incremental.split("private static Snapshot CloneSnapshot", 1)[1].split("private static Dictionary<string, HashSet<int>> CloneIndex", 1)[0]
    assert "SharedIndexMask" in snapshot
    assert "SharedIndexMask = AllIndexMasks" in clone
    for name in ("Exact", "Intent", "Predicate", "Entity", "Ngram", "AtomicFactOwners"):
        assert f"{name} = source.{name}" in clone
        assert f"case {name}IndexMask:" in incremental
    assert "EnsureIndexWritable(snapshot, mask)" in incremental
    assert "removed.Count == 0 && added.Count == 0" in incremental
    assert "UpdateIndexEntries(snapshot, IntentIndexMask" in incremental
    assert "AddIncremental(snapshot, AtomicFactOwnersIndexMask" in index
    assert "Records = source.Records.ToList()" in clone


def test_v2_disable_delete_and_bulk_replace_keep_snapshot_hot():
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    incremental = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Incremental.cs")
    assert 'KnowledgeEngineV2Service.ApplyRecordDelete(seller, id)' in repo
    assert 'KnowledgeEngineV2Service.ReplaceSnapshot(seller, normalized)' in repo
    assert 'internal static void ApplyRecordDelete' in incremental
    assert 'replacement.Status = "deleted";' in incremental
    assert "RefreshCommittedRecord(seller, shop.ShopKey, id)" in incremental
    assert 'internal static void ReplaceSnapshot' in incremental
    assert 'BuildSnapshot(shop.ShopKey, enabled)' in incremental
    assert 'if (indexable && index >= 0)' in incremental
    replace = incremental[incremental.index("internal static void ReplaceSnapshot"):incremental.index("private static Snapshot CloneSnapshot")]
    assert replace.index("using (EnterShopLock(BuildLocks, shop.ShopKey))") < replace.index("KnowledgeEngineV2Repository.LoadSnapshotCorpus(seller, out version)") < replace.index("BuildSnapshot(shop.ShopKey, enabled)")
    assert "records ?? Enumerable.Empty" not in replace
    assert 'else KnowledgeEngineV2Service.Invalidate(seller);' not in repo


def test_conflict_is_scoped_to_same_fact_key():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    assert 'private static bool IsMeaningfulConflictPair' in index
    assert 'KnowledgeEngineV2Semantics.FactKey(left)' in index
    assert 'KnowledgeEngineV2Semantics.FactKey(right)' in index
    assert 'KnowledgeEngineV2Semantics.TextSimilarity(left.Title, right.Title)' in index

    # Conflict identity must distinguish otherwise similar facts that apply to
    # different intents/products/entities/conditions. FactKey remains the broad
    # business-scope boundary, while the pair helper additionally requires the
    # buyer questions and conclusions to be genuinely incompatible.
    assert 'var subject = Compact(record.Subject);' in semantics
    assert 'var predicate = NormalizePredicate(record.Predicate);' in semantics
    assert 'var intent = NormalizeIntent(record.Intent);' in semantics
    assert 'var products = Signature(record.ProductIds' in semantics
    assert 'var entities = Signature(' in semantics
    assert 'var conditions = Signature(record.Conditions' in semantics
    assert 'var required = Signature(record.RequiredContext' in semantics
    assert 'var exclusions = Signature(record.Exclusions' in semantics
    assert '+ "|p=" + products' in semantics
    assert '+ "|e=" + entities' in semantics
    assert '+ "|c=" + conditions' in semantics
    assert '+ "|r=" + required' in semantics
    assert '+ "|x=" + exclusions' in semantics


def test_working_memory_only_supplements_context_dependent_messages():
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    assert 'if (query.ContextDependent && memory != null' in semantics
    assert 'if (currentProducts.Count == 0)' in semantics
    assert 'memory.Entities : memory.Entities.Where(IsProductEntity)' in semantics
    assert 'if (query.Predicate == "general") query.Predicate = memory.Predicate;' in semantics


def test_v2_runtime_has_no_memory_v1_handler_and_preserves_safe_send_path():
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    app = read("src/Bot/App.xaml.cs")
    assert not (ROOT / "src/Bot/ChromeNs/KnowledgeMemoryEngine.cs").exists()
    assert not (ROOT / "src/Bot/Knowledge/KnowledgeMemoryEngineUi.cs").exists()
    assert "KnowledgeMemoryRuntimeBridge" not in runtime
    assert "KnowledgeMemoryEngine" not in app
    assert "TryHandleWithContextAsync(" in runtime
    assert "BuyerMessageBurstLease lease" in runtime
    assert "if (!KnowledgeEngineV2Service.IsEnabled(burst.SellerNick))" in runtime
    assert "ParallelReplyRelevanceGate.ShouldSend" in runtime
    assert "SendTextWithRetryAsync" in runtime

def test_v2_is_called_explicitly_by_the_canonical_streaming_handler_not_a_racing_reflection_wrapper():
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    streaming = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    assert "TryHandleAsync(QN qn, BuyerMessageBurstLease lease)" in runtime
    assert "V2HandlerWrapper" not in runtime
    assert "PatchedCoordinators" not in runtime
    assert "PatchExisting()" not in runtime
    plan = streaming.index("private static async Task ProcessTextBurstStreamingAsync")
    v2 = streaming.index("KnowledgeEngineV2RuntimeBridge.TryHandleWithContextAsync(qn, lease)", plan)
    generating = streaming.index('lease.MarkGenerating("streaming_answer_started")', plan)
    ai = streaming.index("StreamingBuyerAnswerService.GetAnswerAsync(", plan)
    assert v2 < generating < ai
    assert "knowledgeV2Result = await KnowledgeEngineV2RuntimeBridge.TryHandleWithContextAsync(qn, lease);" in streaming
    assert "knowledgeV2Result.ContextPromptAddon" in streaming


def test_verified_human_evidence_auto_publishes_and_unverified_history_is_skipped():
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")
    session = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    history = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")

    assert "KnowledgeV2AuthorityPolicy.IsProductionApproved" in public
    assert "public static bool IsCandidate(KnowledgeV2Record record)" in bridge
    assert "public static bool IsAutoPublishedHumanEvidenceSource" in bridge
    assert "ai_auto_publish_verified_human_evidence" in session
    assert "EnableVerifiedCorpusNewKnowledgeWrites = true" in session
    assert "EnableVerifiedCorpusCorrectionWrites = true" in session
    assert "EnableAutomaticWrites = false" in session
    assert "TryCreateVerifiedSessionKnowledge(" in repo
    assert "ai_auto_learned_human_evidence" in bridge
    assert "if (record != null && IsAutoPublishedHumanEvidenceSource(record.SourceType))" in bridge
    assert "evidenceValid" in history
    assert "chat_history_unverified_candidate" not in history
    assert "result.Rejected++" in history
    assert "BotFeatureStore.SaveKnowledgeBase" not in repo

def test_disabled_records_remain_visible_to_knowledge_center_management():
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert 'return KnowledgeEngineV2Repository.LoadAll(seller)' in public
    assert '.Select(Clone)' in public


def test_new_knowledge_center_has_required_navigation_and_debugger():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    ops = read("src/Bot/Knowledge/KnowledgeCenterV2OperationsPages.cs")
    for label in ["知识管理", "接待中心", "质量与治理", "回复与来源", "更多工具"]:
        assert f'Nav("{label}"' in ui
    for key in ["知识", "图片知识", "测试台", "导入导出", "设置"]:
        assert f'new KnowledgeV2HubTab("{key}"' in ui
    assert 'Nav("学习与质量"' not in ui
    assert 'AI 学习候选' not in ui
    assert 'case "商品知识":' in ui and 'case "流程":' in ui
    assert "ApplyCategoryShortcut" in ui
    assert "KnowledgeV2SectionHubPage" in ui
    assert '30次性能测试' in ops
    assert 'P95 ≤ 50ms' in ops
    assert '导出完整备份' in ops
    assert '导出结构化知识' in ops
    assert '导入知识包' in ops
    assert '安全合并（推荐）' in ops
    assert 'Tag = "merge"' in ops and 'Tag = "append"' in ops and 'Tag = "replace"' in ops
    assert '重建检索索引' in ops
    assert 'CreateAutomaticBackup' in ops


def test_build_props_compiles_all_v2_sources():
    props = read("src/Bot/Directory.Build.props")
    for name in [
        "KnowledgeEngineV2.Models.cs",
        "KnowledgeEngineV2.Repository.cs",
        "KnowledgeEngineV2.Semantics.cs",
        "KnowledgeEngineV2.Service.Index.cs",
        "KnowledgeEngineV2.Service.Incremental.cs",
        "KnowledgeEngineV2.Service.Public.cs",
        "KnowledgeCenterV2Ui.cs",
        "KnowledgeCenterHelpWindow.cs",
        "KnowledgeCenterV2RecordsPage.cs",
        "KnowledgeCenterV2OperationsPages.cs",
        "KnowledgeEngineV2RuntimeBridge.cs",
        "KnowledgeEngineV2LearningBridge.cs",
    ]:
        assert name in props

def test_knowledge_v2_disabled_and_deleted_provenance_is_never_normalized_back_to_active():
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")
    auto = bridge.split("private static void ApplyAutoPublished(", 1)[1].split(
        "private static void ApplyHumanConfirmed(", 1
    )[0]
    human = bridge.split("private static void ApplyHumanConfirmed(", 1)[1].split(
        "\n    }\n}", 1
    )[0]

    for method in (auto, human):
        assert "record == null || !record.Enabled" in method
        assert '!string.Equals(record.Status, "active"' in method
        assert 'IsCandidate(record)' in method
        assert 'record.Status = "active";' in method
    assert "IsPersistedStateSynchronized" not in bridge
    assert "MirrorOneToLegacy" not in read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")

def test_knowledge_center_hides_deleted_tombstones_but_keeps_disabled_records_manageable():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    apply_filter = page.split("private void ApplyFilter()", 1)[1].split(
        "private bool MatchesMode(", 1
    )[0]
    assert 'x.Status, "deleted"' in apply_filter
    assert "Where(MatchesMode)" in apply_filter

    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    stats = public.split("public static KnowledgeV2Stats GetStats(", 1)[1].split(
        "public static void Invalidate(", 1
    )[0]
    assert 'x.Status, "deleted"' in stats


def test_bot_reply_knowledge_mapping_only_offers_enabled_production_records():
    page = read("src/Bot/Knowledge/KnowledgeV2BotReplyManagementPage.cs")
    rank = page.split("private static List<BotReplyKnowledgeResult> RankKnowledge(", 1)[1].split(
        "private static", 1
    )[0]
    assert "x.Enabled" in rank
    assert 'x.Status, "deleted"' in rank
    assert "KnowledgeV2AuthorityPolicy.IsCandidate(x)" in rank


def test_ocr_cold_snapshot_resolves_instead_of_skipping_the_only_knowledge_engine():
    ocr = read("src/Bot/ChromeNs/OcrFirstKnowledgeDecisionService.cs")
    assert "SnapshotWarmWaitMs" not in ocr
    assert "if (!KnowledgeEngineV2Service.IsSnapshotReady(knowledgeSeller))" not in ocr
    assert "Knowledge V2索引未就绪" not in ocr
    assert "KnowledgeEngineV2Service.ResolveWithEvidence(" in ocr
    assert "KnowledgeEngineV2Service.ResolveWithCuratedImageKnowledgeEvidence(" in ocr
    assert "cancellationToken.ThrowIfCancellationRequested();" in ocr

def test_knowledge_center_has_a_shop_scoped_operator_overview_and_clear_navigation():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    assert 'Nav("总览", () => new KnowledgeV2OverviewPage(_seller, _shopId)' in ui
    assert 'FirstOrDefault(x => x.Name == "总览")' in ui
    assert "KnowledgeEngineV2Service.GetStats(_seller)" in ui
    assert "VisualImageKnowledgeService.Load(_shopId, _seller)" in ui
    assert "ShopReceptionConfigService.GetJson(_seller)" in ui
    assert "ReceptionWorkflowCatalogService.GetActiveJson(_seller, _shopId)" in ui
    assert "当前 ShopId" in ui
    assert "new KnowledgeV2DebuggerPage(_owner, _seller, _shopId)" in ui
    assert "new KnowledgeV2QualityGovernancePage(_owner, _seller, _shopId)" in ui
    assert "AddQuickGroup(body" not in ui



def test_advanced_knowledge_quality_revision_and_governance_are_reachable_from_main_navigation():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    assert 'Nav("质量与治理"' in ui
    assert "new KnowledgeV2QualityGovernancePage(_owner, _seller, _shopId)" in ui
    assert "new KnowledgeV2ConflictPage(_owner, _seller)" in ui
    assert "new KnowledgeV2QualityWindow(_owner, _seller).ShowDialog()" in ui
    assert "new KnowledgeV2RevisionWindow(_owner, _seller).ShowDialog()" in ui
    assert "new KnowledgeV2GovernanceWindow(_owner, _seller).ShowDialog()" in ui
    assert "KnowledgeV2ModalLauncherPage" not in ui
    assert "public void OpenTool(string key)" in ui


def test_knowledge_list_shows_human_category_and_product_scope():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert 'Col("知识分类", "Type", 104)' in page
    assert "KnowledgeV2TypeLabelConverter" in page
    assert 'Col("适用商品", "ProductIds", 132)' in page
    assert "KnowledgeV2ProductScopeConverter" in page
    assert 'case "product_knowledge": return "商品知识";' in page
    assert 'if (values.Count == 0) return "全店通用";' in page


def test_bot_reply_source_page_exposes_direct_answer_editing_and_knowledge_relocation():
    page = read("src/Bot/Knowledge/KnowledgeV2BotReplyManagementPage.cs")
    assert 'Button("修改回复并设为直答", 154)' in page
    assert "_correctSourceButton.IsEnabled = false" in page
    assert "_saveSourceButton.Visibility = Visibility.Collapsed" in page
    assert "_findSourceButton.Visibility = Visibility.Collapsed" in page
    assert "private void UpdateSourceActions()" in page
    assert "CorrectSelectedReplyAsDirect()" in page
    assert "IsSentBotReply(_selectedSource)" in page
    assert "用该回复检索知识" in page
    assert "定位原知识" in page


def test_knowledge_center_navigation_uses_four_lazy_loaded_work_hubs():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    assert "internal sealed class KnowledgeV2SectionHubPage" in ui
    assert "Dictionary<string, UIElement> _pages" in ui
    assert "private UIElement EnsurePage(TabItem item)" in ui
    assert "ResolveHubName(name)" in ui
    assert 'GetHubPage<KnowledgeV2RecordsPage>("知识")' in ui
    assert 'GetHubPage<KnowledgeV2BotReplyManagementPage>("Bot回复管理")' in ui
    assert "hub.SelectPage(name)" in ui
    for hub in ["知识管理", "接待中心", "回复与来源", "更多工具"]:
        assert f'Nav("{hub}"' in ui
    assert 'Nav("质量与治理"' in ui
    assert 'Nav("学习与质量"' not in ui


def test_knowledge_editor_exposes_provenance_evidence_and_bot_reply_usage_route():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    shell = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    assert "复制来源编号" in page
    assert "按答案查找已发送回复" in page
    assert "EvidenceImageKnowledgeIds" in page
    assert "EvidenceImageMessageRefs" in page
    assert "EvidenceOrderRefs" in page
    assert "_openReplySearch(_selected.Intent" in page or "_openReplySearch(" in page
    assert "OpenBotReplySourceSearch)" in shell
    assert "OpenBotReplySourceSearch(string answer)" in shell
    assert "page.OpenSourceSearch(answer)" in shell


def test_conflict_review_displays_scope_and_evidence_context_before_resolution():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2OperationsPages.cs")
    assert "适用商品：" in page
    assert "适用条件：" in page
    assert "排除条件：" in page
    assert "回答前需核实：" in page
    assert "_recordGrid.SelectionChanged += delegate { UpdateScopeInfo(); };" in page
    assert "DisplayValues(record.Conditions, \"未设置\")" in page
    assert "范围不同的知识不要误删" in page


def test_knowledge_center_help_explains_agent_first_reception_and_answer_source_paths():
    help = read("src/Bot/Knowledge/KnowledgeCenterHelpWindow.cs")
    assert 'Tab("功能地图", BuildNavigationDocument())' in help
    assert 'TitleBlock("智能知识中心功能地图")' in help
    assert "Agent 自动接待 =" in help
    assert "高级人工覆盖 =" in help
    assert "接待决策记录 = 运行结果与证据审计" in help
    assert "Bot 回复溯源" in help
    assert "修改回复并设为直答" in help
    assert "按答案查找已发送回复" in help

def test_user_help_doc_matches_knowledge_center_v2_workspaces_and_source_paths():
    doc = read("docs/KNOWLEDGE_CENTER_V2_USER_HELP.md")
    for label in ["知识管理", "接待中心", "质量与治理", "回复与来源", "更多工具"]:
        assert label in doc
    assert "学习与质量" not in doc
    assert "业务流程知识" in doc and "Agent 自动接待" in doc and "高级人工覆盖" in doc
    assert "接待决策记录" in doc
    assert "修改回复并设为直答" in doc
    assert "按答案查找已发送回复" in doc
    assert "版本指纹核对" in doc


def test_knowledge_center_branding_matches_knowledge_center_2_0():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    assert 'Text = "智能知识中心"' in ui
    assert "FontSize = 22" in ui
    assert "图片知识、接待规则、质量治理与回复来源" in ui
    assert 'window.Title = "AI客服 - 智能知识中心"' in ui


def test_knowledge_center_new_ui_compile_regressions_are_guarded():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    audit = read("src/Bot/Knowledge/KnowledgeV2ReceptionAuditPage.cs")
    assert "using System.Threading.Tasks;" in ui
    assert "private TextBlock _status = new TextBlock();" in ui
    assert "从左侧导航进入对应工作区" in ui
    header = ui[ui.index("private UIElement BuildHeader()"):ui.index("private static Button Button")]
    assert "TextBox" not in header
    assert "刷新" not in header
    assert "System.Convert.ToString(value)" in records
    assert "DateTimeStyles.AdjustToUniversal" in audit
    assert ".ToLocalTime().ToString(\"yyyy-MM-dd HH:mm:ss\")" in audit


def test_help_and_user_doc_do_not_point_to_removed_flat_navigation_paths():
    help = read("src/Bot/Knowledge/KnowledgeCenterHelpWindow.cs")
    doc = read("docs/KNOWLEDGE_CENTER_V2_USER_HELP.md")
    assert "更多工具 → 备份与迁移" in help
    assert "接待中心 → 模拟接待测试" in help
    assert "知识中心“导入导出”" not in help
    assert "查看测试台原因" not in doc
    assert "接待中心 → 模拟接待测试" in doc


def test_bot_reply_trace_uses_human_friendly_sent_reply_tab_label():
    page = read("src/Bot/Knowledge/KnowledgeV2BotReplyManagementPage.cs")
    assert 'Header = "已发送回复来源"' in page
    assert "查看已发送 Bot 回复来自哪条知识或固定话术" in page


def test_cached_knowledge_editors_load_once_and_keep_selection_through_search_filtering():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert "internal static class KnowledgeV2PageLifecycle" in ui
    assert "ConditionalWeakTable<FrameworkElement, LoadMarker>" in ui
    assert "Interlocked.Exchange(ref marker.Started, 1)" in ui
    assert "Loaded += delegate { RefreshAutomatically(); };" in records
    assert "private void RefreshAutomatically()" in records
    assert "if (_editorWindow != null && _editorWindow.IsVisible) return;" in records
    assert "每次打开列表会自动同步，点击操作中的编辑按钮" in records
    assert "if (_suppressSelectionChanged) return;" in records
    assert "当前编辑记录被筛选隐藏，编辑内容仍保留。" in records
    assert "ConfirmDiscardEditorChanges" in records
    assert "当前图片知识有未保存修改" in read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    assert "放弃未保存修改" in read("src/Bot/Knowledge/KnowledgeV2ReceptionRulesPage.cs")


def test_manual_refresh_drops_an_editor_selection_deleted_by_another_device():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert '!string.Equals(x.Status, "deleted", StringComparison.OrdinalIgnoreCase)' in page
    assert "_selected = _all.FirstOrDefault(x =>" in page
    assert "EditorRecordFingerprint(_selected)" in page
    assert "LoadEditor(refreshed);" not in page


def test_image_evidence_ids_are_searchable_from_the_knowledge_work_area():
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert "public void PrepareForEvidenceSearch()" in records
    assert "_selectedFingerprint = string.Empty;" in records
    assert "LoadEditor(null);" in records
    assert "item.EvidenceImageKnowledgeIds" in records
    assert "item.EvidenceImageMessageRefs" in records
    assert "item.EvidenceOrderRefs" in records


def test_hub_global_search_is_applied_only_when_query_changes_not_on_every_tab_return():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    assert "Dictionary<string, string> _appliedSearchByKey" in ui
    assert "_appliedSearchByKey[spec.Key] = _globalSearch;" in ui
    assert "!_appliedSearchByKey.TryGetValue(spec.Key, out appliedSearch)" in ui
    assert "string.Equals(appliedSearch, _globalSearch, StringComparison.Ordinal)" in ui


def test_knowledge_records_workspace_has_one_search_one_save_and_contextual_bulk_actions():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    operator = read("src/Bot/Knowledge/KnowledgeV2OperatorUiBridge.cs")
    assert 'new KnowledgeV2HubTab("商品知识"' not in ui
    assert 'new KnowledgeV2HubTab("流程"' not in ui
    assert 'case "商品知识":' in ui and 'case "流程":' in ui
    assert "ResolveTabKey(string key)" in ui
    assert 'ApplyCategoryShortcut("product_scope")' in ui
    assert 'ApplyCategoryShortcut("process_scope")' in ui
    assert "private TextBox _search;" in records
    assert "点击“搜索”" in records and "按 Enter 搜索" in records
    assert 'Btn("更多操作", 92)' not in records
    assert 'Btn("AI一句话新增"' not in records
    assert "InjectAiCreate" not in operator
    assert 'Btn("搜索"' in records
    assert 'Btn("批量修改"' in records
    assert "private void SearchRecords()" in records
    assert "private void BulkEditCurrentResults()" in records
    assert 'Btn("批量启用"' not in records
    assert 'Btn("批量停用"' not in records
    assert 'Btn("批量删除"' not in records
    for action in ("启用所选知识", "停用所选知识", "删除所选知识"):
        assert action in records
    assert "TryUpdateEditorRecords" in records
    assert 'Header = "确认候选并入库…"' not in records
    assert "PromoteSelectedCandidate" not in records
    assert "BulkPromoteCandidates" not in records
    assert "批量确认并入库" not in records
    bulk = records.split("private void BulkEditCurrentResults()", 1)[1].split("private static void AddBulkOption", 1)[0]
    for method in ("TryUpdateEditorRecords", "TrySetEditorRecordsEnabled", "TryDeleteEditorRecords"):
        assert method in bulk
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    bulk_repository = repository.split("internal static bool TryUpdateEditorRecords", 1)[1].split(
        "internal static string EditorRecordFingerprint", 1
    )[0]
    assert "EditorRecordFingerprint(record)" in bulk_repository
    assert "HasCurrentImageEvidence" in bulk_repository
    assert "allowedStatuses" in bulk_repository
    assert "KnowledgeV2AuthorityPolicy.Promote(record)" in bulk_repository
    assert 'record.Status = "candidate"' not in bulk_repository
    assert 'record.Status = "disabled"' in bulk_repository
    assert 'record.Status = "active"' in bulk_repository
    assert 'var allowedStatuses = new HashSet<string>(new[] { "active", "disabled" }' in bulk_repository
    assert "BuildAtomicFactRows" in bulk_repository
    assert "SaveRecordsInTransaction(writes)" in bulk_repository
    assert "KnowledgeEngineV2Service.ReplaceSnapshot(seller, null)" in bulk_repository
    assert "TryUpdateEditorRecords" in repository
    assert 'Btn("保存修改", 104)' in records
    assert 'Btn("保存修改", 90)' not in records
    assert 'Btn("刷新", 68)' not in records
    assert "来源与使用情况（高级）" in records
    assert "未选择知识。请从左侧列表选择一条记录" in records
    assert "KnowledgeV2SettingsOperationAudit.Initialize();" in operator
    assert "InjectAiCreate" not in operator


def test_knowledge_quality_and_governance_tools_are_grouped_without_placeholder_tabs():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    assert 'Nav("质量与治理", () => new KnowledgeV2QualityGovernancePage(_owner, _seller, _shopId))' in ui
    assert "internal sealed class KnowledgeV2QualityGovernancePage" in ui
    governance = read("src/Bot/Knowledge/KnowledgeCenterV2GovernanceUi.cs")
    assert "检查冲突" in ui and "查看质量" in ui and "打开治理" in ui
    assert "审核修订" not in ui
    assert 'Btn("管理修订候选"' in governance
    assert "KnowledgeV2ModalLauncherPage" not in ui
    assert 'case "冲突":' in ui and 'case "知识质量":' in ui
    assert "quality.OpenTool(requestedKey)" in ui


def test_knowledge_center_removes_duplicate_header_and_overview_shortcuts():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert 'Button("模拟接待"' not in ui
    assert 'Button("导入知识"' not in ui
    assert "AddQuickGroup(body" not in ui
    assert "private void AddQuickGroup(" not in ui
    assert 'Nav("更多工具"' in ui
    assert 'new KnowledgeV2HubTab("测试台"' in ui
    assert 'new KnowledgeV2HubTab("智能导入"' not in ui
    assert "OpenSmartImport" in records



def test_legacy_knowledge_navigation_names_remain_supported_after_tab_consolidation():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert 'case "全部知识":' in ui
    assert 'case "业务流程知识":' in ui
    assert 'case "知识冲突检查":' in ui
    assert 'case "知识质量反馈":' in ui
    assert 'case "AI 修订候选":' in ui
    assert 'case "知识治理中心":' in ui
    assert 'default: return "文本知识";' in records


def test_each_list_owns_search_without_a_global_header_refresh():
    shell = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    images = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    audit = read("src/Bot/Knowledge/KnowledgeV2ReceptionAuditPage.cs")
    rules = read("src/Bot/Knowledge/KnowledgeV2ReceptionRulesPage.cs")
    workflow = read("src/Bot/Knowledge/KnowledgeV2WorkflowDraftPage.cs")
    header = shell[shell.index("private UIElement BuildHeader()"):shell.index("private static Button Button")]
    assert "TextBox" not in header
    assert "刷新" not in header
    assert "_refreshButton = Button" not in shell
    for source, marker in (
        (records, "SearchRecords"),
        (images, "ApplySearch"),
        (audit, "ApplySearch"),
        (rules, "ApplyVisualRuleSearch"),
        (workflow, "ApplyFlowSearch"),
        (workflow, "ApplyStepSearch"),
    ):
        assert marker in source


def test_import_export_actions_are_consolidated_with_safe_merge_as_default():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2OperationsPages.cs")
    block = page[page.index("internal sealed class KnowledgeV2ImportExportPage"):
                 page.index("internal sealed class KnowledgeV2SettingsPage")]
    assert 'Btn("导出完整备份"' in block
    assert 'Btn("导出结构化知识"' in block
    assert 'Btn("导入知识包"' in block
    assert 'Content = "安全合并（推荐）"' in block
    assert 'Tag = "merge"' in block and '_importMode.SelectedIndex = 0;' in block
    assert 'Tag = "append"' in block and 'Tag = "replace"' in block
    assert 'Header = "高级维护（仅检索异常时使用）"' in block
    assert 'private void ImportPackage() { ImportPackage("replace"); }' not in block



def test_second_round_workspaces_place_tools_with_their_business_context():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    knowledge = ui.split('Nav("知识管理"', 1)[1].split('Nav("接待中心"', 1)[0]
    reception = ui.split('Nav("接待中心"', 1)[1].split('Nav("质量与治理"', 1)[0]
    more = ui.split('Nav("更多工具"', 1)[1].split('};', 1)[0]
    assert 'new KnowledgeV2HubTab("智能导入"' not in knowledge
    assert "OpenSmartImport" in records
    assert "private static NavItem Section(" not in ui
    assert "IsSection" not in ui
    assert 'new KnowledgeV2HubTab("测试台"' in reception
    assert 'new KnowledgeV2HubTab("优化记录"' not in ui
    assert 'new KnowledgeV2AiOptimizationHistoryPage(_owner, _seller, _shopId)' in ui
    assert 'OpenOptimizationHistory' in ui
    assert 'new KnowledgeV2HubTab("智能导入"' not in more
    assert 'new KnowledgeV2HubTab("测试台"' not in more


def test_knowledge_center_header_removes_global_search_and_refresh_in_favor_of_list_search():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    image = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    header = ui[ui.index("private UIElement BuildHeader()"):ui.index("private static Button Button")]
    assert "TextBox" not in header
    assert "刷新" not in header
    assert "_globalSearch = new TextBox" not in ui
    assert "_refreshButton = Button" not in ui
    assert "private TextBox _search;" in records
    assert "private TextBox _search;" in image
    assert "ApplyGlobalSearch" in records


def test_agent_reception_is_default_and_legacy_manual_overrides_are_collapsed():
    rules = read("src/Bot/Knowledge/KnowledgeV2ReceptionRulesPage.cs")
    assert 'Header = "店铺专项覆盖（可选，默认由 Agent 自动管理）"' in rules
    assert 'Header = "高级规则（消息过滤、视觉证据与原始 JSON）"' in rules
    assert 'IsExpanded = false' in rules
    assert 'Text = "Agent 自动接待"' in rules
    assert 'Knowledge V2 Agent 内置理解买家问题' in rules
    assert '_agentSummary = new TextBlock' in rules
    assert '_productIds = Field(form,' in rules
    assert '_policyPrompt = Field(form,' in rules
    assert 'private void OpenWorkflowEditor()' in rules
    assert 'new KnowledgeV2WorkflowDraftPage(_seller, _shopKey)' in rules
    assert "private void DiscardEdits()" in rules
    assert "当前有尚未保存的高级覆盖修改" in rules
    assert "AttachDirtyTracking()" in rules
    assert '_quarantineKnowledgeIds = Field(advancedPanel,' in rules
    assert '_visualUncertainPatterns = Field(advancedPanel,' in rules
    assert '_phoneWaitReason = Field(advancedPanel,' in rules
    assert '_visualRules' not in rules
    assert 'Field(advancedPanel, "复杂视觉规则（JSON 数组）"' not in rules
    assert '自动充值授权（始终关闭）' in rules


def test_record_editor_surfaces_operational_state_and_risk_without_expanding_ai_metadata():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    main = page.split("var advanced = new Expander", 1)[0]
    advanced = page.split("var advanced = new Expander", 1)[1].split("var sourceExpander", 1)[0]
    assert 'AddSectionHeading(panel, "使用状态与风险")' in main
    assert '_enabled = new CheckBox { Content = "启用"' in main
    assert '_status = FriendlyCombo(panel, "知识状态"' in main
    assert '_risk = FriendlyCombo(panel, "风险等级"' in main
    assert 'new[] { "AI 候选（系统标记）", "learning_candidate" }' not in main
    assert "_type.IsEnabled = !systemCandidateType" not in page
    assert "确认入库后会自动转换为普通业务知识" not in page
    assert '_status = FriendlyCombo(advancedPanel' not in advanced
    assert '_risk = FriendlyCombo(advancedPanel' not in advanced
    assert "参与接待检索" in page
    assert "正常使用即启用并参与生产检索" in page
    assert 'Btn("批量修改"' in page
    bulk = page.split("private void BulkEditCurrentResults()", 1)[1].split("dialog.Content = panel;", 1)[0]
    assert 'AddBulkOption(operation, "修改分类、风险和状态", "edit");' in bulk
    assert 'AddBulkOption(recordStatus, "保持不变", "");' in bulk
    assert 'AddBulkOption(recordStatus, "正常使用", "active");' in bulk
    assert 'AddBulkOption(recordStatus, "待确认", "candidate");' not in bulk
    assert 'AddBulkOption(recordStatus, "已停用", "disabled");' in bulk
    assert "TryUpdateEditorRecords(_seller, expected, nextType, nextRisk, nextStatus)" in bulk
    assert "启用所选知识" in page
    assert "停用所选知识" in page
    assert "删除所选知识" in page
    assert "批量确认并入库" not in page
    assert "确认候选并入库" not in page
    assert "private async void BulkPromoteCandidates()" not in page
    assert "TryPromoteCandidate(" not in page
    assert "当前状态与分类筛选结果（关键词为空）" in bulk
    assert "IEnumerable<KnowledgeV2Record> scope = _view.AsEnumerable();" in bulk
    assert "hasSearch" not in bulk
    assert 'Btn("更多操作"' not in page


def test_condition_only_search_and_bulk_actions_share_the_visible_and_scoped_result_set():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    toolbar = page[page.index("var filters = new DockPanel"):page.index("Grid.SetRow(filters, 2);")]
    assert toolbar.index("_search = new TextBox") < toolbar.index("_statusFilter = new ComboBox")
    assert toolbar.index("_statusFilter = new ComboBox") < toolbar.index("_typeFilter = new ComboBox")
    assert toolbar.index("_typeFilter = new ComboBox") < toolbar.index("_searchButton = Btn")
    assert toolbar.index("_searchButton = Btn") < toolbar.index("_bulkEditButton = Btn")
    assert "关键词可留空" in toolbar

    filters = page[page.index("private void ApplyFilter()"):page.index("private static bool MatchesStatusFilter")]
    assert filters.index(".Where(x => MatchesStatusFilter(x, statusFilter))") < filters.index(".Where(x => MatchesTypeFilter(x, typeFilter))")
    assert filters.index(".Where(x => MatchesTypeFilter(x, typeFilter))") < filters.index(".Where(x => MatchesQuery(x, query))")
    assert "private void SearchRecords()" in page

    bulk = page.split("private void BulkEditCurrentResults()", 1)[1].split("private static void AddBulkOption", 1)[0]
    assert "IEnumerable<KnowledgeV2Record> scope = _view.AsEnumerable();" in bulk
    assert "var targetRecords = scope" in bulk
    assert "hasSearch" not in bulk
    assert "当前状态与分类筛选结果（关键词为空）" in bulk
    assert "当前关键词、状态与分类组合筛选结果" in bulk
    assert "当前页面全部未删除知识（不受状态和分类筛选影响）" not in bulk
    assert "当前搜索结果（同时遵循状态和分类筛选）" not in bulk

    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    update = repository.split("internal static bool TryUpdateEditorRecords(", 1)[1].split(
        "internal static string EditorRecordFingerprint(", 1
    )[0]
    assert 'var allowedStatuses = new HashSet<string>(new[] { "active", "disabled" }' in update
    assert "KnowledgeV2AuthorityPolicy.Promote(record)" in update
    assert "HasCurrentImageEvidence" in update
    assert "EditorRecordFingerprint(record)" in update
    assert "SaveRecordsInTransaction(writes)" in update


def test_reception_audit_uses_explicit_record_type_selector_instead_of_hidden_cycle_button():
    audit = read("src/Bot/Knowledge/KnowledgeV2ReceptionAuditPage.cs")
    assert 'Content = "切换记录类型"' not in audit
    assert 'Content = "接待决策", Tag = 0' in audit
    assert 'Content = "图片证据链", Tag = 1' in audit
    assert 'Content = "条件性建议证据", Tag = 2' in audit
    assert "viewModeSelector.SelectionChanged" in audit


def test_reception_audit_ignores_stale_async_results_after_record_type_switch():
    audit = read("src/Bot/Knowledge/KnowledgeV2ReceptionAuditPage.cs")
    assert "Interlocked.Increment(ref _loadGeneration)" in audit
    assert "if (generation != _loadGeneration || viewMode != _viewMode) return;" in audit


def test_primary_knowledge_editors_share_common_control_style():
    style = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    rules = read("src/Bot/Knowledge/KnowledgeV2ReceptionRulesPage.cs")
    workflow = read("src/Bot/Knowledge/KnowledgeV2WorkflowDraftPage.cs")
    image = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    audit = read("src/Bot/Knowledge/KnowledgeV2ReceptionAuditPage.cs")
    ai_tools = read("src/Bot/Knowledge/KnowledgeCenterV2AiToolsUi.cs")
    quality = read("src/Bot/Knowledge/KnowledgeCenterV2QualityUi.cs")
    revisions = read("src/Bot/Knowledge/KnowledgeCenterV2RevisionUi.cs")
    governance = read("src/Bot/Knowledge/KnowledgeCenterV2GovernanceUi.cs")
    operations = read("src/Bot/Knowledge/KnowledgeCenterV2OperationsPages.cs")
    replies = read("src/Bot/Knowledge/KnowledgeV2BotReplyManagementPage.cs")
    buyer_page = read("src/Bot/Knowledge/BuyerMessageManagementPage.cs")
    operator = read("src/Bot/Knowledge/KnowledgeV2OperatorUiBridge.cs")

    assert "internal static class KnowledgeV2ControlStyle" in style
    assert "Height = 32" in style
    assert "Microsoft YaHei UI" in style
    for page in (records, rules, workflow, image, audit, ai_tools, quality, revisions, governance, operations, replies, buyer_page):
        assert "KnowledgeV2ControlStyle.Button" in page
    assert "KnowledgeV2ControlStyle.Button" not in operator
    for page in (records, rules, workflow, image, ai_tools, quality, revisions, governance, operations):
        assert "KnowledgeV2ControlStyle.ApplyTextBox" in page


def test_knowledge_detail_and_image_editors_have_explicit_discard_paths():
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    image = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    assert '_editorCancelButton = Btn("放弃修改", 88)' in records
    assert "private void CancelCurrentEdit()" in records
    assert "ConfirmDiscardEditorChanges" in records
    assert "private void AttachEditorDirtyTracking()" in records
    assert "window.Content = BuildEditor();" in records
    assert 'Header = "操作"' in records
    close_handler = records.split("window.Closing += delegate(object sender, CancelEventArgs e)", 1)[1].split(
        "window.Closed += delegate", 1
    )[0]
    assert "DiscardEditorChanges();" in close_handler
    assert '_cancelButton = CreateButton("放弃修改")' in image
    assert "private void CancelEdit()" in image
    assert "ConfirmDiscardChanges" in image
    assert "private void AttachDirtyTracking()" in image
    assert 'ButtonColumn("原图", "查看"' in image
    assert 'ButtonColumn("操作", "编辑"' in image
    assert "ShowImagePreview(" in image
    refresh = image.split("public void RefreshView()", 1)[1].split("private void Build()", 1)[0]
    assert "if (_operationInProgress)" in refresh
    assert "if (_dirty && !ConfirmDiscardChanges(" in refresh
    assert "_dirty = false;" in refresh
    assert "_selected = _items.FirstOrDefault" in refresh
    assert "ApplySearch();" in refresh
    confirm = image.split("private bool ConfirmDiscardChanges(string action)", 1)[1].split("private void CancelEdit()", 1)[0]
    assert "_dirty = false;" not in confirm
    load = image.split("private void LoadEditor(VisualImageKnowledgeEntry item)", 1)[1].split(
        "private void AttachDirtyTracking()", 1
    )[0]
    assert "_dirty = false;" in load


def test_image_ocr_save_and_delete_operations_are_serialized_and_use_path_snapshots():
    image = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    refresh = image.split("public void RefreshView()", 1)[1].split("private void Build()", 1)[0]
    assert "if (_operationInProgress)" in refresh
    assert "++_ocrGeneration;" in refresh
    assert "SetListEnabled(false);" in refresh

    editor_enabled = image.split("private void SetEditorEnabled(bool enabled)", 1)[1].split(
        "private void UpdateEditorActions()", 1
    )[0]
    assert "if (_ocrText != null) _ocrText.IsEnabled = enabled;" in editor_enabled
    assert "_viewImageButton" in editor_enabled

    recognize = image.split("private async Task RecognizeImageAsync()", 1)[1].split(
        "private void SetEditorEnabled(bool enabled)", 1
    )[0]
    assert "var imagePath = _currentImagePath;" in recognize
    assert "var generation = ++_ocrGeneration;" in recognize
    assert "SetEditorEnabled(false);" in recognize
    assert "TryRecognizeAsync(\n                    imagePath" in recognize
    assert "generation != _ocrGeneration" in recognize
    assert "string.Equals(_currentImagePath, imagePath" in recognize
    assert "AnalyzeForManualAsync" in recognize
    assert "图片说明留空" in recognize
    assert recognize.index("LocalOcrService.TryRecognizeAsync") < recognize.index("AnalyzeForManualAsync")
    assert "if (generation == _ocrGeneration)" in recognize

    save = image.split("private async Task SaveAsync()", 1)[1].split("private async Task DeleteAsync()", 1)[0]
    assert "var imagePath = _currentImagePath;" in save
    assert "var imageSha256 = _currentImageSha256;" in save
    assert "VisualImageKnowledgeService.Save(_shopKey, _seller, item, imagePath)" in save
    assert "_operationInProgress = true;" in save
    assert "ReconcilePendingEvidenceRevocations" in save
    assert "图片知识已保存；关联知识证据撤销尚未完成" in save
    assert "closeEditor = true;" in save
    assert "_operationInProgress = false;" in save

    delete = image.split("private async Task DeleteAsync()", 1)[1].split("internal void ImportImageFile", 1)[0]
    assert "if (_operationInProgress || _selected == null) return;" in delete
    assert "SetEditorEnabled(false);" in delete
    assert "SetEditorEnabled(true);" in delete


def test_record_editor_discard_confirmation_waits_for_replacement_action():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    confirm = page.split("private bool ConfirmDiscardEditorChanges(string action)", 1)[1].split(
        "private void DiscardEditorChanges()", 1
    )[0]
    assert "_editorDirty = false;" not in confirm

    discard = page.split("private void DiscardEditorChanges()", 1)[1].split(
        "private void CancelCurrentEdit()", 1
    )[0]
    assert "_all ?? new List<KnowledgeV2Record>()" in discard
    assert "LoadEditor(persisted);" in discard

    new_record = page.split("private void NewRecord()", 1)[1].split(
        "private void RollbackLastBotCorrection()", 1
    )[0]
    assert 'ConfirmDiscardEditorChanges("新增知识")' in new_record
    assert "DiscardEditorChanges();" in new_record

    refresh = page.split("public void RefreshView()", 1)[1].split("private void Build()", 1)[0]
    assert refresh.index("Task.Run") < refresh.index("_selected = _all.FirstOrDefault")
    assert "EditorRecordFingerprint(_selected)" in refresh
    assert "if (_editorDirty) DiscardEditorChanges();" in refresh
    assert "LoadEditor(refreshed);" not in refresh
    assert "if (_grid != null) _grid.IsEnabled = false;" in refresh
    assert "if (_bulkEditButton != null) _bulkEditButton.IsEnabled = false;" in refresh
    assert "_recordsRefreshFailed = true;" in refresh
    assert "_recordsRefreshFailed = false;" in refresh

    assert "BulkPromoteCandidates" not in page
    assert "UpdateBulkPromoteButtonState" not in page
    assert "_bulkPromoteButton" not in page

    bulk = page.split("private void BulkEditCurrentResults()", 1)[1].split(
        "private static void AddBulkOption", 1
    )[0]
    assert bulk.index('MessageBox.Show(dialog, "确认对"') < bulk.index("DiscardEditorChanges();")
    assert "DiscardEditorChanges();" in bulk
    assert "if (_recordSaving || _recordsRefreshFailed || _grid == null) return;" in bulk
    assert "IEnumerable<KnowledgeV2Record> scope = _view.AsEnumerable();" in bulk


def test_reception_rule_and_workflow_editors_protect_unsaved_changes():
    rules = read("src/Bot/Knowledge/KnowledgeV2ReceptionRulesPage.cs")
    workflow = read("src/Bot/Knowledge/KnowledgeV2WorkflowDraftPage.cs")
    assert "private void DiscardEdits()" in rules
    assert "当前有尚未保存的高级覆盖修改" in rules
    assert "private void DiscardChanges()" in workflow
    assert "当前有尚未发布的人工修改" in workflow
    assert "RefreshView(true);" in rules
    assert "RefreshView(true);" in workflow
    assert "private void RefreshView(bool discardConfirmed)" in rules
    assert "private void RefreshView(bool discardConfirmed)" in workflow
    workflow_refresh = workflow.split("private void RefreshView(bool discardConfirmed)", 1)[1].split(
        "private void AttachDirtyTracking()", 1
    )[0]
    assert workflow_refresh.index("Task.Run") < workflow_refresh.index("SetClean();")
    load_catalog = workflow.split("private void LoadCatalog(string json)", 1)[1].split(
        "private void LoadFlowSelector", 1
    )[0]
    assert load_catalog.index("LoadFlowSelector(null);") < load_catalog.index("SetClean();")
    assert "发布人工覆盖" in workflow


def test_reception_rule_refresh_and_restore_keep_dirty_state_until_verified_readback():
    rules = read("src/Bot/Knowledge/KnowledgeV2ReceptionRulesPage.cs")
    refresh = rules.split("public void RefreshView()", 1)[1].split("private void AttachDirtyTracking()", 1)[0]
    assert refresh.index("Task.Run") < refresh.index("SetClean();")
    assert 'if (string.IsNullOrWhiteSpace(result.RulesJson) && _dirty)' in refresh
    assert "原有未保存修改仍保留" in refresh

    restore = rules.split("private void Restore()", 1)[1].split("private static void AddSection", 1)[0]
    assert restore.index("RestoreLatestBackup") < restore.index("SetClean();")
    assert restore.index("SetClean();") < restore.index("_expectedFingerprint = string.Empty;")
    assert restore.index("_expectedFingerprint = string.Empty;") < restore.index("RefreshView();")


def test_advanced_reception_override_is_always_scoped_to_exact_shopkey():
    page = read("src/Bot/Knowledge/KnowledgeV2ReceptionRulesPage.cs")
    assert "private ShopContext RequireShop()" in page
    assert "ShopContextLocator.ResolveRuntimeByShopId(_shopKey)" in page
    assert "ShopSettingsScope.Enter(RequireShop())" in page
    assert "InShop(() => ShopReceptionConfigService.GetJson(_seller))" in page
    assert "InShop(() => ShopReceptionConfigService.SaveJson" in page
    assert "InShop(() => ShopReceptionConfigService.RestoreLatestBackup" in page


def test_ai_one_sentence_entry_is_removed_but_structured_add_remains_shop_scoped():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    operator = read("src/Bot/Knowledge/KnowledgeV2OperatorUiBridge.cs")
    assert "private ShopContext RequireShop()" in page
    assert "ShopContextLocator.ResolveRuntimeByShopId(_shopId)" in page
    assert "TryAddAiCreatedRecord(KnowledgeV2Record record)" in page
    assert "return InShop(() =>" in page
    assert 'Btn("新增知识"' in page
    assert "InjectAiCreate" not in operator
    assert "AI一句话新增" not in operator
    assert "var seller = page.Seller;" not in operator
    assert "page.TryAddAiCreatedRecord(record)" not in operator


def test_overview_distinguishes_builtin_agent_from_optional_legacy_overrides():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    assert "ManualOverridesEnabled" in ui
    assert 'StatusRow("Agent 自动接待", _agentState)' in ui
    assert 'StatusRow("高级人工覆盖", _rulesState)' in ui
    assert "由机器人自动回复管线驱动" in ui
    assert "默认无需配置" in ui


def test_knowledge_center_back_navigation_preserves_page_instances_and_isolates_shop_windows():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    window = read("src/Bot/Knowledge/KnowledgeCenterWindow.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    assert "private readonly Dictionary<string, UIElement> _pages" in ui
    assert "_pages.TryGetValue(item.Name, out page)" in ui
    assert "page = item.Factory();" in ui
    assert "ResolveRuntimeByShopId(shopId)" in window
    assert "RequestedShopId = shop.ShopId" in window
    assert "ShopContextLocator.ResolveRuntimeByShopId(_shopId)" in records
    assert "ShopSettingsScope.Enter(RequireShop())" in records


def test_knowledge_center_sandbox_and_image_editor_factories_compile_cleanly():
    sandbox = read("src/Bot/Knowledge/KnowledgeV2SandboxConversation.cs")
    visual = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    assert "string status = string.Empty;" in sandbox
    assert "private static TextBox Multi(double height)" in visual
    multi = visual[visual.index("private static TextBox Multi(double height)"):]
    assert "var box = new TextBox" in multi
    assert "KnowledgeV2ControlStyle.ApplyTextBox(box);" in multi
    assert "return box;" in multi



def test_buyer_message_scan_and_delete_actions_are_contextual():
    page = read("src/Bot/Knowledge/BuyerMessageManagementPage.cs")
    assert "_stopScan.Visibility = Visibility.Collapsed" in page
    assert "_stopScan.Visibility = Visibility.Visible" in page
    assert "_deleteButton.Visibility = Visibility.Collapsed" in page
    assert "private void UpdateSelectionActions()" in page
    assert "_list.SelectedItems.Count > 0" in page


def test_governance_mutation_actions_are_hidden_until_a_row_is_selected():
    governance = read("src/Bot/Knowledge/KnowledgeCenterV2GovernanceUi.cs")
    assert "_verify.Visibility = Visibility.Collapsed" in governance
    assert "_disable.Visibility = Visibility.Collapsed" in governance
    assert "_rollback.Visibility = Visibility.Collapsed" in governance
    assert "private void UpdateSelectedActions()" in governance
    assert "var hasIssue = _issueGrid != null && _issueGrid.SelectedItem != null;" in governance
    assert "var hasImpact = _impactGrid != null && _impactGrid.SelectedItem != null;" in governance


def test_knowledge_center_lists_have_local_search_and_bulk_selection_uses_filtered_results():
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    image = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    audit = read("src/Bot/Knowledge/KnowledgeV2ReceptionAuditPage.cs")
    rules = read("src/Bot/Knowledge/KnowledgeV2ReceptionRulesPage.cs")
    conflicts = read("src/Bot/Knowledge/KnowledgeCenterV2OperationsPages.cs")
    workflow = read("src/Bot/Knowledge/KnowledgeV2WorkflowDraftPage.cs")
    replies = read("src/Bot/Knowledge/KnowledgeV2BotReplyManagementPage.cs")
    smart_import = read("src/Bot/Knowledge/KnowledgeCenterV2AiToolsUi.cs")
    quality = read("src/Bot/Knowledge/KnowledgeCenterV2QualityUi.cs")
    revisions = read("src/Bot/Knowledge/KnowledgeCenterV2RevisionUi.cs")
    governance = read("src/Bot/Knowledge/KnowledgeCenterV2GovernanceUi.cs")
    buyer_messages = read("src/Bot/Knowledge/BuyerMessageManagementPage.cs")
    short_replies = read("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")
    reconciliation = records.split("internal sealed class ConditionalBusinessAdviceReconciliationWindow", 1)[1]
    atomic_facts = records.split("private async void OpenAtomicFacts()", 1)[1]

    for source, marker in (
        (records, "SearchRecords"),
        (records, "批量修改"),
        (image, "ApplySearch"),
        (audit, "ApplySearch"),
        (rules, "ApplyVisualRuleSearch"),
        (conflicts, "ApplyConflictSearch"),
        (conflicts, "ApplyRecordSearch"),
        (governance, "ApplyImpactFilter"),
        (workflow, "ApplyFlowSearch"),
        (workflow, "ApplyStepSearch"),
        (replies, "ApplyKnowledgeResultFilter"),
        (smart_import, "ApplyMediaSearch"),
        (smart_import, "_search.TextChanged"),
        (quality, "_search.TextChanged"),
        (revisions, "_search.TextChanged"),
        (governance, "ApplyIssueFilter"),
        (governance, "ApplyAuditFilter"),
        (governance, "ApplyImpactFilter"),
        (replies, "FilterSources"),
        (replies, "FilterPresets"),
        (buyer_messages, "TextChanged"),
        (short_replies, "TextChanged"),
        (reconciliation, "private void ApplySearch()"),
        (atomic_facts, "搜索事实值、原始证据分句"),
    ):
        assert marker in source

    assert 'Btn("搜索", 64)' in records
    assert 'Btn("批量修改", 88)' in records
    assert "Width = 176" in records
    assert "SelectionMode = DataGridSelectionMode.Single" in records
    assert "ItemsSource = _view" in records
    assert 'Content = "学习候选", Tag = "learning_candidate"' not in records
    assert "private void SearchRecords()" in records
    assert "private void BulkEditCurrentResults()" in records
    assert "_view.AsEnumerable()" in records
    assert "当前状态与分类筛选结果（关键词为空）" in records
    assert "当前关键词、状态与分类组合筛选结果" in records
    assert "nextStatus" in records
    filter_body = records[records.index("private void ApplyFilter()"):records.index("private static bool MatchesStatusFilter")]
    assert "if (_view == null || _grid == null) return;" in filter_body
    assert "TryUpdateEditorRecords" in read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    assert "SaveRecordsInTransaction(writes)" in read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")


def test_knowledge_center_modal_windows_inherit_the_same_workspace_control_resources():
    style = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    quality = read("src/Bot/Knowledge/KnowledgeCenterV2QualityUi.cs")
    revisions = read("src/Bot/Knowledge/KnowledgeCenterV2RevisionUi.cs")
    governance = read("src/Bot/Knowledge/KnowledgeCenterV2GovernanceUi.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    reception = read("src/Bot/Knowledge/KnowledgeV2ReceptionRulesPage.cs")
    assert "ApplyWorkspaceWindow(Window window)" in style
    assert "ApplyWorkspaceResources(window.Resources)" in style
    assert "ApplyWorkspaceWindow(this);" in quality
    assert "ApplyWorkspaceWindow(this);" in revisions
    assert "ApplyWorkspaceWindow(this);" in governance
    assert records.count("KnowledgeV2ControlStyle.ApplyWorkspaceWindow(") >= 4
    assert "KnowledgeV2ControlStyle.ApplyWorkspaceWindow(window);" in reception
    assert style.count("KnowledgeV2ControlStyle.ApplyWorkspaceWindow(window);") >= 2


def test_knowledge_records_use_list_first_and_edit_only_in_a_popup():
    page = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    build = page.split("private void Build()", 1)[1].split("private void EditRowClicked", 1)[0]
    assert 'Header = "操作"' in build
    assert 'Button.ContentProperty, "编辑"' in build
    assert "Grid.SetRow(_grid, 3);" in build
    assert "editorBorder" not in build
    assert "main.Children.Add" not in build
    assert "window.Content = BuildEditor();" in page
    assert "window.ShowDialog();" in page



def test_snapshot_load_uses_strict_typed_sqlite_and_single_pass_row_conversion():
    helper = read("src/BotLib/Db/Sqlite/SQLiteHelper.cs")
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    assert "public List<T> ReadTableStrict<T>() where T : new()" in helper
    strict = helper.split("public List<T> ReadTableStrict<T>()", 1)[1].split("public List<T> ReadTable<T>()", 1)[0]
    assert "return conn.QueryStrict<T>(sql, new object[0]);" in strict
    assert "catch" not in strict
    load = repo.split("internal static List<KnowledgeV2Record> LoadSnapshotCorpus", 1)[1].split(
        "internal static KnowledgeV2Record LoadCommittedRecordForSnapshot", 1
    )[0]
    assert "ReadTableStrict<KnowledgeV2RecordRow>()" in load
    assert "ConvertSnapshotRows(rows)" in load
    assert "internal static List<KnowledgeV2Record> ConvertSnapshotRows(" in repo
    parse = repo.split("private static List<string> ParseList", 1)[1].split(
        "private static ShopContext ResolveShopRequired", 1
    )[0]
    assert "json.Length == 2 && json[0] == '[' && json[1] == ']'" in parse


def test_cold_snapshot_publication_is_fenced_against_concurrent_commits():
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    fence = repo.split("private static bool TryPublishSnapshotAtVersion(RepositoryState state", 1)[1].split(
        "internal static bool TryPublishSnapshotAtVersion(string seller", 1
    )[0]
    assert "lock (state.Sync)" in fence
    assert "Interlocked.Read(ref state.CorpusVersion) != expectedVersion" in fence
    assert fence.index("expectedVersion") < fence.index("publish();")

    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    cold = index.split("private static Snapshot GetSnapshot", 1)[1].split(
        "private const long SnapshotCacheBudgetBytes", 1
    )[0]
    assert "attempt < 4" in cold
    assert "TryPublishSnapshotAtVersion" in cold
    assert cold.index("TryPublishSnapshotAtVersion") < cold.index("return snapshot;")
    assert "已拒绝发布旧快照" in cold

    incremental = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Incremental.cs")
    assert "TryPublishSnapshotAtVersion" in incremental
    assert "Invalidate(seller);" in incremental


def test_cold_index_build_reuses_normalized_aliases_and_avoids_redundant_scope_allocations():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    build = index.split("private static Snapshot BuildSnapshot", 1)[1].split(
        "private static void IndexAtomicFacts", 1
    )[0]
    assert "IndexableAtomicFacts(record, productCount)" in build
    assert "CountNormalizedProductIdsUpToTwo(record.ProductIds)" in build
    assert "if (productCount == 0)" in build
    assert "var exactKeys = new HashSet<string>" in build
    assert "var ngramSeen = new HashSet<string>" in build
    assert "var ngramOrdered = new List<string>" in build
    assert "CollectRecordIndexKeys(record, exactKeys, ngramKeys, entityKeys, ngramSeen, ngramOrdered)" in build
    assert "AddRecordTextIndexKeys" in index
    assert "AddRecallNgramsFromCompact" in index
    assert "internal static List<string> RecallNgramsFromCompact" in semantics
    assert "internal static void AddRecallNgramsFromCompact" in semantics

    collect = index.split("private static void CollectRecordIndexKeys(KnowledgeV2Record row,", 1)[1].split(
        "private static int CountNormalizedProductIdsUpToTwo", 1
    )[0]
    assert "exactKeys.Clear();" in collect
    assert "ngramKeys.Clear();" in collect
    assert "entityKeys.Clear();" in collect
    assert "entityKeys.Contains(aliasKey)" in collect
    assert "entity-only alias" in collect
    recall = index.split("private static HashSet<int> Recall(string seller, Snapshot snapshot, KnowledgeV2Query query)", 1)[1].split(
        "private static bool HasPrunedMeaningfulConflict", 1
    )[0]
    assert "var hasResolvedContext = HasResolvedContextScope(query);" in recall
    assert recall.count("if (!query.ContextDependent || hasResolvedContext)") == 2
    assert 'if (!query.ContextDependent || !string.Equals(query.Predicate, "general", StringComparison.OrdinalIgnoreCase))' in recall
    assert 'if (!query.ContextDependent || !string.Equals(query.Intent, "general", StringComparison.OrdinalIgnoreCase))' in recall
    assert "if (!query.ContextDependent || hasResolvedContext)" in recall
    product_count = index.split("private static int CountNormalizedProductIdsUpToTwo", 1)[1].split(
        "private static Snapshot TouchSnapshot", 1
    )[0]
    assert "StringComparison.OrdinalIgnoreCase" in product_count
    assert "KnowledgeEngineV2Semantics.Compact(normalized)" in product_count
    assert "return 2;" in product_count

    estimate = index.split("private static void AccumulateListCacheMetrics", 1)[1].split(
        "private static void CollectRecordIndexKeys", 1
    )[0]
    assert "AccumulateListCacheMetrics(row.EvidenceOrderRefs" in estimate
    assert "EstimateIndexKeyBytes(row.Intent, row.Predicate)" in estimate
    assert ".SelectMany(" not in estimate
    assert ".Sum(" not in estimate
    assert "new[] { row.Id" not in estimate


def test_windows_sqlite_regression_measures_real_conversion_and_concurrent_shop_cold_start():
    script = read("tests/windows/test-knowledge-v2-sqlite-recovery.ps1")
    assert "'startup'" in script
    assert "$readStrict.Invoke($readback, @())" in script
    assert "function Convert-SnapshotRows([object]$rows)" in script
    assert "return ,$convertSnapshotRows.Invoke($null, $invokeArgs)" in script
    assert "$records = Convert-SnapshotRows $readRows" in script
    assert "$shopCount = 4" in script
    assert "$scope.Count -eq $CorpusSize" in script
    assert "$expectedRecall = [Math]::Min(96, $CorpusSize)" in script
    assert "$scope.Contains($candidate)" in script
    assert "[System.Diagnostics.Process]::Start($startInfo)" in script
    assert "Stdout = $child.StandardOutput.ReadToEndAsync()" in script
    assert "Stderr = $child.StandardError.ReadToEndAsync()" in script
    assert "$exitCode = $child.ExitCode" in script
    assert "peak_aggregate_working_set_bytes" in script
    assert "peak_cpu_utilization_percent" in script
    assert "CountNormalizedProductIdsUpToTwo" in script
    assert "AddRecallNgramsFromCompact" in script
    assert "Bulk ngram helper preserves the original selected posting-key set" in script
    assert "Equivalent normalized product IDs remain a single-product scope" in script
    assert "Distinct normalized product IDs remain a multi-product scope" in script
    assert "TryPublishSnapshotAtVersion" in read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")

def test_snapshot_skips_atomic_fact_scoping_when_record_has_no_comparable_facts():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    method = index.split("private static Dictionary<string, HashSet<string>> IndexableAtomicFacts(KnowledgeV2Record record, int productCount)", 1)[1].split("private static bool UnboundTopicCompatible", 1)[0]
    assert "var raw = PreSendAnswerValidator.ComparableRecordFactAtoms(record, false);" in method
    assert "if (raw.Count == 0) return raw;" in method
    assert method.index("if (raw.Count == 0) return raw;") < method.index("ScopeUnboundAtoms(")
    assert method.index("if (raw.Count == 0) return raw;") < method.index("AtomicTopics(")



def test_reviewed_bot_reply_management_resolves_exact_shop_id_before_writing():
    page = read("src/Bot/Knowledge/KnowledgeV2BotReplyManagementPage.cs")
    assert "ShopContextLocator.ResolveRuntimeByShopId(_shopKey)" in page
    assert "using (ShopSettingsScope.Enter(shop))" in page
    assert "TrySaveReviewedDirectAnswer(" in page
