using Bot.AssistWindow.NotifyIcon;
using Bot.Automation;
using Bot.Automation.ChatDeskNs;
using Bot.Automation.ChatDeskNs.Automators;
using Bot.Common;
using BotLib;
using BotLib.BaseClass;
using BotLib.Extensions;
using BotLib.Misc;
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

                    // If this HWND itself exposes a unique authenticated seller, upgrade the
                    // generic Desk through the one-to-one registry. When seller evidence is
                    // still ambiguous the shell remains attached but business routing stays closed.
                    if (desk != null && !QnAccountFinder.IsGenericReceptionTitle(chatWnd.Name))
                    {
                        var bound = chatWnd.ShopKey.Length > 0
                            ? DeskSellerBindingRegistry.BindResolvedSeller(
                                desk, chatWnd.Name, "native-window-shopkey-identity", chatWnd.ShopKey)
                            : DeskSellerBindingRegistry.BindResolvedSeller(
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
                    var msg = string.Empty;
                    if (Process.GetProcessesByName("AliWorkbench").Length < 1)
                    {
                        msg = string.Format("需要打开千牛【接待窗口】,{0}才能起作用", Params.AppName);
                    }
                    else
                    {
                        msg = string.Format("需要运行千牛，并打开接待窗口，{0}才能起作用!!", Params.AppName);
                    }
                    _hadTipNoSellerEver = true;
                    MsgBox.ShowTrayTip(msg, "没有检测到【千牛接待窗口】", 30);
                }
            }
            else
            {
                _hadDetectSellerEver = true;
            }
        }

        protected override void CleanUp_Managed_Resources()
        {
            _timer.Stop();
            _timer.Dispose();
        }
    }
}
