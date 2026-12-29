from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_bot_panel_renders_qianniu_style_message_timeline_instead_of_qa_cards():
    source = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.xaml.cs")
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")

    assert "StartMessageMirror();" in source
    assert "RefreshMessageMirror(true);" in source
    assert "stkDialog.Children.Add(ctlConversation)" not in source

    assert 'var sender = isBot ? "Bot" : (isSeller ? seller : buyer);' in mirror
    assert 'turn.Timestamp.ToString("yyyy-MM-dd HH:mm:ss")' in mirror
    assert "HorizontalAlignment.Right" in mirror
    assert "HorizontalAlignment.Left" in mirror
    assert "BuildMessageMirrorDateSeparator" in mirror
    assert "BuildMessageMirrorBotContextMenu" in mirror
    assert "BuildCopyOnlyContextMenu" in mirror


def test_mirror_uses_real_buyer_and_seller_chat_events_and_remote_history():
    qn = read("src/Bot/ChromeNs/QN.cs")
    context = read("src/Bot/ChromeNs/ConversationContextStore.cs")

    seller_marker = """if (IsSellerMessage(message))
            {"""
    buyer_marker = """if (!_handledBuyerMessageDeduplicator.TryAccept(businessMessageKey))
                {"""

    assert seller_marker in qn
    assert buyer_marker in qn
    assert "ConversationContextStore.RefreshAndRecordForIngress(" in qn
    assert "ConversationContextStore.RefreshAndRecord(message, messageText);" in qn

    assert "GetMirrorTurns(" in context
    assert "Math.Min(100, maxTurns)" in context
    assert "RequestMirrorRemoteRefresh(" in context
    assert "requestedCount = 40" in context
    assert "Math.Min(100, requestedCount)" in context
    assert "state, shop, seller, buyer, ccode, 100, expectedClient, expectedSessionId);" in context
    assert ".ThenBy(t => t.MessageKey" not in context


def test_a_suffix_is_transport_only_and_bot_is_rendered_on_right_with_native_actions():
    conversation = read("src/Bot/AssistWindow/Widget/Robot/CtlConversation.xaml.cs")
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")

    assert 'const string marker = "[A]"' in mirror
    assert "TryExtractBotEchoAnswer" in mirror
    assert "var usedNativeBotConversations = new HashSet<CtlConversation>();" in mirror
    assert "if (nativeBotConversation == null)" in mirror
    assert "usedNativeBotConversations.Add(nativeBotConversation);" in mirror
    assert "BuildMessageMirrorBubble(" in mirror
    assert "turn, seller, buyerDisplay, botAnswer, nativeBotConversation" in mirror
    assert "messageElement = nativeBotConversation;" not in mirror
    assert "BuildMessageMirrorBotContextMenu(botAction, turn, seller, buyerIdentity, buyer," in mirror

    # Bot bubbles retain their original actions even though the old Q/A card
    # is no longer the rendered element.
    assert "CreateAnswerContextMenu" in conversation
    assert "MirrorRequestResend" in mirror
    assert "MirrorRequestEdit" in mirror
    assert "KnowledgeCenterV2UiBridge.ShowBotReplySearch" in mirror
    assert "MirrorAnswerSource" in mirror
    for label in ("查看", "复制", "重发", "修改", "来源"):
        assert f'Header = "{label}"' in mirror

    # Human seller and buyer messages follow the same bubble layout.
    assert "messageElement = BuildMessageMirrorBubble(\n                        turn, seller, buyerDisplay, null, null, null, null, buyerIdentity);" in mirror


def test_mirror_renderer_is_wired_into_windows_build():
    targets = read("src/Directory.Build.targets")
    xaml = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.xaml")

    assert "CtlRobot.MessageMirror.cs" in targets
    assert 'Background="#F4F6F8"' in xaml
    assert 'Text="暂无聊天消息"' in xaml
    assert 'x:Name="txtMirrorStatus"' in xaml

