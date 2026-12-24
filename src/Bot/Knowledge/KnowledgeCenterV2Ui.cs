using Bot.ChromeNs;
using Bot.Options;
using Bot.ShopScope;
using BotLib;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Threading.Tasks;

namespace Bot.Knowledge
{
    internal interface IKnowledgeV2Searchable
    {
        void ApplyGlobalSearch(string text);
    }

    internal interface IKnowledgeV2Refreshable
    {
        void RefreshView();
    }

    internal static class KnowledgeCenterV2UiBridge
    {
        private static readonly ConditionalWeakTable<KnowledgeCenterWindow, object> Installed =
            new ConditionalWeakTable<KnowledgeCenterWindow, object>();
        private static int _initialized;

        public static void Initialize()
        {
            if (Interlocked.Exchange(ref _initialized, 1) != 0) return;
            KnowledgeV2OperatorUiBridge.Initialize();
            EventManager.RegisterClassHandler(typeof(KnowledgeCenterWindow), FrameworkElement.LoadedEvent,
                new RoutedEventHandler(OnLoaded), true);
        }

        public static void ShowBotReplySearch(
            Window owner, string seller, string buyer, string question, string answer,
            string shopKey = "")
        {
            Initialize();
            ShopContext shop;
            try
            {
                shop = string.IsNullOrWhiteSpace(shopKey)
                    ? ShopContextLocator.ResolveRuntimeBySellerNick(seller)
                    : ShopContextLocator.ResolveRuntimeByShopId(shopKey);
                shopKey = shop.ShopId;
            }
            catch (Exception ex)
            {
                MessageBox.Show(owner, "无法确认 Bot 回复所属店铺：" + ex.Message,
                    "Bot 回复检索", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var window = new KnowledgeCenterWindow
            {
                RequestedSeller = seller,
                RequestedShopKey = shopKey
            };
            ShopScopedUiBridge.Attach(window, shop);
            if (owner != null) window.Owner = owner;
            window.Loaded += delegate
            {
                window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    var shell = window.Content as KnowledgeCenterV2Shell;
                    if (shell != null)
                        shell.OpenBotReplySearch(question, answer);
                    else
                        Log.ErrorWithMaxCount("打开Bot回复反查知识页面失败：Knowledge Center V2 shell未就绪。", 5);
                }));
            };
            window.Show();
        }

