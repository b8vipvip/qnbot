from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_auto_reply_rules_expose_custom_first_inquiry_reply():
    source = read("src/Bot/Options/FeatureSettingsOptionsControl.cs")
    assert "OrganizeAutoReplyRulesPage" in source
    assert '"自动回复规则"' in source
    assert 'Text = "自动回复规则"' not in source
    assert '"启用首条咨询固定回复"' in source
    assert '"固定答案"' in source
    assert '"① 首条咨询固定回复"' not in source
    assert '"② 下单后及高级自动回复"' not in source
    assert "DetachLegacyScrollHost" in source
    assert "new ScrollViewer" in source
    assert "VerticalScrollBarVisibility = ScrollBarVisibility.Auto" in source
    assert "FirstInquiryFixedReplyService.Load(Seller)" in source
    assert "FirstInquiryFixedReplyService.Save(" in source
    assert "_firstInquiryFixedReplyAnswer.Text" in source


def test_first_inquiry_reply_is_shop_scoped_and_customizable():
    source = read("src/Bot/ChromeNs/QN.RuntimeSafety.cs")
    assert 'SettingsScope = "feature"' in source
    assert 'EnabledKey = "FirstInquiryFixedReplyEnabled"' in source
    assert 'AnswerKey = "FirstInquiryFixedReplyAnswer"' in source
    assert "ShopSettingsScope.Current" in source
    assert "ShopContextLocator.ResolveCurrentOrBySellerNick" in source
    assert "PersistentParams.TrySaveParam2Key" in source
    assert "PersistentParams.GetParam2Key" in source


def test_first_inquiry_defaults_to_enabled_and_expected_answer():
    source = read("src/Bot/ChromeNs/QN.RuntimeSafety.cs")
    compact = "".join(source.split())
    assert 'DefaultAnswer = "在的，亲！"' in source
    assert 'GetParam2Key(EnabledKey,SettingsScope,"true")' in compact
    assert 'GetParam2Key(AnswerKey,SettingsScope,DefaultAnswer)' in compact


def test_first_inquiry_is_once_per_30_minute_actual_problem_session():
    source = read("src/Bot/ChromeNs/QN.RuntimeSafety.cs")
    assert "SessionResetMinutes = 30" in source
    assert "ConversationContextStore.GetRecentTurns(" in source
    assert "currentQuestion" in source
    assert "latestPrior.Timestamp == DateTime.MinValue" in source
    assert "latestPrior.Timestamp >= now.AddMinutes(-SessionResetMinutes)" in source
    assert "TriggeredAt" in source
    assert "PendingReplies" in source
    assert "SameBurstHistoryGraceSeconds = 8" in source
    assert "IsIgnorableFirstInquiryHistoryTurn" in source
    assert 'string.Equals(x.Role, "user", StringComparison.Ordinal)' in source
    history_guard = source[source.index("private static bool IsIgnorableFirstInquiryHistoryTurn"):source.index("private static string Compact")]
    assert 'string.Equals(turn.Role, "user", StringComparison.Ordinal)' in history_guard
    assert "return !IsActualProblemText(turn.Text);" in history_guard


def test_first_inquiry_session_is_committed_after_real_delivery():
    source = read("src/Bot/ChromeNs/QN.RuntimeSafety.cs")
    assert "public static void MarkDelivered" in source
    assert "public static void ReleaseReservation" in source
    assert "InFlight" in source
    resolve = source[source.index("public static bool TryResolve"):source.index("public static void MarkDelivered")]
    assert "TriggeredAt[key] = now" not in resolve
    delivered = source[source.index("public static void MarkDelivered"):source.index("public static void ReleaseReservation")]
    assert "TriggeredAt[key] = DateTime.Now" in delivered