def test_message_mirror_identity_and_reads_include_shop_key():
    robot = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.xaml.cs")
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    assert "BuildConversationKey(shopId, seller, buyer)" in robot
    assert "_messageMirrorShopId" in mirror
    assert "ShopIdentityResolver.Resolve(qn.Seller).ShopId" in mirror
    assert "LoadMessageMirrorTurns(QN qn, string seller, string buyer)" in mirror
    assert "ShopContextLocator.ResolveRuntimeBySeller(qn)" in mirror
    assert "using (ShopSettingsScope.Enter(shop))" in mirror

def test_message_mirror_resolves_live_ccode_and_canonical_buyer_identity():
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    request = mirror.split(
        "private async void RequestMessageMirrorHistory(", 1
    )[1].split("private void RefreshMessageMirror(", 1)[0]

    # qnbotStatus creates a lightweight Conversation snapshot without CCode.
    # The mirror must query the live current conversation before fetching history.
    assert "await qn.CDP.GetCurrentConversationIDForHistory()" in request
    assert "var current = qn.Buyer;" in request
    assert "current.Ccode" in request
    assert "BuyerIdentityAliasService.AreEquivalent(seller, current.Nick, buyer)" in request
    assert "await ConversationContextStore.RequestMirrorRemoteRefresh(" in request
    assert "seller, internalBuyer, ccode, sourceClient, sourceSessionId" in request
    assert "_messageMirrorHistoryRequests.TryAdd(requestKey, 0)" in request

    # Raw chat events are keyed by the internal buyer nick; the panel may show
    # the display alias, so all timeline reads must use the canonical identity.
    assert "ResolveInternalNick(seller, buyerDisplay)" in mirror
    assert "GetMirrorTurns(seller, internalBuyer, 100)" in mirror

def test_message_mirror_keeps_display_alias_separate_from_canonical_action_identity():
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    assert "RenderMessageMirror(seller, buyerLabel, buyer, turns, keepBottom);" in mirror
    assert "string buyerDisplay,\n            string buyerIdentity," in mirror
    assert "FindMessageMirrorActionConversation(\n                        seller,\n                        buyerIdentity," in mirror
    assert "BotConversationHistoryStore.RecordBotEcho(\n                        seller, buyerIdentity," in mirror
    assert "BuildMessageMirrorBubble(\n                        turn, seller, buyerDisplay, botAnswer" in mirror
    assert "BuildMessageMirrorBotContextMenu(botAction, turn, seller, buyerIdentity, buyer," in mirror
    assert "LoadRecent(shopId, seller, buyerIdentity, 200)" in mirror
    assert "ResolveShopKeyForConversation(seller, buyerIdentity), seller, botEchoRecordId" in mirror
    assert "ResolveShopKeyForConversation(seller, buyer), seller, botEchoRecordId" not in mirror
    assert '"\\n买家：" + buyerDisplay' in mirror



def test_message_mirror_history_reads_survive_cdp_contention_and_are_coalesced():
    cdp = read("src/Bot/ChromeNs/CDPClient.cs")
    context = read("src/Bot/ChromeNs/ConversationContextStore.cs")
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")

    assert "HistoryGateWaitTimeoutMs = 10000" in cdp  # retained for explicit user-initiated full-history scans
    assert "InvokeForHistory<T>" in cdp
    assert "await _executeGate.WaitAsync(effectiveGateWaitTimeoutMs).ConfigureAwait(false)" in cdp
    assert "GetCurrentConversationIDForHistory" in cdp
    assert "RemoteHistoryInFlight" in context
    assert "RemoteHistoryLoaded" in context
    assert "TimeSpan.FromSeconds(5)" in context
    assert "TimeSpan.FromSeconds(30)" in context
    assert 'InvokeOpportunisticRawAsync("im.singlemsg.GetRemoteHisMsg"' in context
    assert "OpportunisticProbeGateBusy" in context
    assert "state.LastRemoteRefresh = DateTime.MinValue;" in context
    assert "千牛镜像历史同步完成" in context
    assert "qn.Buyer.Ccode" in mirror