        public static void ImportBuyerImage(
            Window owner, string seller, string buyer, string shopKey, string messageKey)
        {
            Initialize();
            ShopContext shop;
            try
            {
                shop = ShopContextLocator.ResolveRuntimeByShopId(shopKey);
                if (shop == null || !string.Equals(shop.ShopId, shopKey, StringComparison.Ordinal)
                    || !string.Equals((shop.SellerNick ?? string.Empty).Trim(), (seller ?? string.Empty).Trim(), StringComparison.Ordinal))
                    throw new InvalidOperationException("图片消息所属店铺身份不匹配。");
            }
            catch (Exception ex)
            {
                MessageBox.Show(owner, "无法确认图片消息所属店铺：" + ex.Message,
                    "导入图片知识", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var window = new KnowledgeCenterWindow
            {
                RequestedSeller = seller,
                RequestedShopKey = shopKey
            };
            ShopScopedUiBridge.Attach(window, shop);
            if (owner != null) window.Owner = owner;
            window.Loaded += async delegate
            {
                await window.Dispatcher.BeginInvoke(new Action(async () =>
                {
                    var shell = window.Content as KnowledgeCenterV2Shell;
                    if (shell == null) return;
                    var imagePath = await VisionImageCacheService.TryGetCachedImagePathAsync(
                        shopKey, seller, buyer, messageKey);
                    if (string.IsNullOrWhiteSpace(imagePath) || !System.IO.File.Exists(imagePath))
                    {
                        MessageBox.Show(window,
                            "这条买家图片尚未完成本地缓存，或缓存已过期。请稍后重试，或在图片知识页面手动上传原图。",
                            "原始图片暂不可用", MessageBoxButton.OK, MessageBoxImage.Information);
                        shell.OpenImageKnowledge(null);
                        return;
                    }
                    shell.OpenImageKnowledge(imagePath);
                }), System.Windows.Threading.DispatcherPriority.ContextIdle);
            };
            window.Show();
        }

        /// <summary>
        /// Open the actual producer/configuration page of one confirmed Bot message.
        /// Never infer a knowledge or preset ID from a similar answer.
        /// </summary>
        public static void ShowBotReplyTarget(
            Window owner, string seller, string buyer, string answer,
            string sourceRecordId, string source, bool manuallyCorrected,
            string shopKey = "")
        {
            Initialize();
            ShopContext shop;
            try
            {
                shop = string.IsNullOrWhiteSpace(shopKey)
                    ? ShopContextLocator.ResolveRuntimeBySellerNick(seller)
                    : ShopContextLocator.ResolveRuntimeByShopId(shopKey);
                shopKey = shop.ShopId;
            }
            catch (Exception ex)
            {
                MessageBox.Show(owner, "无法确认消息所属店铺：" + ex.Message,
                    "查看Bot来源设置", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var route = BotReplySourceRouting.Resolve(source, manuallyCorrected);
            if (route.Kind == BotReplySourceRouting.RouteKind.AutoReplyRule)
            {
                var activeShopId = ActiveShopSessionRegistry.GetActiveShopId();
                var activeSeller = ActiveShopSessionRegistry.GetActiveSellerNick();
                var activeMismatch = !string.IsNullOrWhiteSpace(activeShopId)
                    ? !string.Equals(activeShopId, shop.ShopId, StringComparison.Ordinal)
                    : !string.IsNullOrWhiteSpace(activeSeller)
                        && !string.Equals(activeSeller, seller, StringComparison.Ordinal);
                if (activeMismatch)
                {
                    MessageBox.Show(owner,
                        "当前活动店铺与该消息所属店铺不同。为避免跨店修改，请切换至该消息所属店铺后重试。"
                        + "\n消息所属店铺 ShopId：" + shop.ShopId,
                        "店铺作用域保护", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                WndOption.MyShow(shop, null, OptionEnum.AutoReplyRules);
                return;
            }

            var window = new KnowledgeCenterWindow
            {
                RequestedSeller = seller,
                RequestedShopKey = shopKey
            };
            ShopScopedUiBridge.Attach(window, shop);
            if (owner != null) window.Owner = owner;
            window.Loaded += delegate
            {
                window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    var shell = window.Content as KnowledgeCenterV2Shell;
                    if (shell == null)
                    {
                        MessageBox.Show(window, "知识中心界面未加载，无法打开目标设置。",
                            "查看Bot来源设置", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    if (route.Kind == BotReplySourceRouting.RouteKind.LocalShortReply)
                    {
                        shell.OpenLocalShortReplyManager();
                        return;
                    }
                    if (route.Kind == BotReplySourceRouting.RouteKind.Preset)
                    {
                        if (shell.OpenPresetById(route.TargetId)) return;
                        MessageBox.Show(window,
                            "历史消息中的固定话术已被删除或配置不可读取。"
                            + "已转到这条消息的来源管理，避免错误打开其他话术。",
                            "历史话术不可定位", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else if (route.Kind == BotReplySourceRouting.RouteKind.KnowledgeRecord)
                    {
                        shell.OpenKnowledgeRecordById(route.TargetId);
                        return;
                    }
                    shell.OpenReplySourceById(sourceRecordId, answer);
                }), System.Windows.Threading.DispatcherPriority.ContextIdle);
            };
            window.Show();
        }

        private static void OnLoaded(object sender, RoutedEventArgs e)
        {
            var window = sender as KnowledgeCenterWindow;
            if (window == null) return;
            object marker;
            if (Installed.TryGetValue(window, out marker)) return;
            try { Installed.Add(window, new object()); } catch { return; }

            try
            {
                window.Title = "AI客服 - 智能知识中心";
                window.MinWidth = 1100;
                window.MinHeight = 720;
                window.Width = Math.Max(window.Width, 1320);
                window.Height = Math.Max(window.Height, 820);
                window.Content = new KnowledgeCenterV2Shell(window);
                Log.Info("智能知识中心界面已替换旧版知识管理页面。");
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("加载Knowledge Center V2界面失败，已阻止回退到旧版知识管理: " + ex.Message, 10);
                window.Content = new Border
                {
                    Background = Brushes.White,
                    Padding = new Thickness(28),
                    Child = new TextBlock
                    {
                        Text = "智能知识中心暂时无法加载。为保证数据来源唯一，旧版知识管理页面不会作为兜底。请检查日志后重试。",
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 16,
                        Foreground = Brushes.Firebrick
                    }
                };
            }
        }
    }

    internal sealed class KnowledgeCenterV2Shell : UserControl
    {
        private sealed class NavItem
        {
            public string Name { get; set; }
            public string DisplayName { get; set; }
            public Func<UIElement> Factory { get; set; }
            public override string ToString() { return DisplayName ?? Name; }
        }

        private readonly KnowledgeCenterWindow _owner;
        private readonly string _seller;
        private readonly string _shopId;
        private readonly ListBox _nav;
        private readonly ContentControl _content;
        private TextBlock _status;
        private readonly Dictionary<string, UIElement> _pages = new Dictionary<string, UIElement>(StringComparer.Ordinal);

        public KnowledgeCenterV2Shell(KnowledgeCenterWindow owner)
        {
            _owner = owner;
            _seller = !string.IsNullOrWhiteSpace(owner.RequestedSeller)
                ? owner.RequestedSeller : KnowledgeCenterV2Context.ResolveSeller(owner);
            _shopId = KnowledgeCenterV2Context.ResolveShopId(owner, _seller);

            var root = new Grid { Background = Brushes.White };
            KnowledgeV2ControlStyle.ApplyWorkspaceResources(root.Resources);
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var header = BuildHeader();
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(body, 1);
            root.Children.Add(body);

            _nav = new ListBox
            {
                Margin = new Thickness(8, 10, 6, 10),
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                FontSize = 13,
                ItemContainerStyle = BuildNavigationItemStyle()
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(_nav, "KnowledgeCenterV2.Navigation");
            ScrollViewer.SetVerticalScrollBarVisibility(_nav, ScrollBarVisibility.Auto);
            Grid.SetColumn(_nav, 0);
            body.Children.Add(_nav);

            _content = new ContentControl { Margin = new Thickness(6, 8, 10, 10) };
            Grid.SetColumn(_content, 1);
            body.Children.Add(_content);

            var items = new[]
            {
                Nav("总览", () => new KnowledgeV2OverviewPage(_seller, _shopId)),
                Nav("知识管理", () => new KnowledgeV2SectionHubPage(new[]
                {
                    new KnowledgeV2HubTab("知识", "文本知识", () => new KnowledgeV2RecordsPage(_owner, _seller, KnowledgeV2RecordsPageMode.All, OpenBotReplySourceSearch)),
                    new KnowledgeV2HubTab("图片知识", "图片知识", () => new KnowledgeV2VisualUnderstandingPage(_seller, _shopId, OpenImageKnowledgeReferences)),
                    new KnowledgeV2HubTab("短语直答", "短语直答", () => new LocalShortReplyManagerControl(_seller, _shopId)),
                    new KnowledgeV2HubTab("内置固定话术", "内置固定话术", () => new KnowledgeV2BotReplyManagementPage(_owner, _seller, _shopId, true))
                })),
                Nav("接待中心", () => new KnowledgeV2SectionHubPage(new[]
                {
                    new KnowledgeV2HubTab("Agent 自动接待", "Agent 自动接待", () => new KnowledgeV2ReceptionRulesPage(_seller, _shopId)),
                    new KnowledgeV2HubTab("接待决策", "接待决策记录", () => new KnowledgeV2ReceptionAuditPage(_seller, _shopId)),
                    new KnowledgeV2HubTab("测试台", "模拟接待测试", () => new KnowledgeV2DebuggerPage(_owner, _seller, _shopId))
                })),
                Nav("质量与治理", () => new KnowledgeV2QualityGovernancePage(_owner, _seller, _shopId)),
                Nav("回复与来源", () => new KnowledgeV2SectionHubPage(new[]
                {
                    new KnowledgeV2HubTab("Bot回复管理", "Bot 回复溯源", () => new KnowledgeV2BotReplyManagementPage(_owner, _seller, _shopId)),
                    new KnowledgeV2HubTab("历史聊天整理", "历史聊天学习", () => new KnowledgeV2ChatHistoryPage(_owner, _seller)),
                    new KnowledgeV2HubTab("买家消息管理", "买家消息记录", () => new BuyerMessageManagementPage(_owner, _seller))
                })),
                Nav("更多工具", () => new KnowledgeV2SectionHubPage(new[]
                {
                    new KnowledgeV2HubTab("导入导出", "备份与迁移", () => new KnowledgeV2ImportExportPage(_owner, _seller, _shopId)),
                    new KnowledgeV2HubTab("设置", "高级设置", () => new KnowledgeV2SettingsPage(_owner, _seller))
                }))
            };
            foreach (var item in items) _nav.Items.Add(item);
            _nav.SelectionChanged += delegate { Navigate(); };
            _nav.SelectedItem = _nav.Items.OfType<NavItem>().FirstOrDefault(x => x.Name == "总览");
            Content = root;

            Loaded += delegate
            {
                UpdateStatus();
                if (!string.IsNullOrWhiteSpace(_seller))
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        try
                        {
                            if (string.IsNullOrWhiteSpace(_shopId)) return;
                            var shop = ShopContextLocator.ResolveRuntimeByShopId(_shopId);
                            using (ShopSettingsScope.Enter(shop))
                                KnowledgeEngineV2Service.Warm(_seller);
                        }
                        catch { }
                    });
            };
        }

        private UIElement BuildHeader()
        {
            var grid = new Grid
            {
                Margin = new Thickness(14, 12, 14, 4),
                Background = new SolidColorBrush(Color.FromRgb(248, 250, 253))
            };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titlePanel = new StackPanel { Margin = new Thickness(12, 8, 20, 8) };
            titlePanel.Children.Add(new TextBlock
            {
                Text = "智能知识中心",
                FontSize = 22,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(28, 39, 56))
            });
            _status = new TextBlock
            {
                Text = "统一管理当前店铺的文本知识、图片知识、接待规则、质量治理与回复来源。",
                Foreground = Brushes.DimGray,
                Margin = new Thickness(0, 4, 0, 0)
            };
            titlePanel.Children.Add(_status);
            Grid.SetColumn(titlePanel, 0);
            grid.Children.Add(titlePanel);

            var buttonPanel = new WrapPanel
            {
                Margin = new Thickness(10, 10, 10, 8),
                VerticalAlignment = VerticalAlignment.Center
            };
            var help = Button("使用帮助", 92);
            help.Click += delegate { KnowledgeCenterHelpWindow.MyShow(_owner, _seller); };
            buttonPanel.Children.Add(help);
            Grid.SetColumn(buttonPanel, 1);
            grid.Children.Add(buttonPanel);
            return grid;
        }

        private static Button Button(string text, double width)
        {
            return new Button { Content = text, Width = width, Height = 30, Margin = new Thickness(0, 0, 8, 0) };
        }

        internal void OpenImageKnowledge(string imagePath)
        {
            SelectNav("图片知识");
            var page = GetHubPage<KnowledgeV2VisualUnderstandingPage>("图片知识");
            if (page != null && !string.IsNullOrWhiteSpace(imagePath))
                page.ImportImageFile(imagePath);
        }

        internal void OpenReplySourceById(string sourceRecordId, string answer)
        {
            SelectNav("Bot回复管理");
            var page = GetHubPage<KnowledgeV2BotReplyManagementPage>("Bot回复管理");
            if (page != null) page.OpenSourceById(sourceRecordId, answer);
        }

        internal bool OpenPresetById(string presetId)
        {
            SelectNav("内置固定话术");
            var page = GetHubPage<KnowledgeV2BotReplyManagementPage>("内置固定话术");
            return page != null && page.OpenPresetById(presetId);
        }

        internal void OpenLocalShortReplyManager()
        {
            SelectNav("短语直答");
        }


        public void OpenImageKnowledgeReferences(string imageKnowledgeId)
        {
            imageKnowledgeId = (imageKnowledgeId ?? string.Empty).Trim();
            if (imageKnowledgeId.Length == 0) return;
            SelectNav("知识");
            var page = GetHubPage<KnowledgeV2RecordsPage>("知识");
            if (page == null) return;
            page.PrepareForEvidenceSearch();
            var hub = _content.Content as KnowledgeV2SectionHubPage;
            if (hub != null) hub.ApplyGlobalSearch(imageKnowledgeId);
        }

        internal void OpenKnowledgeRecordById(string recordId)
        {
            SelectNav("知识");
            var page = GetHubPage<KnowledgeV2RecordsPage>("知识");
            if (page != null) page.OpenRecordById(recordId);
        }

        internal void OpenReplySource(string reply)
        {
            SelectNav("Bot回复管理");
            var page = GetHubPage<KnowledgeV2BotReplyManagementPage>("Bot回复管理");
            if (page != null) page.OpenSourceSearch(reply);
        }

        internal void OpenPresetManager(string reply)
        {
            SelectNav("内置固定话术");
            var page = GetHubPage<KnowledgeV2BotReplyManagementPage>("内置固定话术");
            if (page != null) page.OpenPresetSearch(reply);
        }

        private static NavItem Nav(string name, Func<UIElement> factory)
        {
            return new NavItem { Name = name, DisplayName = FriendlyNavigationName(name), Factory = factory };
        }

        private static string FriendlyNavigationName(string name)
        {
            switch (name)
            {
                case "总览": return "知识总览";
                case "知识管理": return "知识管理";
                case "接待中心": return "接待中心";
                case "回复与来源": return "回复与来源";
                case "更多工具": return "更多工具";
                case "文本知识": case "知识": case "全部知识": return "文本知识";
                case "图片知识": return "图片知识";
                case "商品知识": return "商品知识";
                case "流程": case "业务流程知识": return "业务流程知识";
                case "接待决策": return "接待决策记录";
                case "接待规则": return "接待规则";
                case "Reception Agent 接待流程": return "自动接待流程";
                case "学习": return "待确认知识";
                case "冲突": case "知识冲突检查": return "知识冲突检查";
                case "知识质量": case "知识质量反馈": return "知识质量反馈";
                case "修订候选": case "AI 修订候选": return "AI 修订候选";
                case "知识治理": case "知识治理中心": return "知识治理中心";
                case "质量与治理": return "质量与治理";
                case "测试台": return "模拟接待测试";
                case "导入导出": return "备份与迁移";
                case "智能导入": return "AI 智能导入";
                case "历史聊天整理": return "历史聊天学习";
                case "买家消息管理": return "买家消息记录";
                case "Bot回复管理": return "Bot 回复溯源";
                case "短语直答": case "短消息回复": return "短语直答";
                case "内置固定话术": return "内置固定话术";
                case "优化记录": return "AI 优化记录";
                case "设置": return "高级设置";
                default: return name;
            }
        }

        private static Style BuildNavigationItemStyle()
        {
            var style = new Style(typeof(ListBoxItem));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(12, 8, 8, 8)));
            style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(4, 1, 4, 1)));
            style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
            style.Setters.Add(new Setter(Control.FontSizeProperty, 13.0));
            return style;
        }

        private void Navigate()
        {
            var item = _nav.SelectedItem as NavItem;
            if (item == null || item.Factory == null) return;
            UIElement page;
            if (!_pages.TryGetValue(item.Name, out page))
            {
                page = item.Factory();
                _pages[item.Name] = page;
            }
            _content.Content = page;
        }

        private static string ResolveHubName(string name)
        {
            switch (name)
            {
                case "知识": case "文本知识": case "全部知识": case "商品知识": case "流程": case "业务流程知识": case "智能导入":
                case "图片知识": return "知识管理";
                case "接待规则": case "Reception Agent 接待流程": case "接待决策": case "测试台": return "接待中心";
                case "学习": case "冲突": case "知识冲突检查": case "知识质量": case "知识质量反馈": case "修订候选": case "AI 修订候选": case "知识治理": case "知识治理中心": case "质量与治理": case "优化记录": case "AI 优化记录": return "质量与治理";
                case "Bot回复管理": case "历史聊天整理": case "买家消息管理": return "回复与来源";
                case "短语直答": case "短消息回复": case "内置固定话术": return "知识管理";
                case "导入导出": case "设置": return "更多工具";
                default: return name;
            }
        }

        private void SelectNav(string name)
        {
            var hubName = ResolveHubName(name);
            foreach (var item in _nav.Items.OfType<NavItem>())
            {
                if (item.Name != hubName) continue;
                _nav.SelectedItem = item;
                break;
            }
            var hub = _content.Content as KnowledgeV2SectionHubPage;
            if (hub != null && !string.Equals(hubName, name, StringComparison.Ordinal))
                hub.SelectPage(name);
        }

        private T GetHubPage<T>(string key) where T : class
        {
            var hub = _content.Content as KnowledgeV2SectionHubPage;
            return hub == null ? null : hub.GetPage(key) as T;
        }

        public void OpenBotReplySearch(string question, string answer)
        {
            SelectNav("Bot回复管理");
            var page = GetHubPage<KnowledgeV2BotReplyManagementPage>("Bot回复管理");
            if (page != null) page.OpenKnowledgeSearch(question, answer);
        }

        public void OpenBotReplySourceSearch(string answer)
        {
            SelectNav("Bot回复管理");
            var page = GetHubPage<KnowledgeV2BotReplyManagementPage>("Bot回复管理");
            if (page != null) page.OpenSourceSearch(answer);
        }

        private void UpdateStatus()
        {
            if (_status == null) return;
            if (string.IsNullOrWhiteSpace(_seller) || string.IsNullOrWhiteSpace(_shopId))
            {
                _status.Text = "当前店铺身份尚未确认，知识编辑和店铺级检索暂不可用。";
                return;
            }
            _status.Text = "当前店铺：" + _seller + "　·　店铺知识与回复配置已隔离";
        }
    }