def test_first_inquiry_requires_substantive_actual_problem_and_keeps_buxing_meaningful():
    service = read("src/Bot/ChromeNs/QN.RuntimeSafety.cs")

    classifier = service[service.index("internal static bool IsActualProblemMessage"):service.index("private static bool ShouldSuppressForOffHours")]
    assert "ConversationContextStore.IsPlatformSystemTip(message, messageText)" in classifier
    assert "ConversationContextStore.IsProductLink(message, messageText)" in classifier
    assert "ConversationContextStore.IsWithdrawalNotice(message, messageText)" in classifier
    assert "GreetingOnlyTexts.Contains(semantic)" in classifier
    assert "MeaninglessOnlyTexts.Contains(semantic)" in classifier
    assert "return ParallelReplyRelevanceGate.IsGreetingOnly(rawText) || IsActualProblemText(rawText);" in classifier

    greeting_block = service[service.index("GreetingOnlyTexts"):service.index("MeaninglessOnlyTexts")]
    noise_block = service[service.index("MeaninglessOnlyTexts"):service.index("private sealed class PendingReply")]
    for text in [
        "你好", "您好", "在吗", "在么", "请问在吗", "请问在么",
        "有人吗", "客服在么", "亲在么", "亲亲在么", "hi", "hello",
    ]:
        assert f'"{text}"' in greeting_block
    for text in ["嗯", "哦", "好的", "谢谢", "111", "666"]:
        assert f'"{text}"' in noise_block
    # “不行” is a short but substantive failure report and must not be classified as greeting/noise.
    assert '"不行"' not in greeting_block
    assert '"不行"' not in noise_block


def test_fresh_actual_problem_can_prepare_fixed_reply_with_full_message_metadata():
    service = read("src/Bot/ChromeNs/QN.RuntimeSafety.cs")
    router = read("src/Bot/ChromeNs/VisionMessageDecision.cs")
    assert "public static bool TryPrepare(" in service
    assert 'decision.MessageLabel, "历史消息"' in service
    assert "FirstInquiryFixedReplyService.TryPrepare(" in router
    assert "ParallelReplyRelevanceGate.IsGreetingOnly(firstQuestion)" in router
    prepare = router.index("FirstInquiryFixedReplyService.TryPrepare(")
    ordinary_text = router.index("if (safetyDecision.ShouldCallAi)", prepare)
    image_route = router.index('if (!string.Equals(safetyDecision.MessageLabel, "[图片]"', ordinary_text)
    assert prepare < ordinary_text < image_route
    prepare_end = router.index("shopKey);", prepare) + len("shopKey);")
    prepare_call = router[prepare:prepare_end]
    assert "message," in prepare_call
    assert "out fixedAnswer," in prepare_call
    assert "shopKey" in prepare_call
    assert "IncomingMessageSafety.GetDisplayText(message, text)" in router
    assert "Kind = VisionDecisionKind.Text" in router[prepare:ordinary_text]
    assert "纯问候命中首条咨询固定回复；实质性问题不发送固定欢迎语。" in router
    actual_problem = service[service.index("internal static bool IsActualProblemMessage"):service.index("internal static bool IsActualProblemText")]
    assert "ParallelReplyRelevanceGate.IsGreetingOnly(currentQuestion)" in actual_problem
    assert "return ParallelReplyRelevanceGate.IsGreetingOnly(rawText) || IsActualProblemText(rawText);" in actual_problem
    assert "首条咨询固定回复已预留" in service
    assert "actualProblem=true" in service


def test_platform_system_and_product_messages_cannot_late_create_first_inquiry_reservation():
    safety = read("src/Bot/ChromeNs/IncomingMessageSafety.cs")
    service = read("src/Bot/ChromeNs/QN.RuntimeSafety.cs")
    router = read("src/Bot/ChromeNs/VisionMessageDecision.cs")
    assert 'Skip("[淘宝系统提示]"' in safety
    assert 'decision.MessageLabel, "[淘宝系统提示]"' in service
    assert 'decision.MessageLabel, "[撤回提示]"' in service
    assert 'decision.MessageLabel, "[空白或未知消息]"' in service
    assert "ConversationContextStore.IsProductLink(message, messageText)" in service
    prepare = router.index("FirstInquiryFixedReplyService.TryPrepare(")
    normal_skip = router.index("return Skip(safetyDecision.MessageLabel, safetyDecision.Note);", prepare)
    assert prepare < normal_skip

    resolve = service[service.index("public static bool TryResolve"):service.index("public static void MarkDelivered")]
    assert "PendingReplies.TryGetValue" in resolve
    assert "ResolveFreshCurrentScope" not in resolve
    assert "full incoming message" in resolve