def test_message_mirror_preserves_last_good_timeline_on_transient_read_failure():
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    loader = mirror.split(
        "private List<ConversationContextTurn> LoadMessageMirrorTurns(", 1
    )[1].split("private async void RequestMessageMirrorHistory(", 1)[0]
    refresh = mirror.split(
        "private void RefreshMessageMirror(bool force)", 1
    )[1].split("private static bool SameDisplayedTurn(", 1)[0]
    identity = refresh.split("if (identityChanged)", 1)[1].split(
        "var turns = LoadMessageMirrorTurns", 1
    )[0]
    outer_catch = refresh.split("catch (Exception ex)", 1)[1]

    # A transient read/scope exception must propagate to the outer refresh catch;
    # it must not be converted into an empty timeline that erases visible messages.
    assert "catch (Exception ex)" not in loader
    assert "return new List<ConversationContextTurn>()" not in loader
    assert "Log.ErrorWithMaxCount(\"刷新千牛镜像聊天区失败：" in outer_catch
    assert "RenderEmptyMessageMirror()" not in outer_catch

    # When the shop/buyer identity really changes, old messages are cleared before
    # attempting the new read, so preserving a last-good view cannot leak identities.
    assert "stkDialog.Children.Clear();" in identity
    assert "grdTipNoConv.Visibility = Visibility.Visible;" in identity
    assert "stkDialog.Children.Add(grdTipNoConv);" in identity


def test_message_mirror_recovers_using_exact_active_shop_and_cdp_session():
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    registry = read("src/Bot/ChromeNs/MultiShopRuntimeSessionCoordinator.cs")

    assert "internal static string GetActiveSessionId()" in registry
    assert "var activeSessionId = ActiveShopSessionRegistry.GetActiveSessionId();" in mirror
    assert "ShopContextLocator.FindConnectedQnByShopId(\n                        activeShopId, activeSessionId)" in mirror
    assert "ActiveShopSessionRegistry.IsCurrentSessionForReadOnlyUi(current)" in mirror

def test_read_only_bot_panel_identity_checks_do_not_require_qianniu_foreground():
    registry = read("src/Bot/Automation/ChatDeskNs/DeskSellerBindingRegistry.cs")
    native_binding = registry.split(
        "internal static bool IsSellerForDeskByShopId(Desk desk, string seller, string shopId)", 1
    )[1].split("internal static bool IsBoundToDeskForReadOnlyUi", 1)[0]
    read_only_binding = registry.split(
        "internal static bool IsBoundToDeskForReadOnlyUi", 1
    )[1].split("internal static Desk BindResolvedSeller", 1)[0]

    # Keep strict foreground proof for side-effecting/native automation, but use
    # stable HWND + ShopKey + seller ownership for read-only assistant rendering.
    assert "desk.IsForeground" in native_binding
    assert "desk.IsForeground" not in read_only_binding
    assert "ShopIdToHwnd.TryGetValue(shopId" in read_only_binding
    assert "ActiveShopIdByHwnd.TryGetValue(hwnd" in read_only_binding
    assert "ActiveSellerByHwnd.TryGetValue(hwnd" in read_only_binding

    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    resolver = mirror.split(
        "private QN ResolveMessageMirrorQn()", 1
    )[1].split("private List<ConversationContextTurn> LoadMessageMirrorTurns", 1)[0]
    assert "IsBoundToDeskForReadOnlyUi(" in resolver
    assert "_desk, seller, shop.ShopId)" in resolver
    assert "IsSellerForDesk(_desk, seller)" not in resolver

    session_ui = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MultiShopSession.cs")
    assert "IsCurrentSessionForReadOnlyUi(qn)" in session_ui
    assert "IsBoundToDeskForReadOnlyUi(" in session_ui
    assert "_desk, seller, shopKey)" in session_ui

    robot_ui = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.xaml.cs")
    reshow = robot_ui.split("public void ReShowAfterQNChange()", 1)[1].split(
        "private void RefreshConversations()", 1
    )[0]
    assert "IsCurrentSessionForReadOnlyUi(current)" in reshow
    assert "IsBoundToDeskForReadOnlyUi(_desk, seller, shopId)" in reshow
    assert "IsActive(current)" not in reshow

    coordinator = read("src/Bot/ChromeNs/MultiShopRuntimeSessionCoordinator.cs")
    sync_ui = coordinator.split("private static void SyncAttachedUi(QN qn)", 1)[1].split(
        "\n        private static ", 1
    )[0]
    assert "ActiveShopSessionRegistry.IsCurrentSessionForReadOnlyUi(qn)" in sync_ui
    assert "IsBoundToDeskForReadOnlyUi(desk, seller, shopId)" in sync_ui
    assert "ActiveShopSessionRegistry.IsActive(qn)" not in sync_ui

