from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def canonical_block():
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    start = coordinator.index("internal static class CanonicalPreMergeDecisionService")
    end = coordinator.index("internal sealed class BuyerMessageBurstCoordinator", start)
    return coordinator[start:end]


def test_local_short_reply_is_shop_scoped_exact_match_and_never_calls_ai():
    service = read("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")

    assert 'ConfigFileName = "local-short-replies.json"' in service
    assert "Paths.GetConfigPath(shop, ConfigFileName)" in service
    assert "ShopSettingsScope.Current" in service
    assert "ShopContextLocator.ResolveCurrentOrBySellerNick(seller)" in service
    assert "NormalizePhrase(phrase), normalized, StringComparison.Ordinal" in service
    assert "TrailingSafePunctuation" in service
    assert "？" not in service[service.index("TrailingSafePunctuation"):service.index("private sealed class CacheState")]
    assert "Contains(normalized)" not in service

    local_start = service.index("internal static class LocalShortReplyService")
    ui_start = service.index("namespace Bot.Knowledge")
    local_block = service[local_start:ui_start]
    assert "AiEndpointStore" not in local_block
    assert "StreamMessagesAsync" not in local_block
    assert "SemanticEmbeddingService" not in local_block


def test_defaults_cover_common_acknowledgement_thanks_wait_solved_and_closing_phrases():
    service = read("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")

    for phrase in [
        "好的", "好", "OK", "嗯", "收到", "知道了", "明白了",
        "谢谢", "辛苦了", "已经好了", "解决了", "稍等一下",
        "我试试", "不用了", "不好意思", "再见", "晚安",
        "在么", "在吗", "请问在么", "客服在么", "亲在么", "亲亲在么", "哈喽在么",
    ]:
        assert phrase in service

    assert '"好的。"' in service
    assert '"不客气。"' in service
    assert '"好的，您先操作，有问题再告诉我。"' in service
    assert '"好的，有需要再联系我们。"' in service


def test_knowledge_center_gets_phrase_direct_answer_manager_under_knowledge_management():
    service = read("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")
    nav = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")

    assert "LocalShortReplyManagerControl" in service
    assert 'new KnowledgeV2HubTab("短语直答", "短语直答", () => new LocalShortReplyManagerControl(_seller, _shopKey))' in nav
    assert 'new KnowledgeV2HubTab("内置固定话术", "内置固定话术", () => new KnowledgeV2BotReplyManagementPage(_owner, _seller, _shopKey, true))' in nav
    assert "legacy tab injection into" in service
    assert '"新增"' in service
    assert '"编辑所选"' in service
    assert '"启用/停用所选"' in service
    assert '"删除所选"' in service
    assert '"恢复默认模板"' in service
    assert '"导入 JSON…"' in service
    assert '"导出 JSON…"' in service
    assert 'ConfigureOperationMenu(_operationButton)' in service
    assert "LocalShortReplyEditWindow" in service
    assert "SaveForCurrentUi" in service


def test_canonical_short_reply_precedes_normal_merge_and_preserves_handoff_priority():
    canonical = canonical_block()

    local = canonical.index("LocalShortReplyService.TryResolve(")
    outcome = "return localOutcome;"
    local_end = canonical.index(outcome, local) + len(outcome)
    handoff_check = canonical.rfind("BotFeatureStore.EvaluateAutoReplyRule(question)", 0, local)
    first = canonical.index("FirstInquiryFixedReplyService.TryResolve(")
    local_block = canonical[local:local_end]
    assert handoff_check >= 0
    assert handoff_check < local < local_end < first
    assert '"短语直答"' in local_block
    assert outcome in local_block
    assert "aiCalled=false" in local_block


def test_new_buyer_message_enters_one_premerge_queue_before_merge():
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")

    enqueue_start = coordinator.index("public void Enqueue(BuyerMessageBurstItem item)")
    observe = coordinator.index("_sessionAgent.ObserveBuyerMessage(", enqueue_start)
    queue = coordinator.index("state.PendingRules.Enqueue(item)", observe)
    worker = coordinator.index("private async Task RunAsync", queue)
    decision = coordinator.index("CanonicalPreMergeDecisionService.HandleAsync(", worker)
    merge = coordinator.index("EnqueueForMerge(item)", decision)
    assert enqueue_start < observe < queue < worker < decision < merge
    assert "Task.Run(async () =>" not in coordinator[enqueue_start:worker]
    assert "item.SessionGeneration = observation.Generation;" in coordinator[observe:queue]

    premerge = coordinator.split("private async Task ProcessPreMergeAsync", 1)[1].split(
        "private bool HasPendingBuyerMessages", 1
    )[0]
    pending = coordinator.split("private bool HasPendingBuyerMessages", 1)[1].split(
        "private void EnqueueForMerge", 1
    )[0]
    assert "pendingRulesCount = state.PendingRules.Count;" in premerge
    assert "mergeItemsCount = state.Items.Count;" in premerge
    assert "state.InFlightDispatches.Count == 0" not in premerge
    assert "allowLocalShortReply = pendingRulesCount == 0 && mergeItemsCount == 0;" in premerge
    assert '", inFlightDispatches="' in premerge
    assert "state.PendingRules.Count > 0" in pending
    assert "state.Items.Count > 0" in pending
    assert "state.InFlightDispatches.Count > 0" in pending