def test_first_reply_is_premerge_prelude_and_same_problem_continues_normal_reply_pipeline():
    deterministic = read("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")
    router = read("src/Bot/ChromeNs/VisionMessageDecision.cs")
    streaming = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")

    manual = deterministic.index("var manualDecision = BotFeatureStore.EvaluateAutoReplyRule(question)")
    local_short = deterministic.index("if (allowLocalShortReply)", manual)
    local_resolve = deterministic.index("LocalShortReplyService.TryResolve(", local_short)
    resolve = deterministic.index("FirstInquiryFixedReplyService.TryResolve(", local_resolve)
    invoke_send = deterministic.index("var firstOk = await SendFixedAsync(", resolve)
    mark = deterministic.index("FirstInquiryFixedReplyService.MarkDelivered(", invoke_send)
    normal_continue = deterministic.index("return true;", mark)
    assert manual < local_short < local_resolve < resolve < invoke_send < mark < normal_continue
    assert "纯问候命中首条咨询固定回复；实质性问题不发送固定欢迎语。" in router
    assert "StreamingBuyerAnswerService.GetAnswerAsync(" in streaming


def test_fixed_reply_does_not_enter_ai_learning_path():
    source = read("src/Bot/ChromeNs/QN.cs")
    start = source.index("if (usedFirstInquiryFixedReply)")
    fixed = source[start:source.index("else", start)]
    assert "KnowledgeLearningService.RegisterAnswerSource(" in fixed
    assert '"首条咨询固定回复"' in fixed
    assert "QueueLearn(" not in fixed
    assert "FirstInquiryFixedReplyService.MarkDelivered(" in source


def test_qnrpa_no_longer_requires_global_desk_and_send_path_is_nonblocking_main_area_click():
    source = read("src/Bot/ChromeNs/QNRpa.cs")
    native = read("src/Bot/ChromeNs/QNRpa.NativeSend.cs")
    reliable = read("src/Bot/ChromeNs/QNRpa.ReliableSend.cs")
    ctor = source[source.index("public QNRpa(QN qn)"):source.index("private bool IsSendButtonName")]
    assert "Application.Attach(Desk.Inst.ProcessId)" not in ctor
    assert "EnsureSellerDeskBinding(false)" in ctor
    assert ".GetAwaiter().GetResult()" not in source
    assert "ProbeInputboxEmptyAsync" in source
    assert "Task.WhenAny" in source
    assert "ConfigureAwait(false)" in source
    assert "已放弃等待且不会阻塞UI线程" in source

    cdp = source[source.index("private async Task<bool> TrySetPlainTextByCdpAsync"):source.index("private async Task<bool> OpenAndSendText")]
    assert "RunUiMutationAsync" not in cdp
    dispatch = cdp.split("client.InsertPinnedTextAsync(buyer, text, dispatch =>", 1)[1]
    lock = dispatch.index("lock (_uiMutationLock)")
    assert dispatch.index('CanStartComposerMutation("CDP写入派发门禁")', lock) < dispatch.index("dispatch();")
    assert "跳过重复UIA刷新" in cdp
    native_send = native.split("private async Task<bool> TrySendTextNativeFirstAsync(", 1)[1]
    assert native_send.index("HasExpectedDraftFastAsync(text, 1000)") < native_send.index("TryTriggerSendViaCdpDomAsync(")
    assert "检测到本次Bot草稿仍在输入框，重试直接复用且不再次追加" in cdp
    assert cdp.index("if (!before.IsEmpty)") < cdp.index("准备通过CDP写入输入框")

    assert "TryPressEnterTextSendAsync" not in source
    assert "TryFocusEditorForEnterFast" not in source
    assert "PressEnter()" not in source
    assert "keybd_event(0x0D" not in source
    assert "Enter主发送开始" not in source
    button = source[source.index("private async Task<bool> TrySendTextViaUiaAsync"):source.index("public async Task SendImageAsync")]
    assert "TryInvokeCachedSendButtonNow" in source
    assert "_sendMessageButton.AsButton().Invoke()" not in source
    assert "uia3Automation.FromPoint(new System.Drawing.Point(x, y))" in source
    assert "IsSafeMainSendInvokeCandidate" in source
    assert "禁止Invoke整块分裂按钮" in source
    assert "TryClickCachedSendButtonNow" in button
    assert "_sendMessageButtonRect" in source
    assert "arrowGuard" in source
    assert "发送主按钮左侧区域坐标点击" in source
    assert "sellerDesk.BringTop()" in source
    assert "发送主按钮坐标" in button
    assert "_lastSendButtonCoordinateClickRejected" in source
    assert "发送主按钮坐标输入被系统拒绝，准备定位左侧主发送UIA子控件" in button
    assert "if (!_lastSendButtonCoordinateClickRejected)" in button
    assert "HasExpectedDraftFastAsync(text, 900)" in button
    assert "坐标点击异常后目标草稿已不存在或无法确认，禁止UIA二次动作" in button
    assert button.index("TryClickCachedSendButtonNow") < button.index("TryInvokeCachedSendButtonNow")
    click_method = source[source.index("private bool TryClickCachedSendButtonNow"):source.index("private bool TryInvokeCachedSendButtonNow")]
    assert "_lastSendButtonCoordinateClickRejected = false" in click_method
    assert "_lastSendButtonCoordinateClickRejected = true" in click_method
    assert "sendRect=" in reliable

    open_send = source[source.index("private async Task<bool> OpenAndSendText"):]
    assert "VerifyCurrentBuyerWithoutNavigationAsync" in open_send
    assert "TrySendTextNativeFirstAsync" in open_send
    assert "Action manualReplyObserver = () =>" in open_send
    assert "sendResult = await TrySendTextNativeFirstAsync(\n                    buyer, text, sendStart, shopKey, watchdogId, manualReplyObserver, mayWrite, recordPhysicalAttempt, cancellationToken)" in open_send
    assert "SetPlainText(text)" not in open_send
    assert "method=CDP页面按钮+HWND安全消息+UIA安全回退" in open_send
    assert "preSendGuard" in native