def test_message_mirror_preserves_last_good_timeline_only_for_same_identity_probe_failure():
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    refresh = mirror.split("private void RefreshMessageMirror(bool force)", 1)[1].split(
        "private static bool SameDisplayedTurn", 1
    )[0]
    assert "if (qn == null)" in refresh
    assert "ShopIdentityResolver.Resolve(candidate.Seller).ShopId" in refresh
    assert "string.Equals(candidateSeller, _messageMirrorSeller, StringComparison.Ordinal)" in refresh
    assert "BuyerIdentityAliasService.AreEquivalent(" in refresh
    assert "if (!preserveCurrentTimeline) RenderEmptyMessageMirror();" in refresh
    assert refresh.index("preserveCurrentTimeline") < refresh.index("RenderEmptyMessageMirror")


def test_same_identity_empty_snapshot_does_not_erase_last_good_message_timeline():
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    refresh = mirror.split("private void RefreshMessageMirror(bool force)", 1)[1].split(
        "private static bool SameDisplayedTurn", 1
    )[0]
    empty_snapshot = refresh.split("var turns = LoadMessageMirrorTurns", 1)[1].split(
        "var signature = BuildMessageMirrorSignature", 1
    )[0]
    assert "if (turns.Count == 0)" in empty_snapshot
    assert "RequestMessageMirrorHistory(qn, seller, buyer, false);" in empty_snapshot
    assert "if (!identityChanged && _messageMirrorRenderedTurns != null" in empty_snapshot
    assert "_messageMirrorRenderedTurns.Count > 0" in empty_snapshot
    assert "return;" in empty_snapshot
    # A real buyer/shop switch still clears before attempting to render the new identity.
    assert "if (identityChanged)" in refresh
    assert refresh.index("stkDialog.Children.Clear();") < refresh.index("var turns = LoadMessageMirrorTurns")


def test_message_mirror_emits_privacy_safe_stage_diagnostics_for_history_and_rendering():
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    helper = mirror.split("private static void LogMessageMirrorStage(", 1)[1].split(
        "private void StartMessageMirror()", 1
    )[0]
    request = mirror.split("private async void RequestMessageMirrorHistory(", 1)[1].split(
        "private void RefreshMessageMirror(", 1
    )[0]
    refresh = mirror.split("private void RefreshMessageMirror(bool force)", 1)[1].split(
        "private static bool SameDisplayedTurn(", 1
    )[0]

    assert "DiagnosticRef(\"shop\", shopId)" in helper
    assert "DiagnosticRef(\"seller\", seller)" in helper
    assert "DiagnosticRef(\"buyer\", buyer)" in helper
    assert "history-request-start" in request
    assert "waiting-cdp" in request
    assert "waiting-conversation-identity" in request
    assert "waiting-ccode" in request
    assert "history-request-dispatched" in request
    assert "history-request-failed" in request
    assert "identity-bound" in refresh
    assert "timeline-empty" in refresh
    assert "timeline-loaded" in refresh
    assert "turnCount=" in refresh
    assert "LogMessageMirrorStage(shopId, seller, buyer" in refresh


def test_message_mirror_status_is_visible_and_distinguishes_recovery_states():
    xaml = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.xaml")
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")

    assert 'x:Name="txtMirrorStatus"' in xaml
    assert "SetMessageMirrorStatus(string status)" in mirror
    for state in (
        "无法确认当前店铺或会话身份",
        "本地暂无消息，正在尝试从千牛补抓历史",
        "等待千牛 CDP 通道就绪",
        "无法读取当前买家会话身份",
        "尚未提供历史记录标识 CCode",
        "千牛历史接口返回 0 条消息",
        "千牛历史已读取 ",
        "千牛历史同步未完成：",
        "已同步 ",
        "千牛历史读取失败",
        "读取消息失败",
        "当前千牛会话已切换",
        "权威店铺或买家身份不匹配",
        "当前权威会话暂不可用",
    ):
        assert state in mirror


