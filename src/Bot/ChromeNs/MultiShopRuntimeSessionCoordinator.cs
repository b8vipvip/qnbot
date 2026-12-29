using Bot.AssistWindow;
using Bot.AssistWindow.Widget;
using Bot.AssistWindow.Widget.Robot;
using Bot.Automation.ChatDeskNs;
using Bot.ShopScope;
using BotLib;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Bot
{
    public partial class App
    {
        private readonly object _multiShopRuntimeSessionBootstrap =
            ChromeNs.MultiShopRuntimeSessionCoordinator.InitializeForApp();
    }
}

namespace Bot.ChromeNs
{
    internal static class MultiShopRuntimeSessionCoordinator
    {
        private sealed class ActiveShopProbe
        {
            public QN Qn { get; set; }
            public string Seller { get; set; }
            public string TargetId { get; set; }
            public string Buyer { get; set; }
            public string SessionId { get; set; }
            public bool Focused { get; set; }
            public bool Visible { get; set; }
            public bool LoginIdPresent { get; set; }
            public bool ConversationIdPresent { get; set; }
            public string DocumentReadyState { get; set; }
        }

        private static readonly ConditionalWeakTable<QN, object> Subscribed = new ConditionalWeakTable<QN, object>();
        private static readonly object SubscriptionSync = new object();
        private static Timer _timer;
        private static int _started;
        private static int _probeRunning;
        private static int _refreshRunning;
        private static DateTime _lastProbeStartedUtc = DateTime.MinValue;

        public static object InitializeForApp()
        {
            Start();
            return new object();
        }

