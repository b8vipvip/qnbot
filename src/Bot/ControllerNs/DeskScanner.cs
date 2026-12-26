using Bot.AssistWindow.NotifyIcon;
using Bot.Automation;
using Bot.Automation.ChatDeskNs;
using Bot.Automation.ChatDeskNs.Automators;
using Bot.ChromeNs;
using Bot.Common;
using BotLib;
using BotLib.BaseClass;
using BotLib.Extensions;
using BotLib.Misc;
using Bot.ShopScope;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace Bot.ControllerNs
{
    public class DeskScanner : Disposable
    {
        private const int ScanIntervalMs = 1000;
        private static NoReEnterTimer _timer;
        private static bool _hadDetectSellerEver;
        private static bool _hadTipNoSellerEver;

        static DeskScanner()
        {
            _hadDetectSellerEver = false;
            _hadTipNoSellerEver = false;
        }

        public static void LoopScan()
        {
            _timer = new NoReEnterTimer(Loop, ScanIntervalMs, 0);
        }

        private static async void Loop()
        {
            try
            {
                var opened = GetOpenedChatWnds();
                DetectQianniu(opened.FirstOrDefault());

                var openedHandles = new HashSet<int>(opened.Select(x => x.Hwnd));
                foreach (var chatWnd in opened)
                {
                    if (chatWnd == null || chatWnd.Hwnd == 0) continue;
                    var desk = Desk.FindExistingByHwnd(chatWnd.Hwnd);
                    if (desk == null)
                    {
                        desk = Desk.Create(chatWnd);
                        if (desk != null)
                        {
                            Log.Info("已注册千牛店铺窗口: seller=" + chatWnd.Name
                                + ", pid=" + chatWnd.Pid + ", hwnd=" + chatWnd.Hwnd);
                        }
                    }

                    // ShopKey is the canonical identity evidence. A generic native caption
                    // (for example "千牛接待台") must not suppress a binding when the finder
                    // already resolved this exact HWND to one authenticated ShopKey via its
                    // TargetId/window evidence. Resolve the canonical seller from that ShopKey;
                    // never pass the generic caption as a seller nickname.
                    if (desk != null && !string.IsNullOrWhiteSpace(chatWnd.ShopKey))
                    {
                        try
                        {
                            var shop = ShopContextLocator.ResolveRuntimeByShopKey(chatWnd.ShopKey);
                            var canonicalSeller = shop == null ? string.Empty : (shop.SellerNick ?? string.Empty).Trim();
                            if (canonicalSeller.Length > 0
                                && !QnAccountFinder.IsGenericReceptionTitle(canonicalSeller))
                            {
                                var bound = DeskSellerBindingRegistry.BindResolvedSeller(
                                    desk, canonicalSeller, "native-window-shopkey-identity", chatWnd.ShopKey);
                                if (bound != null) desk = bound;
                                else
                                    Log.ErrorWithMaxCount("千牛窗口已有唯一ShopKey证据，但Desk绑定未完成: status=native_window_shopkey_bind_rejected"
                                        + ", pid=" + chatWnd.Pid + ", hwnd=" + chatWnd.Hwnd, 20);
                            }
                            else
                            {
                                Log.ErrorWithMaxCount("千牛窗口ShopKey无法恢复有效规范店铺身份: status=native_window_canonical_seller_missing"
                                    + ", pid=" + chatWnd.Pid + ", hwnd=" + chatWnd.Hwnd, 20);
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.ErrorWithMaxCount("千牛窗口ShopKey证据无法恢复规范店铺身份: status=native_window_shopkey_resolution_failed"
                                + ", pid=" + chatWnd.Pid + ", hwnd=" + chatWnd.Hwnd
                                + ", errorType=" + ex.GetType().Name, 20);
                        }
                    }
                    else if (desk != null && !QnAccountFinder.IsGenericReceptionTitle(chatWnd.Name))
                    {
                        // Legacy title-only binding remains available only when the title
                        // itself identifies a non-generic seller; ambiguous captions stay closed.
                        var bound = DeskSellerBindingRegistry.BindResolvedSeller(
                            desk, chatWnd.Name, "native-window-identity");
                        if (bound != null) desk = bound;
                    }

                    if (desk != null && desk.AssistWindow != null)
                    {
                        desk.AssistWindow.EnsureVisibleForMultiShopAttachedMode();
                    }
                }

                foreach (var desk in Desk.Snapshot().ToList())
                {
                    if (desk == null || desk.Hwnd == null) continue;
                    if (openedHandles.Contains(desk.Hwnd.Handle) && desk.IsAlive) continue;
                    Log.Info("千牛店铺窗口已关闭或已离开接待聊天窗口，释放独立会话: seller=" + desk.WndTitle
                        + ", pid=" + desk.ProcessId + ", hwnd=" + desk.Hwnd.Handle);
                    desk.Dispose();
                }

                if (opened.Count == 0)
                {
                    await Task.Delay(1000);
                }
            }
            catch (Exception e)
            {
                Log.Exception(e);
            }
        }

        private static IList<QnChatWnd> GetOpenedChatWnds()
        {
            var candidates = QnAccountFinderFactory.Finder.GetOpenChatWnds()
                ?? new List<QnChatWnd>();
            return candidates
                .Where(IsVerifiedReceptionChatWindow)
                .ToList();
        }

        private static bool IsVerifiedReceptionChatWindow(QnChatWnd chatWnd)
        {
            if (chatWnd == null || chatWnd.Hwnd == 0 || chatWnd.Pid <= 0) return false;
            try
            {
                if (!WinApi.IsVisible(chatWnd.Hwnd) || WinApi.IsWindowMinimized(chatWnd.Hwnd)) return false;

                // QnAccountFinder already limits candidates to visible, reception-sized Qt windows.
                // Do not send WM_GETTEXT again here: recent Qianniu Qt windows can reject that call,
                // causing one SendForGetText failure per second and making the verified Desk vanish.
                var title = QnAccountFinder.ReadNativeWindowTitle(chatWnd.Hwnd);
                if (QnAccountFinder.IsSystemNotificationTitle(title)) return false;

                // seller identity and window size alone are still not proof for arbitrary Qt windows;
                // the finder already applied class/size/reception filtering before this second guard.
                // A full-size candidate with an empty native caption is valid on recent Qianniu, so
                // an unavailable caption must not tear down the Desk or stop current-buyer probing.
                if (string.IsNullOrWhiteSpace(title)) return true;

                if (title.Equals("千牛接待台", StringComparison.OrdinalIgnoreCase)) return true;
                if (title.IndexOf("接待", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (title.IndexOf("客服", StringComparison.OrdinalIgnoreCase) >= 0) return true;

                // Seller-specific titles are also accepted when QnAccountFinder has already resolved
                // this candidate to a concrete authenticated seller.
                return !QnAccountFinder.IsGenericReceptionTitle(chatWnd.Name);
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("验证千牛接待聊天窗口失败: pid=" + chatWnd.Pid
                    + ", hwnd=" + chatWnd.Hwnd + ", " + ex.Message, 10);
                return false;
            }
        }

        private static void DetectQianniu(QnChatWnd chatWnd)
        {
            if (chatWnd == null)
            {
                if (!_hadDetectSellerEver && !_hadTipNoSellerEver)
                {
                    var qianniuRunning = Process.GetProcessesByName("AliWorkbench").Length > 0;
                    var msg = BuildReceptionWindowHint(qianniuRunning);
                    _hadTipNoSellerEver = true;
                    MsgBox.ShowTrayTip(msg, "没有检测到【千牛接待窗口】", 30);
                }
            }
            else
            {
                _hadDetectSellerEver = true;
            }
        }

        internal static string BuildReceptionWindowHint(bool qianniuRunning)
        {
            var status = qianniuRunning
                ? "已检测到千牛进程，但还没有检测到接待会话窗口。"
                : "尚未检测到千牛进程，请先启动千牛工作台。";
            return status
                + "请在千牛工作台中进入【客服/接待】或【接待】页面，并打开一个买家聊天会话；"
                + "仅停留在工作台首页、消息通知窗口或店铺管理页面不算接待窗口。"
                + Params.AppName + "才能正常工作。";
        }

        protected override void CleanUp_Managed_Resources()
        {
            _timer.Stop();
            _timer.Dispose();
        }
    }
}