def test_history_status_survives_throttled_polls_and_ignores_obsolete_view_updates():
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    status = mirror.split("private void SetMessageMirrorStatus(string status)", 1)[1].split(
        "private void SetMessageMirrorHistoryStatus(", 1
    )[0]
    history_status = mirror.split("private void SetMessageMirrorHistoryStatus(", 1)[1].split(
        "private static void LogMessageMirrorStage(", 1
    )[0]
    request = mirror.split("private async void RequestMessageMirrorHistory(", 1)[1].split(
        "private void RefreshMessageMirror(", 1
    )[0]
    refresh = mirror.split("private void RefreshMessageMirror(bool force)", 1)[1].split(
        "private static bool SameDisplayedTurn(", 1
    )[0]
    empty = mirror.split("private void RenderEmptyMessageMirror()", 1)[1].split(
        "private void RenderMessageMirror(", 1
    )[0]

    assert status.index("string.Equals(_messageMirrorStatus, status") < status.index("DateTime.Now")
    assert history_status.index("viewGeneration != _messageMirrorViewGeneration") < history_status.index("_messageMirrorHistoryStatus = status")
    assert "if (_messageMirrorShowHistoryStatus && IsVisible)" in history_status
    assert "SetMessageMirrorStatus(" not in request
    assert request.index("_messageMirrorHistoryRequests.TryAdd") < request.index("SetMessageMirrorHistoryStatus(viewGeneration,")
    assert "var viewGeneration = _messageMirrorViewGeneration;" in request
    assert "_messageMirrorShowHistoryStatus = turns.Count == 0;" in refresh
    assert "? \"本地暂无消息，正在尝试从千牛补抓历史\"" in refresh
    assert ": _messageMirrorHistoryStatus);" in refresh
    assert "_messageMirrorViewGeneration++;" in refresh.split("if (identityChanged)", 1)[1]
    assert "_messageMirrorViewGeneration++;" in empty
    assert "_messageMirrorHistoryStatus = string.Empty;" in empty


def test_mirror_render_failure_invalidates_append_prefix_and_commits_signature_only_on_success():
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    refresh = mirror.split("private void RefreshMessageMirror(bool force)", 1)[1].split(
        "private static bool SameDisplayedTurn(", 1
    )[0]
    render = refresh.split("var keepBottom = force || identityChanged", 1)[1]
    assert render.index("RenderMessageMirror(seller, buyerLabel, buyer, turns, keepBottom);") < render.index("_messageMirrorSignature = signature;")
    failure = render.split("catch", 1)[1].split("_messageMirrorSignature = signature;", 1)[0]
    assert "_messageMirrorSignature = string.Empty;" in failure
    assert "_messageMirrorRenderedTurns = null;" in failure
    assert "throw;" in failure
    assert render.index("_messageMirrorSignature = signature;") < render.index('SetMessageMirrorStatus("已同步 "')


def test_message_mirror_history_request_is_pinned_to_the_same_authoritative_cdp_session():
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    request = mirror.split(
        "private async void RequestMessageMirrorHistory(", 1
    )[1].split("private void RefreshMessageMirror(", 1)[0]
    assert "var sourceClient = qn.CDP;" in request
    assert "var sourceSessionId = sourceClient == null ? string.Empty : sourceClient.SessionId;" in request
    assert "ActiveShopSessionRegistry.IsCurrentSessionForReadOnlyUi(qn)" in request
    assert "ReferenceEquals(qn.CDP, sourceClient)" in request
    assert "sourceClient.IsInvalidated || sourceClient.IsShopIdentityRetired" in request
    assert "history-source-session-changed" in request
    assert "history-dispatch-authority-mismatch" in request
    dispatch = request.index("ConversationContextStore.RequestMirrorRemoteRefresh")
    assert request.index("ReferenceEquals(activeQn.CDP, sourceClient)") < dispatch
    assert request.index("ActiveShopSessionRegistry.IsCurrentSessionForReadOnlyUi(activeQn)") < dispatch