def test_order_system_event_uses_order_pipeline_not_a_separate_first_inquiry_bridge():
    direct = read("src/Bot/ChromeNs/DirectOrderEventBridge.cs")
    v2 = read("src/Bot/ChromeNs/OrderTemplateRequiredFieldsV2.cs")
    targets = read("src/Directory.Build.targets")
    assert "ProcessDirectOrderMessageAsync" in direct
    assert "OrderPlacedAutoReplyService.TryCreatePlan" in direct
    assert "OrderTemplateRequiredFieldsV2.TryOwnExistingPlan" in direct
    assert "ProcessOrderPlacedReplyAsync(plan)" in direct
    assert "OrderEventHub.Publish" in v2
    assert "ProcessOrderTemplateRequiredFieldsPlanAsync" in v2
    assert "FirstInquiryDeliveryBridge.cs" not in targets


def test_delayed_exact_seller_echo_cancels_retry_and_false_failure():
    source = read("src/Bot/ChromeNs/QN.cs")
    retry = source[source.index("public async Task<bool> SendTextWithRetryAsync"):source.index("private async Task<bool> EnsureActiveBuyerForSendAsync")]
    assert "WaitForSellerEchoGraceAsync" in retry
    assert "StopForUnattributedSellerEcho(buyer, text, sendStartedAt)" in retry
    assert "按真实送达处理并取消重试" in retry
    assert "按真实送达处理并取消重复发送" in retry
    assert "最终失败判定前收到延迟卖家回显，改判真实送达" in retry
    assert retry.index("if (hasDeliveryProof())") < retry.index("ok = await SendTextCoreAsync(buyer, text, preSendGuard, cancellationToken, bindDeliveryProof)", retry.index("for (var i = 0"))


def test_first_inquiry_settings_never_fall_back_to_global_for_unresolved_nonempty_seller():
    service = read("src/Bot/ChromeNs/QN.RuntimeSafety.cs")
    resolver = service[
        service.index("private static T RunInShopScope"):
        service.index("\n    }\n\n    public partial class QN", service.index("private static T RunInShopScope"))
    ]
    save = service[
        service.index("public static void Save(string seller"):
        service.index("public static bool TryPrepare", service.index("public static void Save(string seller"))
    ]

    assert "ShopContextLocator.ResolveCurrentOrBySellerNick(seller)" in resolver
    assert "if (string.IsNullOrWhiteSpace(seller)) return action();" in resolver
    assert "return default(T);" in resolver
    assert "if (shop == null) return action();" not in resolver
    assert "if (current != null)" in resolver
    assert "current.ShopId, shop.ShopId" in resolver
    assert "if (!saved)" in save
    assert "已阻止保存到全局设置" in save