    internal static class KnowledgeV2PageLifecycle
    {
        private sealed class LoadMarker { public int Started; }
        private static readonly ConditionalWeakTable<FrameworkElement, LoadMarker> Markers =
            new ConditionalWeakTable<FrameworkElement, LoadMarker>();

        // Cached WPF tab content can be unloaded and loaded again when users switch
        // work areas. Load remote data once; explicit Refresh remains the safe reload path.
        public static void LoadOnce(FrameworkElement page, Action load)
        {
            if (page == null || load == null) return;
            var marker = Markers.GetValue(page, _ => new LoadMarker());
            page.Loaded += delegate
            {
                if (Interlocked.Exchange(ref marker.Started, 1) == 0) load();
            };
        }
    }

    internal sealed class KnowledgeV2HubTab
    {
        public string Key { get; private set; }
        public string Title { get; private set; }
        public Func<UIElement> Factory { get; private set; }

        public KnowledgeV2HubTab(string key, string title, Func<UIElement> factory)
        {
            Key = key ?? string.Empty;
            Title = title ?? key ?? string.Empty;
            Factory = factory;
        }
    }

    /// <summary>
    /// Groups related Knowledge V2 pages behind a small set of clear work areas.
    /// Child pages are created on first use and remain cached for the lifetime
    /// of the center, preserving their editor state and exact source routing.
    /// </summary>
    internal sealed class KnowledgeV2SectionHubPage : UserControl, IKnowledgeV2Searchable, IKnowledgeV2Refreshable
    {
        private readonly TabControl _tabs;
        private readonly Dictionary<string, TabItem> _tabItems =
            new Dictionary<string, TabItem>(StringComparer.Ordinal);
        private readonly Dictionary<string, UIElement> _pages =
            new Dictionary<string, UIElement>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _appliedSearchByKey =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private string _globalSearch = string.Empty;