        public static void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0) return;
            _timer = new Timer(_ => Refresh(), null, 300, 400);
            Log.Info("多店铺运行时会话协调器已启动：活动店铺由聚焦千牛WebView仲裁。");
        }

        internal static bool EnsureShopBinding(ShopContext shop)
        {
            if (shop == null || string.IsNullOrWhiteSpace(shop.ShopId)) return false;
            // DisplayName is presentation data and may differ from Nick or be
            // shared by several shops. Resolve the exact persisted ShopId instead
            // of selecting an arbitrary QN instance by a display string.
            var qn = ShopContextLocator.FindConnectedQnByShopId(shop.ShopId);
            if (qn == null || qn.Rpa == null || !ActiveShopSessionRegistry.IsActive(qn)) return false;
            var ok = qn.Rpa.EnsureSellerDeskBinding(true);
            SyncAttachedUi(qn);
            return ok;
        }

        private static void Refresh()
        {
            // Timer callbacks may overlap when one shop's CDP/UI binding is slow.
            // Only one coordinator pass may enumerate and rebind the shared QN set.
            if (Interlocked.CompareExchange(ref _refreshRunning, 1, 0) != 0) return;
            try
            {
                var snapshot = QN.GetRuntimeSafetySnapshot().Where(x => x != null).ToList();
                foreach (var qn in snapshot)
                {
                    try
                    {
                        lock (SubscriptionSync)
                        {
                            object marker;
                            if (!Subscribed.TryGetValue(qn, out marker))
                            {
                                try
                                {
                                    Subscribe(qn);
                                    Subscribed.Add(qn, new object());
                                }
                                catch
                                {
                                    Unsubscribe(qn);
                                    throw;
                                }
                            }
                        }
                        var seller = Seller(qn);
                        var shopId = ShopId(qn);
                        var desk = DeskSellerBindingRegistry.FindSellerDeskByShopId(seller, shopId);
                        if (qn.Rpa != null && ActiveShopSessionRegistry.IsActive(qn)
                            && (desk == null || DeskSellerBindingRegistry.IsSellerForDeskByShopId(desk, seller, shopId)))
                            qn.Rpa.EnsureSellerDeskBinding();
                        SyncAttachedUi(qn);
                    }
                    catch (Exception ex)
                    {
                        Log.ErrorWithMaxCount("单个千牛会话多店铺协调失败，继续处理其他店铺：" + ex.Message, 10);
                    }
                }

                // Legacy status/init code can still assign CurQN while refreshing a background
                // seller. Reassert the independently arbitrated seller on every coordinator tick.
                try { ActiveShopSessionRegistry.ReassertCurrent("runtime-refresh"); }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("重新确认活动店铺失败：" + ex.Message, 10);
                }
                try { QueueActiveShopProbe(snapshot); }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("排队活动店铺探测失败：" + ex.Message, 10);
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("刷新多店铺运行时会话失败: " + ex.Message, 10);
            }
            finally
            {
                Interlocked.Exchange(ref _refreshRunning, 0);
            }
        }

        private static void QueueActiveShopProbe(IList<QN> snapshot)
        {
            if (snapshot == null || snapshot.Count == 0) return;
            // Focus proof remains valid for five seconds; probing every 900ms needlessly
            // competes with message/history CDP calls on the same serialized WebSocket lane.
            if ((DateTime.UtcNow - _lastProbeStartedUtc).TotalMilliseconds < 2500) return;
            if (Interlocked.CompareExchange(ref _probeRunning, 1, 0) != 0) return;
            _lastProbeStartedUtc = DateTime.UtcNow;
            Task.Run(async () =>
            {
                try { await ProbeActiveShopAsync(snapshot).ConfigureAwait(false); }
                catch (Exception ex) { Log.ErrorWithMaxCount("活动店铺WebView探测失败: " + ex.Message, 20); }
                finally { Interlocked.Exchange(ref _probeRunning, 0); }
            });
        }

        private static async Task ProbeActiveShopAsync(IList<QN> qns)
        {
            var eligibleQns = qns.Where(x => x != null && x.CDP != null && !string.IsNullOrWhiteSpace(Seller(x))).ToArray();
            if (eligibleQns.Length == 0)
            {
                Log.ErrorWithMaxCount("活动店铺WebView探测诊断: status=no_cdp_candidates, runtimeQnCount="
                    + (qns == null ? 0 : qns.Count), 20);
                return;
            }
            var results = await Task.WhenAll(eligibleQns.Select(ProbeOneAsync)).ConfigureAwait(false);
            var identityMatched = results.Where(x => x != null).ToList();
            var probes = identityMatched.Where(x => x.Visible && x.Focused).ToList();

            if (probes.Count == 1)
            {
                var probe = probes[0];
                if (ActiveShopSessionRegistry.ActivateFromFocusedWebView(
                    probe.Qn, probe.SessionId, probe.TargetId, probe.Buyer, "document.hasFocus+visibility"))
                    EnsureQn(probe.Qn, true);
                else
                    LogProbeDiagnostic("activation_rejected", probe.Qn, probe.SessionId,
                        "targetIdPresent=" + (probe.TargetId.Length > 0));
            }
            else if (probes.Count > 1)
            {
                Log.ErrorWithMaxCount("活动店铺WebView探测诊断: status=multiple_focused_candidates, "
                    + "identityMatchedCount=" + identityMatched.Count + ", focusedVisibleCount=" + probes.Count
                    + "; 保持上一次活动店铺，避免串店。", 20);
            }
            else
            {
                Log.ErrorWithMaxCount("活动店铺WebView探测诊断: status=no_unique_focused_visible_webview, "
                    + "eligibleCount=" + eligibleQns.Length + ", identityMatchedCount=" + identityMatched.Count
                    + ", focusedVisibleCount=0; 具体身份阻断原因见同一时段的 probe status 日志。", 20);
            }
            ActiveShopSessionRegistry.ReassertCurrent("webview-probe-complete");
        }

        private static async Task<ActiveShopProbe> ProbeOneAsync(QN qn)
        {
            try
            {
                var expectedSeller = Seller(qn);
                var expectedTargetId = qn.Seller == null ? string.Empty : (qn.Seller.TargetId ?? string.Empty).Trim();
                var cdp = qn.CDP;
                if (cdp == null)
                {
                    LogProbeDiagnostic("cdp_unavailable", qn, string.Empty, "identityMatched=false");
                    return null;
                }
                if (string.IsNullOrWhiteSpace(cdp.SessionId))
                {
                    LogProbeDiagnostic("cdp_session_missing", qn, string.Empty, "identityMatched=false");
                    return null;
                }
                var sessionId = cdp.SessionId;
                const string expression = "(function(){try{var l=(window._vs&&window._vs.loginID)?window._vs.loginID:null;var c=(window._vs&&window._vs.conversationID)?window._vs.conversationID:(window._conversationId||null);var nick=l&&l.nick?String(l.nick):'';var tid=l&&(l.targetId||l.targetid)?String(l.targetId||l.targetid):'';return {sellerNick:nick,targetId:tid,buyerNick:c&&c.nick?String(c.nick):'',loginIdPresent:!!l,loginIdType:typeof l,loginNickPresent:!!nick,targetIdPresent:!!tid,conversationIdPresent:!!c,focused:!!(document.hasFocus&&document.hasFocus()),hidden:!!document.hidden,visibilityState:String(document.visibilityState||''),documentReadyState:String(document.readyState||'')};}catch(e){return {errorType:(e&&e.name)?String(e.name):'Error'}}})()";
                var raw = await cdp.EvaluatePhysicalPageIdentityExpressionAsync(expression, "ActiveShopWebViewProbe").ConfigureAwait(false);
                if (string.Equals(raw, CDPClient.OpportunisticProbeGateBusy, StringComparison.Ordinal))
                {
                    LogProbeDiagnostic("probe_deferred_gate_busy", qn, sessionId, "probeSkipped=true, businessLaneUnblocked=true");
                    return null;
                }
                if (string.IsNullOrWhiteSpace(raw))
                {
                    LogProbeDiagnostic("empty_probe_result", qn, sessionId, "identityMatched=false");
                    return null;
                }
                var jo = JObject.Parse(raw);
                var seller = Convert.ToString(jo["sellerNick"] ?? string.Empty).Trim();
                var targetId = Convert.ToString(jo["targetId"] ?? string.Empty).Trim();
                var buyer = Convert.ToString(jo["buyerNick"] ?? string.Empty).Trim();
                var focused = jo.Value<bool?>("focused") == true;
                var hidden = jo.Value<bool?>("hidden") == true;
                var visibility = Convert.ToString(jo["visibilityState"] ?? string.Empty).Trim();
                var visible = !hidden && !string.Equals(visibility, "hidden", StringComparison.OrdinalIgnoreCase);
                var loginIdPresent = jo.Value<bool?>("loginIdPresent") == true;
                var conversationIdPresent = jo.Value<bool?>("conversationIdPresent") == true;
                var readyState = Convert.ToString(jo["documentReadyState"] ?? string.Empty).Trim();

                if (seller.Length == 0)
                {
                    LogProbeDiagnostic("seller_identity_missing", qn, sessionId,
                        "loginIdPresent=" + loginIdPresent + ", loginIdType="
                        + Convert.ToString(jo["loginIdType"] ?? "unknown") + ", documentReadyState=" + readyState);
                    return null;
                }
                if (!string.Equals(seller, expectedSeller, StringComparison.Ordinal))
                {
                    LogProbeDiagnostic("seller_identity_mismatch", qn, sessionId,
                        "expectedSellerRef=" + MyWebSocketServer.RuntimeAcceptanceDiagnosticRef("seller", expectedSeller)
                        + ", actualSellerRef=" + MyWebSocketServer.RuntimeAcceptanceDiagnosticRef("seller", seller));
                    return null;
                }
                if (expectedTargetId.Length > 0
                    && (targetId.Length == 0
                        || !string.Equals(expectedTargetId, targetId, StringComparison.Ordinal)))
                {
                    LogProbeDiagnostic("target_id_mismatch", qn, sessionId,
                        "expectedTargetPresent=true, actualTargetPresent=" + (targetId.Length > 0));
                    return null;
                }
                if (!focused || !visible)
                    LogProbeDiagnostic("webview_not_foreground", qn, sessionId,
                        "focused=" + focused + ", visible=" + visible + ", hidden=" + hidden
                        + ", visibilityState=" + visibility + ", documentReadyState=" + readyState
                        + ", loginIdPresent=" + loginIdPresent + ", conversationIdPresent=" + conversationIdPresent);
                return new ActiveShopProbe
                {
                    Qn = qn, Seller = seller, TargetId = targetId, Buyer = buyer,
                    SessionId = sessionId, Focused = focused, Visible = visible,
                    LoginIdPresent = loginIdPresent, ConversationIdPresent = conversationIdPresent,
                    DocumentReadyState = readyState
                };
            }
            catch (Exception ex)
            {
                LogProbeDiagnostic("probe_exception", qn,
                    qn == null || qn.CDP == null ? string.Empty : qn.CDP.SessionId,
                    "errorType=" + ex.GetType().Name);
                return null;
            }
        }

        private static void LogProbeDiagnostic(string status, QN qn, string sessionId, string detail)
        {
            var seller = Seller(qn);
            Log.ErrorWithMaxCount("活动店铺WebView探测诊断: status=" + (status ?? "unknown")
                + ", sellerRef=" + MyWebSocketServer.RuntimeAcceptanceDiagnosticRef("seller", seller)
                + ", sessionRef=" + MyWebSocketServer.RuntimeAcceptanceDiagnosticRef("session", sessionId)
                + ", " + (detail ?? string.Empty), 20);
        }

        private static void Subscribe(QN qn)
        {
            qn.EvSellerSwitched += Qn_EvSellerSwitched;
            qn.EvBuyerSwitched += Qn_EvBuyerSwitched;
            qn.EvRecieveNewMessage += Qn_EvRecieveNewMessage;
            Log.Info("已订阅店铺运行时会话: seller=" + Seller(qn));
        }

        private static void Unsubscribe(QN qn)
        {
            if (qn == null) return;
            try { qn.EvRecieveNewMessage -= Qn_EvRecieveNewMessage; } catch { }
            try { qn.EvBuyerSwitched -= Qn_EvBuyerSwitched; } catch { }
            try { qn.EvSellerSwitched -= Qn_EvSellerSwitched; } catch { }
        }

        private static void Qn_EvSellerSwitched(object sender, SellerSwitchedEventArgs e)
        {
            var qn = sender as QN;
            // A programmatic openChat can also emit onChatDlgActive. It is not foreground
            // proof and must not seed a provisional active shop when no seller is elected.
            if (e != null && e.IsProgrammatic)
            {
                ActiveShopSessionRegistry.ReassertCurrent("programmatic-seller-switched");
                return;
            }
            ActiveShopSessionRegistry.ObserveChatDialogActive(qn, "onChatDlgActive");
            EnsureQn(qn, true);
            ActiveShopSessionRegistry.ReassertCurrent("seller-switched-complete");
        }

        private static void Qn_EvBuyerSwitched(object sender, BuyerSwitchedEventArgs e)
        {
            var qn = sender as QN;
            // onConversationChange may come from a background seller. It can refresh that QN's
            // buyer state, but it is not allowed to elect the global active seller.
            EnsureQn(qn, true);
            ActiveShopSessionRegistry.ReassertCurrent("buyer-switched-complete");
        }

        private static void Qn_EvRecieveNewMessage(object sender, RecieveNewMessageEventArgs e)
        {
            EnsureQn(sender as QN, true);
            ActiveShopSessionRegistry.ReassertCurrent("message-complete");
        }

        private static void EnsureQn(QN qn, bool force)
        {
            if (qn == null) return;
            try
            {
                var seller = Seller(qn);
                var shopId = ShopId(qn);
                var desk = DeskSellerBindingRegistry.FindSellerDeskByShopId(seller, shopId);
                if (qn.Rpa != null && ActiveShopSessionRegistry.IsActive(qn)
                    && (desk == null || DeskSellerBindingRegistry.IsSellerForDeskByShopId(desk, seller, shopId)))
                    qn.Rpa.EnsureSellerDeskBinding(force);
                SyncAttachedUi(qn);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("校准店铺运行时会话失败: seller=" + Seller(qn) + ", " + ex.Message, 10);
            }
        }

        private static void SyncAttachedUi(QN qn)
        {
            var seller = Seller(qn);
            var shopId = ShopId(qn);
            // This method only refreshes the attached read-only UI. Do not require
            // native-window foreground/focus proof: the user may be interacting with
            // the assistant panel while the Qianniu Desk remains the same bound shop.
            if (seller.Length == 0 || shopId.Length == 0
                || !ActiveShopSessionRegistry.IsCurrentSessionForReadOnlyUi(qn)) return;
            var desk = DeskSellerBindingRegistry.FindSellerDeskByShopId(seller, shopId);
            if (desk == null
                || !DeskSellerBindingRegistry.IsBoundToDeskForReadOnlyUi(desk, seller, shopId)) return;
            var assist = desk.AssistWindow;
            if (assist == null || assist.Dispatcher == null) return;
            Action action = () =>
            {
                try
                {
                    var tab = assist.ctlRightPanel.GetTabItem(RightPanel.TabTypeEnum.Robot);
                    var robot = tab == null ? null : tab.Content as CtlRobot;
                    if (robot != null) robot.SynchronizeSellerSession(qn);
                }
                catch (Exception ex)
                {
                    Log.ErrorWithMaxCount("同步店铺Bot界面失败: seller=" + seller + ", " + ex.Message, 10);
                }
            };
            if (assist.Dispatcher.CheckAccess()) action();
            else if (!assist.Dispatcher.HasShutdownStarted && !assist.Dispatcher.HasShutdownFinished)
                assist.Dispatcher.BeginInvoke(DispatcherPriority.Background, action);
        }

        private static string ShopId(QN qn)
        {
            try { return qn == null ? string.Empty : (ShopContextLocator.ResolveRuntimeBySeller(qn).ShopId ?? string.Empty).Trim(); }
            catch { return string.Empty; }
        }

        private static string Seller(QN qn)
        {
            return qn == null || qn.Seller == null ? string.Empty : (qn.Seller.Nick ?? string.Empty).Trim();
        }
    }

    /// <summary>
    /// Source of truth for the seller currently owning the visible Bot panel/native composer.
    /// Identity is ShopId/TargetId + CDP session; the AliWorkbench HWND is only a shared container.
    /// </summary>
    internal static class ActiveShopSessionRegistry
    {
        private static readonly object Sync = new object();
        private static string _activeSeller = string.Empty;
        private static string _activeShopId = string.Empty;
        private static string _activeTargetId = string.Empty;
        private static string _activeSessionId = string.Empty;
        private static DateTime _lastFocusProofUtc = DateTime.MinValue;
        private static readonly TimeSpan FocusProofMaxAge = TimeSpan.FromSeconds(5);

        private static bool HasFreshFocusProofLocked()
        {
            if (_lastFocusProofUtc == DateTime.MinValue) return false;
            var age = DateTime.UtcNow - _lastFocusProofUtc;
            return age >= TimeSpan.Zero && age <= FocusProofMaxAge;
        }

        internal static string GetActiveSellerNick()
        {
            lock (Sync) return _activeSeller;
        }

        internal static string GetActiveShopId()
        {
            lock (Sync) return _activeShopId;
        }

        internal static string GetActiveShopKey()
        {
            // Compatibility alias; the returned value is the non-secret ShopId.
            return GetActiveShopId();
        }

        internal static string GetActiveSessionId()
        {
            // Read under the same lock as activation/retirement so callers never
            // observe a partially updated authoritative session identifier.
            lock (Sync) return _activeSessionId;
        }

        internal static void GetReadOnlyAcceptanceState(
            out string shopId,
            out string sessionId,
            out bool focusProofFresh,
            out int? focusProofAgeSeconds)
        {
            lock (Sync)
            {
                shopId = _activeShopId;
                sessionId = _activeSessionId;
                focusProofFresh = HasFreshFocusProofLocked();
                if (_lastFocusProofUtc == DateTime.MinValue)
                {
                    focusProofAgeSeconds = null;
                }
                else
                {
                    var age = DateTime.UtcNow - _lastFocusProofUtc;
                    if (age < TimeSpan.Zero)
                        focusProofAgeSeconds = null;
                    else
                        focusProofAgeSeconds = Math.Max(0, (int)Math.Floor(age.TotalSeconds));
                }
            }
        }

        internal static bool IsActive(QN qn)
        {
            if (qn == null || qn.Seller == null) return false;
            var seller = (qn.Seller.Nick ?? string.Empty).Trim();
            var shopId = ShopId(qn);
            var sessionId = qn.CDP == null ? string.Empty : (qn.CDP.SessionId ?? string.Empty).Trim();
            if (!OwnsAuthoritativeSession(qn, shopId, sessionId)) return false;
            lock (Sync)
            {
                return seller.Length > 0
                    && _activeShopId.Length > 0
                    && shopId.Length > 0
                    && string.Equals(_activeSeller, seller, StringComparison.Ordinal)
                    && string.Equals(_activeShopId, shopId, StringComparison.Ordinal)
                    && _activeSessionId.Length > 0
                    && sessionId.Length > 0
                    && string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal)
                    && HasFreshFocusProofLocked();
            }
        }

        // Read-only UI surfaces may render the last authoritative conversation while the
        // embedded WebView is temporarily unable to prove document focus. Focus proof remains
        // mandatory for native send/automation paths through IsActive/ValidateNativeSend.
        internal static bool IsCurrentSessionForReadOnlyUi(QN qn)
        {
            if (qn == null || qn.Seller == null) return false;
            var seller = (qn.Seller.Nick ?? string.Empty).Trim();
            var shopId = ShopId(qn);
            var sessionId = qn.CDP == null ? string.Empty : (qn.CDP.SessionId ?? string.Empty).Trim();
            if (!OwnsAuthoritativeSession(qn, shopId, sessionId)) return false;
            lock (Sync)
            {
                return seller.Length > 0
                    && _activeShopId.Length > 0
                    && shopId.Length > 0
                    && string.Equals(_activeSeller, seller, StringComparison.Ordinal)
                    && string.Equals(_activeShopId, shopId, StringComparison.Ordinal)
                    && _activeSessionId.Length > 0
                    && sessionId.Length > 0
                    && string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal);
            }
        }

        internal static void ObserveChatDialogActive(QN qn, string evidence)
        {
            if (qn == null || qn.Seller == null) return;
            Activate(qn, qn.CDP == null ? string.Empty : qn.CDP.SessionId,
                qn.Seller.TargetId, false, evidence);
        }

        internal static bool ActivateFromFocusedWebView(QN qn, string sessionId, string targetId, string buyer, string evidence)
        {
            if (qn == null || qn.Seller == null) return false;
            var expectedTargetId = (qn.Seller.TargetId ?? string.Empty).Trim();
            targetId = (targetId ?? string.Empty).Trim();
            if (expectedTargetId.Length > 0
                && (targetId.Length == 0
                    || !string.Equals(expectedTargetId, targetId, StringComparison.Ordinal))) return false;
            return Activate(qn, sessionId, targetId, true,
                evidence + (string.IsNullOrWhiteSpace(buyer) ? string.Empty : ", buyer=" + buyer));
        }

        // A real Qianniu onConversationChange is generated by selecting a buyer conversation
        // inside the currently selected seller tab. The caller must supply the seller identity
        // from that event (not the cached QN nick), and the event must arrive through the exact
        // authoritative ShopKey/CDP session. This is stronger evidence than a background
        // onChatDlgActive notification, which deliberately remains observation-only.
        internal static bool ActivateFromVerifiedConversationChange(
            QN qn,
            string eventSellerNick,
            string eventTargetId,
            string sessionId,
            string buyer,
            string evidence)
        {
            if (qn == null || qn.Seller == null) return false;
            eventSellerNick = (eventSellerNick ?? string.Empty).Trim();
            var expectedSeller = (qn.Seller.Nick ?? string.Empty).Trim();
            if (eventSellerNick.Length == 0
                || expectedSeller.Length == 0
                || !string.Equals(eventSellerNick, expectedSeller, StringComparison.Ordinal))
                return false;

            var expectedTargetId = (qn.Seller.TargetId ?? string.Empty).Trim();
            eventTargetId = (eventTargetId ?? string.Empty).Trim();
            if (expectedTargetId.Length > 0
                && (eventTargetId.Length == 0
                    || !string.Equals(expectedTargetId, eventTargetId, StringComparison.Ordinal)))
                return false;

            buyer = (buyer ?? string.Empty).Trim();
            if (buyer.Length == 0) return false;

            return Activate(qn, sessionId, eventTargetId, true,
                "verified-onConversationChange:" + (evidence ?? string.Empty) + ", buyer=" + buyer);
        }

        internal static bool ValidateNativeSend(QN qn, out string reason)
        {
            return ValidateNativeSend(qn, string.Empty, out reason);
        }

        // Revalidate the conversation that owns the pending reply at the physical
        // dispatch boundary. A correct seller/session is not enough if QN has already
        // switched to another buyer while AI generation or UI scheduling was in flight.
        internal static bool ValidateNativeSend(QN qn, string expectedBuyer, out string reason)
        {
            reason = string.Empty;
            if (qn == null || qn.Seller == null) { reason = "QN卖家身份为空"; return false; }
            var seller = (qn.Seller.Nick ?? string.Empty).Trim();
            var shopId = ShopId(qn);
            var sessionId = qn.CDP == null ? string.Empty : (qn.CDP.SessionId ?? string.Empty).Trim();
            var targetId = qn.Seller.TargetId == null ? string.Empty : qn.Seller.TargetId.Trim();
            if (!OwnsAuthoritativeSession(qn, shopId, sessionId))
            { reason = "CDP会话已失效或不再拥有该店铺"; return false; }

            // document.hasFocus() can become false when the operator moves focus to the
            // assistant panel, even though the native Qianniu Desk still foregrounds the
            // exact seller tab. Re-check the native Desk's current ShopKey binding outside
            // Sync (the Desk registry also reads the active-session registry) to avoid
            // lock inversion. This is an independent, live native-window proof, not a TTL
            // extension: it must be the foreground Desk mapped to this exact seller/ShopKey.
            var desk = DeskSellerBindingRegistry.FindSellerDeskByShopId(seller, shopId);
            var foregroundDeskProvesSeller = desk != null
                && DeskSellerBindingRegistry.IsSellerForDeskByShopId(desk, seller, shopId);

            // Resolve buyer aliases outside the global active-session lock. Alias resolution
            // may consult the shop profile store; never hold Sync across that work.
            if (!string.IsNullOrWhiteSpace(expectedBuyer))
            {
                var currentBuyer = qn.Buyer == null ? string.Empty : (qn.Buyer.Nick ?? string.Empty).Trim();
                if (currentBuyer.Length == 0
                    || !BuyerIdentityAliasService.AreEquivalent(seller, currentBuyer, expectedBuyer))
                {
                    reason = "当前买家会话与待发送目标不一致或缺失";
                    return false;
                }
            }

            lock (Sync)
            {
                if (_activeSeller.Length == 0) { reason = "尚未确认当前活动店铺"; return false; }
                if (!string.Equals(_activeSeller, seller, StringComparison.Ordinal))
                { reason = "活动seller不一致: active=" + _activeSeller + ", target=" + seller; return false; }
                if (_activeShopId.Length == 0 || shopId.Length == 0
                    || !string.Equals(_activeShopId, shopId, StringComparison.Ordinal))
                { reason = "ShopId缺失或不一致"; return false; }
                if (_activeTargetId.Length > 0
                    && (targetId.Length == 0 || !string.Equals(_activeTargetId, targetId, StringComparison.Ordinal)))
                { reason = "千牛TargetId不一致或缺失"; return false; }
                if (_activeSessionId.Length == 0 || sessionId.Length == 0
                    || !string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal))
                { reason = "CDP会话不一致或缺失: activeSession=" + _activeSessionId + ", targetSession=" + sessionId; return false; }
                if (!HasFreshFocusProofLocked() && !foregroundDeskProvesSeller)
                { reason = "WebView焦点证明已过期且前台千牛窗口未能证明当前seller/ShopId绑定，已阻止发送"; return false; }
                return true;
            }
        }

        internal static void ReassertCurrent(string reason)
        {
            string seller;
            string shopId;
            string sessionId;
            lock (Sync)
            {
                seller = _activeSeller;
                shopId = _activeShopId;
                sessionId = _activeSessionId;
            }
            // Seller nickname is not an identity key. If an old or incomplete
            // activation has no ShopId, fail closed instead of selecting an
            // arbitrary QN wrapper with the same visible nickname.
            if (seller.Length == 0 || shopId.Length == 0) return;
            var qn = ShopContextLocator.FindConnectedQnByShopId(shopId, sessionId);
            var current = QN.CurQN;
            if (ReferenceEquals(qn, current)) return;
            lock (Sync)
            {
                if (!string.Equals(_activeShopId, shopId, StringComparison.Ordinal)
                    || !string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal)
                    || !ReferenceEquals(QN.CurQN, current))
                    return;

                if (qn == null)
                {
                    QN.CurQN = null;
                    Log.Info("活动ShopId尚无匹配CDP会话，已清除过期全局QN引用: activeShopId="
                        + shopId + ", reason=" + (reason ?? string.Empty));
                }
                else
                {
                    QN.CurQN = qn;
                    Log.Info("已按ShopId/CDP会话纠正全局当前店铺，阻止后台WebView抢占: seller="
                        + seller + ", shopId=" + shopId + ", reason=" + (reason ?? string.Empty));
                }
            }
            // Reasserting the global QN pointer is not new foreground evidence. Only the
            // focused-WebView probe may update the native Desk's active ShopKey.
        }

        private static bool Activate(QN qn, string sessionId, string targetId, bool focusProof, string evidence)
        {
            var seller = qn == null || qn.Seller == null ? string.Empty : (qn.Seller.Nick ?? string.Empty).Trim();
            if (seller.Length == 0) return false;
            var shopId = ShopId(qn);
            if (shopId.Length == 0) return false;
            targetId = (targetId ?? string.Empty).Trim();
            sessionId = (sessionId ?? string.Empty).Trim();
            if (!OwnsAuthoritativeSession(qn, shopId, sessionId)) return false;

            string previousSeller;
            string previousShopId;
            bool changed;
            lock (Sync)
            {
                // Evaluate background events and update ownership under the same lock.
                // Only fresh focus evidence may replace an already elected session.
                if (!focusProof && _activeShopId.Length > 0
                    && (!string.Equals(_activeShopId, shopId, StringComparison.Ordinal)
                        || !string.Equals(_activeSeller, seller, StringComparison.Ordinal)
                        || !string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal)))
                    return false;

                previousSeller = _activeSeller;
                previousShopId = _activeShopId;
                changed = !string.Equals(_activeSeller, seller, StringComparison.Ordinal)
                    || !string.Equals(_activeShopId, shopId, StringComparison.Ordinal)
                    || (_activeSessionId.Length > 0 && sessionId.Length > 0
                        && !string.Equals(_activeSessionId, sessionId, StringComparison.Ordinal));
                _activeSeller = seller;
                _activeShopId = shopId;
                _activeTargetId = targetId.Length > 0 ? targetId : (qn.Seller.TargetId ?? string.Empty).Trim();
                _activeSessionId = sessionId;
                if (focusProof) _lastFocusProofUtc = DateTime.UtcNow;
                else if (changed) _lastFocusProofUtc = DateTime.MinValue;
                QN.CurQN = qn;
            }
            if (focusProof)
                DeskSellerBindingRegistry.BindForegroundSeller(qn, "active-shop:" + (evidence ?? string.Empty));
            if (changed)
            {
                Log.Info("活动店铺会话已切换: previousSeller=" + previousSeller + ", previousShopId=" + previousShopId
                    + ", seller=" + seller + ", shopId=" + shopId + ", targetId=" + _activeTargetId
                    + ", session=" + sessionId + ", focusProof=" + focusProof + ", evidence=" + (evidence ?? string.Empty));
            }
            // Persist the read-only acceptance snapshot immediately after verified foreground
            // evidence. The periodic WebSocket sweep is 30 seconds and would otherwise miss
            // the 5-second focus-proof window required for A/B/A acceptance sampling.
            if (focusProof)
            {
                var server = MyWebSocketServer.WSocketSvrInst;
                if (server != null) server.QueueReadOnlyAcceptanceSnapshotRefresh();
            }
            return true;
        }

        private static bool OwnsAuthoritativeSession(QN qn, string shopId, string sessionId)
        {
            var cdp = qn.CDP;
            var server = MyWebSocketServer.WSocketSvrInst;
            return sessionId.Length > 0 && cdp != null && !cdp.IsInvalidated && !cdp.IsShopIdentityRetired
                && string.Equals(cdp.SessionId, sessionId, StringComparison.Ordinal)
                && server != null && server.IsAuthoritativeShopSession(shopId, sessionId);
        }

        private static string ShopId(QN qn)
        {
            try
            {
                return qn == null || qn.Seller == null ? string.Empty
                    : (ShopIdentityResolver.Resolve(qn.Seller).ShopId ?? string.Empty).Trim();
            }
            catch { return string.Empty; }
        }
    }
}
