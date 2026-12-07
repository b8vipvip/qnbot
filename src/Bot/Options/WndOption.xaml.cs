using Bot.AssistWindow;
using Bot.ChromeNs;
using Bot.Knowledge;
using Bot.Common;
using Bot.Common.Windows;
using Bot.ShopScope;
using BotLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Bot.Options
{
    public partial class WndOption : EtWindow
    {
        private sealed class SettingsPage
        {
            public string Group { get; set; }
            public string Title { get; set; }
            public string Description { get; set; }
            public OptionEnum PageType { get; set; }
            public IOptions Control { get; set; }
            public string FeaturePage { get; set; }
            public RadioButton NavigationButton { get; set; }
        }

        private readonly ShopContext _shop;
        private readonly List<SettingsPage> _pages = new List<SettingsPage>();
        private readonly List<IOptions> _visitedOptions = new List<IOptions>();
        private FeatureSettingsOptionsControl _featureSettings;
        private SettingsPage _currentPage;
        private KnowledgeCenterWindow _knowledgeCenterWindow;
        private OptionEnum _pendingPage = OptionEnum.Unknown;
        private bool _initialized;

        private WndOption(ShopContext shop)
        {
            if (shop == null) throw new ArgumentNullException(nameof(shop));
            _shop = shop;
            // The live QN session is the authoritative source for the display/login
            // nickname. A persisted profile can contain an older nickname, while the
            // ShopKey remains stable across account-label changes.
            var exactQn = ShopContextLocator.FindConnectedQnByShopKey(shop.ShopKey);
            var liveSellerNick = exactQn == null || exactQn.Seller == null
                ? string.Empty
                : (exactQn.Seller.Nick ?? string.Empty).Trim();
            var savedSellerNick = (shop.SellerNick ?? string.Empty).Trim();
            Seller = liveSellerNick.Length > 0
                ? liveSellerNick
                : (string.Equals(savedSellerNick, shop.ShopKey, StringComparison.Ordinal)
                    ? string.Empty
                    : savedSellerNick);
            // For a stable, explicitly supplied ShopKey, DisplayName is acceptable
            // as a UI label when an offline legacy profile has no saved seller nick.
            // It is never used to resolve or switch the shop identity.
            if (Seller.Length == 0 && shop.HasStableSellerId)
                Seller = (shop.DisplayName ?? string.Empty).Trim();
            if (Seller.Length == 0)
                throw new InvalidOperationException(
                    "该店铺资料缺少可验证的卖家昵称，且当前未连接对应千牛账号；已阻止使用显示名称代替卖家身份。");
            InitializeComponent();
            SettingsOperationAudit.Attach(this,
                () => _currentPage == null ? "other" : _currentPage.Title, "bot_settings");
            Loaded += WndOption_Loaded;
        }

        private WndOption(string seller)
        {
            Seller = seller;
            // Never open a settings editor in the legacy global path when
            // seller nickname resolution is ambiguous or unavailable.
            _shop = ShopContextLocator.ResolveBySellerNick(seller);
            InitializeComponent();
            SettingsOperationAudit.Attach(this,
                () => _currentPage == null ? "other" : _currentPage.Title, "bot_settings");
            Loaded += WndOption_Loaded;
        }

        private void WndOption_Loaded(object sender, RoutedEventArgs e)
        {
            if (_initialized) return;
            _initialized = true;
            BuildSettingsPages();
            BuildNavigation();
            UpdateShopScopeHeader();
            var firstPage = _pendingPage == OptionEnum.Unknown
                ? _pages.FirstOrDefault(x => x.PageType == OptionEnum.ShopBinding)
                : _pages.FirstOrDefault(x => x.PageType == _pendingPage);
            NavigateTo(firstPage ?? _pages.FirstOrDefault());
        }

        private void BuildSettingsPages()
        {
            ShopBindingOptionsControl shopBinding = null;
            CtlDataManagement dataManagement = null;
            BotUpdateOptionsControl aboutUpdate = null;
            AutoDeliveryOptionsControl autoDelivery = null;
            ShopStrategyOptionsControl shopStrategy = null;
            RunInShopScope(delegate
            {
                shopBinding = new ShopBindingOptionsControl(Seller);
                try
                {
                    _featureSettings = new FeatureSettingsOptionsControl(Seller);
                }
                catch (Exception ex)
                {
                    // Feature-specific UI is optional. Keep the critical Shop Binding
                    // page available so a stale/offline QN session cannot lock the user
                    // out of replacing the Bot client token.
                    _featureSettings = null;
                    Log.Exception(ex);
                }
                autoDelivery = new AutoDeliveryOptionsControl(Seller);
                shopStrategy = new ShopStrategyOptionsControl(_shop.ShopKey);
                dataManagement = new CtlDataManagement();
                aboutUpdate = new BotUpdateOptionsControl();
            });

            AddPage("店铺与连接", "店铺绑定", "管理当前店铺身份、Bot 服务端地址、独立令牌和云端智能知识中心同步。",
                OptionEnum.ShopBinding, shopBinding);
            AddPage("店铺与连接", "店铺策略", "本店商品列表、每7天自动更新和立即获取商品。",
                OptionEnum.ShopStrategy, shopStrategy);
            if (_featureSettings != null)
            {
                AddFeaturePage("回复与通知", "智能知识中心", "管理文本知识、图片知识和模拟接待测试。",
                    OptionEnum.GoodsKnowledge, "智能知识中心");
                AddFeaturePage("回复与通知", "自动回复规则", "设置首条咨询、下班、下单回复和关键词边界。",
                    OptionEnum.AutoReplyRules, "自动回复规则");
                AddFeaturePage("回复与通知", "转人工策略", "配置转人工规则、转人工通知和通知渠道。",
                    OptionEnum.Notifications, "转人工策略");
                AddFeaturePage("回复与通知", "消息策略", "控制语气、长度、禁用词和知识使用方式。",
                    OptionEnum.MessagePolicy, "消息策略");
            }
            AddPage("订单自动化", "自动发货", "虚拟商品待发货订单按设定延迟自动选择“无需物流”并确认发货。",
                OptionEnum.AutoDelivery, autoDelivery);
            AddPage("数据与安全", "数据管理", "备份、恢复和迁移当前店铺的业务数据。",
                OptionEnum.DataManagement, dataManagement);
            if (_featureSettings != null)
            {
                AddFeaturePage("数据与安全", "日志与调试", "查看运行日志和诊断信息。",
                    OptionEnum.Diagnostics, "日志与调试");
                AddFeaturePage("数据与安全", "商业化合规", "维护上线前的隐私、告知和人工接管清单。",
                    OptionEnum.Compliance, "商业化合规清单");
            }
            AddPage("系统", "关于与更新", "检查正式版本、查看更新说明和自动更新状态。",
                OptionEnum.AboutUpdate, aboutUpdate);
        }

        private void AddPage(string group, string title, string description, OptionEnum pageType, IOptions control)
        {
            if (control == null) throw new InvalidOperationException("设置页面初始化失败：" + title);
            _pages.Add(new SettingsPage
            {
                Group = group,
                Title = title,
                Description = description,
                PageType = pageType,
                Control = control
            });
        }

        private void AddFeaturePage(string group, string title, string description, OptionEnum pageType, string featurePage)
        {
            AddPage(group, title, description, pageType, _featureSettings);
            _pages[_pages.Count - 1].FeaturePage = featurePage;
        }

        private void BuildNavigation()
        {
            navPanel.Children.Clear();
            string currentGroup = null;
            var navStyle = FindResource("SettingsNavItem") as Style;
            var groupStyle = FindResource("SettingsGroupTitle") as Style;
            foreach (var page in _pages)
            {
                if (!string.Equals(currentGroup, page.Group, StringComparison.Ordinal))
                {
                    currentGroup = page.Group;
                    navPanel.Children.Add(new TextBlock { Text = currentGroup, Style = groupStyle });
                }
                var title = new TextBlock
                {
                    Text = page.Title,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                var description = new TextBlock
                {
                    Text = page.Description,
                    FontSize = 10.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(102, 112, 133)),
                    Margin = new Thickness(0, 3, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                var content = new StackPanel();
                content.Children.Add(title);
                content.Children.Add(description);
                var button = new RadioButton
                {
                    GroupName = "SettingsNavigation",
                    Style = navStyle,
                    Content = content,
                    Tag = page
                };
                button.Checked += NavigationButton_Checked;
                page.NavigationButton = button;
                navPanel.Children.Add(button);
            }
        }

        private void NavigationButton_Checked(object sender, RoutedEventArgs e)
        {
            var button = sender as RadioButton;
            var page = button == null ? null : button.Tag as SettingsPage;
            NavigateTo(page);
        }

        private void NavigateTo(SettingsPage page)
        {
            if (page == null) return;
            if (page.PageType == OptionEnum.GoodsKnowledge)
            {
                // A direct destination, not an embedded settings page.
                // Keep the last real settings section selected in the sidebar;
                // opening/closing V2 must not leave a blank launcher behind.
                RestoreCurrentSettingsSelection();
                OpenKnowledgeCenterDirectly();
                return;
            }
            if (!string.IsNullOrWhiteSpace(page.FeaturePage)) _featureSettings.NavigateTo(page.FeaturePage);
            _currentPage = page;
            Log.Info("[SettingsOperation] surface=bot_settings;event=navigate;page=" + page.Title);
            contentHost.Content = page.Control;
            txtPageTitle.Text = page.Title;
            txtPageDescription.Text = page.Description;
            if (page.NavigationButton != null && page.NavigationButton.IsChecked != true)
                page.NavigationButton.IsChecked = true;
            if (!_visitedOptions.Contains(page.Control)) _visitedOptions.Add(page.Control);
            btnRestoreCurrent.IsEnabled = !(page.Control is FeatureSettingsOptionsControl);
            btnRestoreCurrent.Opacity = btnRestoreCurrent.IsEnabled ? 1.0 : 0.55;
        }

        private void RestoreCurrentSettingsSelection()
        {
            var previous = _currentPage ??
                _pages.FirstOrDefault(x => x.PageType == OptionEnum.ShopBinding);
            if (previous == null) return;
            if (_currentPage == null)
                NavigateTo(previous);
            else if (previous.NavigationButton != null
                && previous.NavigationButton.IsChecked != true)
                previous.NavigationButton.IsChecked = true;
        }

        private void OpenKnowledgeCenterDirectly()
        {
            if (_knowledgeCenterWindow != null)
            {
                if (_knowledgeCenterWindow.WindowState == WindowState.Minimized)
                    _knowledgeCenterWindow.WindowState = WindowState.Normal;
                _knowledgeCenterWindow.Activate();
                return;
            }
            try
            {
                var knowledge = KnowledgeCenterWindow.ShowForSeller(this, Seller, _shop.ShopKey);
                _knowledgeCenterWindow = knowledge;
                knowledge.Closed += delegate
                {
                    if (ReferenceEquals(_knowledgeCenterWindow, knowledge))
                        _knowledgeCenterWindow = null;
                };
                Log.Info("[SettingsOperation] surface=bot_settings;page=智能知识中心;event=open_knowledge_center_direct");
            }
            catch (Exception ex)
            {
                Log.Info("[SettingsOperation] surface=bot_settings;page=智能知识中心;event=open_failed;type="
                    + ex.GetType().Name);
                MessageBox.Show(this, "打开本店知识中心失败：" + ex.Message,
                    "智能知识中心", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void UpdateShopScopeHeader()
        {
            if (_shop == null)
            {
                txtShopScope.Text = Seller + " · 旧全局兼容模式（尚未取得稳定 ShopKey）";
                btnSave.ToolTip = "保存为当前客服的旧全局兼容设置";
                return;
            }
            txtShopScope.Text = (_shop.DisplayName ?? Seller) + " · ShopKey：" + _shop.ShopKey + " · 设置窗口已锁定本店";
            btnSave.ToolTip = "保存到本店独立配置：" + _shop.ShopKey + "。切换千牛客服后请重新打开设置。";
        }

        private void btnHelp_Click(object sender, RoutedEventArgs e)
        {
            if (_currentPage != null && _currentPage.Control != null) _currentPage.Control.NavHelp();
        }

        internal static void MyShow(ShopContext shop, WndAssist owner = null,
            OptionEnum showPage = OptionEnum.Unknown, Action uiCallback = null)
        {
            if (shop == null) throw new ArgumentNullException(nameof(shop));

            // ShopKey identifies the window instance, but EtWindow.Seller is consumed
            // by legacy settings/services as a seller nickname. ShowSameNickOneInstance
            // calls FirstShow(shopKey), overwriting Seller with the ShopKey and causing
            // every scoped editor to resolve that hash as a Qianniu nickname.
            var wndOp = Application.Current == null
                ? null
                : Application.Current.Windows.OfType<WndOption>().FirstOrDefault(x =>
                    x._shop != null
                    && string.Equals(x._shop.ShopKey, shop.ShopKey, StringComparison.Ordinal));
            if (wndOp == null)
            {
                wndOp = new WndOption(shop);
                wndOp.FirstShow(wndOp.Seller, owner, null, true);
            }
            else
            {
                if (wndOp.WindowState == WindowState.Minimized)
                    wndOp.WindowState = WindowState.Normal;
                wndOp.Show();
                wndOp.Activate();
            }

            ShopScopedUiBridge.Attach(wndOp, shop);
            Log.Info("设置窗口按ShopKey绑定完成: shopKey=" + shop.ShopKey
                + ", sellerFieldIsShopKey="
                + string.Equals(wndOp.Seller, shop.ShopKey, StringComparison.Ordinal));
            if (uiCallback != null) wndOp.Closed += delegate { uiCallback(); };
            if (showPage > OptionEnum.Unknown) wndOp.ShowPage(showPage);
        }

        public static void MyShow(string seller, WndAssist owner = null,
            OptionEnum showPage = OptionEnum.Unknown, Action uiCallback = null)
        {
            seller = (seller ?? string.Empty).Trim();
            if (seller.Length == 0) return;

            try
            {
                ShopContext shop = owner == null ? null : ShopScopedUiBridge.Get(owner);
                if (shop != null)
                {
                    var exactQn = ShopContextLocator.FindConnectedQnByShopKey(shop.ShopKey);
                    var attachedSeller = exactQn == null || exactQn.Seller == null
                        ? (shop.SellerNick ?? string.Empty).Trim()
                        : (exactQn.Seller.Nick ?? string.Empty).Trim();
                    // An attached ShopContext is an exact identity. Accept either its
                    // live seller nickname or the exact ShopKey supplied by a scoped
                    // caller; never re-resolve that ShopKey as a nickname.
                    var sellerMatches = string.Equals(attachedSeller, seller, StringComparison.Ordinal)
                        || string.Equals(shop.ShopKey, seller, StringComparison.Ordinal);
                    if (!sellerMatches && !shop.HasStableSellerId && attachedSeller.Length > 0)
                        sellerMatches = string.Equals(
                            ShopKeyGenerator.NormalizeFallbackNickname(attachedSeller),
                            ShopKeyGenerator.NormalizeFallbackNickname(seller),
                            StringComparison.Ordinal);
                    if (!sellerMatches) shop = null;
                }
                if (shop == null)
                {
                    var activeSeller = ActiveShopSessionRegistry.GetActiveSellerNick();
                    var activeShopKey = ActiveShopSessionRegistry.GetActiveShopKey();
                    if (!string.IsNullOrWhiteSpace(activeShopKey)
                        && (string.Equals(activeSeller, seller, StringComparison.Ordinal)
                            || string.Equals(activeShopKey, seller, StringComparison.Ordinal)))
                    {
                        Log.Info("打开设置时使用活动店铺的精确ShopKey: requestedSeller="
                            + seller + ", activeSeller=" + activeSeller);
                        shop = ShopContextLocator.ResolveRuntimeByShopKey(activeShopKey);
                    }
                    else
                    {
                        // A current QN is a valid exact source only when the active
                        // arbitration also confirms the same seller. Otherwise a
                        // nickname-only request may refer to a different account
                        // sharing that nickname and must go through ambiguity checks.
                        var current = QN.CurQN;
                        if (current != null && current.Seller != null
                            && string.Equals(ActiveShopSessionRegistry.GetActiveSellerNick(),
                                seller, StringComparison.Ordinal)
                            && string.Equals((current.Seller.Nick ?? string.Empty).Trim(),
                                seller, StringComparison.Ordinal))
                            shop = ShopContextLocator.ResolveRuntimeBySeller(current);
                        else
                            shop = ShopContextLocator.ResolveRuntimeBySellerNick(seller);
                    }
                }

                MyShow(shop, owner, showPage, uiCallback);
            }
            catch (Exception ex)
            {
                MessageBox.Show(owner,
                    "无法确认设置窗口所属店铺，已阻止打开未隔离的全局设置。\n" + ex.Message,
                    "店铺身份保护", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ShowPage(OptionEnum showPage)
        {
            if (showPage == OptionEnum.Robot) showPage = OptionEnum.ShopBinding;
            _pendingPage = showPage;
            if (!_initialized) return;
            NavigateTo(_pages.FirstOrDefault(x => x.PageType == showPage));
        }

        private void sbSave_Click(object sender, RoutedEventArgs e)
        {
            Save(Seller);
        }

        private void Save(string seller)
        {
            Util.Assert(!string.IsNullOrEmpty(seller));
            try
            {
                Log.Info("[SettingsOperation] surface=bot_settings;event=save_started;page="
                    + (_currentPage == null ? "other" : _currentPage.Title)
                    + ";visitedSections=" + _visitedOptions.Count);
                RunInShopScope(delegate
                {
                    foreach (var options in _visitedOptions.ToList()) options.Save(seller);
                });
                SettingsOperationAudit.SaveResult("bot_settings",
                    _currentPage == null ? "other" : _currentPage.Title, "save_all", true);
                Log.Info("设置已保存，保留设置窗口继续编辑（内容不记录）");
            }
            catch (Exception ex)
            {
                SettingsOperationAudit.SaveResult("bot_settings",
                    _currentPage == null ? "other" : _currentPage.Title,
                    "save_all", false, ex);
                Log.Exception(ex);
                Show();
                Activate();
                MessageBox.Show(this, "保存设置失败：" + ex.Message + "\n\n窗口已保留，请修正后重试。",
                    "保存失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void btnCancel_Click(object sender, RoutedEventArgs e) { Close(); }

        private void btnRestoreCurrentPageToDef_Click(object sender, RoutedEventArgs e)
        {
            if (_currentPage == null || _currentPage.Control == null) return;
            Log.Info("[SettingsOperation] surface=bot_settings;event=restore_default;page="
                + _currentPage.Title);
            RunInShopScope(_currentPage.Control.RestoreDefault);
        }

        private void EtWindow_Closed(object sender, EventArgs e) { }

        private void RunInShopScope(Action action)
        {
            if (action == null) return;
            if (_shop == null) { action(); return; }
            using (ShopSettingsScope.Enter(_shop)) action();
        }
    }
}