        public event Action ActivePageChanged;

        public bool SupportsCurrentPageSearch
        {
            get { return CurrentPage() is IKnowledgeV2Searchable; }
        }

        public bool SupportsCurrentPageRefresh
        {
            get { return CurrentPage() is IKnowledgeV2Refreshable; }
        }

        public KnowledgeV2SectionHubPage(IEnumerable<KnowledgeV2HubTab> tabs)
        {
            _tabs = new TabControl { Margin = new Thickness(2, 0, 2, 2) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(_tabs, "KnowledgeCenterV2.HubTabs");
            foreach (var spec in tabs ?? Enumerable.Empty<KnowledgeV2HubTab>())
            {
                if (spec == null || string.IsNullOrWhiteSpace(spec.Key) || spec.Factory == null
                    || _tabItems.ContainsKey(spec.Key)) continue;
                var item = new TabItem { Header = spec.Title, Tag = spec };
                _tabItems.Add(spec.Key, item);
                _tabs.Items.Add(item);
            }
            _tabs.SelectionChanged += (s, e) =>
            {
                if (!ReferenceEquals(e.Source, _tabs)) return;
                var selected = _tabs.SelectedItem as TabItem;
                if (selected != null) EnsurePage(selected);
                NotifyActivePageChanged();
            };
            Content = _tabs;
            if (_tabs.Items.Count > 0) _tabs.SelectedIndex = 0;
        }

        public void SelectPage(string key)
        {
            var tabKey = ResolveTabKey(key);
            TabItem item;
            if (string.IsNullOrWhiteSpace(tabKey) || !_tabItems.TryGetValue(tabKey, out item)) return;
            _tabs.SelectedItem = item;
            var page = EnsurePage(item);
            ApplyAlias(page, key, true);
            NotifyActivePageChanged();
        }

        public UIElement GetPage(string key)
        {
            var tabKey = ResolveTabKey(key);
            TabItem item;
            if (string.IsNullOrWhiteSpace(tabKey) || !_tabItems.TryGetValue(tabKey, out item)) return null;
            var page = EnsurePage(item);
            ApplyAlias(page, key, false);
            return page;
        }

        private static string ResolveTabKey(string key)
        {
            switch ((key ?? string.Empty).Trim())
            {
                case "文本知识":
                case "全部知识":
                case "智能导入":
                    return "知识";
                case "短消息回复":
                    return "短语直答";
                case "商品知识":
                case "流程":
                case "业务流程知识":
                    return "知识";
                case "冲突":
                case "知识冲突检查":
                case "知识质量":
                case "知识质量反馈":
                case "修订候选":
                case "AI 修订候选":
                case "知识治理":
                case "知识治理中心":
                case "优化记录":
                case "AI 优化记录":
                    return "质量与治理";
                default:
                    return (key ?? string.Empty).Trim();
            }
        }

        private void NotifyActivePageChanged()
        {
            var handler = ActivePageChanged;
            if (handler != null) handler();
        }

        private static void ApplyAlias(UIElement page, string requestedKey, bool openTool)
        {
            var records = page as KnowledgeV2RecordsPage;
            if (records != null)
            {
                if (requestedKey == "商品知识") records.ApplyCategoryShortcut("product_scope");
                else if (requestedKey == "流程" || requestedKey == "业务流程知识") records.ApplyCategoryShortcut("process_scope");
                else if (requestedKey == "知识" || requestedKey == "文本知识" || requestedKey == "全部知识") records.ApplyCategoryShortcut("all");
                else if (openTool && requestedKey == "智能导入") records.OpenSmartImport();
            }

            var quality = page as KnowledgeV2QualityGovernancePage;
            if (openTool && quality != null) quality.OpenTool(requestedKey);
        }

        public void ApplyGlobalSearch(string text)
        {
            _globalSearch = text ?? string.Empty;
            var selected = _tabs.SelectedItem as TabItem;
            var spec = selected == null ? null : selected.Tag as KnowledgeV2HubTab;
            if (spec != null) _appliedSearchByKey[spec.Key] = _globalSearch;
            var searchable = CurrentPage() as IKnowledgeV2Searchable;
            if (searchable != null) searchable.ApplyGlobalSearch(_globalSearch);
        }

        public void RefreshView()
        {
            var refreshable = CurrentPage() as IKnowledgeV2Refreshable;
            if (refreshable != null) refreshable.RefreshView();
        }

        private UIElement CurrentPage()
        {
            var item = _tabs.SelectedItem as TabItem;
            return item == null ? null : EnsurePage(item);
        }

        private UIElement EnsurePage(TabItem item)
        {
            var spec = item == null ? null : item.Tag as KnowledgeV2HubTab;
            if (spec == null) return null;
            UIElement page;
            if (!_pages.TryGetValue(spec.Key, out page))
            {
                page = spec.Factory();
                if (page == null) return null;
                _pages[spec.Key] = page;
                item.Content = page;
            }
            var searchable = page as IKnowledgeV2Searchable;
            string appliedSearch;
            if (searchable != null
                && (!_appliedSearchByKey.TryGetValue(spec.Key, out appliedSearch)
                    || !string.Equals(appliedSearch, _globalSearch, StringComparison.Ordinal)))
            {
                searchable.ApplyGlobalSearch(_globalSearch);
                _appliedSearchByKey[spec.Key] = _globalSearch;
            }
            return page;
        }
    }

    /// <summary>
    /// A single entry point for four related review tools. Their audited workflows
    /// remain intact; this removes four empty intermediate tabs, not capabilities.
    /// </summary>
    internal sealed class KnowledgeV2QualityGovernancePage : UserControl
    {
        private readonly Window _owner;
        private readonly string _seller;
        private readonly string _shopId;

