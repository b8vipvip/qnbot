using Bot.ShopScope;
using Bot.ChromeNs;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace Bot.Knowledge
{
    internal sealed class KnowledgeV2ConflictPage : UserControl, IKnowledgeV2Refreshable
    {
        private readonly Window _owner;
        private readonly string _seller;
        private readonly string _shopKey;
        private string _conflictFingerprint;
        private readonly ObservableCollection<KnowledgeV2Conflict> _conflicts = new ObservableCollection<KnowledgeV2Conflict>();
        private readonly ObservableCollection<KnowledgeV2Record> _records = new ObservableCollection<KnowledgeV2Record>();
        private DataGrid _conflictGrid;
        private DataGrid _recordGrid;
        private TextBox _conflictSearch;
        private TextBox _recordSearch;
        private TextBlock _scopeInfo;
        private TextBlock _status;

        public KnowledgeV2ConflictPage(Window owner, string seller)
        {
            _owner = owner;
            _seller = seller ?? string.Empty;
            _shopKey = KnowledgeCenterV2Context.ResolveShopKey(owner, _seller);
            Build();
            Loaded += delegate { RefreshView(); };
        }

        public void RefreshView()
        {
            if (string.IsNullOrWhiteSpace(_seller)) return;
            _status.Text = "正在检查相同业务对象和问题属性下，是否存在互相矛盾的答案...";
            Task.Run(() => InConflictShop(() =>
            {
                var records = KnowledgeEngineV2Repository.LoadAll(_seller);
                return Tuple.Create(KnowledgeEngineV2Repository.ComputeCloudSyncFingerprint(records),
                    KnowledgeEngineV2Service.GetConflictsForRecords(records));
            }))
                .ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
                {
                    _conflicts.Clear();
                    _records.Clear();
                    if (t.IsFaulted)
                    {
                        _status.Text = "冲突检查失败：" + t.Exception.GetBaseException().Message;
                        return;
                    }
                    _conflictFingerprint = t.Result.Item1;
                    foreach (var item in t.Result.Item2) _conflicts.Add(item);
                    ApplyConflictSearch();
                    _status.Text = _conflicts.Count == 0
                        ? "未发现同范围冲突或同问法的跨范围疑似冲突。"
                        : "发现 " + _conflicts.Count + " 组需要核实的知识。商品或适用条件不同的记录可能都正确，请先检查范围，不要直接批量停用。";
                })));
        }

        private void Build()
        {
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            header.Children.Add(new TextBlock
            {
                Text = "知识冲突",
                FontSize = 21,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(34, 47, 66))
            });
            header.Children.Add(new TextBlock
            {
                Text = "对比相互矛盾的答案，确认商品和适用条件。范围不同的知识不要误删；处理前会检查是否有其他设备同时修改。",
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(116, 128, 145)),
                Margin = new Thickness(0, 4, 0, 8)
            });
            var actions = new WrapPanel();
            var refresh = Btn("重新检查", 90);
            refresh.Click += delegate { RefreshView(); };
            var keep = Btn("保留所选答案", 110);
            keep.Click += delegate { KeepSelected(); };
            var review = Btn("其余转学习候选", 124);
            review.Click += delegate { MarkOthersCandidate(); };
            actions.Children.Add(refresh);
            actions.Children.Add(keep);
            actions.Children.Add(review);
            var atoms = Btn("查看详细证据", 112);
            atoms.Click += delegate { OpenAtomicConflictPreview(); };
            actions.Children.Add(atoms);
            header.Children.Add(actions);
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            var main = new Grid();
            main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42, GridUnitType.Star) });
            main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58, GridUnitType.Star) });
            Grid.SetRow(main, 1);
            root.Children.Add(main);

            var leftPanel = new Grid { Margin = new Thickness(0, 0, 8, 0) };
            leftPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            leftPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _conflictSearch = new TextBox
            {
                Height = 30,
                Margin = new Thickness(0, 0, 0, 8),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "搜索业务对象、问题属性、冲突类型或编号"
            };
            _conflictSearch.TextChanged += delegate { ApplyConflictSearch(); };
            Grid.SetRow(_conflictSearch, 0);
            leftPanel.Children.Add(_conflictSearch);

            _conflictGrid = new DataGrid
            {
                AutoGenerateColumns = false,
                IsReadOnly = true,
                CanUserAddRows = false,
                ItemsSource = _conflicts
            };
            _conflictGrid.Columns.Add(new DataGridTextColumn { Header = "业务对象", Binding = new Binding("Subject"), Width = 160 });
            _conflictGrid.Columns.Add(new DataGridTextColumn { Header = "问题属性", Binding = new Binding("Predicate"), Width = 150 });
            _conflictGrid.Columns.Add(new DataGridTextColumn { Header = "系统识别类型", Binding = new Binding("ResolutionMode"), Width = 140 });
            _conflictGrid.Columns.Add(new DataGridTextColumn { Header = "冲突编号", Binding = new Binding("FactKey"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            _conflictGrid.SelectionChanged += delegate { LoadConflictRecords(); };
            Grid.SetRow(_conflictGrid, 1);
            leftPanel.Children.Add(_conflictGrid);
            Grid.SetColumn(leftPanel, 0);
            main.Children.Add(leftPanel);

            var rightPanel = new Grid();
            rightPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            rightPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star) });
            rightPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _recordSearch = new TextBox
            {
                Height = 30,
                Margin = new Thickness(0, 0, 0, 8),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "搜索当前冲突下的知识名称、答案、来源或适用范围"
            };
            _recordSearch.TextChanged += delegate { ApplyRecordSearch(); };
            Grid.SetRow(_recordSearch, 0);
            rightPanel.Children.Add(_recordSearch);

            _recordGrid = new DataGrid
            {
                AutoGenerateColumns = false,
                IsReadOnly = true,
                CanUserAddRows = false,
                ItemsSource = _records,
                Margin = new Thickness(0, 0, 0, 8)
            };
            _recordGrid.Columns.Add(new DataGridTextColumn { Header = "知识名称", Binding = new Binding("Title"), Width = 180 });
            _recordGrid.Columns.Add(new DataGridTextColumn { Header = "标准答案", Binding = new Binding("Answer"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            _recordGrid.Columns.Add(new DataGridTextColumn { Header = "AI可信度", Binding = new Binding("ConfidenceText"), Width = 72 });
            _recordGrid.Columns.Add(new DataGridTextColumn { Header = "知识来源", Binding = new Binding("SourceType"), Width = 110 });
            _recordGrid.SelectionChanged += delegate { UpdateScopeInfo(); };
            Grid.SetRow(_recordGrid, 1);
            rightPanel.Children.Add(_recordGrid);

            _scopeInfo = new TextBlock
            {
                Text = "选择一条知识，查看它的商品范围、适用条件和排除条件。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(92, 107, 126)),
                Background = new SolidColorBrush(Color.FromRgb(248, 250, 253)),
                Padding = new Thickness(9),
                Margin = new Thickness(0, 0, 0, 2)
            };
            Grid.SetRow(_scopeInfo, 2);
            rightPanel.Children.Add(_scopeInfo);
            Grid.SetColumn(rightPanel, 1);
            main.Children.Add(rightPanel);            main.Children.Add(rightPanel);

            _status = new TextBlock { Margin = new Thickness(0, 8, 0, 0), Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(_status, 2);
            root.Children.Add(_status);
            Content = root;
        }

        private void ApplyConflictSearch()
        {
            if (_conflictGrid == null) return;
            var query = (_conflictSearch == null ? string.Empty : _conflictSearch.Text ?? string.Empty).Trim();
            var view = CollectionViewSource.GetDefaultView(_conflicts);
            if (view == null) return;
            view.Filter = value =>
            {
                var item = value as KnowledgeV2Conflict;
                if (item == null) return false;
                if (query.Length == 0) return true;
                var own = string.Join(" ", new[] { item.Subject, item.Predicate, item.ResolutionMode, item.FactKey });
                return own.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                    || (item.Records ?? new List<KnowledgeV2Record>()).Any(x =>
                        ((x.Title ?? string.Empty) + " " + (x.Answer ?? string.Empty))
                            .IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
            };
            view.Refresh();
        }

        private void ApplyRecordSearch()
        {
            if (_recordGrid == null) return;
            var query = (_recordSearch == null ? string.Empty : _recordSearch.Text ?? string.Empty).Trim();
            var view = CollectionViewSource.GetDefaultView(_records);
            if (view == null) return;
            view.Filter = value =>
            {
                var item = value as KnowledgeV2Record;
                if (item == null) return false;
                if (query.Length == 0) return true;
                var haystack = string.Join(" ", new[]
                {
                    item.Title, item.Answer, item.Subject, item.Predicate, item.SourceType,
                    string.Join(" ", item.ProductIds ?? new List<string>()),
                    string.Join(" ", item.Conditions ?? new List<string>()),
                    string.Join(" ", item.Exclusions ?? new List<string>())
                });
                return haystack.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            };
            view.Refresh();
        }

        private void LoadConflictRecords()
        {
            _records.Clear();
            var conflict = _conflictGrid.SelectedItem as KnowledgeV2Conflict;
            if (conflict == null) return;
            foreach (var record in conflict.Records.OrderByDescending(x => x.Confidence)) _records.Add(record);
            ApplyRecordSearch();
            if (_recordGrid.Items.Count > 0) _recordGrid.SelectedIndex = 0;
            else UpdateScopeInfo();
        }

        private void UpdateScopeInfo()
        {
            if (_scopeInfo == null) return;
            var record = _recordGrid == null ? null : _recordGrid.SelectedItem as KnowledgeV2Record;
            if (record == null)
            {
                _scopeInfo.Text = "选择一条知识，查看它的商品范围、适用条件和排除条件。";
                return;
            }
            _scopeInfo.Text = "适用商品：" + DisplayValues(record.ProductIds, "全店通用")
                + Environment.NewLine + "适用条件：" + DisplayValues(record.Conditions, "未设置")
                + Environment.NewLine + "排除条件：" + DisplayValues(record.Exclusions, "未设置")
                + Environment.NewLine + "回答前需核实：" + DisplayValues(record.RequiredContext, "无额外要求")
                + Environment.NewLine + "状态：" + (record.Enabled ? "启用" : "停用")
                + " · " + (record.Status ?? "未设置");
        }

        private static string DisplayValues(IEnumerable<string> values, string emptyLabel)
        {
            var items = (values ?? Enumerable.Empty<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .ToList();
            return items.Count == 0 ? emptyLabel : string.Join("；", items);
        }

        private T InConflictShop<T>(Func<T> action)
        {
            var shop = ShopContextLocator.ResolveRuntimeByShopKey(_shopKey);
            if (shop == null || !shop.HasStableSellerId || shop.ShopKey != _shopKey)
                throw new InvalidOperationException("无法绑定冲突管理所属店铺。");
            using (ShopSettingsScope.Enter(shop)) return action();
        }

        private async void OpenAtomicConflictPreview()
        {
            var conflict = _conflictGrid.SelectedItem as KnowledgeV2Conflict;
            if (conflict == null || string.IsNullOrWhiteSpace(conflict.AtomicIndexKey)) return;
            try
            {
                var preview = await Task.Run(() => InConflictShop(() =>
                    KnowledgeEngineV2Repository.GetAtomicConflictPreview(_seller, conflict.FactKey)));
                var window = new Window { Owner = _owner, Title = "原子事实冲突详情", Width = 1000, Height = 560,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner };
                var root = new DockPanel { Margin = new Thickness(12) };
                var status = new TextBlock { Text = preview.Reason, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,8) };
                DockPanel.SetDock(status, Dock.Top); root.Children.Add(status);
                var apply = Btn("批量统一所选值", 145);
                apply.IsEnabled = preview.CanBatch;
                DockPanel.SetDock(apply, Dock.Bottom); root.Children.Add(apply);
                var grid = new DataGrid { IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, ItemsSource = preview.Items };
                foreach (var col in new[] { Tuple.Create("知识标题","Title",180.0), Tuple.Create("事实值","FactValue",100.0),
                    Tuple.Create("证据分句","EvidenceClause",260.0), Tuple.Create("来源","EvidenceReference",240.0) })
                    grid.Columns.Add(new DataGridTextColumn { Header = col.Item1, Binding = new Binding(col.Item2), Width = col.Item3 });
                root.Children.Add(grid); window.Content = root;
                apply.Click += async delegate
                {
                    var winner = grid.SelectedItem as KnowledgeV2AtomicConflictItem;
                    if (winner == null) return;
                    var targetCount = preview.Items.Count(x => x.FactValue != winner.FactValue);
                    if (MessageBox.Show(window, "将 " + targetCount + " 条同范围知识的这项事实统一为：" + winner.FactValue
                        + "？其他事实保留。", "确认批量修订", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                    apply.IsEnabled = false;
                    try
                    {
                        var outcome = await Task.Run(() => InConflictShop(() =>
                        {
                            string reason;
                            var ok = KnowledgeEngineV2Repository.TryResolveAtomicConflictBatch(_seller, preview.ConflictKey,
                                preview.Fingerprint, winner.AtomId, "windows:" + Guid.NewGuid().ToString("N"), out reason);
                            return Tuple.Create(ok, reason);
                        }));
                        status.Text = outcome.Item2;
                        if (outcome.Item1) { window.Close(); RefreshView(); }
                    }
                    catch (Exception ex) { status.Text = "操作失败：" + ex.Message; }
                };
                window.ShowDialog();
            }
            catch (Exception ex) { MessageBox.Show(_owner, "原子冲突读取失败：" + ex.Message); }
        }

        private void KeepSelected() { ResolveSelected(false); }
        private void MarkOthersCandidate() { ResolveSelected(true); }

        private void ResolveSelected(bool asCandidate)
        {
            var conflict = _conflictGrid.SelectedItem as KnowledgeV2Conflict;
            var selected = _recordGrid.SelectedItem as KnowledgeV2Record;
            var fingerprint = _conflictFingerprint;
            if (conflict == null || selected == null || string.IsNullOrEmpty(fingerprint)) return;
            if (conflict.RequiresScopeReview)
            {
                MessageBox.Show(_owner, "两条知识的商品或条件范围不同，请在知识列表中修正适用条件，避免停用其他有效场景。");
                return;
            }
            if (MessageBox.Show(_owner, "保留所选答案，只停用与它直接矛盾的文本知识，是否继续？",
                "解决知识冲突", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            Task.Run(() => InConflictShop(() =>
                KnowledgeEngineV2Service.TryResolveConflict(_seller, fingerprint, conflict.FactKey, selected.Id, asCandidate)))
                .ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (t.IsFaulted) MessageBox.Show(_owner, "解决冲突失败：" + t.Exception.GetBaseException().Message);
                    else if (!t.Result) MessageBox.Show(_owner, "知识已经变化，请重新检查冲突。");
                    RefreshView();
                })));
        }

        private static Button Btn(string text, double width)
        {
            return KnowledgeV2ControlStyle.Button(text, width);
        }
    }

    internal sealed class KnowledgeV2DebuggerPage : UserControl, IKnowledgeV2Refreshable
    {
        private readonly Window _owner;
        private readonly string _seller;
        private readonly string _shopKey;
        private TextBox _question;
        private TextBox _result;
        private TextBlock _status;

        public KnowledgeV2DebuggerPage(Window owner, string seller, string shopKey)
        {
            _owner = owner;
            _seller = (seller ?? string.Empty).Trim();
            _shopKey = (shopKey ?? string.Empty).Trim();
            Build();
        }

        private ShopContext RequireShop()
        {
            if (string.IsNullOrWhiteSpace(_shopKey))
                throw new InvalidOperationException("模拟接待测试缺少精确 ShopKey。");
            var shop = ShopContextLocator.ResolveRuntimeByShopKey(_shopKey);
            if (shop == null || !shop.HasStableSellerId
                || !string.Equals(shop.ShopKey, _shopKey, StringComparison.Ordinal)
                || (!DirectOrderIdentityResolver.IdentityEquals(shop.SellerNick, _seller)
                    && !DirectOrderIdentityResolver.IdentityEquals(shop.DisplayName, _seller)))
                throw new InvalidOperationException("模拟接待测试的 Seller/ShopKey 不匹配。");
            return shop;
        }

        private T InShop<T>(Func<T> action)
        {
            using (ShopSettingsScope.Enter(RequireShop())) return action();
        }

        private void InShop(Action action)
        {
            using (ShopSettingsScope.Enter(RequireShop())) action();
        }

        public void RefreshView()
        {
            if (string.IsNullOrWhiteSpace(_seller)) return;
            Task.Run(() => InShop(() => KnowledgeEngineV2Service.Warm(_seller)));
            _status.Text = "索引预热已提交。测试检索不会触发定时全量重建。";
        }

        private void Build()
        {
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            header.Children.Add(new TextBlock { Text = "知识调试台", FontSize = 20, FontWeight = FontWeights.SemiBold });
            _status = new TextBlock
            {
                Text = "显示消息理解 → 候选召回 → 精排 → 决策的独立耗时；目标：热查询 P95 ≤ 50ms。",
                Foreground = Brushes.DimGray,
                Margin = new Thickness(0, 4, 0, 0)
            };
            header.Children.Add(_status);
            root.Children.Add(header);

            var query = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            query.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            query.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            query.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _question = new TextBox { Height = 34, VerticalContentAlignment = VerticalAlignment.Center, Text = "这个是电视机上的会员服务吗？" };
            KnowledgeV2ControlStyle.ApplyTextBox(_question);
            query.Children.Add(_question);
            var test = KnowledgeV2ControlStyle.Button("测试检索", 90, true);
            test.Click += async delegate { await RunOneAsync(); };
            Grid.SetColumn(test, 1);
            query.Children.Add(test);
            var bench = KnowledgeV2ControlStyle.Button("30次性能测试", 110, true);
            bench.Click += async delegate { await RunBenchmarkAsync(); };
            Grid.SetColumn(bench, 2);
            query.Children.Add(bench);
            Grid.SetRow(query, 1);
            root.Children.Add(query);

            _result = new TextBox
            {
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new FontFamily("Consolas")
            };
            Grid.SetRow(_result, 2);
            root.Children.Add(_result);
            var tabs = new TabControl();
            tabs.Items.Add(new TabItem { Header = "模拟对话", Content = new KnowledgeV2SandboxConversation(_seller, _shopKey) });
            tabs.Items.Add(new TabItem { Header = "知识检索与性能", Content = root });
            Content = tabs;
        }

        private async Task RunOneAsync()
        {
            if (string.IsNullOrWhiteSpace(_seller)) return;
            _result.Text = "正在测试...";
            try
            {
                var message = _question.Text ?? string.Empty;
                var buyer = "__knowledge_v2_debug__" + Guid.NewGuid().ToString("N");
                var decision = await Task.Run(() => InShop(() => KnowledgeEngineV2Service.Resolve(_seller, buyer, message)));
                _result.Text = Format(decision);
            }
            catch (Exception ex) { _result.Text = "测试失败：" + ex.Message; }
        }

        private async Task RunBenchmarkAsync()
        {
            if (string.IsNullOrWhiteSpace(_seller)) return;
            _result.Text = "正在预热并执行 30 次热查询...";
            try
            {
                var message = _question.Text ?? string.Empty;
                var samples = await Task.Run(() => InShop(() =>
                {
                    KnowledgeEngineV2Service.Warm(_seller);
                    var list = new List<long>();
                    for (var i = 0; i < 30; i++)
                    {
                        var decision = KnowledgeEngineV2Service.Resolve(
                            _seller, "__knowledge_v2_benchmark__" + i, message);
                        list.Add(decision.TotalMs);
                    }
                    return list;
                }));
                samples.Sort();
                var p50 = Percentile(samples, 0.50);
                var p95 = Percentile(samples, 0.95);
                var max = samples.Count == 0 ? 0 : samples[samples.Count - 1];
                _result.Text = "30次 Knowledge Engine V2 热查询性能\r\n"
                    + "P50: " + p50 + " ms\r\n"
                    + "P95: " + p95 + " ms\r\n"
                    + "MAX: " + max + " ms\r\n"
                    + "目标: P95 ≤ 50 ms\r\n\r\n"
                    + (p95 <= 50 ? "结果：达到当前性能目标。" : "结果：未达到性能目标，请检查索引规模与候选召回。")
                    + "\r\n样本: " + string.Join(", ", samples);
            }
            catch (Exception ex) { _result.Text = "性能测试失败：" + ex.Message; }
        }

        private static long Percentile(List<long> values, double p)
        {
            if (values == null || values.Count == 0) return 0;
            var index = (int)Math.Ceiling(values.Count * p) - 1;
            index = Math.Max(0, Math.Min(values.Count - 1, index));
            return values[index];
        }

        private static string Format(KnowledgeV2Decision d)
        {
            if (d == null) return "没有返回决策。";
            var q = d.Query;
            var text = "总耗时: " + d.TotalMs + " ms\r\n"
                + "解析: " + d.ParseMs + " ms\r\n"
                + "召回: " + d.RecallMs + " ms\r\n"
                + "精排: " + d.RankMs + " ms\r\n"
                + "决策: " + d.DecisionMs + " ms\r\n"
                + "候选召回数: " + d.CandidateCount + "\r\n"
                + "可本地直答: " + (d.CanDirectReply ? "是" : "否") + "\r\n"
                + "事实冲突: " + (d.HasConflict ? "是" : "否") + "\r\n"
                + "原因: " + d.Reason + "\r\n\r\n";
            if (q != null)
            {
                text += "【消息理解】\r\n"
                    + "Intent: " + q.Intent + "\r\n"
                    + "Subject: " + q.Subject + "\r\n"
                    + "Predicate: " + q.Predicate + "\r\n"
                    + "Entities: " + string.Join(", ", q.Entities ?? new List<string>()) + "\r\n"
                    + "ContextDependent: " + q.ContextDependent + "\r\n"
                    + "WorkingMemory: " + q.WorkingMemoryReason + "\r\n\r\n";
            }
            text += "【Top Matches】\r\n";
            var i = 0;
            foreach (var match in d.Matches ?? new List<KnowledgeV2Match>())
            {
                i++;
                text += "#" + i + " score=" + match.Score.ToString("0.000")
                    + " confidence=" + match.ConfidenceScore.ToString("0.000")
                    + "\r\nQ: " + (match.Record == null ? "" : match.Record.Title)
                    + "\r\nA: " + (match.Record == null ? "" : match.Record.Answer)
                    + "\r\nFact: " + (match.Record == null ? "" : KnowledgeEngineV2Semantics.FactKey(match.Record))
                    + "\r\nReason: " + match.Reason + "\r\n\r\n";
            }
            if (d.CanDirectReply) text += "【最终本地答案】\r\n" + d.Answer;
            return text;
        }
    }

    internal sealed class KnowledgeV2PortablePackage
    {
        public int SchemaVersion { get; set; }
        public string ExportedAt { get; set; }
        public List<KnowledgeV2Record> Records { get; set; }
        public KnowledgeV2Settings Settings { get; set; }
        public string SourceShopKey { get; set; }
        public List<KnowledgeV2FeedbackEventRow> FeedbackEvents { get; set; }

        public KnowledgeV2PortablePackage()
        {
            Records = new List<KnowledgeV2Record>();
            Settings = new KnowledgeV2Settings();
        }
    }

    internal sealed class KnowledgeV2ImportExportPage : UserControl, IKnowledgeV2Refreshable
    {
        private readonly Window _owner;
        private readonly string _seller;
        private readonly string _shopKey;
        private TextBlock _status;
        private ComboBox _importMode;

        public KnowledgeV2ImportExportPage(Window owner, string seller, string shopKey)
        {
            _owner = owner;
            _seller = seller ?? string.Empty;
            _shopKey = (shopKey ?? string.Empty).Trim();
            Build();
            Loaded += delegate { RefreshView(); };
        }

        public void RefreshView()
        {
            if (string.IsNullOrWhiteSpace(_seller)) return;
            try
            {
                using (ShopSettingsScope.Enter(RequireShop()))
                {
                    var stats = KnowledgeEngineV2Service.GetStats(_seller);
                    _status.Text = "当前 V2 知识 " + stats.Total + " 条；数据库：" + stats.DatabasePath;
                }
            }
            catch (Exception ex) { _status.Text = "读取状态失败：" + ex.Message; }
        }

        private ShopContext RequireShop()
        {
            if (string.IsNullOrWhiteSpace(_shopKey))
                throw new InvalidOperationException("知识包操作缺少精确 ShopKey。");
            var shop = ShopContextLocator.ResolveRuntimeByShopKey(_shopKey);
            if (shop == null || !shop.HasStableSellerId
                || !string.Equals(shop.ShopKey, _shopKey, StringComparison.Ordinal)
                || (!DirectOrderIdentityResolver.IdentityEquals(shop.SellerNick, _seller)
                    && !DirectOrderIdentityResolver.IdentityEquals(shop.DisplayName, _seller)))
                throw new InvalidOperationException("知识包操作的店铺身份不匹配。");
            return shop;
        }

        private void InShop(Action action)
        {
            try
            {
                using (ShopSettingsScope.Enter(RequireShop())) action();
            }
            catch (Exception ex) { MessageBox.Show(_owner, "知识管理操作失败：" + ex.Message); }
        }

        private void Build()
        {
            var root = new StackPanel { Margin = new Thickness(6) };
            root.Children.Add(new TextBlock { Text = "导入导出", FontSize = 20, FontWeight = FontWeights.SemiBold });
            root.Children.Add(new TextBlock
            {
                Text = "完整包包含 V2 结构化知识、检索设置及本店反馈事件（可能包含买家消息，请妥善保管）。反馈仅恢复到原店铺，按事件ID合并去重。跨店迁移请使用仅导出结构化知识。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.DimGray,
                Margin = new Thickness(0, 5, 0, 14)
            });
            var actions = new WrapPanel();
            var export = Btn("导出完整备份", 112);
            export.ToolTip = "包含当前店铺 V2 知识、检索设置和反馈事件；请妥善保管";
            export.Click += delegate { InShop(ExportPackage); };
            var exportRecords = Btn("导出结构化知识", 132);
            exportRecords.ToolTip = "适合跨店迁移；不包含店铺反馈事件和检索设置";
            exportRecords.Click += delegate { InShop(ExportRecords); };
            _importMode = new ComboBox
            {
                Width = 188, Height = 32, Margin = new Thickness(0, 0, 8, 8),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "默认安全合并；只有明确选择完整替换才会替换当前店铺知识"
            };
            _importMode.Items.Add(new ComboBoxItem { Content = "安全合并（推荐）", Tag = "merge" });
            _importMode.Items.Add(new ComboBoxItem { Content = "仅追加新知识", Tag = "append" });
            _importMode.Items.Add(new ComboBoxItem { Content = "完整替换当前知识", Tag = "replace" });
            _importMode.SelectedIndex = 0;
            var import = Btn("导入知识包", 104);
            import.Click += delegate
            {
                var selected = _importMode.SelectedItem as ComboBoxItem;
                var mode = selected == null ? "merge" : Convert.ToString(selected.Tag);
                InShop(() => ImportPackage(string.IsNullOrWhiteSpace(mode) ? "merge" : mode));
            };
            actions.Children.Add(export);
            actions.Children.Add(exportRecords);
            actions.Children.Add(_importMode);
            actions.Children.Add(import);
            root.Children.Add(actions);

            var advanced = new Expander
            {
                Header = "高级维护（仅检索异常时使用）",
                IsExpanded = false,
                Margin = new Thickness(0, 8, 0, 0)
            };
            var advancedPanel = new StackPanel { Margin = new Thickness(8, 8, 8, 4) };
            advancedPanel.Children.Add(new TextBlock
            {
                Text = "重建前会自动备份当前知识；此操作不会删除或重写文本知识，只重建当前店铺的 V2 检索索引。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.DimGray,
                Margin = new Thickness(0, 0, 0, 8)
            });
            var rebuild = Btn("重建检索索引", 112);
            rebuild.Click += delegate { InShop(RebuildIndex); };
            advancedPanel.Children.Add(rebuild);
            advanced.Content = advancedPanel;
            root.Children.Add(advanced);
            _status = new TextBlock { Margin = new Thickness(0, 16, 0, 0), TextWrapping = TextWrapping.Wrap };
            root.Children.Add(_status);
            Content = root;
        }

        private void ExportPackage()
        {
            try
            {
                var dialog = new SaveFileDialog
                {
                    Title = "导出 Knowledge Center V2 完整包",
                    FileName = "qianniu-knowledge-center-v2-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json",
                    Filter = "JSON文件 (*.json)|*.json|所有文件 (*.*)|*.*"
                };
                if (dialog.ShowDialog(_owner) != true) return;
                File.WriteAllText(dialog.FileName,
                    JsonConvert.SerializeObject(BuildPackage(), Formatting.Indented),
                    new System.Text.UTF8Encoding(false));
                _status.Text = "完整包已导出：" + dialog.FileName;
            }
            catch (Exception ex) { MessageBox.Show(_owner, "导出失败：" + ex.Message); }
        }

        private void ExportRecords()
        {
            try
            {
                var dialog = new SaveFileDialog
                {
                    Title = "导出结构化知识",
                    FileName = "qianniu-knowledge-v2-records.json",
                    Filter = "JSON文件 (*.json)|*.json|所有文件 (*.*)|*.*"
                };
                if (dialog.ShowDialog(_owner) != true) return;
                File.WriteAllText(dialog.FileName,
                    JsonConvert.SerializeObject(new KnowledgeV2PortablePackage
                    {
                        SchemaVersion = KnowledgeEngineV2Constants.SchemaVersion,
                        ExportedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        Records = KnowledgeEngineV2Repository.LoadAll(_seller),
                        Settings = null,
                        FeedbackEvents = null
                    }, Formatting.Indented),
                    new System.Text.UTF8Encoding(false));
                _status.Text = "结构化知识已导出：" + dialog.FileName;
            }
            catch (Exception ex) { MessageBox.Show(_owner, "导出失败：" + ex.Message); }
        }

        private void ImportPackage(string mode)
        {
            var replace = mode == "replace";
            var append = mode == "append";
            try
            {
                var dialog = new OpenFileDialog
                {
                    Title = "导入 Knowledge Center V2 完整包",
                    Filter = "JSON文件 (*.json)|*.json|所有文件 (*.*)|*.*"
                };
                if (dialog.ShowDialog(_owner) != true) return;
                var package = ParseValidatedPackage(
                    File.ReadAllText(dialog.FileName, System.Text.Encoding.UTF8));
                if (package.FeedbackEvents != null && package.FeedbackEvents.Count > 0
                    && !string.Equals(package.SourceShopKey, _shopKey, StringComparison.Ordinal))
                    throw new InvalidDataException("该完整包包含其他店铺反馈事件，禁止跨店恢复。");
                if (package.FeedbackEvents != null)
                {
                    var shop = RequireShop();
                    if (package.FeedbackEvents.Any(x => !DirectOrderIdentityResolver.IdentityEquals(x.Seller, shop.SellerNick)
                        && !DirectOrderIdentityResolver.IdentityEquals(x.Seller, shop.DisplayName)))
                        throw new InvalidDataException("知识包反馈卖家身份不匹配。");
                }
                if (MessageBox.Show(_owner,
                    "将" + (replace ? "替换" : append ? "仅追加新ID到" : "合并到") + "店铺 " + _seller
                    + "（ShopKey: " + _shopKey + "）的 V2 知识，导入包含 " + package.Records.Count + " 条记录。"
                    + (replace && package.Records.Count == 0 ? "注意：该包为空，将清空当前知识。" : string.Empty)
                    + (replace ? "未包含的旧记录将写入删除标记。" : "保留现有知识及设置；合并时不同内容保留为禁用候选，追加不覆盖已有ID。")
                    + "已删除的ID不会自动复活。导入前自动备份。是否继续？",
                    "导入完整包", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

                KnowledgeEngineV2Repository.ResumePortableImport(_seller);
                var before = BuildPackage();
                var expectedFingerprint = KnowledgeEngineV2Repository.ComputeCloudSyncFingerprint(before.Records);
                var replacement = replace ? BuildImportReplacement(before.Records, package.Records)
                    : KnowledgeV2CloudSyncService.MergeCloudAndLocal(before.Records,
                        append ? package.Records.Where(x => !before.Records.Any(old => old.Id == x.Id)) : package.Records,
                        preserveLocalOnly: true);
                var backup = CreateAutomaticBackup(before);
                var recovery = replace ? new KnowledgeEngineV2Repository.PortableImportRecovery
                {
                    ShopKey = _shopKey, BeforeSettings = before.Settings, TargetSettings = package.Settings,
                    FeedbackEvents = package.FeedbackEvents
                } : null;
                if (!KnowledgeEngineV2Repository.TryReplaceAllIfUnchanged(_seller, expectedFingerprint, replacement, recovery))
                    throw new InvalidOperationException("备份期间文本知识已被自动学习或其他设备修改；未覆盖任何知识，请重新导入。");
                // In additive modes settings and feedback remain untouched. The full
                // restore's durable intent was committed with its knowledge rows.
                int restoredFeedback;
                try { restoredFeedback = KnowledgeEngineV2Repository.ResumePortableImport(_seller); }
                catch (Exception ex)
                {
                    _status.Text = "知识已提交，反馈/设置恢复尚未完成；已保留恢复日志及备份：" + backup;
                    MessageBox.Show(_owner, _status.Text + "\n" + ex.Message);
                    return;
                }
                KnowledgeEngineV2Service.Warm(_seller);
                _status.Text = "导入完成，当前共 " + replacement.Count + " 条（含删除标记及候选）；新增反馈 " + restoredFeedback
                    + " 条。" + (!replace ? "合并/追加未修改检索设置或恢复反馈事件。" :
                        KnowledgeEngineV2Repository.GetLastPortableImportStatus(_seller) == "completed_settings_conflict_preserved"
                        ? "检索设置在恢复期间发生并发修改，已保留较新设置。" : "") + " 导入前备份：" + backup;
            }
            catch (Exception ex) { MessageBox.Show(_owner, "导入失败：" + ex.Message); }
        }

        internal static List<KnowledgeV2Record> BuildImportReplacement(
            IEnumerable<KnowledgeV2Record> current, IEnumerable<KnowledgeV2Record> incoming)
        {
            var rows = (incoming ?? Enumerable.Empty<KnowledgeV2Record>())
                .ToDictionary(x => x.Id, StringComparer.Ordinal);
            foreach (var old in current ?? Enumerable.Empty<KnowledgeV2Record>())
            {
                if (old == null || string.IsNullOrWhiteSpace(old.Id)) continue;
                if (string.Equals(old.Status, "deleted", StringComparison.OrdinalIgnoreCase))
                {
                    // Explicit deletion remains authoritative even when an older package is imported.
                    rows[old.Id] = old;
                    continue;
                }
                if (rows.ContainsKey(old.Id)) continue;
                var tombstone = JsonConvert.DeserializeObject<KnowledgeV2Record>(JsonConvert.SerializeObject(old));
                tombstone.Enabled = false;
                tombstone.Status = "deleted";
                tombstone.UpdatedAt = DateTime.Now;
                rows.Add(tombstone.Id, tombstone);
            }
            // A previously deleted human-evidence source must not return under another random ID.
            var deletedEvidence = new HashSet<string>(rows.Values
                .Where(x => string.Equals(x.Status, "deleted", StringComparison.OrdinalIgnoreCase)
                    && KnowledgeV2AuthorityPolicy.IsAutoPublishedHumanEvidenceSource(x.SourceType))
                .Select(x => (x.SourceId ?? string.Empty).Trim()).Where(x => x.Length > 0), StringComparer.Ordinal);
            foreach (var row in rows.Values)
            {
                if (!KnowledgeV2AuthorityPolicy.IsAutoPublishedHumanEvidenceSource(row.SourceType)
                    || !deletedEvidence.Contains((row.SourceId ?? string.Empty).Trim())) continue;
                row.Enabled = false;
                row.Status = "deleted";
            }
            return rows.Values.ToList();
        }

        internal static KnowledgeV2PortablePackage ParseValidatedPackage(string json)
        {
            // Constructor defaults must not turn arbitrary JSON into an empty replacement.
            var root = JObject.Parse(json);
            var version = root.GetValue("SchemaVersion", StringComparison.OrdinalIgnoreCase);
            var rows = root.GetValue("Records", StringComparison.OrdinalIgnoreCase) as JArray;
            if (version == null || version.Type != JTokenType.Integer
                || version.Value<long>() != KnowledgeEngineV2Constants.SchemaVersion || rows == null)
                throw new InvalidDataException("文件缺少受支持的 V2 版本或 Records 数组。");

            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in rows)
            {
                var row = token as JObject;
                var id = row == null ? null : row.GetValue("Id", StringComparison.OrdinalIgnoreCase);
                var title = row == null ? null : row.GetValue("Title", StringComparison.OrdinalIgnoreCase);
                var answer = row == null ? null : row.GetValue("Answer", StringComparison.OrdinalIgnoreCase);
                if (id == null || id.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)id)
                    || !ids.Add(((string)id).Trim())
                    || title == null || title.Type != JTokenType.String
                    || answer == null || answer.Type != JTokenType.String)
                    throw new InvalidDataException("知识包包含无效记录或重复 ID，未替换现有知识。");
            }

            var package = root.ToObject<KnowledgeV2PortablePackage>();
            foreach (var record in package.Records)
                record.Id = record.Id.Trim();
            var feedback = root.GetValue("FeedbackEvents", StringComparison.OrdinalIgnoreCase);
            if (feedback != null && feedback.Type != JTokenType.Null && !(feedback is JArray))
                throw new InvalidDataException("反馈事件必须为数组。");
            KnowledgeEngineV2FeedbackService.ValidateBackupEvents(package.FeedbackEvents, package.Records);
            var settings = root.GetValue("Settings", StringComparison.OrdinalIgnoreCase);
            if (settings == null || settings.Type == JTokenType.Null)
                package.Settings = null;
            else
            {
                var obj = settings as JObject;
                if (obj == null || obj.GetValue("DirectThreshold", StringComparison.OrdinalIgnoreCase) == null
                    || obj.GetValue("MinConfidence", StringComparison.OrdinalIgnoreCase) == null
                    || package.Settings == null
                    || double.IsNaN(package.Settings.DirectThreshold) || double.IsInfinity(package.Settings.DirectThreshold)
                    || double.IsNaN(package.Settings.MinConfidence) || double.IsInfinity(package.Settings.MinConfidence))
                    throw new InvalidDataException("知识包包含无效的 V2 检索阈值。");
            }
            return package;
        }

        private void RebuildIndex()
        {
            try
            {
                var backup = CreateAutomaticBackup();
                KnowledgeEngineV2Service.Invalidate(_seller);
                KnowledgeEngineV2Service.Warm(_seller);
                var stats = KnowledgeEngineV2Service.GetStats(_seller);
                _status.Text = "已重建 Knowledge V2 检索索引；当前知识 " + stats.Total
                    + " 条。数据未清空。操作前备份：" + backup;
            }
            catch (Exception ex) { MessageBox.Show(_owner, "重建V2索引失败：" + ex.Message); }
        }

        private KnowledgeV2PortablePackage BuildPackage()
        {
            var records = KnowledgeEngineV2Repository.LoadAll(_seller);
            var ids = new HashSet<string>(records.Select(x => x.Id), StringComparer.Ordinal);
            return new KnowledgeV2PortablePackage
            {
                SchemaVersion = KnowledgeEngineV2Constants.SchemaVersion,
                ExportedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Records = records,
                Settings = KnowledgeEngineV2Service.GetSettingsView(_seller),
                SourceShopKey = _shopKey,
                FeedbackEvents = KnowledgeEngineV2FeedbackService.ExportEvents(_seller).Where(x => ids.Contains(x.KnowledgeId)).ToList()
            };
        }

        private string CreateAutomaticBackup(KnowledgeV2PortablePackage snapshot = null)
        {
            var dbPath = KnowledgeEngineV2Repository.GetDatabasePath(_seller);
            var root = Path.Combine(Path.GetDirectoryName(dbPath) ?? string.Empty, "backups");
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "knowledge-center-v2-before-import-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, JsonConvert.SerializeObject(snapshot ?? BuildPackage(), Formatting.Indented), new System.Text.UTF8Encoding(false));
            return path;
        }

        private static Button Btn(string text, double width)
        {
            var button = KnowledgeV2ControlStyle.Button(text, width);
            button.Margin = new Thickness(0, 0, 8, 8);
            return button;
        }
    }

    internal sealed class KnowledgeV2SettingsPage : UserControl, IKnowledgeV2Refreshable
    {
        private readonly Window _owner;
        private readonly string _seller;
        private readonly string _shopKey;
        private ComboBox _mode;
        private TextBox _threshold;
        private TextBox _confidence;
        private TextBlock _stats;

        public KnowledgeV2SettingsPage(Window owner, string seller)
        {
            _owner = owner;
            _seller = seller ?? string.Empty;
            _shopKey = KnowledgeCenterV2Context.ResolveShopKey(owner, _seller);
            Build();
            KnowledgeV2PageLifecycle.LoadOnce(this, RefreshView);
        }

        private T InShop<T>(Func<T> action)
        {
            if (string.IsNullOrWhiteSpace(_shopKey))
                throw new InvalidOperationException("知识设置缺少精确 ShopKey。");
            var shop = ShopContextLocator.ResolveRuntimeByShopKey(_shopKey);
            if (shop == null || !shop.HasStableSellerId
                || !string.Equals(shop.ShopKey, _shopKey, StringComparison.Ordinal)
                || (!DirectOrderIdentityResolver.IdentityEquals(shop.SellerNick, _seller)
                    && !DirectOrderIdentityResolver.IdentityEquals(shop.DisplayName, _seller)))
                throw new InvalidOperationException("知识设置店铺身份不匹配。");
            using (ShopSettingsScope.Enter(shop)) return action();
        }

        public void RefreshView()
        {
            if (string.IsNullOrWhiteSpace(_seller)) return;
            try
            {
                var snapshot = InShop(() => new { Settings = KnowledgeEngineV2Service.GetSettingsView(_seller), Stats = KnowledgeEngineV2Service.GetStats(_seller) });
                var settings = snapshot.Settings;
                var stats = snapshot.Stats;
                _mode.Text = KnowledgeEngineV2Constants.ModeProduction;
                _threshold.Text = settings.DirectThreshold.ToString("0.00");
                _confidence.Text = settings.MinConfidence.ToString("0.00");
                _stats.Text = "知识 " + stats.Total + " 条；商品绑定 " + stats.ProductBound + " 条；学习候选 "
                    + stats.LearningCandidates + " 条；冲突 " + stats.Conflicts + " 组；索引时间 "
                    + stats.SnapshotBuiltAt.ToString("HH:mm:ss.fff") + "。";
            }
            catch (Exception ex) { _stats.Text = "读取设置失败：" + ex.Message; }
        }

        private void Build()
        {
            var panel = new StackPanel { Margin = new Thickness(8), MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
            panel.Children.Add(new TextBlock { Text = "Knowledge Engine V2 设置", FontSize = 20, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(new TextBlock
            {
                Text = "Knowledge V2 是唯一文本知识数据源和唯一检索引擎，始终启用。未命中可靠知识时交由 AI 结合当前对话处理；高风险、冲突和订单流程保护始终生效。", 
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.DimGray,
                Margin = new Thickness(0, 5, 0, 14)
            });
            panel.Children.Add(new TextBlock
            {
                Text = "运行状态：始终启用（不可关闭）",
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 10)
            });
            _mode = new ComboBox { Visibility = Visibility.Collapsed };
            _mode.Items.Add(KnowledgeEngineV2Constants.ModeProduction);
            _mode.SelectedIndex = 0;
            panel.Children.Add(new TextBlock { Text = "本地直答匹配阈值（0.70~0.96）", FontWeight = FontWeights.SemiBold });
            _threshold = new TextBox { Width = 220, Height = 32, Margin = new Thickness(0, 4, 0, 10), HorizontalAlignment = HorizontalAlignment.Left };
            KnowledgeV2ControlStyle.ApplyTextBox(_threshold);
            panel.Children.Add(_threshold);
            panel.Children.Add(new TextBlock { Text = "最低知识可信度（0.50~0.95）", FontWeight = FontWeights.SemiBold });
            _confidence = new TextBox { Width = 220, Height = 32, Margin = new Thickness(0, 4, 0, 12), HorizontalAlignment = HorizontalAlignment.Left };
            KnowledgeV2ControlStyle.ApplyTextBox(_confidence);
            panel.Children.Add(_confidence);
            var actions = new WrapPanel();
            var save = KnowledgeV2ControlStyle.Button("保存设置", 90);
            save.Click += delegate { Save(); };
            actions.Children.Add(save);
            panel.Children.Add(actions);
            panel.Children.Add(new TextBlock
            {
                Text = "检索索引会在知识更新后按需刷新。只有出现检索异常时，才到“更多工具 → 备份与迁移 → 高级维护”手动重建。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.DimGray,
                Margin = new Thickness(0, 10, 0, 0)
            });
            _stats = new TextBlock { Margin = new Thickness(0, 16, 0, 0), TextWrapping = TextWrapping.Wrap };
            panel.Children.Add(_stats);
            panel.Children.Add(new TextBlock
            {
                Text = "性能目标：普通热查询 P95 ≤ 50ms；买家消息不触发定时全量索引重建；知识编辑后只使当前店铺快照失效并按需重建。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.DimGray,
                Margin = new Thickness(0, 14, 0, 0)
            });
            Content = panel;
        }

        private void Save()
        {
            double threshold;
            double confidence;
            if (!double.TryParse(_threshold.Text, out threshold) || !double.TryParse(_confidence.Text, out confidence))
            {
                MessageBox.Show(_owner, "阈值必须是数字。", "Knowledge Engine V2", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try
            {
                InShop(() =>
                {
                    KnowledgeEngineV2Service.SetSettings(_seller, true, KnowledgeEngineV2Constants.ModeProduction, threshold, confidence);
                    return true;
                });
                RefreshView();
                _stats.Text = "设置已保存。" + _stats.Text;
            }
            catch (Exception ex) { MessageBox.Show(_owner, "保存失败：" + ex.Message); }
        }
    }
}