def test_phrase_manager_uses_v2_knowledge_center_navigation_without_legacy_tab_injection():
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    service = read("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")
    nav = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")

    assert "Bot.Knowledge.LocalShortReplyUi.Initialize();" in coordinator
    assert "Compatibility shim for older runtime callers" in service
    assert "legacy tab injection into" in service
    assert 'new KnowledgeV2HubTab("短语直答", "短语直答", () => new LocalShortReplyManagerControl(_seller, _shopKey))' in nav

def test_legacy_deterministic_fallback_uses_same_manual_short_first_inquiry_priority():
    service = read("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")
    method = service[
        service.index("private static async Task<bool> HandleScopedBeforeMergeAsync"):
        service.index("private static async Task<bool> SendFixedAsync")
    ]
    manual = method.index("BotFeatureStore.EvaluateAutoReplyRule(question)")
    local = method.index("LocalShortReplyService.TryResolve(")
    first = method.index("FirstInquiryFixedReplyService.TryResolve(")
    assert manual < local < first
    assert "FirstInquiryFixedReplyService.ReleaseReservation(" in method[manual:local]
    assert "return false;" in method[local:first]


def test_short_reply_management_consolidates_operations_and_guards_stale_search():
    service = read("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")
    manager = service.split("internal sealed class LocalShortReplyManagerControl", 1)[1].split(
        "internal sealed class LocalShortReplyEditWindow", 1
    )[0]

    assert 'AddButton(tools, "搜索"' in manager
    assert 'AddButton(tools, "新增"' in manager
    assert 'KnowledgeV2ControlStyle.Button("操作"' in manager
    assert "ConfigureOperationMenu(_operationButton);" in manager
    assert "_search.KeyDown" in manager
    assert "System.Windows.Input.Key.Enter" in manager
    assert "private string _appliedQuery = string.Empty;" in service
    assert "var query = _appliedQuery;" in manager
    assert 'new MenuItem { Header = "编辑所选" }' in manager
    assert 'new MenuItem { Header = "启用/停用所选" }' in manager
    assert 'new MenuItem { Header = "删除所选" }' in manager
    assert 'new MenuItem { Header = "恢复默认模板" }' in manager
    assert 'new MenuItem { Header = "导入 JSON…"' in manager
    assert 'new MenuItem { Header = "导出 JSON…"' in manager

    update = manager.split("private void UpdateSelectionActions()", 1)[1].split(
        "private void Search()", 1
    )[0]
    assert "var canMutate = selected != null && !IsSearchPending() && _baseline != null;" in update
    assert "_editItem.IsEnabled = canMutate;" in update
    assert "_toggleItem.IsEnabled = canMutate;" in update
    assert "_deleteItem.IsEnabled = canMutate;" in update
    assert "private bool IsSearchPending()" in manager
    assert "private void Search()" in manager
    assert '_appliedQuery = (_search.Text ?? string.Empty).Trim();' in manager

    for method in ("EditSelected", "ToggleSelected", "DeleteSelected"):
        body = manager.split(f"private void {method}()", 1)[1].split("\n        private ", 1)[0]
        assert "if (IsSearchPending())" in body
        assert '点击“搜索”或按 Enter' in body

    assert "_selectionActions" not in manager
    assert "_editButton" not in manager
    assert "_toggleButton" not in manager
    assert "_deleteButton" not in manager
    assert "_grid.SelectionChanged" in manager
    assert "KnowledgeV2ControlStyle.ApplyTextBox(_search)" in manager
    assert "KnowledgeV2ControlStyle.ApplyWorkspaceResources(root.Resources)" in manager


def test_knowledge_center_workspaces_share_common_control_and_list_styles():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    shell = ui.split("internal sealed class KnowledgeCenterV2Shell", 1)[1].split(
        "private UIElement BuildHeader()", 1
    )[0]
    styles = ui.split("internal static class KnowledgeV2ControlStyle", 1)[1]

    assert "KnowledgeV2ControlStyle.ApplyWorkspaceResources(root.Resources);" in shell
    for marker in (
        "resources[typeof(Button)]",
        "resources[typeof(TextBlock)]",
        "resources[typeof(TextBox)]",
        "resources[typeof(ComboBox)]",
        "resources[typeof(CheckBox)]",
        "resources[typeof(DataGrid)]",
        "resources[typeof(System.Windows.Controls.Primitives.DataGridColumnHeader)]",
        "resources[typeof(DataGridCell)]",
        "DataGridGridLinesVisibility.Horizontal",
        "DataGrid.RowHeightProperty",
        "DataGrid.ColumnHeaderHeightProperty",
        "new Thickness(0, 0, 0, 1)",
    ):
        assert marker in styles