def test_first_inquiry_runtime_state_is_isolated_by_shopkey_and_scope_fail_closed():
    service = read("src/Bot/ChromeNs/QN.RuntimeSafety.cs")
    runtime_key = service[
        service.index("private static string RuntimeKey"):
        service.index("private static T RunInShopScope")
    ]
    assert "ShopSettingsScope.Current" in runtime_key
    assert "scope.ShopKey" in runtime_key
    assert "scope.SellerNick" in runtime_key
    assert "return string.Empty;" in runtime_key
    assert 'return scope.ShopKey.Trim() + "#" + seller + "#" + buyer;' in runtime_key

    delivered = service[
        service.index("public static void MarkDelivered"):
        service.index("internal static bool IsActualProblemMessage")
    ]
    assert delivered.count("RunInShopScope(seller, delegate") == 3
    assert delivered.count("}, shopKey);") == 3
    assert "var key = RuntimeKey(seller, buyer);" in delivered
    assert "if (key.Length == 0)" in delivered

    remember = service[
        service.index("private static void RememberKnownNonProblemMessage"):
        service.index("private static bool IsKnownNonProblemHistoryTurn")
    ]
    assert "RunInShopScope(seller, delegate" in remember
    assert "}, shopKey);" in remember
    assert "if (scopedKey.Length == 0) return false;" in remember
    known_key = service[
        service.index("private static string KnownNonProblemKey"):
        service.index("private static bool ShouldSuppressForOffHours")
    ]
    assert "runtimeKey.Length == 0" in known_key
    assert "? string.Empty" in known_key

    returning = read("src/Bot/ChromeNs/ReturningBuyerFirstReplyBridge.Send.cs")
    assert "ShopContextLocator.ResolveRuntimeBySeller(qn)" in returning
    assert "using (ShopSettingsScope.Enter(shop))" in returning
    assert "FirstInquiryFixedReplyService.HasPending(seller, buyer, shop.ShopKey)" in returning



def test_first_inquiry_delay_is_shop_scoped_persisted_and_verified_before_cloud_ack():
    service = read("src/Bot/ChromeNs/QN.RuntimeSafety.cs")
    options = read("src/Bot/Options/FeatureSettingsOptionsControl.cs")
    sync = read("src/Bot/ChromeNs/BotWebAutoReplyRulesSyncService.cs")
    assert 'DelayKey = "FirstInquiryFixedReplyDelaySeconds"' in service
    assert "public static int ClampDelaySeconds(int seconds)" in service
    assert "public static int GetDelaySeconds(string seller, string shopKey = null)" in service
    assert 'GetParam2Key(DelayKey, SettingsScope, "0")' in service
    save = service[service.index("public static void Save(string seller, bool enabled, string answer, int delaySeconds") : service.index("public static bool TryPrepare(")]
    assert "TrySaveParam2Key(DelayKey" in save
    assert "GetParam2Key(DelayKey" in save
    assert "Read back all three" in save
    assert "_firstInquiryFixedReplyDelaySeconds" in options
    assert "FirstInquiryFixedReplyService.Save(" in options
    assert "FirstInquiryFixedReplyService.Load(shop.SellerNick, shop.ShopId)" in sync
    assert '"first_inquiry_fixed_reply_delay_seconds"' in sync


def test_retry_rechecks_delayed_seller_echo_after_buyer_activation():
    source = (Path(__file__).resolve().parents[1] / "src/Bot/ChromeNs/QN.cs").read_text(encoding="utf-8-sig")
    retry = source.split("for (var i = 0; !ok && i < retry; i++)", 1)[1].split("if (!ok && await WaitForSellerEchoGraceAsync(hasDeliveryProof, 1400", 1)[0]
    activate = retry.index("await EnsureActiveBuyerForSendAsync")
    final_echo = retry.index("if (hasDeliveryProof())", activate)
    guard = retry.index('IsPreSendGuardSatisfied(preSendGuard, "重试发送")', final_echo)
    send = retry.index("ok = await SendTextCoreAsync", guard)
    assert activate < final_echo < guard < send
    assert "break;" in retry[final_echo:guard]


