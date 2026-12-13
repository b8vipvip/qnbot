using BotLib;
using Bot.ShopScope;
using FlaUI.Core.AutomationElements;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Bot.ChromeNs
{
    public partial class QNRpa
    {
        private const int PlatformReadProbeTimeoutMs = 650;
        private readonly object _serviceAttitudeReadProbeSync = new object();
        private Task<ServiceAttitudeProbeResult> _serviceAttitudeReadProbeTask;
        private int _lateServiceAttitudeWatchArmed;
        private DateTime _lastServiceAttitudeContinueAt = DateTime.MinValue;

        private sealed class ServiceAttitudeProbeResult
        {
            public bool Detected;
            public bool Continued;
            public string Detail = string.Empty;
            public AutomationElement ContinueButton;
            public AutomationElement ReturnModifyButton;
        }

        /// <summary>
        /// Qianniu's “服务态度提醒” is a platform anti-abuse signal, not a transient transport
        /// dialog. Bot must fail closed and leave the reminder for a human. Automatically clicking
        /// “继续发送” can turn a bad/repeated answer into a buyer complaint, as observed in the
        /// 2026-09-09 field incident.
        /// </summary>
        private string ResolveShopKeyForDeliveryWatchdog()
        {
            try
            {
                var client = _qn == null ? null : _qn.CDP;
                if (client == null || client.IsInvalidated || client.IsShopIdentityRetired)
                    return string.Empty;
                var resolved = ShopContextLocator.ResolveRuntimeBySeller(_qn).ShopKey;
                var bound = (client.ShopKey ?? string.Empty).Trim();
                var server = MyWebSocketServer.WSocketSvrInst;
                return bound.Length > 0
                    && string.Equals(bound, resolved, StringComparison.Ordinal)
                    && server != null
                    && server.IsAuthoritativeShopSession(bound, client.SessionId)
                    ? bound
                    : string.Empty;
            }
            catch { return string.Empty; }
        }

        internal async Task<bool> VerifyShopIdentityBeforeSendAsync(string expectedShopKey)
        {
            expectedShopKey = (expectedShopKey ?? string.Empty).Trim();
            var scopedShop = ShopSettingsScope.Current;
            if (scopedShop != null
                && !string.Equals((scopedShop.ShopKey ?? string.Empty).Trim(), expectedShopKey, StringComparison.Ordinal))
            {
                Log.Info("发送前ShopSettingsScope与目标ShopKey不一致，已fail-closed: expectedShopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", expectedShopKey)
                    + ", scopedShopRef=" + MyWebSocketServer.DiagnosticRef("shop", scopedShop.ShopKey));
                return false;
            }
            var client = _qn == null ? null : _qn.CDP;
            var server = MyWebSocketServer.WSocketSvrInst;
            if (expectedShopKey.Length == 0 || client == null || server == null
                || client.IsInvalidated || client.IsShopIdentityRetired
                || !string.Equals(client.ShopKey, expectedShopKey, StringComparison.Ordinal)
                || !server.IsAuthoritativeShopSession(expectedShopKey, client.SessionId))
                return false;

            try
            {
                var current = await client.GetCurrentUser().ConfigureAwait(false);
                if (current == null || current.Result == null
                    || !ReferenceEquals(_qn.CDP, client)) return false;
                var actualShopKey = ShopContextLocator.ResolveRuntimeBySellerIdentity(current.Result).ShopKey;
                if (!string.Equals(actualShopKey, expectedShopKey, StringComparison.Ordinal))
                {
                    client.IsShopIdentityRetired = true;
                    Log.Info("发送前物理CDP登录身份与任务ShopKey不一致，已阻止发送: expectedShopRef="
                        + MyWebSocketServer.DiagnosticRef("shop", expectedShopKey)
                        + ", actualShopRef=" + MyWebSocketServer.DiagnosticRef("shop", actualShopKey));
                    return false;
                }
                return ReferenceEquals(_qn.CDP, client)
                    && !client.IsShopIdentityRetired
                    && !client.IsInvalidated
                    && server.IsAuthoritativeShopSession(expectedShopKey, client.SessionId);
            }
            catch (Exception ex)
            {
                client.IsShopIdentityRetired = true;
                Log.Info("发送前无法验证物理CDP登录身份，已fail-closed: shopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", expectedShopKey)
                    + ", reason=" + ex.Message);
                return false;
            }
        }

        private async Task<bool> StopIfPlatformSendBlockedAsync(
            string buyer, string expectedText, string stage, string shopKey)
        {
            var detected = await GetBoundedServiceAttitudeReadProbeAsync(buyer, stage).ConfigureAwait(false);
            if (detected == null || !detected.Detected) return false;

            _lastServiceAttitudeContinueAt = DateTime.Now;
            var withdrawn = await WithdrawServiceAttitudeBlockedSendAsync(
                buyer, expectedText, detected, stage).ConfigureAwait(false);
            var detail = string.IsNullOrWhiteSpace(detected.Detail)
                ? "检测到千牛“服务态度提醒”"
                : detected.Detail;
            detail += withdrawn
                ? "；已点击“返回修改”、清空Bot草稿并取消本次发送"
                : "；未能安全执行“返回修改”，Bot已停止自动发送并等待人工处理";
            SetSendCancellation("警告撤回", detail);

            // The send action is now conclusively cancelled by a visible platform guard. Keeping an
            // already-started delivery watchdog alive would report a false “9秒未回显” anomaly even
            // though no submission was allowed. Production 1.1.1499 logs showed exactly that chain,
            // followed by misleading failure reports. Cancel every pending delivery for this exact
            // seller+buyer conversation; the platform reminder itself remains untouched for human
            // review and Bot still never clicks “继续发送”.
            var cancelledWatchdogs = SendDeliveryWatchdog.CancelConversation(
                SellerNick,
                buyer,
                "platform_send_blocked:" + (stage ?? string.Empty),
                shopKey);
            if (cancelledWatchdogs > 0)
            {
                Log.Info("平台发送拦截已同步取消发送回显监控，禁止把明确取消误报为发送异常: seller="
                    + SellerNick + ", buyer=" + buyer + ", count=" + cancelledWatchdogs
                    + ", stage=" + stage);
            }

            Log.ErrorWithMaxCount(
                "检测到千牛服务态度提醒，已撤回/失败关闭本次Bot发送；绝不会自动点击“继续发送”: seller="
                + SellerNick + ", buyer=" + buyer + ", stage=" + stage + ", detail=" + detail,
                50);
            return true;
        }

        private async Task<bool> WithdrawServiceAttitudeBlockedSendAsync(
            string buyer,
            string expectedText,
            ServiceAttitudeProbeResult detected,
            string stage)
        {
            if (detected == null || detected.ReturnModifyButton == null)
            {
                Log.ErrorWithMaxCount(
                    "服务态度提醒已检测到，但未找到唯一“返回修改”按钮；保持弹窗并停止发送: seller="
                    + SellerNick + ", buyer=" + buyer + ", stage=" + stage,
                    50);
                return false;
            }

            var invoked = await RunUiMutationAsync(() =>
            {
                try
                {
                    detected.ReturnModifyButton.AsButton().Invoke();
                    return true;
                }
                catch (Exception ex)
                {
                    Log.Info("点击服务态度提醒“返回修改”失败: " + ex.Message);
                    return false;
                }
            }, "服务态度提醒返回修改").ConfigureAwait(false);
            if (!invoked) return false;

            // Qianniu restores the rejected text to the composer after “返回修改”. Give the
            // native UI a short settling window, then delete only this exact Bot-owned draft.
            await Task.Delay(180).ConfigureAwait(false);
            await ClearExpectedDraftIfSafeAsync(
                buyer,
                expectedText,
                "警告撤回：服务态度提醒返回修改后清空").ConfigureAwait(false);

            var empty = await ProbeInputboxEmptyAsync(
                "服务态度提醒撤回后输入框确认",
                Math.Max(CdpQuickProbeTimeoutMs, 900)).ConfigureAwait(false);
            if (!empty.Completed || !empty.IsEmpty)
            {
                Log.ErrorWithMaxCount(
                    "服务态度提醒已点击“返回修改”，但Bot精确草稿未确认清空；保持取消态且禁止重试: seller="
                    + SellerNick + ", buyer=" + buyer + ", stage=" + stage,
                    50);
                return false;
            }

            Log.Info("服务态度提醒已安全撤回：已点击“返回修改”并清空Bot精确草稿: seller="
                + SellerNick + ", buyer=" + buyer + ", stage=" + stage);
            return true;
        }

        private async Task<ServiceAttitudeProbeResult> GetBoundedServiceAttitudeReadProbeAsync(string buyer, string stage)
        {
            Task<ServiceAttitudeProbeResult> probe;
            lock (_serviceAttitudeReadProbeSync)
            {
                if (_serviceAttitudeReadProbeTask == null || _serviceAttitudeReadProbeTask.IsCompleted)
                    _serviceAttitudeReadProbeTask = Task.Run(() => ProbeServiceAttitudeReminder(false));
                probe = _serviceAttitudeReadProbeTask;
            }

            var winner = await Task.WhenAny(probe, Task.Delay(PlatformReadProbeTimeoutMs)).ConfigureAwait(false);
            if (winner != probe)
            {
                Log.Info("千牛服务态度提醒只读探测超时，已放行发送主链且复用同一后台探测避免UIA堆积: seller="
                    + SellerNick + ", buyer=" + buyer + ", stage=" + stage
                    + ", timeoutMs=" + PlatformReadProbeTimeoutMs);
                return null;
            }

            try { return await probe.ConfigureAwait(false); }
            catch (Exception ex)
            {
                Log.Info("千牛平台发送拦截只读探测失败，保持原发送状态: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// A verified send action followed by a stable empty composer is strong evidence that
        /// Qianniu accepted this exact Bot-owned draft. Live seller echo is still preferred, but a
        /// missing/delayed echo must never cause the same text to be written and sent a second time.
        /// </summary>
        private async Task<bool> WaitForTextSubmissionAcceptedAsync(
            string buyer, string text, DateTime sendStart, string method, int timeoutMs, string shopKey,
            SendDeliveryWatchdog.CapturedPhysicalSend attempt)
        {
            if (attempt == null)
            {
                SetSendIndeterminate("提交归属复核", "未取得本次物理发送检查点，禁止依据回显或清空判成功");
                return false;
            }

            var end = DateTime.Now.AddMilliseconds(Math.Max(900, timeoutMs));
            var emptyObserved = false;
            var unattributedEchoObserved = false;
            var emptyObservedAt = DateTime.MinValue;
            var earlyPlatformProbeDone = false;
            var stablePlatformProbeDone = false;

            while (DateTime.Now < end)
            {
                if (TryAcceptCapturedSellerDelivery(attempt, buyer, method)) return true;
                try
                {
                    // Shared text can warn against replay, but cannot establish ownership.
                    // Still allow independent, verified stable-empty submission evidence.
                    if (!unattributedEchoObserved && _qn != null
                        && _qn.HasRecentBotEcho(buyer, text, sendStart))
                        unattributedEchoObserved = true;
                }
                catch (Exception ex) { Log.Info("检查卖家消息回显失败: " + ex.Message); }

                var remaining = Math.Max(250, (int)(end - DateTime.Now).TotalMilliseconds);
                var probe = await ProbeInputboxEmptyAsync(method + "提交确认", Math.Min(700, remaining)).ConfigureAwait(false);
                if (probe.Completed && probe.IsEmpty)
                {
                    if (!emptyObserved)
                    {
                        emptyObserved = true;
                        emptyObservedAt = DateTime.Now;
                        Log.Info(method + "发送动作后观察到本次输入框清空，进入稳定提交确认；buyer=" + buyer);
                    }

                    if ((DateTime.Now - emptyObservedAt).TotalMilliseconds >= 220)
                    {
                        var stable = await ProbeInputboxEmptyAsync(method + "稳定清空确认", 650).ConfigureAwait(false);
                        if (stable.Completed && stable.IsEmpty)
                        {
                            if (!stablePlatformProbeDone)
                            {
                                stablePlatformProbeDone = true;
                                if (await StopIfPlatformSendBlockedAsync(buyer, text, method + "稳定清空后平台确认", shopKey).ConfigureAwait(false)) return false;
                            }
                            if (!await VerifyShopIdentityBeforeSendAsync(shopKey).ConfigureAwait(false))
                            {
                                // The physical send action has already happened and the composer
                                // is stably empty. A later CDP identity change cannot prove that the
                                // message was not submitted, so keep the delivery watchdog alive
                                // and forbid the outer retry loop from writing it again.
                                SetSendIndeterminate("提交后店铺身份确认", "发送动作后CDP登录身份发生变化；提交结果不确定，保留回显监控并禁止重试");
                                return false;
                            }
                            if (!await VerifyCurrentBuyerWithoutNavigationAsync(buyer, method + "提交后会话确认").ConfigureAwait(false))
                            {
                                if (!LastSendWasCancelled)
                                    SetSendIndeterminate("提交后会话确认", "发送动作后目标会话复核失败；提交结果不确定，保留回显监控并禁止重试");
                                return false;
                            }
                            ResetSendFailure();
                            var submissionEvidence = method + "发送动作后本次Bot精确草稿稳定清空，且目标买家复核通过";
                            if (!TryRecordNativeSubmissionEvidence(attempt, submissionEvidence))
                                return false;
                            BotConnectionDiagnostics.RecordSendAttempt(true, method + "，发送动作后输入框稳定清空，按千牛已接收提交处理；卖家回显可异步补证");
                            Log.Info(method + "发送提交确认成功：本次精确草稿在发送动作后稳定清空；禁止因实时回显缺失重新写入同一文本。buyer=" + buyer);
                            ArmLateServiceAttitudeContinuationWatch(buyer, text, method, shopKey);
                            return true;
                        }
                    }
                }
                else if (probe.Completed && !probe.IsEmpty && !earlyPlatformProbeDone && (DateTime.Now - sendStart).TotalMilliseconds >= 350)
                {
                    earlyPlatformProbeDone = true;
                    if (await StopIfPlatformSendBlockedAsync(buyer, text, method + "发送动作后平台确认", shopKey).ConfigureAwait(false)) return false;
                }
                await Task.Delay(100).ConfigureAwait(false);
            }

            if (!stablePlatformProbeDone && await StopIfPlatformSendBlockedAsync(buyer, text, method + "超时前平台确认", shopKey).ConfigureAwait(false)) return false;
            if (TryAcceptCapturedSellerDelivery(attempt, buyer, method)) return true;
            if (unattributedEchoObserved)
            {
                SetSendIndeterminate(method, "同文本回显未绑定本次物理发送，保留待核验并禁止物理回退");
                return false;
            }
            SetSendFailure("发送确认", method + "后既未检测到本次卖家回显，也未观察到发送动作后的稳定输入框清空；emptyObserved=" + emptyObserved);
            return false;
        }

        private bool TryAcceptCapturedSellerDelivery(
            SendDeliveryWatchdog.CapturedPhysicalSend attempt, string buyer, string method)
        {
            // The watchdog observer owns terminalization and persistence. A cache
            // lookup must never manufacture new submission evidence for this row.
            if (!SendDeliveryWatchdog.IsCapturedPhysicalSendDelivered(attempt)) return false;
            var evidence = (method ?? "发送") + "已核实本次物理发送的卖家回显";
            BotConnectionDiagnostics.RecordSendAttempt(true, evidence);
            Log.Info(evidence + "。buyer=" + buyer);
            return true;
        }

        private bool TryRecordNativeSubmissionEvidence(
            SendDeliveryWatchdog.CapturedPhysicalSend attempt, string evidence)
        {
            if (SendDeliveryWatchdog.MarkSubmissionAccepted(attempt, evidence)) return true;
            SetSendIndeterminate("提交归属复核", "提交证据无法关联到本次物理发送，禁止重复发送");
            return false;
        }

        private void ArmLateServiceAttitudeContinuationWatch(string buyer, string text, string method, string shopKey)
        {
            if (Interlocked.CompareExchange(ref _lateServiceAttitudeWatchArmed, 1, 0) != 0) return;
            var startedAt = DateTime.Now;
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(650).ConfigureAwait(false);
                    if (_lastServiceAttitudeContinueAt >= startedAt) return;
                    await StopIfPlatformSendBlockedAsync(buyer, text, method + "迟到服务态度提醒单次监控", shopKey).ConfigureAwait(false);
                }
                catch (Exception ex) { Log.Info("迟到服务态度提醒单次监控异常: " + ex.Message); }
                finally { Interlocked.Exchange(ref _lateServiceAttitudeWatchArmed, 0); }
            });
        }

        private ServiceAttitudeProbeResult ProbeServiceAttitudeReminder(bool clickContinue)
        {
            var result = new ServiceAttitudeProbeResult();
            if (!EnsureSellerDeskBinding(false) || automationApplication == null || uia3Automation == null) return result;

            try
            {
                var reminderRoots = new List<AutomationElement>();
                var windows = automationApplication.GetAllTopLevelWindows(uia3Automation);
                if (windows != null)
                {
                    foreach (var window in windows.Where(x => x != null))
                    {
                        var title = RegexCompactPlatformGuardText(SafeName(window));
                        if (title.IndexOf("服务态度提醒", StringComparison.Ordinal) >= 0) reminderRoots.Add(window);
                    }
                }

                if (reminderRoots.Count == 0)
                {
                    var desk = ResolveSellerDesk();
                    if (desk != null && desk.Hwnd != null && desk.Hwnd.Handle > 0)
                    {
                        try
                        {
                            var main = uia3Automation.FromHandle(new IntPtr(desk.Hwnd.Handle));
                            if (main != null && RootContainsServiceAttitudeReminder(main)) reminderRoots.Add(main);
                        }
                        catch (Exception ex) { Log.Info("扫描卖家根窗口服务态度提醒失败: " + ex.Message); }
                    }
                }

                if (reminderRoots.Count == 0) return result;
                result.Detected = true;
                var continueButtons = new List<AutomationElement>();
                var returnModifyButtons = new List<AutomationElement>();
                foreach (var root in reminderRoots)
                {
                    var elements = new List<AutomationElement> { root };
                    try { elements.AddRange(root.FindAllDescendants().Where(x => x != null)); }
                    catch (Exception ex) { Log.Info("读取服务态度提醒子控件失败: " + ex.Message); }
                    continueButtons.AddRange(elements.Where(x => string.Equals(RegexCompactPlatformGuardText(SafeName(x)), "继续发送", StringComparison.Ordinal)));
                    returnModifyButtons.AddRange(elements.Where(x => string.Equals(RegexCompactPlatformGuardText(SafeName(x)), "返回修改", StringComparison.Ordinal)));
                }

                continueButtons = continueButtons.Distinct().ToList();
                returnModifyButtons = returnModifyButtons.Distinct().ToList();
                result.ContinueButton = continueButtons.Count == 1 ? continueButtons[0] : null;
                result.ReturnModifyButton = returnModifyButtons.Count == 1 ? returnModifyButtons[0] : null;
                result.Detail = "检测到千牛“服务态度提醒”"
                    + (returnModifyButtons.Count == 1
                        ? "及唯一“返回修改”按钮"
                        : "，“返回修改”按钮数量=" + returnModifyButtons.Count)
                    + "；“继续发送”按钮数量=" + continueButtons.Count;
                // Detection remains read-only here. The guarded caller may invoke only the unique
                // “返回修改” action after it has the exact Bot-owned draft required for safe cleanup.
                result.Continued = false;
                return result;
            }
            catch (Exception ex)
            {
                Log.Info("扫描千牛服务态度提醒失败: " + ex.Message);
                return result;
            }
        }

        private bool RootContainsServiceAttitudeReminder(AutomationElement root)
        {
            if (root == null) return false;
            if (RegexCompactPlatformGuardText(SafeName(root)).IndexOf("服务态度提醒", StringComparison.Ordinal) >= 0) return true;
            try
            {
                foreach (var element in root.FindAllDescendants())
                    if (RegexCompactPlatformGuardText(SafeName(element)).IndexOf("服务态度提醒", StringComparison.Ordinal) >= 0) return true;
            }
            catch { }
            return false;
        }

        private ServiceAttitudeProbeResult InvokeServiceAttitudeContinue(ServiceAttitudeProbeResult detected)
        {
            // Deliberately fail closed. This method remains so older reflection/static contracts do
            // not break, but it no longer performs any UIA side effect.
            var result = detected ?? new ServiceAttitudeProbeResult();
            result.Continued = false;
            result.Detail = string.IsNullOrWhiteSpace(result.Detail)
                ? "服务态度提醒已检测；安全策略禁止Bot自动点击“继续发送”"
                : result.Detail + "；安全策略禁止Bot自动点击“继续发送”";
            return result;
        }

        private static string RegexCompactPlatformGuardText(string value)
        {
            return string.Concat((value ?? string.Empty).Where(c => !char.IsWhiteSpace(c))).Trim();
        }
    }
}