        public KnowledgeV2QualityGovernancePage(Window owner, string seller, string shopKey)
        {
            _owner = owner;
            _seller = seller ?? string.Empty;
            _shopId = (shopKey ?? string.Empty).Trim();
            Build();
        }

        private void Build()
        {
            var root = new StackPanel { Margin = new Thickness(8, 4, 12, 12) };
            root.Children.Add(new TextBlock
            {
                Text = "质量与治理",
                FontSize = 22,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(34, 47, 66))
            });
            root.Children.Add(new TextBlock
            {
                Text = "把冲突核对、真实使用质量和知识治理集中在一个入口。低风险 FAQ 仅在完整真人问答证据通过自动门禁后发布；人工治理操作保留权限校验与可回滚记录，高风险业务继续执行独立安全门禁。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(112, 124, 141)),
                Margin = new Thickness(0, 6, 0, 14),
                MaxWidth = 900
            });

            var grid = new Grid();
            for (var i = 0; i < 3; i++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            AddToolCard(grid, 0, 0, "知识冲突检查",
                "核对同一业务对象下的不同答案、商品范围和适用条件，避免把不同规格误判为冲突。",
                "检查冲突", OpenConflict);
            AddToolCard(grid, 0, 1, "知识质量反馈",
                "查看真实发送、买家认可、人工纠正和撤回记录；此处只读，不会自动修改知识。",
                "查看质量", OpenQuality);
            AddToolCard(grid, 0, 2, "知识治理中心",
                "集中处理低质量、待复核、过期和长期未使用知识；修订候选也在这里统一管理。",
                "打开治理", OpenGovernance);
            AddToolCard(grid, 1, 0, "AI 优化记录",
                "查看历史学习、人工纠正、智能导入和修订动作；这里只读追溯，不直接修改生产知识。",
                "查看记录", OpenOptimizationHistory);
            root.Children.Add(grid);
            Content = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = root
            };
        }

