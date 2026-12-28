using BotLib;
using Newtonsoft.Json;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Bot.ChromeNs
{
    public partial class QNRpa
    {
        private const uint WmMouseMove = 0x0200;
        private const uint WmLButtonDown = 0x0201;
        private const uint WmLButtonUp = 0x0202;
        private const int MkLButton = 0x0001;
        private const uint GaRoot = 2;
        private const uint CwpSkipInvisible = 0x0001;
        private const uint CwpSkipDisabled = 0x0002;
        private const uint CwpSkipTransparent = 0x0004;
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const uint TokenQuery = 0x0008;
        private const int TokenIntegrityLevel = 25;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SidAndAttributes
        {
            public IntPtr Sid;
            public int Attributes;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(NativePoint point);

        [DllImport("user32.dll")]
        private static extern IntPtr ChildWindowFromPointEx(IntPtr hwndParent, NativePoint point, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint point);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(
            IntPtr tokenHandle,
            int tokenInformationClass,
            IntPtr tokenInformation,
            int tokenInformationLength,
            out int returnLength);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint subAuthority);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>
        /// Preferred text-send pipeline. It never guesses an undocumented IMSDK API and never
        /// invokes the whole Qt split button. First try a send control exposed inside the injected
        /// web page, then a HWND-targeted left-button message at the already verified safe point,
        /// then a proven left/main-action UIA child, and only then retain the legacy physical
        /// coordinate fallback. The initial exact draft read is performed once; another exact read
        /// is required only after a physical action was actually attempted before falling back. A
        /// verified send action followed by a stable empty composer is accepted as
        /// a Qianniu submission even if the real-time seller echo is late/missing, so the same text
        /// is never re-written merely because transport evidence arrived late.
        /// </summary>
        private async Task<bool> TrySendTextNativeFirstAsync(
            string buyer, string text, DateTime sendStart, string shopKey, string watchdogId,
            Action manualReplyObserver, Func<bool> preSendGuard,
            Action<SendDeliveryWatchdog.CapturedPhysicalSend> recordPhysicalAttempt, CancellationToken cancellationToken)
        {

            // Compose the existing business/version guard with a last-moment
            // ShopKey + seller + TargetId + authoritative CDP + buyer check.
            // This guard is executed by the physical-send fence immediately before
            // the DOM/HWND/UIA action, not merely before AI generation.
            Func<bool> physicalSendGuard = () =>
            {
                if (preSendGuard != null && !preSendGuard()) return false;
                if (RuntimeShopCount() <= 1) return true;
                var currentShopKey = ResolveShopKey();
                if (!string.Equals(currentShopKey, shopKey, StringComparison.Ordinal))
                {
                    Log.Info("多客服物理发送边界拒绝：目标ShopKey已变化，禁止跨店发送。");
                    return false;
                }
                string identityReason;
                if (ActiveShopSessionRegistry.ValidateNativeSend(_qn, buyer, out identityReason))
                    return true;
                Log.Info("多客服物理发送边界拒绝：店铺/会话/买家证据已变化，禁止发送。reason=" + identityReason);
                return false;
            };
            if (!IsPreSendGuardSatisfied(physicalSendGuard, "原生发送开始")) return false;
            if (!await HasExpectedDraftFastAsync(text, 1000).ConfigureAwait(false))
            {
                if (LastSendWasDeferred) return false;
                SetSendFailure("原生发送前草稿确认", "输入框内容已变化或无法确认，已阻止发送；无法确认输入框仍为本次Bot完整草稿");
                return false;
            }

            if (await StopIfPlatformSendBlockedAsync(buyer, text, "发送前", shopKey).ConfigureAwait(false)) return false;
            if (manualReplyObserver != null) manualReplyObserver();

            // The CDP DOM path is a real send action, not a harmless probe. Validate the
            // authenticated ShopKey before capturing the physical client, then keep this
            // attempt pinned to that client instead of reading the mutable _qn.CDP again.
            if (!await VerifyShopIdentityBeforeSendAsync(shopKey).ConfigureAwait(false))
            {
                SetSendFailure("CDP页面发送前店铺身份确认", "当前千牛CDP登录身份已变化或无法验证，已阻止页面发送");
                return false;
            }

            var sourceClient = _qn == null ? null : _qn.CDP;
            if (!IsExpectedShopSessionCurrent(sourceClient, shopKey))
            {
                SetSendFailure("CDP页面发送前会话确认", "当前CDP会话不再拥有目标ShopKey，已阻止页面发送");
                return false;
            }

            SendDeliveryWatchdog.CapturedPhysicalSend domAttempt = null;
            var domTriggered = await TryTriggerSendViaCdpDomAsync(
                buyer, text, shopKey, watchdogId, sourceClient, physicalSendGuard,
                attempt => { domAttempt = attempt; recordPhysicalAttempt?.Invoke(attempt); }, cancellationToken).ConfigureAwait(false);
            if (!domTriggered && (LastSendWasCancelled || LastSendWasIndeterminate || LastSendWasDeferred)) return false;
            if (domTriggered)
            {
                if (await WaitForTextSubmissionAcceptedAsync(
                    buyer, text, sendStart, "CDP页面发送按钮", 1700, shopKey, domAttempt).ConfigureAwait(false))
                {
                    return true;
                }
                if (LastSendWasCancelled || LastSendWasIndeterminate || LastSendWasDeferred) return false;
                // Once a DOM click has been attempted, a changed source session is an
                // uncertain submission. Never fall through to HWND/UIA and risk a duplicate.
                if (!IsExpectedShopSessionCurrent(sourceClient, shopKey))
                {
                    SetSendIndeterminate("CDP页面发送后会话复核", "页面发送按钮已触发，但来源CDP会话随后变化；禁止重试，等待同店卖家回显核验");
                    return false;
                }

                if (!await HasExpectedDraftFastAsync(text, 800).ConfigureAwait(false))
                {
                    SetSendIndeterminate("CDP页面发送按钮后确认", "发送动作后草稿已不存在，但提交证据尚不完整；禁止重试，等待卖家回显核验");
                    return false;
                }
                bool lateEchoAccepted;
                if (TryStopForLateSellerEchoBeforeFallback(
                    buyer, text, sendStart, "CDP页面发送回退前", domAttempt, out lateEchoAccepted))
                    return lateEchoAccepted;
                if (!SendDeliveryWatchdog.TryResetRejectedPhysicalSend(domAttempt))
                {
                    SetSendIndeterminate("CDP页面未提交检查点撤销失败",
                        "发送动作后虽仍检测到原始草稿，但无法持久化本次未提交证明；禁止HWND/UIA回退");
                    return false;
                }
                ResetSendFailure();
            }

            if (!IsPreSendGuardSatisfied(physicalSendGuard, "原生发送切换前")) return false;

            if (!await VerifyShopIdentityBeforeSendAsync(shopKey).ConfigureAwait(false))
            {
                SetSendFailure("HWND发送前店铺身份确认", "当前CDP登录身份已变化，已阻止发送回退");
                return false;
            }
            if (!await RevalidateNativeFallbackDraftAsync(buyer, text, "HWND回退前确认").ConfigureAwait(false))
                return false;
            if (manualReplyObserver != null) manualReplyObserver();
            SendDeliveryWatchdog.CapturedPhysicalSend hwndAttempt = null;
            var hwndPosted = await RunUiActionAsync(
                () => TryPostSafeMainSendMouseMessage(
                    physicalSendGuard, buyer, text, shopKey, watchdogId, attempt => { hwndAttempt = attempt; recordPhysicalAttempt?.Invoke(attempt); },
                    cancellationToken),
                "发送按钮HWND安全消息",
                UiActionTimeoutMs).ConfigureAwait(false);
            if (!hwndPosted && (LastSendWasIndeterminate || LastSendWasCancelled || LastSendWasDeferred)) return false;
            if (hwndPosted)
            {
                if (await WaitForTextSubmissionAcceptedAsync(
                    buyer, text, sendStart, "发送按钮HWND安全消息", 1800, shopKey, hwndAttempt).ConfigureAwait(false))
                {
                    return true;
                }
                if (LastSendWasCancelled || LastSendWasIndeterminate || LastSendWasDeferred) return false;
                if (!await HasExpectedDraftFastAsync(text, 800).ConfigureAwait(false))
                {
                    SetSendIndeterminate("HWND安全消息后确认", "HWND发送动作后草稿已不存在，但提交证据尚不完整；禁止重试，等待卖家回显核验");
                    return false;
                }
                bool lateEchoAccepted;
                if (TryStopForLateSellerEchoBeforeFallback(
                    buyer, text, sendStart, "HWND发送回退前", hwndAttempt, out lateEchoAccepted))
                    return lateEchoAccepted;
                if (!SendDeliveryWatchdog.TryResetRejectedPhysicalSend(hwndAttempt))
                {
                    SetSendIndeterminate("HWND未提交检查点撤销失败",
                        "HWND动作后虽仍检测到原始草稿，但无法持久化本次未提交证明；禁止UIA回退");
                    return false;
                }
                ResetSendFailure();
            }

            if (!IsPreSendGuardSatisfied(physicalSendGuard, "安全UIA回退前")) return false;

            if (!await VerifyShopIdentityBeforeSendAsync(shopKey).ConfigureAwait(false))
            {
                SetSendFailure("UIA发送前店铺身份确认", "当前CDP登录身份已变化，已阻止发送回退");
                return false;
            }
            if (!await RevalidateNativeFallbackDraftAsync(buyer, text, "安全UIA回退前确认").ConfigureAwait(false))
                return false;
            if (manualReplyObserver != null) manualReplyObserver();
            SendDeliveryWatchdog.CapturedPhysicalSend uiaAttempt = null;
            var safeUiaInvoked = await RunUiActionAsync(
                () => TryInvokeCachedSendButtonNow(physicalSendGuard, currentShopKey =>
                {
                    SendDeliveryWatchdog.CapturedPhysicalSend captured;
                    if (!string.Equals(currentShopKey, shopKey, StringComparison.Ordinal)
                        || !SendDeliveryWatchdog.TryCapturePhysicalSendStarted(
                            SellerNick, buyer, text, shopKey, watchdogId, out captured))
                        return false;
                    uiaAttempt = captured;
                    recordPhysicalAttempt?.Invoke(captured);
                    return true;
                }, cancellationToken, () => uiaAttempt),
                "发送按钮左侧UIA安全调用（原生前置）",
                UiActionTimeoutMs).ConfigureAwait(false);
            if (!safeUiaInvoked && (LastSendWasIndeterminate || LastSendWasCancelled || LastSendWasDeferred)) return false;
            if (safeUiaInvoked)
            {
                if (await WaitForTextSubmissionAcceptedAsync(
                    buyer, text, sendStart, "发送按钮左侧UIA安全调用（原生前置）", 1800, shopKey, uiaAttempt).ConfigureAwait(false))
                {
                    return true;
                }
                if (LastSendWasCancelled || LastSendWasIndeterminate || LastSendWasDeferred) return false;
                if (!await HasExpectedDraftFastAsync(text, 800).ConfigureAwait(false))
                {
                    SetSendIndeterminate("安全UIA调用后确认", "UIA发送动作后草稿已不存在，但提交证据尚不完整；禁止重试，等待卖家回显核验");
                    return false;
                }
                bool lateEchoAccepted;
                if (TryStopForLateSellerEchoBeforeFallback(
                    buyer, text, sendStart, "原生UIA发送回退前", uiaAttempt, out lateEchoAccepted))
                    return lateEchoAccepted;
                if (!SendDeliveryWatchdog.TryResetRejectedPhysicalSend(uiaAttempt))
                {
                    SetSendIndeterminate("UIA未提交检查点撤销失败",
                        "UIA动作后虽仍检测到原始草稿，但无法持久化本次未提交证明；禁止兼容UIA回退");
                    return false;
                }
                ResetSendFailure();
            }

            if (!IsPreSendGuardSatisfied(physicalSendGuard, "物理/UIA兼容回退前")) return false;
            if (!await VerifyShopIdentityBeforeSendAsync(shopKey).ConfigureAwait(false))
            {
                SetSendFailure("兼容发送前店铺身份确认", "当前CDP登录身份已变化，已阻止发送回退");
                return false;
            }
            if (!await RevalidateNativeFallbackDraftAsync(buyer, text, "物理/UIA兼容回退前确认").ConfigureAwait(false))
                return false;
            if (manualReplyObserver != null) manualReplyObserver();
            var uiResult = await TrySendTextViaUiaAsync(
                buyer, text, sendStart, shopKey, watchdogId, manualReplyObserver, physicalSendGuard, recordPhysicalAttempt, cancellationToken).ConfigureAwait(false);
            if (uiResult) return true;
            if (LastSendWasCancelled || LastSendWasIndeterminate || LastSendWasDeferred) return false;
            if (await StopIfPlatformSendBlockedAsync(buyer, text, "UIA发送后", shopKey).ConfigureAwait(false)) return false;

            if (!await HasExpectedDraftFastAsync(text, 650).ConfigureAwait(false))
            {
                // No captured compatibility action can prove this transition; keep it pending.
                SetSendIndeterminate("UIA兼容发送后提交确认", "发送动作后输入框已不再包含本次草稿，但未取得回显/提交确认；禁止重试");
            }

            if (_lastSendButtonCoordinateClickRejected)
            {
                LogInputIntegrityDiagnostic("物理坐标发送被系统拒绝");
            }
            return false;
        }

        private async Task<bool> RevalidateNativeFallbackDraftAsync(string buyer, string text, string stage)
        {
            // A previous no-dispatch result says nothing about edits or navigation
            // while we waited for identity validation or earlier send actions.
            if (!await VerifyCurrentBuyerWithoutNavigationAsync(buyer, stage).ConfigureAwait(false))
                return false;
            if (await HasExpectedDraftFastAsync(text, 800).ConfigureAwait(false))
                return true;
            if (!LastSendWasDeferred)
                SetSendCancellation(stage, "输入框已变化或无法确认目标草稿，禁止发送回退");
            return false;
        }

        private bool TryStopForLateSellerEchoBeforeFallback(
            string buyer, string text, DateTime sendStart, string stage,
            SendDeliveryWatchdog.CapturedPhysicalSend attempt, out bool accepted)
        {
            accepted = false;
            try
            {
                if (TryAcceptCapturedSellerDelivery(attempt, buyer, stage))
                {
                    accepted = true;
                    return true;
                }
                if (_qn == null || !_qn.HasRecentBotEcho(buyer, text, sendStart))
                    return false;
                SetSendIndeterminate(stage, "迟到卖家回显无法关联到本次物理发送，禁止继续物理回退");
                return true;
            }
            catch (Exception ex)
            {
                SetSendIndeterminate(stage ?? "发送回退前复核",
                    "无法完成迟到卖家回显复核，禁止继续物理回退: " + ex.GetType().Name);
                return true;
            }
        }

        private bool IsExpectedShopSessionCurrent(CDPClient sourceClient, string expectedShopKey)
        {
            expectedShopKey = (expectedShopKey ?? string.Empty).Trim();
            var server = MyWebSocketServer.WSocketSvrInst;
            return expectedShopKey.Length > 0
                && _qn != null
                && sourceClient != null
                && ReferenceEquals(_qn.CDP, sourceClient)
                && !sourceClient.IsInvalidated
                && !sourceClient.IsShopIdentityRetired
                && string.Equals(sourceClient.ShopKey, expectedShopKey, StringComparison.Ordinal)
                && server != null
                && server.IsAuthoritativeShopSession(expectedShopKey, sourceClient.SessionId);
        }

        private async Task<bool> TryTriggerSendViaCdpDomAsync(
            string buyer, string answer, string shopKey, string watchdogId,
            CDPClient sourceClient, Func<bool> preSendGuard,
            Action<SendDeliveryWatchdog.CapturedPhysicalSend> recordAttempt, CancellationToken cancellationToken)
        {
            if (!IsExpectedShopSessionCurrent(sourceClient, shopKey)) return false;
            SendDeliveryWatchdog.CapturedPhysicalSend physicalAttempt = null;
            var fence = CreatePhysicalSendFence(preSendGuard, "CDP页面发送", captureAttempt: currentShopKey =>
            {
                SendDeliveryWatchdog.CapturedPhysicalSend captured;
                if (!string.Equals(currentShopKey, shopKey, StringComparison.Ordinal)
                    || !SendDeliveryWatchdog.TryCapturePhysicalSendStarted(
                        SellerNick, buyer, answer, shopKey, watchdogId, out captured))
                    return false;
                physicalAttempt = captured;
                recordAttempt(captured);
                return true;
            });
            if (fence == null) return false;
            const string expression = @"(function(){
  try {
    var norm=function(v){return String(v||'').replace(/\s+/g,' ').trim();};
    var lower=function(v){return norm(v).toLowerCase();};
    var isSend=function(v){var s=norm(v);return s==='发送'||s==='發送'||s.toLowerCase()==='send';};
    var bad=function(el){var s=lower((el.id||'')+' '+(el.className||'')+' '+(el.getAttribute&&el.getAttribute('aria-label')||'')+' '+(el.getAttribute&&el.getAttribute('title')||''));return /arrow|dropdown|drop-down|menu|more|chevron|downbutton|下拉|展开/.test(s);};
    var visible=function(el){if(!el||!el.getBoundingClientRect)return false;var r=el.getBoundingClientRect();var st=window.getComputedStyle?getComputedStyle(el):null;return r.width>=18&&r.height>=14&&(!st||st.display!=='none'&&st.visibility!=='hidden'&&Number(st.opacity||1)>0);};
    var nodes=document.querySelectorAll('button,[role=button],[aria-label],[title],a,input[type=button],input[type=submit]');
    var hits=[];
    for(var i=0;i<nodes.length;i++){
      var el=nodes[i]; if(bad(el)||!visible(el))continue;
      var label=norm((el.getAttribute&&el.getAttribute('aria-label'))||'')||norm((el.getAttribute&&el.getAttribute('title'))||'')||norm(el.value)||norm(el.innerText)||norm(el.textContent);
      if(!isSend(label))continue;
      var r=el.getBoundingClientRect(); hits.push({el:el,score:(r.top*10000+r.left),label:label,rect:[Math.round(r.left),Math.round(r.top),Math.round(r.width),Math.round(r.height)]});
    }
    if(!hits.length)return '__QNBOT_DOM_SEND__:not_found';
    hits.sort(function(a,b){return b.score-a.score;});
    var hit=hits[0], el=hit.el;
    try{el.focus&&el.focus({preventScroll:true});}catch(_e){}
    try{el.dispatchEvent(new MouseEvent('mousedown',{bubbles:true,cancelable:true,view:window,button:0}));}catch(_e){}
    try{el.dispatchEvent(new MouseEvent('mouseup',{bubbles:true,cancelable:true,view:window,button:0}));}catch(_e){}
    if(typeof el.click==='function')el.click();else el.dispatchEvent(new MouseEvent('click',{bubbles:true,cancelable:true,view:window,button:0}));
    return '__QNBOT_DOM_SEND__:clicked:'+hit.label+':'+hit.rect.join(',');
  } catch(e) { return '__QNBOT_DOM_SEND__:error:'+String(e&&e.message||e); }
})()";

            try
            {
                var response = await sourceClient.EvaluatePinnedSendExpressionAsync(
                    expression, "发送当前草稿-CDP页面安全按钮", dispatch =>
                    {
                        if (!IsExpectedShopSessionCurrent(sourceClient, shopKey)) return false;
                        if (cancellationToken.IsCancellationRequested) return false;
                        // The corpus fence and checkpoint may both outlive cancellation.
                        // A skipped socket action leaves CDP's issued flag false, so its
                        // existing explicit rejection path retires the exact checkpoint.
                        return fence(() =>
                        {
                            if (!cancellationToken.IsCancellationRequested) dispatch();
                        });
                    }).ConfigureAwait(false);
                response = response ?? string.Empty;
                if (response.IndexOf("__QNBOT_DOM_SEND__:clicked:", StringComparison.Ordinal) >= 0)
                {
                    Log.Info("已触发CDP页面内可验证发送按钮: seller=" + SellerNick
                        + ", buyer=" + buyer + ", response=" + ShortNative(response, 220));
                    return true;
                }
                if (response == "__QNBOT_SEND_FENCE_REJECTED__")
                {
                    // A transport-side rejection can occur after the exact
                    // checkpoint was persisted, without issuing the CDP command.
                    if (physicalAttempt != null && !SendDeliveryWatchdog.TryCancelRejectedPhysicalSend(physicalAttempt))
                    {
                        SetSendIndeterminate("CDP未投递检查点撤销失败", "未能撤销物理发送检查点，禁止自动重试");
                        return false;
                    }
                    SetSendCancellation("CDP发送版本复核", "知识或会话已变更，禁止发送和自动重试");
                    return false;
                }
                if (response.IndexOf("__QNBOT_DOM_SEND__:not_found", StringComparison.Ordinal) < 0)
                {
                    SetSendIndeterminate("CDP页面发送结果不确定", "未取得明确未点击证据，禁止回退或重复发送");
                    return false;
                }
                if (!SendDeliveryWatchdog.TryResetRejectedPhysicalSend(physicalAttempt))
                {
                    SetSendIndeterminate("CDP页面未点击检查点撤销失败",
                        "页面明确未发现发送按钮，但无法持久化撤销物理尝试标记；禁止继续HWND/UIA回退");
                    return false;
                }
                Log.Info("CDP页面未发现可验证的独立发送按钮，已持久化撤销未发生的物理尝试标记并继续HWND/UIA安全链路: seller="
                    + SellerNick + ", buyer=" + buyer + ", response=" + ShortNative(response, 180));
            }
            catch (Exception ex)
            {
                SetSendIndeterminate("CDP页面发送异常", "发送状态无法确认，禁止回退：" + ex.Message);
            }
            return false;
        }

        private bool TryPostSafeMainSendMouseMessage(
            Func<bool> preSendGuard, string buyer, string answer, string shopKey, string watchdogId,
            Action<SendDeliveryWatchdog.CapturedPhysicalSend> recordAttempt, CancellationToken cancellationToken)
        {
            if (_sendMessageButton == null && _sendMessageButtonRect.IsEmpty) return false;
            // Give the exact ShopId/session recovery path a chance before consulting
            // the cached seller->Desk mapping; otherwise a missing cache prevents recovery.
            if (!EnsureSellerDeskBinding(false)) return false;
            var desk = ResolveSellerDesk();
            if (desk == null) return false;

            desk.BringTop();
            Thread.Sleep(100);

            var rect = _sendMessageButtonRect;
            if ((rect.Width <= 0 || rect.Height <= 0) && _sendMessageButton != null)
            {
                try { rect = _sendMessageButton.BoundingRectangle; } catch { }
            }
            if (rect.Width <= 0 || rect.Height <= 0) return false;

            var arrowGuard = Math.Max(18, Math.Min(30, rect.Width / 3));
            var mainWidth = rect.Width - arrowGuard;
            if (mainWidth < 16) return false;
            var screenPoint = new NativePoint
            {
                X = rect.Left + Math.Max(8, Math.Min(mainWidth / 2, mainWidth - 8)),
                Y = rect.Top + rect.Height / 2
            };

            var expectedPid = unchecked((uint)desk.ProcessId);
            var expectedRoot = new IntPtr(desk.Hwnd.Handle);
            if (expectedPid == 0 || expectedRoot == IntPtr.Zero) return false;

            uint rootPid;
            GetWindowThreadProcessId(expectedRoot, out rootPid);
            if (rootPid == 0 || rootPid != expectedPid)
            {
                SetSendFailure("HWND安全发送", "当前卖家根窗口进程归属已漂移，拒绝发送");
                Log.Info("HWND安全发送已阻止卖家根窗口进程漂移: seller=" + SellerNick
                    + ", expectedPid=" + expectedPid + ", rootPid=" + rootPid
                    + ", expectedRoot=" + expectedRoot);
                return false;
            }

            var target = WindowFromPoint(screenPoint);
            var root = target == IntPtr.Zero ? IntPtr.Zero : GetAncestor(target, GaRoot);
            if (root == IntPtr.Zero && target != IntPtr.Zero) root = target;

            // Production 1.1.1192 evidence showed WindowFromPoint can be intercepted by an
            // unrelated overlay even while the verified Qianniu seller root and UIA send-button
            // rectangle are correct. Do not weaken the cross-root check. Instead, resolve the same
            // already-verified safe point strictly inside expectedRoot and then re-prove the root.
            if (target == IntPtr.Zero || root != expectedRoot)
            {
                var outsideTarget = target;
                var outsideRoot = root;
                var constrained = ResolveTargetInsideVerifiedSellerRoot(expectedRoot, screenPoint);
                var constrainedRoot = constrained == IntPtr.Zero ? IntPtr.Zero : GetAncestor(constrained, GaRoot);
                if (constrainedRoot == IntPtr.Zero && constrained != IntPtr.Zero) constrainedRoot = constrained;
                if (constrained != IntPtr.Zero && constrainedRoot == expectedRoot)
                {
                    target = constrained;
                    root = constrainedRoot;
                    Log.Info("HWND安全发送已绕过外部覆盖窗口并在已验证卖家根内重新解析安全点: seller="
                        + SellerNick + ", expectedRoot=" + expectedRoot + ", outsideTarget=" + outsideTarget
                        + ", outsideRoot=" + outsideRoot + ", resolvedTarget=" + target);
                }
            }

            if (target == IntPtr.Zero) return false;
            if (root != expectedRoot)
            {
                uint rejectedPid;
                GetWindowThreadProcessId(target, out rejectedPid);
                SetSendFailure("HWND安全发送", "安全点不属于当前已验证卖家根窗口，拒绝向未知窗口投递点击");
                Log.Info("HWND安全发送已阻止跨根窗口点击: seller=" + SellerNick
                    + ", targetPid=" + rejectedPid + ", expectedRoot=" + expectedRoot + ", actualRoot=" + root);
                return false;
            }

            uint targetPid;
            GetWindowThreadProcessId(target, out targetPid);
            if (targetPid == 0)
            {
                Log.Info("HWND安全发送无法读取安全点进程，已拒绝: seller=" + SellerNick
                    + ", expectedRoot=" + expectedRoot + ", target=" + target);
                return false;
            }
            if (targetPid != expectedPid)
            {
                Log.Info("HWND安全发送已验证千牛辅助进程子窗口: seller=" + SellerNick
                    + ", mainPid=" + expectedPid + ", helperPid=" + targetPid
                    + ", verifiedRoot=" + expectedRoot + ", target=" + target);
            }

            var clientPoint = screenPoint;
            if (!ScreenToClient(target, ref clientPoint))
            {
                Log.Info("HWND安全发送 ScreenToClient 失败: win32=" + Marshal.GetLastWin32Error());
                return false;
            }
            var lParam = new IntPtr((clientPoint.Y << 16) | (clientPoint.X & 0xffff));
            bool moved = false, down = false, up = false;
            int error = 0;
            SendDeliveryWatchdog.CapturedPhysicalSend physicalAttempt = null;
            if (!DispatchPhysicalSend(preSendGuard, "HWND安全发送", () =>
            {
                moved = PostMessage(target, WmMouseMove, IntPtr.Zero, lParam);
                down = PostMessage(target, WmLButtonDown, new IntPtr(MkLButton), lParam);
                up = PostMessage(target, WmLButtonUp, IntPtr.Zero, lParam);
                error = Marshal.GetLastWin32Error();
            }, captureAttempt: currentShopKey =>
            {
                SendDeliveryWatchdog.CapturedPhysicalSend captured;
                if (!string.Equals(currentShopKey, shopKey, StringComparison.Ordinal)
                    || !SendDeliveryWatchdog.TryCapturePhysicalSendStarted(
                        SellerNick, buyer, answer, shopKey, watchdogId, out captured))
                    return false;
                physicalAttempt = captured;
                recordAttempt(captured);
                return true;
            }, cancellationToken: cancellationToken, getPhysicalAttempt: () => physicalAttempt)) return false;
            if (!down || !up)
            {
                if (down || up)
                    SetSendIndeterminate("HWND部分投递", "发送鼠标动作部分已投递，禁止回退重复发送");
                else if (!SendDeliveryWatchdog.TryResetRejectedPhysicalSend(physicalAttempt))
                    SetSendIndeterminate("HWND未投递检查点撤销失败",
                        "Windows明确拒绝鼠标投递，但无法持久化撤销物理尝试标记；禁止UIA回退");
                Log.Info("HWND安全发送被Windows拒绝/失败: seller=" + SellerNick
                    + ", target=" + target + ", moved=" + moved + ", down=" + down + ", up=" + up
                    + ", win32=" + error + ", integrity=" + DescribeInputIntegrity(desk.ProcessId));
                return false;
            }

            Log.Info("已向当前卖家千牛左侧主发送安全点投递HWND鼠标消息: seller=" + SellerNick
                + ", target=" + target + ", targetPid=" + targetPid
                + ", point=" + screenPoint.X + "," + screenPoint.Y
                + ", arrowGuard=" + arrowGuard);
            return true;
        }

        private static IntPtr ResolveTargetInsideVerifiedSellerRoot(IntPtr expectedRoot, NativePoint screenPoint)
        {
            if (expectedRoot == IntPtr.Zero) return IntPtr.Zero;
            const uint flags = CwpSkipInvisible | CwpSkipDisabled | CwpSkipTransparent;
            var current = expectedRoot;
            for (var depth = 0; depth < 10; depth++)
            {
                var local = screenPoint;
                if (!ScreenToClient(current, ref local)) break;
                var child = ChildWindowFromPointEx(current, local, flags);
                if (child == IntPtr.Zero || child == current) break;
                current = child;
            }
            return current;
        }

        private void LogInputIntegrityDiagnostic(string reason)
        {
            try
            {
                var desk = ResolveSellerDesk();
                var detail = desk == null ? "sellerDesk=missing" : DescribeInputIntegrity(desk.ProcessId);
                Log.Info("Windows输入权限诊断: reason=" + reason + ", seller=" + SellerNick + ", " + detail);
            }
            catch (Exception ex)
            {
                Log.Info("Windows输入权限诊断失败: " + ex.Message);
            }
        }

        private static string DescribeInputIntegrity(int targetPid)
        {
            var bot = ReadIntegrityLevel(Process.GetCurrentProcess().Id);
            var qn = ReadIntegrityLevel(targetPid);
            var mismatch = bot.Rid > 0 && qn.Rid > 0 && bot.Rid < qn.Rid;
            return "Bot=" + bot.Name + "(" + bot.Rid + ")"
                + ", Qianniu=" + qn.Name + "(" + qn.Rid + ")"
                + ", targetHigherIntegrity=" + mismatch;
        }

        private sealed class IntegrityInfo
        {
            public int Rid;
            public string Name = "Unknown";
        }

        private static IntegrityInfo ReadIntegrityLevel(int pid)
        {
            IntPtr process = IntPtr.Zero;
            IntPtr token = IntPtr.Zero;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                process = OpenProcess(ProcessQueryLimitedInformation, false, unchecked((uint)pid));
                if (process == IntPtr.Zero) return new IntegrityInfo { Name = "OpenProcessDenied" };
                if (!OpenProcessToken(process, TokenQuery, out token))
                    return new IntegrityInfo { Name = "OpenTokenDenied" };

                int length;
                GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out length);
                if (length <= 0) return new IntegrityInfo();
                buffer = Marshal.AllocHGlobal(length);
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, length, out length))
                    return new IntegrityInfo();

                var label = (SidAndAttributes)Marshal.PtrToStructure(buffer, typeof(SidAndAttributes));
                if (label.Sid == IntPtr.Zero) return new IntegrityInfo();
                var countPtr = GetSidSubAuthorityCount(label.Sid);
                if (countPtr == IntPtr.Zero) return new IntegrityInfo();
                var count = Marshal.ReadByte(countPtr);
                if (count == 0) return new IntegrityInfo();
                var ridPtr = GetSidSubAuthority(label.Sid, (uint)(count - 1));
                if (ridPtr == IntPtr.Zero) return new IntegrityInfo();
                var rid = Marshal.ReadInt32(ridPtr);
                return new IntegrityInfo { Rid = rid, Name = IntegrityName(rid) };
            }
            catch (Exception ex)
            {
                return new IntegrityInfo { Name = "Error:" + ex.GetType().Name };
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                if (token != IntPtr.Zero) CloseHandle(token);
                if (process != IntPtr.Zero) CloseHandle(process);
            }
        }

        private static string IntegrityName(int rid)
        {
            if (rid >= 0x4000) return "System";
            if (rid >= 0x3000) return "High";
            if (rid >= 0x2000) return "Medium";
            if (rid >= 0x1000) return "Low";
            return "Untrusted";
        }

        private static string ShortNative(string value, int max)
        {
            value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return value.Length <= max ? value : value.Substring(0, max) + "...";
        }
    }
}
