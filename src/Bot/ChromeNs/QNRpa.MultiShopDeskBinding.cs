using Bot.Automation.ChatDeskNs;
using Bot.ShopScope;
using BotLib;
using FlaUI.UIA3;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Bot.ChromeNs
{
    public partial class QNRpa
    {
        private readonly object _sellerDeskBindingSync = new object();
        private static readonly ConcurrentDictionary<string, DateTime> SellerActivationRequestsUtc =
            new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);
        private static readonly TimeSpan SellerActivationRequestCooldown = TimeSpan.FromSeconds(5);
        private int _sellerDeskProcessId;
        private int _sellerDeskHwnd;
        private string _sellerDeskBoundSeller = string.Empty;
        private string _sellerDeskBoundShopId = string.Empty;

        private string ResolveShopId()
        {
            try { return ShopContextLocator.ResolveRuntimeBySeller(_qn).ShopId; }
            catch { return string.Empty; }
        }

        // Historical partial-class callers still use this name; the returned value is ShopId.
        private string ResolveShopKey()
        {
            return ResolveShopId();
        }

        internal Desk ResolveSellerDesk()
        {
            var seller = SellerNick;
            var shopId = ResolveShopId();
            if (string.IsNullOrWhiteSpace(seller) || string.IsNullOrWhiteSpace(shopId)) return null;
            var desk = DeskSellerBindingRegistry.FindSellerDeskByShopId(seller, shopId);
            if (desk != null) return desk;

            var desks = Desk.Snapshot().Where(x => x != null && x.IsAlive).ToList();
            if (desks.Count == 1 && RuntimeShopCount() <= 1)
                return DeskSellerBindingRegistry.BindResolvedSellerByShopId(
                    desks[0], seller, "single-shop-unique-desk", shopId);
            return null;
        }

        private Desk TryRecoverActiveSellerDesk(string seller)
        {
            if (RuntimeShopCount() <= 1) return null;

            string isolationReason;
            if (!ActiveShopSessionRegistry.ValidateNativeSend(_qn, out isolationReason)) return null;

            // Production 1.1.1502 showed that the seller->HWND registry can be empty after an
            // attached-window lifecycle transition even though the independently arbitrated
            // active ShopId/CDP session is still valid and AliWorkbench still has exactly one
            // live reception Desk. In that exact case it is safe to reconstruct the many-to-one
            // mapping. Never choose among multiple native windows and never recover a background
            // seller: both conditions remain fail-closed.
            var desks = Desk.Snapshot().Where(x => x != null && x.IsAlive).ToList();
            if (desks.Count != 1) return null;
            if (!desks[0].IsForeground) return null;

            var shopId = ResolveShopId();
            if (string.IsNullOrWhiteSpace(shopId)) return null;
            var desk = DeskSellerBindingRegistry.BindResolvedSellerByShopId(
                desks[0], seller, "active-session-single-desk-recovery", shopId);
            if (!DeskSellerBindingRegistry.IsSellerForDeskByShopId(desk, seller, shopId)) return null;
            Log.Info("多客服RPA已从活动ShopId/CDP身份恢复共享千牛窗口绑定: seller=" + seller
                + ", pid=" + desk.ProcessId + ", hwnd=" + desk.Hwnd.Handle);
            return desk;
        }

        private void RequestSellerActivationForPendingSend(string seller, string isolationReason)
        {
            if (_qn == null || _qn.Buyer == null || _qn.CDP == null
                || _qn.CDP.IsInvalidated || _qn.CDP.IsShopIdentityRetired) return;
            var buyer = (_qn.Buyer.Nick ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(buyer)) return;

            // Only a live, authoritative target session may receive a buyer-open request.
            // Stale CDP sessions, ShopId mismatches and buyer mismatches are not activation
            // problems and must never trigger a background navigation.
            var shopId = ResolveShopId();
            var sessionId = (_qn.CDP.SessionId ?? string.Empty).Trim();
            var server = MyWebSocketServer.WSocketSvrInst;
            if (string.IsNullOrWhiteSpace(shopId) || string.IsNullOrWhiteSpace(sessionId)
                || server == null || !server.IsAuthoritativeShopSession(shopId, sessionId)) return;

            isolationReason = isolationReason ?? string.Empty;
            var activationMayHelp =
                isolationReason.IndexOf("活动seller不一致", StringComparison.Ordinal) >= 0
                || isolationReason.IndexOf("WebView焦点证明已过期", StringComparison.Ordinal) >= 0
                || isolationReason.IndexOf("尚未确认当前活动店铺", StringComparison.Ordinal) >= 0;
            if (!activationMayHelp) return;

            var key = shopId + "|" + sessionId + "|" + buyer;
            var now = DateTime.UtcNow;
            while (true)
            {
                DateTime previous;
                if (SellerActivationRequestsUtc.TryGetValue(key, out previous))
                {
                    if (now - previous < SellerActivationRequestCooldown) return;
                    if (SellerActivationRequestsUtc.TryUpdate(key, now, previous)) break;
                }
                else if (SellerActivationRequestsUtc.TryAdd(key, now))
                {
                    break;
                }
            }

            // This request can emit onConversationChange from a hidden WebView. CDPClient
            // marks that event as programmatic; it may refresh this shop's buyer context but
            // cannot promote the global active seller or satisfy the physical-send focus gate.
            try
            {
                Log.Info("多客服发送等待目标店铺前台证明，已限频请求打开本店买家会话: seller="
                    + seller + ", shopRef=" + MyWebSocketServer.DiagnosticRef("shop", shopId)
                    + ", buyer=" + buyer + ", activeSeller="
                    + ActiveShopSessionRegistry.GetActiveSellerNick() + ", reason=" + isolationReason);
                _qn.OpenChat(buyer);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("多客服发送请求打开本店买家会话失败: seller=" + seller
                    + ", buyer=" + buyer + ", " + ex.Message, 20);
            }

            if (SellerActivationRequestsUtc.Count > 512)
            {
                foreach (var pair in SellerActivationRequestsUtc.ToArray())
                    if (now - pair.Value > TimeSpan.FromMinutes(2))
                    {
                        DateTime ignored;
                        SellerActivationRequestsUtc.TryRemove(pair.Key, out ignored);
                    }
            }
        }

        internal bool TryDeferUntilTargetSellerActive(string stage)
        {
            if (RuntimeShopCount() <= 1 || _qn == null || _qn.CDP == null) return false;
            string reason;
            if (ActiveShopSessionRegistry.ValidateNativeSend(_qn, out reason)) return false;

            var recoverable = reason.IndexOf("活动seller不一致", StringComparison.Ordinal) >= 0
                || reason.IndexOf("WebView焦点证明已过期", StringComparison.Ordinal) >= 0
                || reason.IndexOf("尚未确认当前活动店铺", StringComparison.Ordinal) >= 0;
            if (!recoverable) return false;

            RequestSellerActivationForPendingSend(SellerNick, reason);
            SetSendDeferred(stage, "等待当前店铺取得真实前台/焦点证明；未写入草稿、未执行物理发送。原因：" + reason);
            LastSendWasActiveSellerDeferred = true;
            Log.Info("多客服自动回复已安全延期：等待目标店铺真实前台证明后重新校验Generation/买家并发送: seller="
                + SellerNick + ", shopRef=" + MyWebSocketServer.DiagnosticRef("shop", ResolveShopId())
                + ", reason=" + reason);
            return true;
        }

        internal async Task<bool> WaitForActiveSellerSessionAsync(
            CancellationToken cancellationToken, TimeSpan timeout)
        {
            var shopId = ResolveShopId();
            var initialClient = _qn == null ? null : _qn.CDP;
            var sessionId = initialClient == null ? string.Empty : (initialClient.SessionId ?? string.Empty).Trim();
            var server = MyWebSocketServer.WSocketSvrInst;
            if (string.IsNullOrWhiteSpace(shopId) || string.IsNullOrWhiteSpace(sessionId)
                || server == null || !server.IsAuthoritativeShopSession(shopId, sessionId))
                return false;

            var deadline = DateTime.UtcNow.Add(timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout);
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var currentClient = _qn == null ? null : _qn.CDP;
                if (!ReferenceEquals(currentClient, initialClient)
                    || currentClient == null
                    || !string.Equals((currentClient.SessionId ?? string.Empty).Trim(), sessionId, StringComparison.Ordinal)
                    || !string.Equals(ResolveShopId(), shopId, StringComparison.Ordinal)
                    || !server.IsAuthoritativeShopSession(shopId, sessionId))
                    return false;

                string reason;
                if (ActiveShopSessionRegistry.ValidateNativeSend(_qn, out reason)
                    && EnsureSellerDeskBinding(false)
                    && ReferenceEquals(_qn.CDP, initialClient)
                    && server.IsAuthoritativeShopSession(shopId, sessionId))
                {
                    Log.Info("目标店铺已取得可验证前台/焦点证明，允许可靠发送流程重新进入并复核买家: shopRef="
                        + MyWebSocketServer.DiagnosticRef("shop", shopId)
                        + ", sessionRef=" + MyWebSocketServer.DiagnosticRef("session", sessionId));
                    return true;
                }

                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
            Log.Info("等待目标店铺前台证明超时；本次自动回复未写入草稿且未执行物理发送: shopRef="
                + MyWebSocketServer.DiagnosticRef("shop", shopId)
                + ", sessionRef=" + MyWebSocketServer.DiagnosticRef("session", sessionId));
            return false;
        }

        internal bool EnsureSellerDeskBinding(bool force = false)
        {
            var seller = SellerNick;
            var shopId = ResolveShopId();
            if (string.IsNullOrWhiteSpace(seller) || string.IsNullOrWhiteSpace(shopId)) return false;

            if (RuntimeShopCount() > 1)
            {
                string isolationReason;
                if (!ActiveShopSessionRegistry.ValidateNativeSend(_qn, out isolationReason))
                {
                    RequestSellerActivationForPendingSend(seller, isolationReason);
                    Log.ErrorWithMaxCount("多客服发送安全锁已阻止RPA：目标店铺未通过活动身份校验: seller="
                        + seller + ", activeSeller=" + ActiveShopSessionRegistry.GetActiveSellerNick()
                        + ", reason=" + isolationReason, 30);
                    return false;
                }
            }

            var desk = ResolveSellerDesk();
            if (desk == null) desk = TryRecoverActiveSellerDesk(seller);
            if (desk == null)
            {
                if (Desk.HasMultipleDesks || RuntimeShopCount() > 1)
                {
                    Log.ErrorWithMaxCount(
                        "多店铺RPA绑定失败，未找到当前seller已登记的千牛窗口，禁止猜测其他窗口: seller=" + seller,
                        20);
                }
                return false;
            }

            if (RuntimeShopCount() > 1 && !DeskSellerBindingRegistry.IsSellerForDeskByShopId(desk, seller, shopId))
            {
                Log.ErrorWithMaxCount("多客服RPA已隔离：当前可见千牛输入框不属于目标seller，禁止跨客服写入/发送: seller="
                    + seller + ", activeSeller=" + DeskSellerBindingRegistry.GetSeller(desk)
                    + ", hwnd=" + desk.Hwnd.Handle, 20);
                return false;
            }

            lock (_sellerDeskBindingSync)
            {
                if (automationApplication != null
                    && _sellerDeskProcessId == desk.ProcessId
                    && _sellerDeskHwnd == desk.Hwnd.Handle
                    && string.Equals(_sellerDeskBoundSeller, seller, StringComparison.Ordinal)
                    && string.Equals(_sellerDeskBoundShopId, shopId, StringComparison.Ordinal))
                {
                    return true;
                }

                try
                {
                    automationApplication = FlaUI.Core.Application.Attach(desk.ProcessId);
                    if (uia3Automation == null) uia3Automation = new UIA3Automation();
                    _messageInputTextArea = null;
                    _sendMessageButton = null;
                    _closeContactButton = null;
                    _sellerDeskProcessId = desk.ProcessId;
                    _sellerDeskHwnd = desk.Hwnd.Handle;
                    _sellerDeskBoundSeller = seller;
                    _sellerDeskBoundShopId = shopId;
                    Log.Info("RPA已绑定当前活动客服的千牛窗口: seller=" + seller
                        + ", shopRef=" + MyWebSocketServer.DiagnosticRef("shop", shopId)
                        + ", pid=" + desk.ProcessId + ", hwnd=" + desk.Hwnd.Handle);
                    return true;
                }
                catch (Exception ex)
                {
                    _sellerDeskProcessId = 0;
                    _sellerDeskHwnd = 0;
                    _sellerDeskBoundSeller = string.Empty;
                    _sellerDeskBoundShopId = string.Empty;
                    _messageInputTextArea = null;
                    _sendMessageButton = null;
                    Log.ErrorWithMaxCount("RPA绑定当前活动客服千牛窗口失败: seller=" + seller + ", " + ex.Message, 20);
                    return false;
                }
            }
        }

        internal bool IsSellerDeskBindingReady
        {
            get
            {
                var shopId = ResolveShopId();
                var desk = DeskSellerBindingRegistry.FindSellerDeskByShopId(SellerNick, shopId);
                if (RuntimeShopCount() > 1)
                {
                    string isolationReason;
                    if (!ActiveShopSessionRegistry.ValidateNativeSend(_qn, out isolationReason)) return false;
                }
                return desk != null
                    && DeskSellerBindingRegistry.IsSellerForDeskByShopId(desk, SellerNick, shopId)
                    && automationApplication != null
                    && _sellerDeskProcessId == desk.ProcessId
                    && _sellerDeskHwnd == desk.Hwnd.Handle
                    && string.Equals(_sellerDeskBoundSeller, SellerNick, StringComparison.Ordinal)
                    && string.Equals(_sellerDeskBoundShopId, shopId, StringComparison.Ordinal);
            }
        }

        internal bool TryClearCanceledBotDraft(string buyer, string reason)
        {
            buyer = BuyerIdentityAliasService.ResolveInternalNick(SellerNick, buyer);
            var shopId = ResolveShopId();
            if (string.IsNullOrWhiteSpace(shopId) || string.IsNullOrWhiteSpace(buyer)
                || _qn == null || _qn.Buyer == null || _qn.CDP == null
                || _qn.CDP.IsInvalidated || _qn.CDP.IsShopIdentityRetired) return false;
            var server = MyWebSocketServer.WSocketSvrInst;
            if (server == null || !server.IsAuthoritativeShopSession(shopId, _qn.CDP.SessionId)) return false;
            if (!EnsureSellerDeskBinding()) return false;
            var desk = ResolveSellerDesk();
            if (desk == null || !DeskSellerBindingRegistry.IsSellerForDeskByShopId(desk, SellerNick, shopId)) return false;

            var currentBuyer = BuyerIdentityAliasService.ResolveInternalNick(SellerNick, _qn.Buyer.Nick);
            if (!BuyerIdentityAliasService.AreEquivalent(SellerNick, currentBuyer, buyer)) return false;

            var expected = (LastSetPlainText ?? string.Empty).Trim();
            if (expected.Length == 0 || !HasExpectedDraft(expected)) return false;

            currentBuyer = _qn.Buyer == null
                ? string.Empty
                : BuyerIdentityAliasService.ResolveInternalNick(SellerNick, _qn.Buyer.Nick);
            if (!BuyerIdentityAliasService.AreEquivalent(SellerNick, currentBuyer, buyer)) return false;
            if (!FocusEditor()) return false;

            string latestText;
            if (!TryGetEditorText(out latestText) || !EditorMatchesExpectedText(latestText, expected)) return false;

            currentBuyer = _qn.Buyer == null
                ? string.Empty
                : BuyerIdentityAliasService.ResolveInternalNick(SellerNick, _qn.Buyer.Nick);
            if (!BuyerIdentityAliasService.AreEquivalent(SellerNick, currentBuyer, buyer)) return false;

            PressCtrlA();
            PressBackspace();
            LastSetPlainText = string.Empty;
            LatestSetTextTime = DateTime.MinValue;

            string remaining;
            var cleared = !TryGetEditorText(out remaining) || !EditorMatchesExpectedText(remaining, expected);
            if (cleared)
            {
                Log.Info("已清除已取消的Bot专属草稿: seller=" + SellerNick
                    + ", buyer=" + buyer + ", reason=" + (reason ?? string.Empty));
            }
            return cleared;
        }

        private static int RuntimeShopCount()
        {
            try
            {
                var qns = QN.GetRuntimeSafetySnapshot()
                    .Where(qn => qn != null && qn.Seller != null)
                    .ToList();
                var shopIds = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
                foreach (var qn in qns)
                {
                    string shopId;
                    try { shopId = ShopContextLocator.ResolveRuntimeBySeller(qn).ShopId; }
                    catch { return 2; } // Unknown identity must activate the multi-shop fail-closed gate.
                    if (string.IsNullOrWhiteSpace(shopId)) return 2;
                    shopIds.Add(shopId.Trim());
                }
                return shopIds.Count;
            }
            catch { return 2; }
        }
    }
}
