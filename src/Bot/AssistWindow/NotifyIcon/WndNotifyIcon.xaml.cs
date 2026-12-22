using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using Bot.AssistWindow.NotifyIcon.MenuCreator;
using Bot.Common;
using Bot.ChromeNs;
using BotLib;
using BotLib.Extensions;
using BotLib.Misc;
using BotLib.Wpf.Extensions;
using Bot.Common.Windows;
using Bot.ShopScope;
using System.Linq;
using Bot.UpdateNs;

namespace Bot.AssistWindow.NotifyIcon
{
    public partial class WndNotifyIcon : Window
    {
        private const int WM_HOTKEY = 786;
        private static WndNotifyIcon _inst;
        private bool _exitRequested;
        private readonly HashSet<string> _boundShopMenuTags = new HashSet<string>(StringComparer.Ordinal);

        public static WndNotifyIcon Inst
        {
            get
            {
                if (_inst == null)
                {
                    _inst = new WndNotifyIcon();
                }
                return _inst;
            }
        }

        private WndNotifyIcon()
        {
            InitializeComponent();
            Loaded += WndNotifyIcon_Loaded;
        }

        private async void WndNotifyIcon_Loaded(object sender, RoutedEventArgs e)
        {
            Loaded -= WndNotifyIcon_Loaded;
            this.xMoveToWorkAreaCenter();
            this.xShowFirstTime();
            DelayCaller.CallAfterDelay(() =>
            {
                if (!_exitRequested && IsLoaded)
                {
                    Visibility = Visibility.Collapsed;
                }
            }, 5000, true);
            notifyIcon.Text = string.Format("{0}({1})", Params.AppName, Params.VersionStr);
            CreateHelpMenu();
            notifyIcon.StartBlink(base.FindResource("iconGray") as ImageSource);

            SplashWindow splash = null;
            var startupStage = "bootstrap-init";
            try
            {
                splash = new SplashWindow();
                splash.Show();
                await BootStrap.Init();
                startupStage = "refresh-bound-seller-menu";
                await RefreshBoundSellerMenuAsync();
                UpdateStartupHealthService.ReportReady();
            }
            catch (Exception ex)
            {
                Log.Error("QNBOT 启动初始化失败，stage=" + startupStage + "：" + ex.Message);
                Log.Exception(ex);
                UpdateStartupHealthService.ReportStartupFailure(startupStage, ex);
            }
            finally
            {
                if (splash != null)
                {
                    try { splash.Close(); }
                    catch (Exception ex) { Log.ErrorWithMaxCount("关闭启动欢迎窗口失败：" + ex.Message, 3); }
                }
                notifyIcon.StopBlink();
                if (!_exitRequested && IsLoaded)
                {
                    Visibility = Visibility.Collapsed;
                }
            }
        }

        private void CreateHelpMenu()
        {
            HelpMenuCreator.Create(notifyIcon);
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            try
            {
                base.OnSourceInitialized(e);
                var hWndSrc = PresentationSource.FromVisual(this) as HwndSource;
                if (hWndSrc != null)
                {
                    hWndSrc.AddHook(HwndSourceHookDelegate);
                }
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
            }
        }

        private IntPtr HwndSourceHookDelegate(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY)
            {
                handled = true;
            }
            return IntPtr.Zero;
        }

        private void btnExit_Click(object sender, EventArgs e)
        {
            if (_exitRequested) return;
            _exitRequested = true;

            try { notifyIcon.StopBlink(); }
            catch (Exception ex) { Log.Exception(ex); }

            var app = System.Windows.Application.Current;
            if (app == null) return;

            // A WPF Window cannot be shown again after Close().  The tray window may already
            // have been closed by the attached-only UI lifecycle, so exit must never touch
            // Visibility/Show/EnsureHandle here.  Shutdown the application directly instead.
            if (app.Dispatcher.CheckAccess())
            {
                app.Shutdown();
            }
            else
            {
                app.Dispatcher.BeginInvoke(new Action(app.Shutdown));
            }
        }

        public void AddSellerMenuItem(string nick)
        {
            _ = RefreshBoundSellerMenuAsync();
        }

        public void RemoveSellerMenuItem(HashSet<string> removeNicks)
        {
            _ = RefreshBoundSellerMenuAsync();
        }

        public async Task RefreshBoundSellerMenuAsync()
        {
            try
            {
                var qns = new List<QN>();
                if (QN.QNSet != null) qns.AddRange(QN.QNSet.Where(x => x != null));
                if (QN.CurQN != null && !qns.Any(x => ReferenceEquals(x, QN.CurQN))) qns.Add(QN.CurQN);

                var contexts = new List<ShopContext>();
                foreach (var qn in qns)
                {
                    if (qn.Seller == null) continue;
                    try
                    {
                        var shop = ShopContextLocator.ResolveRuntimeBySeller(qn);
                        if (shop != null && !contexts.Any(x => string.Equals(x.ShopKey, shop.ShopKey, StringComparison.Ordinal)))
                            contexts.Add(shop);
                    }
                    catch { }
                }

                // Tray shop labels are a view of currently logged-in Qianniu sessions,
                // never a projection of historical local profiles. A stale profile may remain
                // on disk after uninstall/reinstall or data migration; it must not make a
                // never-authorized client look as if a shop is configured.
                if (contexts.Count == 0)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        foreach (var tag in _boundShopMenuTags.ToList())
                            notifyIcon.RemoveItem(tag);
                        _boundShopMenuTags.Clear();
                    });
                    return;
                }

                var bound = await ShopBindingManagementService.GetBoundShopKeysAsync(contexts[0]).ConfigureAwait(false);
                var profilesByKey = new ShopProfileStore(new ShopScopedPathProvider()).GetAll()
                    .Where(x => x != null).ToDictionary(x => x.ShopKey, x => x, StringComparer.Ordinal);
                await Dispatcher.InvokeAsync(() =>
                {
                    foreach (var tag in _boundShopMenuTags.ToList())
                        notifyIcon.RemoveItem(tag);
                    _boundShopMenuTags.Clear();

                    foreach (var key in bound.OrderBy(x => x, StringComparer.Ordinal))
                    {
                        ShopProfile profile;
                        if (!profilesByKey.TryGetValue(key, out profile)) continue;
                        var display = string.IsNullOrWhiteSpace(profile.DisplayName)
                            ? (string.IsNullOrWhiteSpace(profile.SellerNick) ? key : profile.SellerNick)
                            : profile.DisplayName;
                        var tag = "bound-shop:" + key;
                        notifyIcon.InsertItem(2, notifyIcon.CreateItem(display, null, null, true, tag));
                        _boundShopMenuTags.Add(tag);
                    }
                });
            }
            catch (Exception ex)
            {
                Log.Info("刷新托盘已绑定店铺列表失败: " + ex.Message);
            }
        }

    }
}