def test_remote_history_refresh_returns_structured_outcome_and_is_bound_to_exact_cdp_session():
    context = read("src/Bot/ChromeNs/ConversationContextStore.cs")
    request = context.split("public static async Task<ConversationHistoryRefreshResult> RequestMirrorRemoteRefresh", 1)[1].split(
        "public static bool TryGetLatestBuyerQuestion", 1
    )[0]
    refresh = context.split("private static ConversationHistoryRefreshResult RefreshRemoteHistory", 1)[1].split(
        "private static bool IsExpectedHistorySessionCurrent", 1
    )[0]
    guard = context.split("private static bool IsExpectedHistorySessionCurrent", 1)[1].split(
        "private static QN FindQn", 1
    )[0]
    assert "CDPClient expectedClient" in request
    assert "string expectedSessionId" in request
    assert "await Task.Run" in request
    assert "StopReason = \"already_in_flight\"" in refresh
    assert "StopReason = \"throttled\"" in refresh
    assert "StopReason = \"invalid_history_response\"" in refresh
    assert 'messages.Count == 0 ? "empty_history" : "completed"' in refresh
    assert "MessagesFetched = messages.Count" in refresh
    assert "MessagesInWindow = merged" in refresh
    assert "expectedClient.InvokeOpportunisticRawAsync" in refresh
    assert "OpportunisticProbeGateBusy" in refresh
    assert "cdp_busy_deferred" in refresh
    assert "IsExpectedHistorySessionCurrent(qn, expectedClient, expectedSessionId, shop.ShopId)" in refresh
    assert "ReferenceEquals(qn.CDP, expectedClient)" in guard
    assert "expectedClient.IsInvalidated" in guard
    assert "expectedClient.IsShopIdentityRetired" in guard
    assert "FindConnectedQnByShopId(shopId, expectedSessionId)" in context
    assert "ActiveShopSessionRegistry.IsCurrentSessionForReadOnlyUi(qn)" in guard


def test_mirror_ui_surfaces_remote_history_result_instead_of_waiting_indefinitely():
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    request = mirror.split("private async void RequestMessageMirrorHistory(", 1)[1].split(
        "private void RefreshMessageMirror(", 1
    )[0]
    assert "var historyResult = await ConversationContextStore.RequestMirrorRemoteRefresh(" in request
    assert "historyResult.MessagesFetched == 0" in request
    assert "historyResult.MessagesInWindow" in request
    assert "historyResult.StopReason" in request
    assert "history-result-complete" in request
    assert "history-result-incomplete" in request
    assert "history-result-missing" in request


def test_mirror_history_status_distinguishes_in_flight_and_throttled_from_errors():
    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    request = mirror.split("private async void RequestMessageMirrorHistory(", 1)[1].split(
        "private void RefreshMessageMirror(", 1
    )[0]
    assert 'historyResult.StopReason, "already_in_flight"' in request
    assert 'historyResult.StopReason, "throttled"' in request
    assert "已有千牛历史读取请求正在进行" in request
    assert "历史接口刚刚查询过" in request
    assert "history-result-in-flight" in request
    assert "history-result-throttled" in request
    assert "history-result-cdp-busy" in request
    assert "cdp_busy_deferred" in request


def test_mirror_history_defers_to_live_ingress_without_applying_failure_throttle():
    context = read("src/Bot/ChromeNs/ConversationContextStore.cs")
    refresh = context.split(
        "private static ConversationHistoryRefreshResult RefreshRemoteHistory(",
        1,
    )[1].split(
        "private static bool IsExpectedHistorySessionCurrent",
        1,
    )[0]
    busy = refresh.split("OpportunisticProbeGateBusy", 1)[1].split(
        "if (!IsExpectedHistorySessionCurrent",
        1,
    )[0]
    assert "InvokeOpportunisticRawAsync" in refresh
    assert 'StopReason = "cdp_busy_deferred"' in busy
    assert 'ErrorCode = "cdp_command_lane_busy"' in busy
    assert "state.LastRemoteRefresh = DateTime.MinValue;" in busy
    assert "实时CDP业务通道忙而延期" in busy

    mirror = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.MessageMirror.cs")
    request = mirror.split(
        "private async void RequestMessageMirrorHistory(",
        1,
    )[1].split(
        "private void RefreshMessageMirror(",
        1,
    )[0]
    assert 'historyResult.StopReason, "cdp_busy_deferred"' in request
    assert "千牛正在处理实时消息，历史补抓已让路，稍后自动重试" in request