def test_returning_buyer_fixed_reply_retains_reservation_after_indeterminate_send():
    send = read("src/Bot/ChromeNs/ReturningBuyerFirstReplyBridge.Send.cs")
    bootstrap = read("src/Bot/ChromeNs/ReturningBuyerFirstReplyBridge.Bootstrap.cs")

    failure = send.split("else if (qn.Rpa != null && qn.Rpa.LastSendWasIndeterminate)", 1)[1].split(
        "else Release(key);", 1
    )[0]
    assert "RetainIndeterminateReservation(key)" in failure
    assert "禁止重复触发" in failure
    catch = send.split("catch (Exception ex)", 1)[1].split("private static void RetainIndeterminateReservation", 1)[0]
    assert "qn.Rpa.LastSendWasIndeterminate" in catch
    assert "RetainIndeterminateReservation(key)" in catch
    assert "if (sendConfirmed)" in catch
    assert "Reservations[key] = DateTime.Now" in catch
    assert "var sendConfirmed = false;" in send
    assert "sendConfirmed = ok;" in send
    retain = send.split("private static void RetainIndeterminateReservation", 1)[1].split(
        "private static void Release", 1
    )[0]
    assert "Reservations[key] = now" in retain
    assert "IndeterminateReservations[key] = now" in retain
    assert "IndeterminateReservations.TryRemove(key, out ignored)" in send

    assert "ConcurrentDictionary<string, DateTime> IndeterminateReservations" in bootstrap
    cleanup = bootstrap.split("var now = DateTime.Now;", 1)[1].split("finally", 1)[0]
    assert "IndeterminateReservations.ContainsKey(x.Key)" in cleanup
    assert "ExistingSessionResetMinutes" in cleanup
    assert "ReturningBuyerIdleMinutes" in cleanup


def test_shadowed_first_inquiry_releases_only_unclaimed_reservation():
    service = read("src/Bot/ChromeNs/QN.RuntimeSafety.cs")
    canonical = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    legacy = read("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")
    claim = service[service.index("public static bool TryResolve"):service.index("public static void MarkDelivered")]
    assert "PendingReplies.TryUpdate(key, claimed, pending)" in claim
    assert "pending.InFlight = true" not in claim
    release = service[service.index("public static void ReleaseReservation"):service.index("public static bool HasPending")]
    assert "(!onlyUnclaimed || !pending.InFlight)" in release
    assert "TryRemovePendingReply(key, pending)" in release
    assert ".Remove(new KeyValuePair<string, PendingReply>(key, expected))" in service
    off_hours = service[service.index("private static bool ShouldSuppressForOffHours"):service.index("private static bool TryParseClock")]
    assert "!pending.InFlight && TryRemovePendingReply(key, pending)" in off_hours
    assert "}, shopKey);" in off_hours
    start = canonical.index("if (ShopReceptionPolicy.TryWaitForEvidence(")
    end = canonical.index("var firstReply = string.Empty;", start)
    priority_rules = canonical[start:end]
    assert priority_rules.count("onlyUnclaimed: true") == 7
    assert legacy.count("onlyUnclaimed: true") >= 3



def test_first_inquiry_prelude_keeps_one_progress_trace_until_substantive_answer_finishes():
    source = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    send = source[
        source.index("private static async Task<CanonicalPreMergeOutcome> SendFixedAsync"):
        source.index("private static bool TryResolveOffHours")
    ]
    assert "bool deferProgressTerminal = false" in send
    assert "if (!deferProgressTerminal)" in send
    assert "HasOnlyGreetingHumanReplies" not in send
    assert "skipFirstInquiryGreeting" not in send
    assert "SuppressDeliveryExpectationKeepTurn(" not in send



def test_substantive_first_question_skips_greeting_prelude_and_reaches_knowledge_pipeline():
    canonical = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    legacy = read("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")
    for source in (canonical, legacy):
        assert "ParallelReplyRelevanceGate.IsGreetingOnly(question)" in source
        assert "实质性买家问题优先进入Knowledge V2/AI问答" in source
    canonical_gate = canonical.split("var isGreetingOnly =", 1)[1].split("if (firstReserved)", 1)[0]
    legacy_gate = legacy.split("var isGreetingOnly =", 1)[1].split("if (firstReserved)", 1)[0]
    assert "&& isGreetingOnly" in canonical_gate
    assert "isGreetingOnly && FirstInquiryFixedReplyService.TryResolve" in legacy_gate
    streaming = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    assert "KnowledgeEngineV2RuntimeBridge.TryHandleWithContextAsync(qn, lease)" in streaming
    assert "StreamingBuyerAnswerService.GetAnswerAsync(" in streaming
