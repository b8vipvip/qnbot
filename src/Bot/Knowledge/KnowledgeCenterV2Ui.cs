using Bot.ChromeNs;
using Bot.Options;
using Bot.ShopScope;
using BotLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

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
                    : ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
                shopKey = shop.ShopKey;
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
                shop = ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
                if (shop == null || !string.Equals(shop.ShopKey, shopKey, StringComparison.Ordinal)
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
                    : ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
                shopKey = shop.ShopKey;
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
                var activeShopKey = ActiveShopSessionRegistry.GetActiveShopKey();
                var activeSeller = ActiveShopSessionRegistry.GetActiveSellerNick();
                var activeMismatch = !string.IsNullOrWhiteSpace(activeShopKey)
                    ? !string.Equals(activeShopKey, shop.ShopKey, StringComparison.Ordinal)
                    : !string.IsNullOrWhiteSpace(activeSeller)
                        && !string.Equals(activeSeller, seller, StringComparison.Ordinal);
                if (activeMismatch)
                {
                    MessageBox.Show(owner,
                        "当前活动店铺与该消息所属店铺不同。为避免跨店修改，请切换至该消息所属店铺后重试。"
                        + "\n消息所属店铺：" + shop.ShopKey,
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
                window.Title = "AI客服 - 智能知识中心 2.0";
                window.MinWidth = 1100;
                window.MinHeight = 720;
                window.Width = Math.Max(window.Width, 1320);
                window.Height = Math.Max(window.Height, 820);
                window.Content = new KnowledgeCenterV2Shell(window);
                Log.Info("知识库界面已替换旧知识库页。");
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("加载Knowledge Center V2界面失败，已阻止回退到旧知识库: " + ex.Message, 10);
                window.Content = new Border
                {
                    Background = Brushes.White,
                    Padding = new Thickness(28),
                    Child = new TextBlock
                    {
                        Text = "Knowledge V2 知识库暂时无法加载。为保证数据来源唯一，旧知识库页面不会作为兜底。请检查日志后重试。",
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
            public bool IsSection { get; set; }
            public Func<UIElement> Factory { get; set; }
            public override string ToString() { return DisplayName ?? Name; }
        }

        private readonly KnowledgeCenterWindow _owner;
        private readonly string _seller;
        private readonly string _shopKey;
        private readonly ListBox _nav;
        private readonly ContentControl _content;
        private TextBox _globalSearch;
        private TextBlock _status;
        private readonly Dictionary<string, UIElement> _pages = new Dictionary<string, UIElement>(StringComparer.Ordinal);

        public KnowledgeCenterV2Shell(KnowledgeCenterWindow owner)
        {
            _owner = owner;
            _seller = !string.IsNullOrWhiteSpace(owner.RequestedSeller)
                ? owner.RequestedSeller : KnowledgeCenterV2Context.ResolveSeller(owner);
            _shopKey = KnowledgeCenterV2Context.ResolveShopKey(owner, _seller);

            var root = new Grid { Background = Brushes.White };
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
            ScrollViewer.SetVerticalScrollBarVisibility(_nav, ScrollBarVisibility.Auto);
            Grid.SetColumn(_nav, 0);
            body.Children.Add(_nav);

            _content = new ContentControl

                    _content = new ContentControl { Margin = new Thickness(6, 8, 10, 10) };
            Grid.SetColumn(_content, 1);
            body.Children.Add(_content);

            var items = new[]
            {
                Section("知识管理"),
                Nav("知识", () => new KnowledgeV2RecordsPage(_owner, _seller, KnowledgeV2RecordsPageMode.All)),
                Nav("商品知识", () => new KnowledgeV2RecordsPage(_owner, _seller, KnowledgeV2RecordsPageMode.Product)),
                Nav("图片知识", () => new KnowledgeV2VisualUnderstandingPage(_seller, _shopKey)),
                Nav("流程", () => new KnowledgeV2RecordsPage(_owner, _seller, KnowledgeV2RecordsPageMode.Process)),

                Section("接待设置"),
                Nav("接待规则", () => new KnowledgeV2ReceptionRulesPage(_seller)),
                Nav("Reception Agent 接待流程", () => new KnowledgeV2WorkflowDraftPage(_seller, _shopKey)),
                Nav("接待决策", () => new KnowledgeV2ReceptionAuditPage(_seller)),

                Section("学习与治理"),
                Nav("学习", () => new KnowledgeV2RecordsPage(_owner, _seller, KnowledgeV2RecordsPageMode.Learning)),
                Nav("冲突", () => new KnowledgeV2ConflictPage(_owner, _seller)),
                Nav("优化记录", () => new KnowledgeV2AiOptimizationHistoryPage(_owner, _seller, _shopKey)),

                Section("回复溯源"),
                Nav("Bot回复管理", () => new KnowledgeV2BotReplyManagementPage(_owner, _seller, _shopKey)),
                Nav("历史聊天整理", () => new KnowledgeV2ChatHistoryPage(_owner, _seller)),
                Nav("买家消息管理", () => new BuyerMessageManagementPage(_owner, _seller)),
                Nav("短消息回复", () => new LocalShortReplyManagerControl(_seller)),

                Section("工具与系统"),
                Nav("测试台", () => new KnowledgeV2DebuggerPage(_owner, _seller)),
                Nav("智能导入", () => new KnowledgeV2SmartImportPage(_owner, _seller, _shopKey)),
                Nav("导入导出", () => new KnowledgeV2ImportExportPage(_owner, _seller, _shopKey)),
                Nav("设置", () => new KnowledgeV2SettingsPage(_owner, _seller))
            };
            foreach (var item in items) _nav.Items.Add(item);
            _nav.SelectionChanged += delegate
            {
                var selected = _nav.SelectedItem as NavItem;
                if (selected != null && selected.IsSection)
                {
                    _nav.SelectedItem = null;
                    return;
                }
                Navigate();
            };
            _nav.SelectedItem = _nav.Items.OfType<NavItem>().FirstOrDefault(x => x.Name == "知识");
            _nav.SelectedIndex = _nav.SelectedItem == null ? 0 : _nav.SelectedIndex;

                    _nav.SelectedIndex = 0;
            Content = root;

            Loaded += delegate
            {
                UpdateStatus();
                if (!string.IsNullOrWhiteSpace(_seller))
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        try
                        {
                            if (string.IsNullOrWhiteSpace(_shopKey)) return;
                            var shop = ShopContextLocator.ResolveRuntimeByShopKey(_shopKey);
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
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titlePanel = new StackPanel { Margin = new Thickness(12, 8, 20, 8) };
            titlePanel.Children.Add(new TextBlock { Text = "智能知识中心 2.0", FontSize = 23, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(28, 39, 56)) });
            _status = new TextBlock
            {
                Text = "管理店铺知识、检查机器人回复，让 AI 持续学会正确接待。",
                Foreground = Brushes.DimGray,
                Margin = new Thickness(0, 4, 0, 0)
            };
            titlePanel.Children.Add(_status);
            Grid.SetColumn(titlePanel, 0);
            grid.Children.Add(titlePanel);

            var searchBorder = new Border
            {
                Margin = new Thickness(10, 12, 10, 12),
                BorderBrush = new SolidColorBrush(Color.FromRgb(210, 217, 226)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 4, 8, 4),
                Background = Brushes.White
            };
            _globalSearch = new TextBox
            {
                BorderThickness = new Thickness(0),
                FontSize = 14,
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "搜索知识名称、客户问题、标准答案或商品信息"
            };
            _globalSearch.TextChanged += delegate
            {
                var searchable = _content == null ? null : _content.Content as IKnowledgeV2Searchable;
                if (searchable != null) searchable.ApplyGlobalSearch(_globalSearch.Text);
            };
            searchBorder.Child = _globalSearch;
            Grid.SetColumn(searchBorder, 1);
            grid.Children.Add(searchBorder);

            var buttonPanel = new WrapPanel { Margin = new Thickness(10, 10, 10, 8), VerticalAlignment = VerticalAlignment.Center };
            var refresh = Button("刷新", 74);
            refresh.Click += delegate
            {
                var page = _content.Content as IKnowledgeV2Refreshable;
                if (page != null) page.RefreshView();
                UpdateStatus();
            };
            var debug = Button("模拟接待", 92);
            debug.Click += delegate { SelectNav("测试台"); };
            var transfer = Button("导入知识", 92);
            transfer.Click += delegate { SelectNav("智能导入"); };
            var help = Button("使用帮助", 92);
            help.Click += delegate { KnowledgeCenterHelpWindow.MyShow(_owner, _seller); };
            buttonPanel.Children.Add(refresh);
            buttonPanel.Children.Add(debug);
            buttonPanel.Children.Add(transfer);
            buttonPanel.Children.Add(help);
            Grid.SetColumn(buttonPanel, 2);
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
            var page = _content.Content as KnowledgeV2VisualUnderstandingPage;
            if (page != null && !string.IsNullOrWhiteSpace(imagePath))
                page.ImportImageFile(imagePath);
        }

        internal void OpenReplySourceById(string sourceRecordId, string answer)
        {
            SelectNav("Bot回复管理");
            var page = _content.Content as KnowledgeV2BotReplyManagementPage;
            if (page != null) page.OpenSourceById(sourceRecordId, answer);
        }

        internal bool OpenPresetById(string presetId)
        {
            SelectNav("Bot回复管理");
            var page = _content.Content as KnowledgeV2BotReplyManagementPage;
            return page != null && page.OpenPresetById(presetId);
        }

        internal void OpenKnowledgeRecordById(string recordId)
        {
            SelectNav("知识");
            var page = _content.Content as KnowledgeV2RecordsPage;
            if (page != null) page.OpenRecordById(recordId);
        }

        internal void OpenReplySource(string reply)
        {
            SelectNav("Bot回复管理");
            var page = _content.Content as KnowledgeV2BotReplyManagementPage;
            if (page != null) page.OpenSourceSearch(reply);
        }

        internal void OpenPresetManager(string reply)
        {
            SelectNav("Bot回复管理");
            var page = _content.Content as KnowledgeV2BotReplyManagementPage;
            if (page != null) page.OpenPresetSearch(reply);
        }

        private static NavItem Nav(string name, Func<UIElement> factory)
        {
            return new NavItem { Name = name, DisplayName = FriendlyNavigationName(name), Factory = factory };
        }

        private static NavItem Section(string title)
        {
            return new NavItem { Name = "__section__" + title, DisplayName = title, IsSection = true };
        }

        private static string FriendlyNavigationName(string name)
        {
            switch (name)
            {
                case "知识": return "全部知识";
                case "图片知识": return "图片与附件";
                case "商品知识": return "商品知识";
                case "流程": return "业务流程";
                case "接待决策": return "接待记录";
                case "接待规则": return "店铺接待规则";
                case "Reception Agent 接待流程": return "自动接待流程";
                case "学习": return "AI 学习候选";
                case "冲突": return "知识冲突";
                case "测试台": return "模拟接待";
                case "导入导出": return "数据导入与备份";
                case "智能导入": return "AI 智能导入";
                case "历史聊天整理": return "历史聊天";
                case "买家消息管理": return "买家消息";
                case "Bot回复管理": return "Bot 回复与来源";
                case "短消息回复": return "短消息回复";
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
            var section = new DataTrigger { Binding = new Binding("IsSection"), Value = true };
            section.Setters.Add(new Setter(UIElement.IsHitTestVisibleProperty, false));
            section.Setters.Add(new Setter(Control.ForegroundProperty, new SolidColorBrush(Color.FromRgb(125, 136, 151))));
            section.Setters.Add(new Setter(Control.FontSizeProperty, 11.0));
            section.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.Bold));
            section.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(12, 15, 8, 5)));
            section.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
            style.Triggers.Add(section);
            return style;
        }

        private void Navigate()
        {
            var item = _nav.SelectedItem as NavItem;
            if (item == null || item.IsSection || item.Factory == null) return;
            UIElement page;
            if (!_pages.TryGetValue(item.Name, out page))
            {
                page = item.Factory();
                _pages[item.Name] = page;
            }
            _content.Content = page;
            var searchable = page as IKnowledgeV2Searchable;
            if (searchable != null) searchable.ApplyGlobalSearch(_globalSearch.Text);
        }

        private void SelectNav(string name)
        {
            foreach (var item in _nav.Items.OfType<NavItem>())
            {
                if (item.Name != name) continue;
                _nav.SelectedItem = item;
                return;
            }
        }

        public void OpenBotReplySearch(string question, string answer)
        {
            SelectNav("Bot回复管理");
            var page = _content.Content as KnowledgeV2BotReplyManagementPage;
            if (page != null) page.OpenKnowledgeSearch(question, answer);
        }

        private void UpdateStatus()
        {
            if (_status == null) return;
            if (string.IsNullOrWhiteSpace(_seller) || string.IsNullOrWhiteSpace(_shopKey))
            {
                _status.Text = "当前店铺身份尚未确认，知识编辑和店铺级检索暂不可用。";
                return;
            }
            _status.Text = "当前店铺：" + _seller + "　·　店铺知识与回复配置已隔离";
        }
    }

    /// <summary>Display-only source route from immutable generation evidence.
    /// Legacy generic source labels do not identify a particular configuration record.
    /// </summary>
    internal static class BotReplySourceRouting
    {
        internal enum RouteKind { SourceRecord, Preset, KnowledgeRecord, AutoReplyRule }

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
                Path = "知识库 → Bot回复管理 → Bot消息来源",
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
                            Path = "知识中心 V2 → Bot回复管理 → 内置固定话术 → " + id,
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
                        Path = "知识中心 V2 → 知识 → " + id,
                        Evidence = "本地知识引擎直接回复时保存的命中记录ID。"
                    };
            }

            if (source == "首条咨询固定回复" || source == "下班自动回复"
                || source == "本地短消息回复")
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
        public static string ResolveSeller(Window owner)
        {
            try
            {
                var attached = ShopScopedUiBridge.Get(owner);
                if (attached != null)
                {
                    if (!string.IsNullOrWhiteSpace(attached.SellerNick))
                        return attached.SellerNick;
                    var exactQn = ShopContextLocator.FindConnectedQnByShopKey(attached.ShopKey);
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

        public static string ResolveShopKey(Window owner, string seller)
        {
            try
            {
                var knowledgeWindow = owner as KnowledgeCenterWindow;
                if (knowledgeWindow != null
                    && !string.IsNullOrWhiteSpace(knowledgeWindow.RequestedShopKey))
                    return knowledgeWindow.RequestedShopKey.Trim();
                var attached = ShopScopedUiBridge.Get(owner);
                if (attached != null) return attached.ShopKey;
                var current = QN.CurQN;
                if (current != null && current.Seller != null
                    && string.Equals((current.Seller.Nick ?? string.Empty).Trim(),
                        (seller ?? string.Empty).Trim(), StringComparison.Ordinal))
                    return ShopIdentityResolver.Resolve(current.Seller).ShopKey;
                return ShopContextLocator.ResolveRuntimeBySellerNick(seller).ShopKey;
            }
            catch { return string.Empty; }
        }
    }
}