        private void AddToolCard(Grid grid, int row, int column, string title,
            string description, string actionLabel, Action action)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 10, 10) };
            panel.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(45, 59, 78))
            });
            panel.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(112, 124, 141)),
                Margin = new Thickness(0, 6, 0, 10),
                MinHeight = 42
            });
            var button = new Button
            {
                Content = actionLabel,
                Width = 108,
                Height = 32,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            button.Click += delegate { Run(action); };
            panel.Children.Add(button);
            var card = new Border
            {
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 231, 238)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14),
                Margin = new Thickness(0, 0, 8, 8),
                Child = panel
            };
            Grid.SetRow(card, row);
            Grid.SetColumn(card, column);
            grid.Children.Add(card);
        }

        public void OpenTool(string key)
        {
            switch ((key ?? string.Empty).Trim())
            {
                case "冲突":
                case "知识冲突检查": OpenConflict(); break;
                case "知识质量":
                case "知识质量反馈": OpenQuality(); break;
                case "修订候选":
                case "AI 修订候选": OpenRevisions(); break;
                case "知识治理":
                case "知识治理中心": OpenGovernance(); break;
                case "优化记录":
                case "AI 优化记录": OpenOptimizationHistory(); break;
            }
        }

        private void Run(Action action)
        {
            try { if (action != null) action(); }
            catch (Exception ex)
            {
                MessageBox.Show(Window.GetWindow(this), "打开功能失败：" + ex.Message,
                    "质量与治理", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void OpenConflict()
        {
            var window = new Window
            {
                Owner = _owner,
                Title = "知识冲突检查",
                Width = 1180,
                Height = 760,
                MinWidth = 920,
                MinHeight = 600,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new KnowledgeV2ConflictPage(_owner, _seller)
            };
            KnowledgeV2ControlStyle.ApplyWorkspaceWindow(window);
            window.ShowDialog();
        }

        private void OpenQuality()
        {
            new KnowledgeV2QualityWindow(_owner, _seller).ShowDialog();
        }

        private void OpenRevisions()
        {
            new KnowledgeV2RevisionWindow(_owner, _seller).ShowDialog();
        }

        private void OpenGovernance()
        {
            new KnowledgeV2GovernanceWindow(_owner, _seller).ShowDialog();
        }

        private void OpenOptimizationHistory()
        {
            var window = new Window
            {
                Owner = _owner,
                Title = "AI 优化记录",
                Width = 1180,
                Height = 760,
                MinWidth = 920,
                MinHeight = 600,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new KnowledgeV2AiOptimizationHistoryPage(_owner, _seller, _shopId)
            };
            KnowledgeV2ControlStyle.ApplyWorkspaceWindow(window);
            window.ShowDialog();
        }
    }

    /// <summary>
    /// Operator landing page: a single, shop-scoped overview of the Knowledge V2
    /// corpus, learning queue, conflicts, images and reception configuration.
    /// It contains navigation shortcuts but never changes production data.
    /// </summary>
    internal sealed class KnowledgeV2OverviewPage : UserControl, IKnowledgeV2Refreshable
    {
        private sealed class OverviewSnapshot
        {
            public int Total;
            public int LearningCandidates;
            public int Conflicts;
            public int ProductBound;
            public int Images;
            public int Procedures;
            public bool EngineEnabled;
            public string EngineMode = string.Empty;
            public bool ManualOverridesEnabled;
            public int WorkflowCount;
            public long WorkflowRevision;
            public DateTime IndexBuiltAt;
            public readonly List<string> Errors = new List<string>();
        }

        private readonly string _seller;
        private readonly string _shopId;
        private bool _loading;
        private readonly TextBlock _total = new TextBlock();
        private readonly TextBlock _candidates = new TextBlock();
        private readonly TextBlock _conflicts = new TextBlock();
        private readonly TextBlock _products = new TextBlock();
        private readonly TextBlock _images = new TextBlock();
        private readonly TextBlock _procedures = new TextBlock();
        private readonly TextBlock _engineState = new TextBlock();
        private readonly TextBlock _agentState = new TextBlock();
        private readonly TextBlock _rulesState = new TextBlock();
        private readonly TextBlock _workflowState = new TextBlock();
        private readonly TextBlock _indexState = new TextBlock();
        private TextBlock _status = new TextBlock();

        public KnowledgeV2OverviewPage(string seller, string shopKey)
        {
            _seller = (seller ?? string.Empty).Trim();
            _shopId = (shopKey ?? string.Empty).Trim();
            Build();
            Loaded += delegate { RefreshView(); };
        }

        private void Build()
        {
            var body = new StackPanel { Margin = new Thickness(6, 2, 8, 12) };
            body.Children.Add(new TextBlock
            {
                Text = "知识总览",
                FontSize = 24,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(31, 42, 58))
            });
            body.Children.Add(new TextBlock
            {
                Text = "先整理可信知识，再检查 AI 学习和冲突；Knowledge V2 Agent 会自动学习接待策略和流程，通常不需要手动配置。所有数据均属于当前店铺。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(111, 123, 140)),
                Margin = new Thickness(0, 5, 0, 12)
            });

            var metrics = new Grid { Margin = new Thickness(0, 0, 0, 14) };
            for (var i = 0; i < 3; i++)
                metrics.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var i = 0; i < 2; i++)
                metrics.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            AddMetric(metrics, 0, 0, "知识总量", _total, "当前店铺的文本知识");
            AddMetric(metrics, 0, 1, "待确认知识", _candidates, "在文本知识中筛选并核实");
            AddMetric(metrics, 0, 2, "待核实冲突", _conflicts, "可能存在答案或适用范围冲突");
            AddMetric(metrics, 1, 0, "关联商品", _products, "已绑定商品范围的知识");
            AddMetric(metrics, 1, 1, "图片知识", _images, "图片、OCR 与命中规则");
            AddMetric(metrics, 1, 2, "业务流程知识", _procedures, "可作为业务说明的流程记录");
            body.Children.Add(metrics);

            AddSection(body, "运行状态", "这些状态只读取当前店铺的 Agent 流程和可选人工覆盖，不会修改配置。");
            var statusCard = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(248, 250, 253)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 231, 238)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 0, 0, 12)
            };
            var statusPanel = new StackPanel();
            statusPanel.Children.Add(StatusRow("知识引擎", _engineState));
            statusPanel.Children.Add(StatusRow("Agent 自动接待", _agentState));
            statusPanel.Children.Add(StatusRow("高级人工覆盖", _rulesState));
            statusPanel.Children.Add(StatusRow("已生效流程", _workflowState));
            statusPanel.Children.Add(StatusRow("检索索引", _indexState));
            statusCard.Child = statusPanel;
            body.Children.Add(statusCard);

            AddSection(body, "工作区", "日常功能已按知识维护、接待配置、学习质量、回复溯源和高级工具分组。请从左侧导航进入对应工作区；这里仅展示当前店铺状态，不再重复列出整套功能按钮。");
            var navigationNote = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(248, 250, 253)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 231, 238)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Child = new TextBlock
                {
                    Text = "常用操作：知识维护进入“知识管理”；待确认知识在文本知识中筛选；Agent 接待、决策记录和模拟测试进入“接待中心”；质量问题进入“质量与治理”；备份进入“更多工具”。",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Color.FromRgb(91, 103, 122))
                }
            };
            body.Children.Add(navigationNote);

            _status = new TextBlock
            {
                Margin = new Thickness(0, 10, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(111, 123, 140)),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11
            };
            body.Children.Add(_status);
            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = body
            };
            Content = scroll;
        }

        public void RefreshView()
        {
            if (_loading) return;
            if (string.IsNullOrWhiteSpace(_seller) || string.IsNullOrWhiteSpace(_shopId))
            {
                _status.Text = "当前店铺身份尚未确认，无法读取知识总览。请先完成店铺绑定。";
                return;
            }
            _loading = true;
            _status.Text = "正在读取当前店铺的知识与接待状态…";
            Task.Run(() => LoadSnapshot())
                .ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
                {
                    _loading = false;
                    if (t.IsFaulted)
                    {
                        _status.Text = "读取总览失败：" + t.Exception.GetBaseException().Message;
                        return;
                    }
                    ApplySnapshot(t.Result);
                })));
        }

        private OverviewSnapshot LoadSnapshot()
        {
            var result = new OverviewSnapshot();
            var shop = ShopContextLocator.ResolveRuntimeByShopId(_shopId);
            if (shop == null || !shop.HasStableSellerId
                || !string.Equals(shop.ShopId, _shopId, StringComparison.Ordinal)
                || (!DirectOrderIdentityResolver.IdentityEquals(shop.SellerNick, _seller)
                    && !DirectOrderIdentityResolver.IdentityEquals(shop.DisplayName, _seller)))
                throw new InvalidOperationException("当前店铺身份与 ShopId 不匹配，已停止读取。");

            using (ShopSettingsScope.Enter(shop))
            {
                try
                {
                    var stats = KnowledgeEngineV2Service.GetStats(_seller);
                    result.Total = stats.Total;
                    result.LearningCandidates = stats.LearningCandidates;
                    result.Conflicts = stats.Conflicts;
                    result.ProductBound = stats.ProductBound;
                    result.Procedures = stats.Procedures;
                    result.IndexBuiltAt = stats.SnapshotBuiltAt;
                    result.EngineEnabled = KnowledgeEngineV2Service.IsEnabled(_seller);
                    result.EngineMode = KnowledgeEngineV2Service.GetMode(_seller) ?? string.Empty;
                }
                catch (Exception ex) { result.Errors.Add("知识数据：" + ex.Message); }

                try
                {
                    var rules = JObject.Parse(ShopReceptionConfigService.GetJson(_seller));
                    result.ManualOverridesEnabled = rules.Value<bool?>("enabled") == true;
                }
                catch (Exception ex) { result.Errors.Add("接待规则：" + ex.Message); }

                try
                {
                    var catalog = JObject.Parse(ReceptionWorkflowCatalogService.GetActiveJson(_seller, _shopId));
                    var flows = catalog["flows"] as JArray;
                    result.WorkflowCount = flows == null ? 0 : flows.Count;
                    result.WorkflowRevision = catalog.Value<long?>("published_revision")
                        ?? catalog.Value<long?>("catalog_revision") ?? 0;
                }
                catch (Exception ex) { result.Errors.Add("自动接待流程：" + ex.Message); }
            }

            try
            {
                result.Images = VisualImageKnowledgeService.Load(_shopId, _seller)
                    .Count(x => x != null && x.Enabled);
            }
            catch (Exception ex) { result.Errors.Add("图片知识：" + ex.Message); }
            return result;
        }

        private void ApplySnapshot(OverviewSnapshot snapshot)
        {
            _total.Text = snapshot.Total.ToString();
            _candidates.Text = snapshot.LearningCandidates.ToString();
            _conflicts.Text = snapshot.Conflicts.ToString();
            _products.Text = snapshot.ProductBound.ToString();
            _images.Text = snapshot.Images.ToString();
            _procedures.Text = snapshot.Procedures.ToString();
            _engineState.Text = (snapshot.EngineEnabled ? "已启用" : "未启用")
                + (string.IsNullOrWhiteSpace(snapshot.EngineMode) ? string.Empty : " · " + snapshot.EngineMode);
            _agentState.Text = "内置能力 · 由机器人自动回复管线驱动";
            _rulesState.Text = snapshot.ManualOverridesEnabled ? "已启用" : "未启用（默认无需配置）";
            _workflowState.Text = snapshot.WorkflowCount + " 条流程 · 目录修订 " + snapshot.WorkflowRevision;
            _indexState.Text = snapshot.IndexBuiltAt == DateTime.MinValue
                ? "尚未构建"
                : snapshot.IndexBuiltAt.ToString("yyyy-MM-dd HH:mm:ss");
            _status.Text = snapshot.Errors.Count == 0
                ? "已更新。统计范围：当前 ShopId；总览不会触发 AI 学习、自动回复或配置修改。"
                : "部分统计暂不可用：" + string.Join("；", snapshot.Errors)
                    + "。其余可用统计已更新。";
        }

        private static void AddMetric(Grid grid, int row, int column, string title, TextBlock value, string hint)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(113, 125, 142))
            });
            value.FontSize = 23;
            value.FontWeight = FontWeights.SemiBold;
            value.Foreground = new SolidColorBrush(Color.FromRgb(36, 49, 68));
            value.Margin = new Thickness(0, 4, 0, 2);
            panel.Children.Add(value);
            panel.Children.Add(new TextBlock
            {
                Text = hint,
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(145, 155, 168)),
                TextWrapping = TextWrapping.Wrap
            });
            var card = new Border
            {
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(230, 234, 239)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 0, 8, 8),
                Child = panel
            };
            Grid.SetRow(card, row);
            Grid.SetColumn(card, column);
            grid.Children.Add(card);
        }

        private static void AddSection(Panel panel, string title, string description)
        {
            panel.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                Margin = new Thickness(0, 5, 0, 2)
            });
            panel.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(119, 131, 148)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 7)
            });
        }

        private static UIElement StatusRow(string label, TextBlock value)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var title = new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(102, 116, 135)),
                VerticalAlignment = VerticalAlignment.Center
            };
            value.FontSize = 12;
            value.Foreground = new SolidColorBrush(Color.FromRgb(45, 59, 78));
            value.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(title, 0);
            Grid.SetColumn(value, 1);
            row.Children.Add(title);
            row.Children.Add(value);
            return row;
        }

    }

    /// <summary>Display-only source route from immutable generation evidence.
    /// Legacy generic source labels do not identify a particular configuration record.
    /// </summary>
    internal static class BotReplySourceRouting
    {
        internal enum RouteKind { SourceRecord, Preset, KnowledgeRecord, AutoReplyRule, LocalShortReply }

        internal sealed class Route
        {
            public RouteKind Kind;
            public string TargetId;
            public string Path;
            public string Evidence;
        }

        public static Route Resolve(string source, bool manuallyCorrected)
        {
            source = (source ?? string.Empty).Trim();
            var fallback = new Route
            {
                Kind = RouteKind.SourceRecord,
                TargetId = string.Empty,
                Path = "回复与来源 → Bot 回复溯源",
                Evidence = manuallyCorrected
                    ? "此消息的来源已被人工更正。仅能确认更正记录，不能据此证明原始生成配置。"
                    : "没有保存可验证的配置条目ID。可查看这条消息的溯源记录，不能凭回复相似度定位配置。"
            };
            if (manuallyCorrected) return fallback;

            const string presetPrefix = "内置话术：";
            if (source.StartsWith(presetPrefix, StringComparison.Ordinal))
            {
                var open = source.LastIndexOf('（');
                if (open > presetPrefix.Length && source.EndsWith("）", StringComparison.Ordinal))
                {
                    var id = source.Substring(open + 1, source.Length - open - 2).Trim();
                    if (id.Length > 0)
                        return new Route
                        {
                            Kind = RouteKind.Preset, TargetId = id,
                            Path = "知识管理 → 内置固定话术 → " + id,
                            Evidence = "发送时保存的话术ID；如该条目之后已删除，管理页会明确提示。"
                        };
                }
            }

            const string knowledgePrefix = "本地知识V2（记录ID：";
            if (source.StartsWith(knowledgePrefix, StringComparison.Ordinal)
                && source.EndsWith("）", StringComparison.Ordinal))
            {
                var id = source.Substring(knowledgePrefix.Length,
                    source.Length - knowledgePrefix.Length - 1).Trim();
                if (id.Length > 0)
                    return new Route
                    {
                        Kind = RouteKind.KnowledgeRecord, TargetId = id,
                        Path = "智能知识中心 → 知识管理 → 文本知识 → " + id,
                        Evidence = "本地知识引擎直接回复时保存的命中记录ID。"
                    };
            }

            if (source == "短语直答" || source == "本地短消息回复")
                return new Route
                {
                    Kind = RouteKind.LocalShortReply, TargetId = string.Empty,
                    Path = "知识管理 → 短语直答",
                    Evidence = "来自当前店铺启用的精确短语直答规则；编辑只影响后续消息。"
                };

            if (source == "首条咨询固定回复" || source == "下班自动回复")
                return new Route
                {
                    Kind = RouteKind.AutoReplyRule, TargetId = string.Empty,
                    Path = "设置 → 回复与通知 → 自动回复规则",
                    Evidence = "来自固定规则链路；该设置页管理规则，历史消息不随设置修改。"
                };

            if (source.IndexOf("知识", StringComparison.Ordinal) >= 0)
            {
                fallback.Evidence = "来源指向知识链路，但历史记录没有保存具体知识ID；不能自动定位相似答案。";
            }
            return fallback;
        }
    }

    internal static class KnowledgeCenterV2Context
    {
        internal static ShopContext RequireExactShopId(string seller, string shopId)
        {
            if (string.IsNullOrWhiteSpace(seller) || string.IsNullOrWhiteSpace(shopId))
                throw new InvalidOperationException("缺少明确的卖家或ShopId，已阻止跨店访问。");
            var shop = ShopContextLocator.ResolveRuntimeByShopId(shopId);
            if (shop == null || !string.Equals(shop.ShopId, shopId, StringComparison.Ordinal)
                || (!string.Equals(shop.SellerNick, seller, StringComparison.Ordinal)
                    && !string.Equals(shop.DisplayName, seller, StringComparison.Ordinal)))
                throw new InvalidOperationException("知识中心卖家与ShopId不匹配，已阻止跨店访问。");
            return shop;
        }

        // Historical helper name retained for source compatibility; the value is ShopId.
        internal static ShopContext RequireExactShop(string seller, string shopKey)
        {
            return RequireExactShopId(seller, shopKey);
        }

        public static string ResolveSeller(Window owner)
        {
            try
            {
                var attached = ShopScopedUiBridge.Get(owner);
                if (attached != null)
                {
                    if (!string.IsNullOrWhiteSpace(attached.SellerNick))
                        return attached.SellerNick;
                    var exactQn = ShopContextLocator.FindConnectedQnByShopId(attached.ShopId);
                    if (exactQn != null && exactQn.Seller != null)
                        return (exactQn.Seller.Nick ?? string.Empty).Trim();
                    return string.Empty;
                }

                var current = QN.CurQN;
                if (current != null && current.Seller != null
                    && !string.IsNullOrWhiteSpace(current.Seller.Nick))
                    return current.Seller.Nick.Trim();
                var qns = QN.QNSet == null ? new QN[0] : QN.QNSet.ToArray();
                var first = qns.FirstOrDefault(x => x != null && x.Seller != null
                    && !string.IsNullOrWhiteSpace(x.Seller.Nick));
                return first == null ? string.Empty : first.Seller.Nick.Trim();
            }
            catch { return string.Empty; }
        }

        public static string ResolveShopId(Window owner, string seller)
        {
            try
            {
                var knowledgeWindow = owner as KnowledgeCenterWindow;
                if (knowledgeWindow != null
                    && !string.IsNullOrWhiteSpace(knowledgeWindow.RequestedShopKey))
                    return knowledgeWindow.RequestedShopKey.Trim();
                var attached = ShopScopedUiBridge.Get(owner);
                if (attached != null) return attached.ShopId;
                var current = QN.CurQN;
                if (current != null && current.Seller != null
                    && string.Equals((current.Seller.Nick ?? string.Empty).Trim(),
                        (seller ?? string.Empty).Trim(), StringComparison.Ordinal))
                    return ShopIdentityResolver.Resolve(current.Seller).ShopId;
                return ShopContextLocator.ResolveRuntimeBySellerNick(seller).ShopId;
            }
            catch { return string.Empty; }
        }

        // Historical helper name retained for source compatibility only.
        public static string ResolveShopKey(Window owner, string seller)
        {
            return ResolveShopId(owner, seller);
        }
    }

    internal static class KnowledgeV2ControlStyle
    {
        internal static void ApplyWorkspaceWindow(Window window)
        {
            if (window != null) ApplyWorkspaceResources(window.Resources);
        }

        internal static void ApplyWorkspaceResources(ResourceDictionary resources)
        {
            if (resources == null) return;
            var font = new FontFamily("Microsoft YaHei UI");
            var foreground = new SolidColorBrush(Color.FromRgb(45, 59, 78));
            var border = new SolidColorBrush(Color.FromRgb(220, 226, 235));
            var controlBackground = new SolidColorBrush(Color.FromRgb(255, 255, 255));
            var buttonBackground = new SolidColorBrush(Color.FromRgb(247, 249, 252));
            var headerBackground = new SolidColorBrush(Color.FromRgb(246, 248, 251));
            var alternateRow = new SolidColorBrush(Color.FromRgb(249, 251, 253));

            var textBlock = new Style(typeof(TextBlock));
            textBlock.Setters.Add(new Setter(TextBlock.FontFamilyProperty, font));
            textBlock.Setters.Add(new Setter(TextBlock.FontSizeProperty, 12.0));
            textBlock.Setters.Add(new Setter(TextBlock.ForegroundProperty, foreground));
            resources[typeof(TextBlock)] = textBlock;

            var button = new Style(typeof(Button));
            button.Setters.Add(new Setter(Control.FontFamilyProperty, font));
            button.Setters.Add(new Setter(Control.FontSizeProperty, 12.0));
            button.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 32.0));
            button.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10, 4, 10, 4)));
            button.Setters.Add(new Setter(Control.ForegroundProperty, foreground));
            button.Setters.Add(new Setter(Control.BackgroundProperty, buttonBackground));
            button.Setters.Add(new Setter(Control.BorderBrushProperty, border));
            button.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
            button.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
            resources[typeof(Button)] = button;

            var textBox = new Style(typeof(TextBox));
            textBox.Setters.Add(new Setter(Control.FontFamilyProperty, font));
            textBox.Setters.Add(new Setter(Control.FontSizeProperty, 12.0));
            textBox.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(7, 5, 7, 5)));
            textBox.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 30.0));
            textBox.Setters.Add(new Setter(Control.ForegroundProperty, foreground));
            textBox.Setters.Add(new Setter(Control.BackgroundProperty, controlBackground));
            textBox.Setters.Add(new Setter(Control.BorderBrushProperty, border));
            textBox.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
            resources[typeof(TextBox)] = textBox;

            var comboBox = new Style(typeof(ComboBox));
            comboBox.Setters.Add(new Setter(Control.FontFamilyProperty, font));
            comboBox.Setters.Add(new Setter(Control.FontSizeProperty, 12.0));
            comboBox.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 30.0));
            comboBox.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(7, 4, 7, 4)));
            comboBox.Setters.Add(new Setter(Control.ForegroundProperty, foreground));
            comboBox.Setters.Add(new Setter(Control.BackgroundProperty, controlBackground));
            comboBox.Setters.Add(new Setter(Control.BorderBrushProperty, border));
            comboBox.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
            resources[typeof(ComboBox)] = comboBox;

            var checkBox = new Style(typeof(CheckBox));
            checkBox.Setters.Add(new Setter(Control.FontFamilyProperty, font));
            checkBox.Setters.Add(new Setter(Control.FontSizeProperty, 12.0));
            checkBox.Setters.Add(new Setter(Control.ForegroundProperty, foreground));
            resources[typeof(CheckBox)] = checkBox;

            var dataGrid = new Style(typeof(DataGrid));
            dataGrid.Setters.Add(new Setter(Control.FontFamilyProperty, font));
            dataGrid.Setters.Add(new Setter(Control.FontSizeProperty, 12.0));
            dataGrid.Setters.Add(new Setter(Control.ForegroundProperty, foreground));
            dataGrid.Setters.Add(new Setter(Control.BackgroundProperty, controlBackground));
            dataGrid.Setters.Add(new Setter(Control.BorderBrushProperty, border));
            dataGrid.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
            dataGrid.Setters.Add(new Setter(DataGrid.RowHeightProperty, 34.0));
            dataGrid.Setters.Add(new Setter(DataGrid.ColumnHeaderHeightProperty, 36.0));
            dataGrid.Setters.Add(new Setter(DataGrid.GridLinesVisibilityProperty, DataGridGridLinesVisibility.Horizontal));
            dataGrid.Setters.Add(new Setter(DataGrid.HorizontalGridLinesBrushProperty, border));
            dataGrid.Setters.Add(new Setter(DataGrid.VerticalGridLinesBrushProperty, Brushes.Transparent));
            dataGrid.Setters.Add(new Setter(DataGrid.RowBackgroundProperty, controlBackground));
            dataGrid.Setters.Add(new Setter(DataGrid.AlternatingRowBackgroundProperty, alternateRow));
            dataGrid.Setters.Add(new Setter(DataGrid.CanUserResizeRowsProperty, false));
            resources[typeof(DataGrid)] = dataGrid;

            var columnHeader = new Style(typeof(System.Windows.Controls.Primitives.DataGridColumnHeader));
            columnHeader.Setters.Add(new Setter(Control.FontFamilyProperty, font));
            columnHeader.Setters.Add(new Setter(Control.FontSizeProperty, 12.0));
            columnHeader.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.SemiBold));
            columnHeader.Setters.Add(new Setter(Control.ForegroundProperty, foreground));
            columnHeader.Setters.Add(new Setter(Control.BackgroundProperty, headerBackground));
            columnHeader.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10, 6, 10, 6)));
            columnHeader.Setters.Add(new Setter(Control.BorderBrushProperty, border));
            columnHeader.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0, 0, 0, 1)));
            resources[typeof(System.Windows.Controls.Primitives.DataGridColumnHeader)] = columnHeader;

            var dataGridCell = new Style(typeof(DataGridCell));
            dataGridCell.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 5, 8, 5)));
            dataGridCell.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
            dataGridCell.Setters.Add(new Setter(Control.BorderBrushProperty, border));
            dataGridCell.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0, 0, 0, 1)));
            resources[typeof(DataGridCell)] = dataGridCell;

            var tabItem = new Style(typeof(TabItem));
            tabItem.Setters.Add(new Setter(Control.FontFamilyProperty, font));
            tabItem.Setters.Add(new Setter(Control.FontSizeProperty, 12.0));
            tabItem.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(12, 7, 12, 7)));
            tabItem.Setters.Add(new Setter(Control.ForegroundProperty, foreground));
            resources[typeof(TabItem)] = tabItem;

            var listBox = new Style(typeof(ListBox));
            listBox.Setters.Add(new Setter(Control.FontFamilyProperty, font));
            listBox.Setters.Add(new Setter(Control.FontSizeProperty, 12.0));
            listBox.Setters.Add(new Setter(Control.ForegroundProperty, foreground));
            resources[typeof(ListBox)] = listBox;
        }

        internal static Button Button(string text, double width, bool leftMargin = false)
        {
            return new Button
            {
                Content = text,
                Width = width,
                Height = 32,
                Margin = leftMargin ? new Thickness(8, 0, 0, 0) : new Thickness(0, 0, 8, 0),
                Padding = new Thickness(10, 4, 10, 4),
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 12,
                VerticalContentAlignment = VerticalAlignment.Center
            };
        }

        internal static void ApplyTextBox(TextBox box)
        {
            if (box == null) return;
            box.FontFamily = new FontFamily("Microsoft YaHei UI");
            box.FontSize = 12;
            box.Padding = new Thickness(7, 5, 7, 5);
            if (box.MinHeight < 30) box.MinHeight = 30;
        }
    }

}
