using System;
using Newtonsoft.Json;
using Bot.ChromeNs;
using Bot.ShopScope;
using System.Collections.Generic;
using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Linq;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace Bot.Knowledge
{
    internal enum KnowledgeV2RecordsPageMode
    {
        All,
        Product,
        Process,
        Learning
    }

    internal sealed class KnowledgeV2RecordsPage : UserControl, IKnowledgeV2Searchable, IKnowledgeV2Refreshable
    {
        private readonly Window _owner;
        private readonly string _seller;
        private readonly string _shopId;
        private readonly KnowledgeV2RecordsPageMode _mode;
        private readonly ObservableCollection<KnowledgeV2Record> _view = new ObservableCollection<KnowledgeV2Record>();
        private List<KnowledgeV2Record> _all = new List<KnowledgeV2Record>();
        private DataGrid _grid;
        private Window _editorWindow;
        private Button _searchButton;
        private Button _bulkEditButton;
        private ComboBox _statusFilter;
        private ComboBox _typeFilter;
        private TextBox _search;
        private TextBlock _count;
        private TextBlock _editorHint;
        private Button _editorSaveButton;
        private Button _editorCancelButton;
        private bool _editorDirty;
        private bool _loadingEditor;
        private TextBlock _sourceInfo;
        private TextBlock _evidenceInfo;
        private TextBlock _usageSummary;
        private Button _copySourceButton;
        private Button _sourceUsageButton;
        private readonly Action<string> _openReplySearch;
        private TextBox _title;
        private ComboBox _type;
        private TextBox _intent;
        private TextBox _subject;
        private TextBox _predicate;
        private TextBox _entities;
        private TextBox _aliases;
        private TextBox _answer;
        private TextBox _shortAnswer;
        private TextBox _conditions;
        private TextBox _exclusions;
        private TextBox _required;
        private TextBox _products;
        private RecordPolicyEditor _recordPolicy;
        private ComboBox _risk;
        private TextBox _confidence;
        private TextBox _authority;
        private CheckBox _enabled;
        private ComboBox _status;
        private KnowledgeV2Record _selected;
        private string _selectedFingerprint = string.Empty;
        private string _globalSearch = string.Empty;
        private string _pendingRecordId = string.Empty;
        private bool _recordsLoaded;
        private bool _recordsLoading;
        private bool _recordsRefreshFailed;
        private bool _recordSaving;
        private bool _suppressSelectionChanged;
        private string _editorRevisionSource = "knowledge-center-editor";
        private bool _requireDirectAnswerScopeCompletion;

        public KnowledgeV2RecordsPage(Window owner, string seller, KnowledgeV2RecordsPageMode mode,
            Action<string> openReplySearch = null)
        {
            _owner = owner;
            _seller = seller ?? string.Empty;
            _mode = mode;
            _openReplySearch = openReplySearch;
            _shopId = KnowledgeCenterV2Context.ResolveShopId(owner, _seller);
            Build();
            Loaded += delegate { RefreshAutomatically(); };
        }

        internal static void OpenReviewedDirectAnswerEditor(Window owner, string seller,
            string question, string answer, string sourceMessageId)
        {
            if (string.IsNullOrWhiteSpace(seller))
            {
                MessageBox.Show(owner, "无法确认当前店铺身份，未打开知识编辑器。", "完善直答知识",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var parsed = KnowledgeEngineV2Semantics.Parse(question ?? string.Empty, null);
            var now = DateTime.Now;
            var record = new KnowledgeV2Record
            {
                Id = Guid.NewGuid().ToString("N"),
                Type = "business_fact",
                Title = (question ?? string.Empty).Trim(),
                Intent = parsed.Intent ?? "general",
                Subject = parsed.Subject ?? string.Empty,
                Predicate = parsed.Predicate ?? "general",
                Entities = parsed.Entities == null ? new List<string>() : parsed.Entities.ToList(),
                Answer = (answer ?? string.Empty).Trim(),
                ShortAnswer = (answer ?? string.Empty).Trim(),
                RiskLevel = "normal",
                Confidence = 0.99,
                Authority = 0.99,
                Enabled = true,
                Status = "active",
                CreatedAt = now,
                UpdatedAt = now,
                LastVerifiedAt = now,
                SourceType = "manual_reviewed_direct"
            };

            var page = new KnowledgeV2RecordsPage(owner, seller, KnowledgeV2RecordsPageMode.All);
            page._requireDirectAnswerScopeCompletion = true;
            page._editorRevisionSource = "manual-direct:"
                + (string.IsNullOrWhiteSpace(sourceMessageId) ? Guid.NewGuid().ToString("N") : sourceMessageId.Trim());
            page._selected = record;
            page.ShowEditorWindow(record, "完善直答知识 · 设置适用条件");
        }

        private ShopContext RequireShop()
        {
            if (string.IsNullOrWhiteSpace(_shopId))
                throw new InvalidOperationException("知识操作缺少精确 ShopId。");
            var shop = ShopContextLocator.ResolveRuntimeByShopId(_shopId);
            if (shop == null || !shop.HasStableSellerId
                || !string.Equals(shop.ShopId, _shopId, StringComparison.Ordinal)
                || (!DirectOrderIdentityResolver.IdentityEquals(shop.SellerNick, _seller)
                    && !DirectOrderIdentityResolver.IdentityEquals(shop.DisplayName, _seller)))
                throw new InvalidOperationException("知识操作店铺身份不匹配。");
            return shop;
        }

        private T InShop<T>(Func<T> action)
        {
            using (ShopSettingsScope.Enter(RequireShop())) return action();
        }

        internal string Seller { get { return _seller; } }

        internal bool ConfirmDiscardBeforeAction(string action)
        {
            if (!ConfirmDiscardEditorChanges(action)) return false;
            DiscardEditorChanges();
            return true;
        }

        internal bool TryAddAiCreatedRecord(KnowledgeV2Record record)
        {
            if (record == null) return false;
            return InShop(() =>
            {
                var added = KnowledgeEngineV2Repository.TryAddHistoryImportRecord(_seller, record);
                if (added) KnowledgeEngineV2Service.Warm(_seller);
                return added;
            });
        }

        public void OpenSmartImport()
        {
            if (!ConfirmDiscardEditorChanges("打开批量智能导入")) return;
            DiscardEditorChanges();
            var window = new Window
            {
                Owner = _owner,
                Title = "批量智能导入",
                Width = 1180,
                Height = 760,
                MinWidth = 920,
                MinHeight = 600,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new KnowledgeV2SmartImportPage(_owner, _seller, _shopId)
            };
            KnowledgeV2ControlStyle.ApplyWorkspaceWindow(window);
            window.ShowDialog();
            RefreshView();
        }

        public void OpenRecordById(string recordId)
        {
            if (!ConfirmDiscardEditorChanges("定位其他知识")) return;
            DiscardEditorChanges();
            // A producer record ID, not an answer substring, identifies the exact
            // knowledge item to edit. Do not select a similar knowledge candidate.
            _pendingRecordId = (recordId ?? string.Empty).Trim();
            _globalSearch = string.Empty;
            if (_search != null) _search.Text = string.Empty;
            if (_recordsLoaded) ApplyFilter();
            else RefreshView();
        }

        public void ApplyGlobalSearch(string text)
        {
            _globalSearch = (text ?? string.Empty).Trim();
            if (_search != null && !string.Equals(_search.Text, _globalSearch, StringComparison.Ordinal))
                _search.Text = _globalSearch;
            ApplyFilter();
        }

        public void PrepareForEvidenceSearch()
        {
            if (!ConfirmDiscardEditorChanges("打开证据搜索")) return;
            if (_editorDirty) DiscardEditorChanges();
            _selected = null;
            _selectedFingerprint = string.Empty;
            if (_grid != null)
            {
                _suppressSelectionChanged = true;
                _grid.UnselectAll();
                _suppressSelectionChanged = false;
            }
        }

        public void RefreshView()
        {
            if (string.IsNullOrWhiteSpace(_seller) || _recordsLoading || _recordSaving) return;
            if (!ConfirmDiscardEditorChanges("刷新知识列表")) return;
            if (_editorDirty) DiscardEditorChanges();
            RefreshRecordsFromStore();
        }

        private void RefreshAutomatically()
        {
            // Background refresh must never interrupt or discard a user's open editor.
            if (_editorWindow != null && _editorWindow.IsVisible) return;
            RefreshRecordsFromStore();
        }

        private void RefreshRecordsFromStore()
        {
            if (string.IsNullOrWhiteSpace(_seller) || _recordsLoading || _recordSaving) return;
            _recordsLoading = true;
            if (_grid != null) _grid.IsEnabled = false;
            if (_search != null) _search.IsEnabled = false;
            if (_searchButton != null) _searchButton.IsEnabled = false;
            if (_statusFilter != null) _statusFilter.IsEnabled = false;
            if (_typeFilter != null) _typeFilter.IsEnabled = false;
            if (_bulkEditButton != null) _bulkEditButton.IsEnabled = false;
            _count.Text = "正在读取店铺知识...";
            Task.Run(() => InShop(() => KnowledgeEngineV2Repository.LoadAll(_seller)))
                .ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
                {
                    _recordsLoading = false;
                    if (_grid != null) _grid.IsEnabled = true;
                    if (_search != null) _search.IsEnabled = true;
                    if (_searchButton != null) _searchButton.IsEnabled = true;
                    if (_statusFilter != null) _statusFilter.IsEnabled = true;
                    if (_typeFilter != null) _typeFilter.IsEnabled = true;
                    if (t.IsFaulted)
                    {
                        // A failed refresh leaves the visible candidates stale. Keep
                        // all bulk mutations disabled until a successful reload rebuilds
                        // the filtered result set and its version fingerprints.
                        _recordsRefreshFailed = true;
                                    if (_bulkEditButton != null) _bulkEditButton.IsEnabled = false;
                        _count.Text = "读取失败：" + (t.Exception == null ? "未知错误" : t.Exception.GetBaseException().Message);
                        return;
                    }
                    _recordsRefreshFailed = false;
                    if (_bulkEditButton != null) _bulkEditButton.IsEnabled = true;
                    var selectedId = _selected == null ? string.Empty : _selected.Id;
                    _all = t.Result ?? new List<KnowledgeV2Record>();
                    _recordsLoaded = true;
                    if (!string.IsNullOrWhiteSpace(selectedId))
                    {
                        _selected = _all.FirstOrDefault(x =>
                            x != null
                            && !string.Equals(x.Status, "deleted", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(x.Id, selectedId, StringComparison.Ordinal));
                        _selectedFingerprint = _selected == null ? string.Empty
                            : KnowledgeEngineV2Repository.EditorRecordFingerprint(_selected);
                    }
                    else
                    {
                        _selected = null;
                        _selectedFingerprint = string.Empty;
                    }
                    ApplyFilter();
                })));
        }

        private void Build()
        {
            var root = new Grid { Margin = new Thickness(4), Background = Brushes.Transparent };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var intro = new StackPanel { Margin = new Thickness(2, 0, 2, 12) };
            intro.Children.Add(new TextBlock
            {
                Text = PageTitle(),
                FontSize = 23,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(31, 42, 58))
            });
            intro.Children.Add(new TextBlock
            {
                Text = PageDescription(),
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(111, 123, 140)),
                Margin = new Thickness(0, 5, 0, 0)
            });
            Grid.SetRow(intro, 0);
            root.Children.Add(intro);

            var toolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            var add = Btn("新增知识", 86);
            System.Windows.Automation.AutomationProperties.SetAutomationId(add, "KnowledgeV2.Records.Add");
            add.Click += delegate { NewRecord(); };
            toolbar.Children.Add(add);

            var strategyButton = Btn("店铺策略", 86);
            System.Windows.Automation.AutomationProperties.SetAutomationId(strategyButton, "KnowledgeV2.Records.ShopStrategy");
            strategyButton.ToolTip = "管理当前店铺的默认、商品和分类策略；策略变更按版本号保存。";
            strategyButton.Click += delegate { OpenShopStrategyEditor(); };
            toolbar.Children.Add(strategyButton);

            if (_mode == KnowledgeV2RecordsPageMode.All)
            {
                var smartImport = Btn("批量智能导入", 112);
                smartImport.ToolTip = "从剪贴板批量提取文字和图片，生成待核实的 Knowledge V2 候选；只新增，不覆盖已有记录。";
                smartImport.Click += delegate { OpenSmartImport(); };
                toolbar.Children.Add(smartImport);
            }

            Grid.SetRow(toolbar, 1);
            root.Children.Add(toolbar);

            var filters = new DockPanel { Margin = new Thickness(0, 0, 0, 10), LastChildFill = false };

            // Keyword, status and category are combined with AND. Keyword is optional.
            _search = new TextBox
            {
                Width = 176,
                Height = 34,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "关键词可留空；留空时仅按状态和分类条件筛选"
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(_search, "KnowledgeV2.Records.Search");
            _search.KeyDown += delegate(object sender, System.Windows.Input.KeyEventArgs e)
            {
                if (e.Key != System.Windows.Input.Key.Enter) return;
                SearchRecords();
                e.Handled = true;
            };
            DockPanel.SetDock(_search, Dock.Left);
            filters.Children.Add(_search);

            _statusFilter = new ComboBox
            {
                Width = 126,
                Height = 34,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(_statusFilter, "KnowledgeV2.Records.StatusFilter");
            _statusFilter.Items.Add(new ComboBoxItem { Content = "全部状态", Tag = "all" });
            _statusFilter.Items.Add(new ComboBoxItem { Content = "正常使用", Tag = "active" });
            _statusFilter.Items.Add(new ComboBoxItem { Content = "已停用", Tag = "disabled" });
            _statusFilter.SelectedIndex = 0;
            _statusFilter.SelectionChanged += delegate { ApplyFilter(); };
            DockPanel.SetDock(_statusFilter, Dock.Left);
            filters.Children.Add(_statusFilter);

            _typeFilter = new ComboBox
            {
                Width = 154,
                Height = 34,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "与状态和关键词组合筛选，多个条件同时满足才显示"
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(_typeFilter, "KnowledgeV2.Records.TypeFilter");
            _typeFilter.Items.Add(new ComboBoxItem { Content = "全部分类", Tag = "all" });
            _typeFilter.Items.Add(new ComboBoxItem { Content = "商品知识", Tag = "product_scope" });
            _typeFilter.Items.Add(new ComboBoxItem { Content = "业务流程知识", Tag = "process_scope" });
            _typeFilter.Items.Add(new ComboBoxItem { Content = "普通业务知识", Tag = "business_fact" });
            _typeFilter.Items.Add(new ComboBoxItem { Content = "使用教程 / 操作流程", Tag = "procedure" });
            _typeFilter.Items.Add(new ComboBoxItem { Content = "订单规则", Tag = "order_rule" });
            _typeFilter.Items.Add(new ComboBoxItem { Content = "售前说明", Tag = "presale" });
            _typeFilter.Items.Add(new ComboBoxItem { Content = "售后政策", Tag = "after_sale" });
            _typeFilter.Items.Add(new ComboBoxItem { Content = "安全规则", Tag = "safety_rule" });
            _typeFilter.Items.Add(new ComboBoxItem { Content = "固定回复", Tag = "fixed_reply" });
            _typeFilter.SelectedIndex = 0;
            _typeFilter.SelectionChanged += delegate { ApplyFilter(); };
            DockPanel.SetDock(_typeFilter, Dock.Left);
            filters.Children.Add(_typeFilter);

            _searchButton = Btn("搜索", 64);
            System.Windows.Automation.AutomationProperties.SetAutomationId(_searchButton, "KnowledgeV2.Records.SearchButton");
            _searchButton.Margin = new Thickness(0, 0, 8, 0);
            _searchButton.ToolTip = "点击“搜索”或按 Enter 搜索；关键词可留空，直接执行状态与分类组合筛选";
            _searchButton.Click += delegate { SearchRecords(); };
            DockPanel.SetDock(_searchButton, Dock.Left);
            filters.Children.Add(_searchButton);

            _bulkEditButton = Btn("批量修改", 88);
            System.Windows.Automation.AutomationProperties.SetAutomationId(_bulkEditButton, "KnowledgeV2.Records.BulkEdit");
            _bulkEditButton.Margin = new Thickness(0, 0, 8, 0);
            _bulkEditButton.ToolTip = "操作当前列表的全部筛选结果。仅修改选中行时，请按 Ctrl/Shift 多选，再右键选择“批量修改选中知识”。";
            _bulkEditButton.Click += delegate { BulkEditCurrentResults(); };
            DockPanel.SetDock(_bulkEditButton, Dock.Left);
            filters.Children.Add(_bulkEditButton);
            Grid.SetRow(filters, 2);
            root.Children.Add(filters);

            _grid = new DataGrid
            {
                AutoGenerateColumns = false,
                IsReadOnly = true,
                CanUserAddRows = false,
                ItemsSource = _view,
                SelectionMode = DataGridSelectionMode.Extended,
                SelectionUnit = DataGridSelectionUnit.FullRow,
                RowHeight = 48,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                AlternationCount = 2,
                Margin = new Thickness(0)
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(_grid, "KnowledgeV2.Records.Grid");
            _grid.Columns.Add(Col("知识名称", "Title", 160));
            var typeColumn = Col("知识分类", "Type", 104);
            typeColumn.Binding = new Binding("Type") { Converter = new KnowledgeV2TypeLabelConverter() };
            _grid.Columns.Add(typeColumn);
            var answerStyle = new Style(typeof(TextBlock));
            answerStyle.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            answerStyle.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center));
            answerStyle.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(5, 0, 5, 0)));
            _grid.Columns.Add(new DataGridTextColumn
            {
                Header = "标准答案摘要",
                Binding = new Binding("Answer"),
                Width = new DataGridLength(1, DataGridLengthUnitType.Star),
                ElementStyle = answerStyle
            });
            var productScopeColumn = Col("适用商品", "ProductIds", 132);
            productScopeColumn.Binding = new Binding("ProductIds") { Converter = new KnowledgeV2ProductScopeConverter() };
            _grid.Columns.Add(productScopeColumn);
            var statusColumn = Col("状态", "Status", 80);
            statusColumn.Binding = new Binding("Status") { Converter = new KnowledgeV2StatusLabelConverter() };
            _grid.Columns.Add(statusColumn);

            var editFactory = new FrameworkElementFactory(typeof(Button));
            editFactory.SetValue(Button.ContentProperty, "编辑");
            editFactory.SetValue(System.Windows.Automation.AutomationProperties.AutomationIdProperty, "KnowledgeV2.Records.EditRow");
            editFactory.SetValue(Button.WidthProperty, 58d);
            editFactory.SetValue(Button.HeightProperty, 28d);
            editFactory.SetValue(Button.MarginProperty, new Thickness(3, 2, 3, 2));
            editFactory.SetValue(Button.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            editFactory.AddHandler(Button.ClickEvent, new RoutedEventHandler(EditRowClicked));
            _grid.Columns.Add(new DataGridTemplateColumn
            {
                Header = "操作",
                Width = new DataGridLength(76),
                CellTemplate = new DataTemplate { VisualTree = editFactory }
            });
            var rowMenu = new ContextMenu();
            var factsMenuItem = new MenuItem { Header = "查看事实与修订历史" };
            factsMenuItem.Click += delegate { OpenAtomicFacts(); };
            var rollbackMenuItem = new MenuItem { Header = "回滚最近一次 Bot 人工纠错…" };
            rollbackMenuItem.Click += delegate { RollbackLastBotCorrection(); };
            var reconcileMenuItem = new MenuItem { Header = "核对条件性建议发送状态…" };
            reconcileMenuItem.Click += delegate { OpenConditionalAdviceReconciliation(); };
            var selectedBulkMenuItem = new MenuItem { Header = "批量修改选中知识…" };
            selectedBulkMenuItem.Click += delegate { BulkEditCurrentResults(true); };
            rowMenu.Items.Add(selectedBulkMenuItem);
            rowMenu.Items.Add(factsMenuItem);
            rowMenu.Items.Add(rollbackMenuItem);
            if (_mode == KnowledgeV2RecordsPageMode.All)
                rowMenu.Items.Add(reconcileMenuItem);
            rowMenu.Opened += delegate
            {
                var single = _grid != null && _grid.SelectedItems.Count == 1 && !_recordSaving;
                selectedBulkMenuItem.IsEnabled = _grid != null && _grid.SelectedItems.Count > 0 && !_recordSaving && !_recordsRefreshFailed;
                factsMenuItem.IsEnabled = single;
                rollbackMenuItem.IsEnabled = single;
                reconcileMenuItem.IsEnabled = !_recordSaving;
            };
            _grid.ContextMenu = rowMenu;
            _grid.PreviewMouseRightButtonDown += delegate(object sender, System.Windows.Input.MouseButtonEventArgs e)
            {
                var source = e.OriginalSource as DependencyObject;
                var row = ItemsControl.ContainerFromElement(_grid, source) as DataGridRow;
                if (row != null && !_grid.SelectedItems.Contains(row.Item))
                {
                    _grid.SelectedItems.Clear();
                    _grid.SelectedItem = row.Item;
                }
            };

            _grid.SelectionChanged += delegate
            {
                if (_suppressSelectionChanged) return;
                _selected = _grid.SelectedItems.Count == 1 ? _grid.SelectedItem as KnowledgeV2Record : null;
                _selectedFingerprint = string.Empty;
            };
            Grid.SetRow(_grid, 3);
            root.Children.Add(_grid);

            _count = new TextBlock
            {
                Margin = new Thickness(2, 8, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(111, 123, 140)),
                FontSize = 12
            };
            Grid.SetRow(_count, 4);
            root.Children.Add(_count);
            Content = root;
        }

        private void EditRowClicked(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var item = button == null ? null : button.DataContext as KnowledgeV2Record;
            if (item == null) return;
            _grid.SelectedItems.Clear();
            _grid.SelectedItem = item;
            EditRecord(item);
            e.Handled = true;
        }

        private void EditRecord(KnowledgeV2Record item)
        {
            if (item == null || !ConfirmDiscardEditorChanges("编辑其他知识")) return;
            DiscardEditorChanges();
            _selected = item;
            ShowEditorWindow(item, "编辑知识");
        }

        private void ShowEditorWindow(KnowledgeV2Record item, string title)
        {
            // Keep the editor fully reachable on compact Windows desktops and
            // remote sessions. The form body already scrolls, so do not force a
            // 760-DIP modal onto a work area that may be shorter than that.
            var workArea = SystemParameters.WorkArea;
            var editorWidth = Math.Max(640, Math.Min(860, workArea.Width - 40));
            var editorHeight = Math.Max(520, Math.Min(760, workArea.Height - 40));
            var window = new Window
            {
                Owner = _owner,
                Title = title,
                Width = editorWidth,
                Height = editorHeight,
                MinWidth = Math.Min(760, editorWidth),
                MinHeight = Math.Min(620, editorHeight),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(window, "KnowledgeV2.Editor.Window");
            _editorWindow = window;
            KnowledgeV2ControlStyle.ApplyWorkspaceWindow(window);
            window.Content = BuildEditor();
            LoadEditor(item);
            window.Loaded += delegate { if (_title != null) _title.Focus(); };
            window.Closing += delegate(object sender, CancelEventArgs e)
            {
                if (!_editorDirty) return;
                if (MessageBox.Show(window, "当前知识详情有未保存修改。关闭将放弃这些修改，是否继续？",
                    "放弃未保存修改", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
                DiscardEditorChanges();
                _editorDirty = false;
            };
            window.Closed += delegate
            {
                if (ReferenceEquals(_editorWindow, window)) _editorWindow = null;
            };
            window.ShowDialog();
        }

        private string PageTitle()
        {
            switch (_mode)
            {
                case KnowledgeV2RecordsPageMode.Product: return "商品知识";
                case KnowledgeV2RecordsPageMode.Process: return "业务流程";
                default: return "文本知识";
            }
        }

        private string PageDescription()
        {
            switch (_mode)
            {
                case KnowledgeV2RecordsPageMode.Product: return "维护商品功能、规格、适用范围和购买前后常见问题。";
                case KnowledgeV2RecordsPageMode.Process: return "维护店铺办理步骤、订单规则和业务处理说明。";
                default: return "把店铺业务整理成 AI 能理解、能正确回答的知识。每次打开列表会自动同步，点击操作中的编辑按钮即可在弹窗中修改。";
            }
        }

        private async void OpenAtomicFacts()
        {
            if (_selected == null || _grid.SelectedItems.Count != 1 || _recordSaving) return;
            var knowledgeId = _selected.Id;
            var dialog = new Window
            {
                Owner = _owner, Title = "文本知识 · 原子事实与修订历史",
                Width = 1020, Height = 640, MinWidth = 760, MinHeight = 480,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            KnowledgeV2ControlStyle.ApplyWorkspaceWindow(dialog);
            var root = new DockPanel { Margin = new Thickness(14) };
            var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            DockPanel.SetDock(actions, Dock.Top); root.Children.Add(actions);
            var refresh = Btn("当前事实", 90);
            var history = Btn("版本历史", 90);
            var edit = Btn("单项修订", 90);
            var rollback = Btn("回滚最近修订", 126);
            var value = new TextBox { Width = 130, Height = 30, Margin = new Thickness(8,0,0,0),
                ToolTip = "新事实值：如30元，状态已/未，支持1/不支持-1" };
            actions.Children.Add(refresh); actions.Children.Add(history);
            actions.Children.Add(value); actions.Children.Add(edit); actions.Children.Add(rollback);
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,8,0,0),
                Text = "只允许修订明确独立的事实；输入新值后确认。历史事实可独立恢复，其他事实保留当前值。" };
            DockPanel.SetDock(status, Dock.Bottom); root.Children.Add(status);
            var search = new TextBox
            {
                Height = 30,
                Margin = new Thickness(0, 0, 0, 8),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "搜索事实值、原始证据分句、证据引用、修订 ID 或父版本"
            };
            DockPanel.SetDock(search, Dock.Top); root.Children.Add(search);
            var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
                SelectionMode = DataGridSelectionMode.Single };
            grid.Columns.Add(Col("事实值", "FactValue", 90));
            grid.Columns.Add(Col("原始证据分句", "EvidenceClause", 240));
            grid.Columns.Add(Col("证据引用", "EvidenceReference", 250));
            grid.Columns.Add(Col("修订ID", "RevisionId", 180));
            grid.Columns.Add(Col("父版本", "ParentVersion", 180));
            root.Children.Add(grid); dialog.Content = root;
            var busy = false;
            var viewingHistory = false;
            var historyParentVersion = "";
            var loadedRowCount = 0;
            Action applySearch = () =>
            {
                if (grid.ItemsSource == null) return;
                var query = (search.Text ?? string.Empty).Trim();
                var view = CollectionViewSource.GetDefaultView(grid.ItemsSource);
                if (view == null) return;
                view.Filter = item =>
                {
                    var row = item as KnowledgeV2AtomicFactRow;
                    if (row == null) return false;
                    if (query.Length == 0) return true;
                    var haystack = string.Join(" ", new[]
                    {
                        row.FactValue, row.EvidenceClause, row.EvidenceReference,
                        row.RevisionId, row.ParentVersion, row.Id
                    });
                    return haystack.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                };
                view.Refresh();
                status.Text = (viewingHistory ? "历史事实" : "当前有效原子事实")
                    + "：当前显示 " + view.Cast<object>().Count() + " / " + loadedRowCount;
            };
            search.TextChanged += delegate { applySearch(); };
            Func<bool, Task> load = async showHistory =>
            {
                if (busy) return;
                busy = true;
                edit.IsEnabled = rollback.IsEnabled = false;
                try
                {
                    var loaded = await Task.Run(() => InShop(() =>
                    {
                        var parent = KnowledgeEngineV2Repository.LoadCommittedRecord(_seller, knowledgeId);
                        var loadedRows = showHistory ? KnowledgeEngineV2Repository.GetAtomicFactHistory(_seller, knowledgeId)
                            : KnowledgeEngineV2Repository.GetCurrentAtomicFacts(_seller, knowledgeId);
                        return Tuple.Create(parent == null ? "" : KnowledgeEngineV2Repository.AtomicFactVersion(parent), loadedRows);
                    }));
                    var rows = loaded.Item2;
                    historyParentVersion = loaded.Item1;
                    grid.ItemsSource = rows;
                    viewingHistory = showHistory;
                    loadedRowCount = rows.Count;
                    status.Text = (showHistory ? "历史事实（最多最近100个父修订）：" : "当前有效原子事实：") + rows.Count;
                    applySearch();
                }
                catch (Exception ex) { status.Text = "读取失败：" + ex.Message; grid.ItemsSource = null; }
                finally { busy = false; edit.IsEnabled = !viewingHistory; rollback.IsEnabled = true;
                    rollback.Content = viewingHistory ? "恢复历史事实" : "回滚最近修订"; }
            };
            Func<bool, Task> mutate = async undo =>
            {
                if (busy || (viewingHistory && !undo)) return;
                var selected = grid.SelectedItem as KnowledgeV2AtomicFactRow;
                if (selected == null) { status.Text = "请先选择一条当前事实。"; return; }
                var replacement = (value.Text ?? "").Trim();
                if (!undo && replacement.Length == 0) { status.Text = "请输入新的事实值。"; return; }
                var restoreHistory = viewingHistory;
                var description = undo ? (restoreHistory ? "恢复选中的历史事实值（其他事实保持当前值）" : "回滚最近一次独立事实修订") : selected.FactValue + " → " + replacement;
                if (MessageBox.Show(dialog, selected.EvidenceClause + "\n" + description + "\n确认提交到当前店铺的文本知识？",
                    "确认原子事实操作", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                busy = true; edit.IsEnabled = rollback.IsEnabled = false;
                try
                {
                    var operation = "knowledge-center:" + Guid.NewGuid().ToString("N");
                    var response = await Task.Run(() => InShop(() =>
                    {
                        string reason;
                        var ok = restoreHistory
                            ? KnowledgeEngineV2Repository.TryRestoreHistoricalAtomicFact(_seller, knowledgeId,
                                historyParentVersion, selected.RevisionId, selected.Id, operation, out reason)
                            : undo ? KnowledgeEngineV2Repository.TryRollbackAtomicFact(_seller, knowledgeId,
                                selected.ParentVersion, selected.Id, operation, out reason)
                            : KnowledgeEngineV2Repository.TryReviseAtomicFact(_seller, knowledgeId,
                                selected.ParentVersion, selected.Id, replacement, operation, out reason);
                        return Tuple.Create(ok, reason);
                    }));
                    status.Text = response.Item2;
                    if (response.Item1) { value.Clear(); RefreshView(); }
                }
                catch (Exception ex) { status.Text = "操作失败：" + ex.Message; }
                finally { busy = false; }
                var message = status.Text;
                await load(false);
                status.Text = message + "；" + status.Text;
            };
            refresh.Click += async delegate { await load(false); };
            history.Click += async delegate { await load(true); };
            edit.Click += async delegate { await mutate(false); };
            rollback.Click += async delegate { await mutate(true); };
            dialog.Loaded += async delegate { await load(false); };
            dialog.ShowDialog();
            await Task.CompletedTask;
        }

        private void OpenConditionalAdviceReconciliation()
        {
            ShopContext shop = null;
            try
            {
                shop = RequireShop();
            }
            catch (Exception ex)
            {
                MessageBox.Show(_owner, "当前店铺身份存在歧义，已取消打开发送核对页面：" + ex.Message, "条件性建议发送核对",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (shop == null || string.IsNullOrWhiteSpace(shop.ShopId))
            {
                MessageBox.Show(_owner, "无法解析当前店铺的ShopId，已取消打开发送核对页面。", "条件性建议发送核对",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var window = new ConditionalBusinessAdviceReconciliationWindow(_owner, shop.ShopId, _seller);
            window.ShowDialog();
        }

        private UIElement BuildEditor()
        {
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var heading = new StackPanel { Margin = new Thickness(2, 0, 2, 10) };
            heading.Children.Add(new TextBlock
            {
                Text = "知识详情",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(36, 49, 68))
            });
            heading.Children.Add(new TextBlock
            {
                Text = "直接修改客户问题和标准答案；保存后只影响后续新回复。",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(125, 136, 151)),
                Margin = new Thickness(0, 4, 0, 0)
            });
            _editorHint = new TextBlock
            {
                Text = "请先从左侧选择一条知识；新增知识请使用上方“新增知识”按钮。",
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(91, 103, 122)),
                Margin = new Thickness(0, 8, 0, 0)
            };
            heading.Children.Add(_editorHint);
            Grid.SetRow(heading, 0);
            root.Children.Add(heading);

            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var panel = new StackPanel { Margin = new Thickness(2, 0, 6, 8) };
            scroll.Content = panel;

            AddSectionHeading(panel, "基本信息");
            _title = Field(panel, "知识名称", false, 34);
            System.Windows.Automation.AutomationProperties.SetAutomationId(_title, "KnowledgeV2.Editor.Title");
            _type = FriendlyCombo(panel, "知识分类",
                new[] { "普通业务知识", "business_fact" },
                new[] { "商品知识", "product_knowledge" },
                new[] { "使用教程 / 操作流程", "procedure" },
                new[] { "订单规则", "order_rule" },
                new[] { "售前说明", "presale" },
                new[] { "售后政策", "after_sale" },
                new[] { "安全规则", "safety_rule" },
                new[] { "固定回复", "fixed_reply" },
                new[] { "临时知识", "temporary" });
            _aliases = Field(panel, "客户还可能怎样提问（每行一条）", true, 68);
            _aliases.ToolTip = "写入买家可能使用的不同说法，帮助 AI 找到同一条知识。";

            AddSectionHeading(panel, "AI 应该怎样回答");
            _answer = Field(panel, "标准答案", true, 132);
            System.Windows.Automation.AutomationProperties.SetAutomationId(_answer, "KnowledgeV2.Editor.Answer");
            _answer.ToolTip = "这是 AI 回答客户时最主要的业务依据。请填写真实、完整、可执行的说明。";
            _shortAnswer = Field(panel, "简短答案（可选）", true, 58);

            AddSectionHeading(panel, "适用范围");
            _conditions = Field(panel, "适用条件：什么情况下适用（每行一条）", true, 58);
            _exclusions = Field(panel, "排除条件：什么情况下不适用（每行一条）", true, 58);
            _required = Field(panel, "必要上下文：回答前还必须核实什么（每行一条）", true, 62);
            _required.ToolTip = "填写通用证据要求。只有业务确实依赖订单、图片或其他证据时才填写；图片知识不限定行业。";
            _products = Field(panel, "绑定商品ID（可选，每行一条）", true, 48);
            _products.ToolTip = "留空表示不限定商品。填写后，知识只适用于对应商品范围。";

            AddSectionHeading(panel, "适用范围校验与知识策略（默认继承上级策略）");
            _recordPolicy = new RecordPolicyEditor(panel, delegate
            {
                if (!_loadingEditor) { _editorDirty = true; UpdateEditorActionState(); }
            });

            AddSectionHeading(panel, "使用状态与风险");
            _enabled = new CheckBox { Content = "启用", Margin = new Thickness(0, 8, 0, 6), FontSize = 12 };
            _enabled.ToolTip = "控制这条知识是否参与接待检索；可临时停用，不必删除知识。";
            panel.Children.Add(_enabled);
            _status = FriendlyCombo(panel, "知识状态",
                new[] { "正常使用", "active" },
                new[] { "已停用", "disabled" });
            _status.ToolTip = "正常使用即启用并参与生产检索；已停用不参与检索。";
            _enabled.Checked += delegate
            {
                if (!_suppressSelectionChanged) SetComboRawValue(_status, "active");
            };
            _enabled.Unchecked += delegate
            {
                if (!_suppressSelectionChanged) SetComboRawValue(_status, "disabled");
            };
            _status.SelectionChanged += delegate
            {
                if (_suppressSelectionChanged) return;
                _enabled.IsChecked = string.Equals(GetComboRawValue(_status), "active", StringComparison.OrdinalIgnoreCase);
            };
            _risk = FriendlyCombo(panel, "风险等级",
                new[] { "普通风险", "normal" }, new[] { "高风险", "high" });
            _risk.ToolTip = "高风险知识不会本地直答；涉及付款、退款、账号和凭据时应谨慎标记。";

            var advanced = new Expander
            {
                Header = "AI 高级信息（一般不需要修改）",
                IsExpanded = false,
                Margin = new Thickness(0, 10, 0, 10),
                Foreground = new SolidColorBrush(Color.FromRgb(76, 91, 111))
            };
            var advancedPanel = new StackPanel
            {
                Margin = new Thickness(8, 8, 8, 4)
            };
            advancedPanel.Children.Add(new TextBlock
            {
                Text = "这些字段用于知识引擎识别业务对象和匹配问题。普通知识维护通常不需要调整。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(125, 136, 151)),
                Margin = new Thickness(0, 0, 0, 6)
            });
            _intent = Field(advancedPanel, "识别意图（Intent）", false, 30);
            _subject = Field(advancedPanel, "业务对象（Subject）", false, 30);
            _predicate = Field(advancedPanel, "询问属性（Predicate）", false, 30);
            _entities = Field(advancedPanel, "业务实体（每行一项）", true, 54);
            _confidence = Field(advancedPanel, "AI 可信度（0 到 1）", false, 30);
            _authority = Field(advancedPanel, "知识权威度（0 到 1）", false, 30);
            advanced.Content = advancedPanel;
            panel.Children.Add(advanced);

            var sourceExpander = new Expander
            {
                Header = "来源与使用情况（高级）",
                IsExpanded = false,
                Margin = new Thickness(0, 10, 0, 8),
                Foreground = new SolidColorBrush(Color.FromRgb(76, 91, 111))
            };
            var sourcePanel = new StackPanel { Margin = new Thickness(8, 8, 8, 4) };
            _sourceInfo = new TextBlock
            {
                Text = "来源：选中知识后显示",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(106, 119, 137)),
                Margin = new Thickness(0, 2, 0, 6)
            };
            sourcePanel.Children.Add(_sourceInfo);
            _evidenceInfo = new TextBlock
            {
                Text = "证据关联：选中知识后显示",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(106, 119, 137)),
                Margin = new Thickness(0, 0, 0, 6)
            };
            sourcePanel.Children.Add(_evidenceInfo);
            var sourceActions = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            _copySourceButton = Btn("复制来源编号", 104);
            _copySourceButton.IsEnabled = false;
            _copySourceButton.Click += delegate { CopySourceId(); };
            _sourceUsageButton = Btn("按答案查找已发送回复", 154);
            _sourceUsageButton.IsEnabled = false;
            _sourceUsageButton.Click += delegate { OpenSourceUsage(); };
            sourceActions.Children.Add(_copySourceButton);
            sourceActions.Children.Add(_sourceUsageButton);
            sourcePanel.Children.Add(sourceActions);
            _usageSummary = new TextBlock
            {
                Text = "使用情况：选中知识后显示",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(106, 119, 137)),
                Margin = new Thickness(0, 0, 0, 8)
            };
            sourcePanel.Children.Add(_usageSummary);
            sourceExpander.Content = sourcePanel;
            panel.Children.Add(sourceExpander);

            Grid.SetRow(scroll, 1);
            root.Children.Add(scroll);

            var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            _editorCancelButton = Btn("放弃修改", 88);
            System.Windows.Automation.AutomationProperties.SetAutomationId(_editorCancelButton, "KnowledgeV2.Editor.Cancel");
            _editorCancelButton.IsEnabled = false;
            _editorCancelButton.Click += delegate { CancelCurrentEdit(); };
            DockPanel.SetDock(_editorCancelButton, Dock.Right);
            footer.Children.Add(_editorCancelButton);
            _editorSaveButton = Btn("保存修改", 104);
            System.Windows.Automation.AutomationProperties.SetAutomationId(_editorSaveButton, "KnowledgeV2.Editor.Save");
            _editorSaveButton.IsEnabled = false;
            _editorSaveButton.Click += delegate { SaveCurrent(); };
            DockPanel.SetDock(_editorSaveButton, Dock.Right);
            footer.Children.Add(_editorSaveButton);
            var note = new TextBlock
            {
                Text = "修改会保留版本记录，并进行并发版本校验。",
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(132, 143, 158)),
                VerticalAlignment = VerticalAlignment.Center
            };
            footer.Children.Add(note);
            Grid.SetRow(footer, 2);
            root.Children.Add(footer);
            AttachEditorDirtyTracking();
            return root;
        }

        private static void AddSectionHeading(Panel panel, string text)
        {
            panel.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(54, 68, 88)),
                Margin = new Thickness(0, 12, 0, 5)
            });
        }

        private static ComboBox FriendlyCombo(Panel panel, string label, params string[][] options)
        {
            panel.Children.Add(new TextBlock
            {
                Text = label,
                Margin = new Thickness(0, 7, 0, 3),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(89, 102, 121))
            });
            var box = new ComboBox
            {
                Height = 32,
                IsEditable = false,
                Margin = new Thickness(0, 0, 0, 6),
                VerticalContentAlignment = VerticalAlignment.Center,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 12
            };
            foreach (var option in options ?? new string[0][])
            {
                if (option == null || option.Length < 2) continue;
                box.Items.Add(new ComboBoxItem { Content = option[0], Tag = option[1] });
            }
            panel.Children.Add(box);
            return box;
        }

        private static void SetComboRawValue(ComboBox combo, string rawValue)
        {
            if (combo == null) return;
            var raw = (rawValue ?? string.Empty).Trim();
            var item = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(x =>
                string.Equals(Convert.ToString(x.Tag), raw, StringComparison.OrdinalIgnoreCase));
            if (item == null && raw.Length > 0)
            {
                item = new ComboBoxItem { Content = raw, Tag = raw };
                combo.Items.Add(item);
            }
            combo.SelectedItem = item;
        }

        private static string GetComboRawValue(ComboBox combo)
        {
            if (combo == null) return string.Empty;
            var item = combo.SelectedItem as ComboBoxItem;
            return item == null ? (combo.Text ?? string.Empty).Trim() : Convert.ToString(item.Tag);
        }

        private static string FriendlySourceLabel(string sourceType)
        {
            var value = (sourceType ?? string.Empty).Trim();
            if (value.Length == 0) return "来源未记录";
            var lower = value.ToLowerInvariant();
            if (value.IndexOf("人工", StringComparison.OrdinalIgnoreCase) >= 0 || lower.Contains("manual"))
                return "人工维护";
            if (value.IndexOf("学习", StringComparison.OrdinalIgnoreCase) >= 0 || lower.Contains("learn") || lower.Contains("candidate"))
                return "AI 学习";
            if (value.IndexOf("导入", StringComparison.OrdinalIgnoreCase) >= 0 || lower.Contains("import"))
                return "资料导入";
            if (lower.Contains("bot") || lower.Contains("reply"))
                return "Bot 回复纠错";
            return value;
        }

        private static TextBox Field(Panel panel, string label, bool multiline, double height)
        {
            panel.Children.Add(new TextBlock
            {
                Text = label,
                Margin = new Thickness(0, 7, 0, 3),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(89, 102, 121))
            });
            var box = new TextBox
            {
                Height = height,
                AcceptsReturn = multiline,
                TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
                VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center
            };
            KnowledgeV2ControlStyle.ApplyTextBox(box);
            panel.Children.Add(box);
            return box;
        }

        private static ComboBox Combo(Panel panel, string label, IEnumerable<string> values)
        {
            panel.Children.Add(new TextBlock
            {
                Text = label,
                Margin = new Thickness(0, 7, 0, 3),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(89, 102, 121))
            });
            var box = new ComboBox
            {
                Height = 32,
                IsEditable = true,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 12
            };
            foreach (var value in values) box.Items.Add(value);
            panel.Children.Add(box);
            return box;
        }

        private void SearchRecords()
        {
            if (_search == null) return;
            _globalSearch = (_search.Text ?? string.Empty).Trim();
            if (!string.Equals(_search.Text, _globalSearch, StringComparison.Ordinal))
                _search.Text = _globalSearch;
            ApplyFilter();
        }

        private void ApplyFilter()
        {
            if (_view == null || _grid == null) return;
            var query = (_globalSearch ?? string.Empty).Trim();
            var statusFilter = GetComboRawValue(_statusFilter);
            var typeFilter = GetComboRawValue(_typeFilter);
            var filtered = (_all ?? new List<KnowledgeV2Record>())
                .Where(x => x != null && !string.Equals(x.Status, "deleted", StringComparison.OrdinalIgnoreCase))
                .Where(MatchesMode)
                .Where(x => MatchesStatusFilter(x, statusFilter))
                .Where(x => MatchesTypeFilter(x, typeFilter))
                .Where(x => MatchesQuery(x, query))
                .OrderByDescending(x => x.UpdatedAt)
                .ThenBy(x => x.Title)
                .ToList();
            var selectedId = _selected == null ? string.Empty : _selected.Id;
            _suppressSelectionChanged = true;
            KnowledgeV2Record visibleSelection = null;
            try
            {
                _view.Clear();
                foreach (var item in filtered) _view.Add(item);
                visibleSelection = _view.FirstOrDefault(x =>
                    !string.IsNullOrWhiteSpace(selectedId)
                    && string.Equals(x.Id, selectedId, StringComparison.Ordinal));
                _grid.SelectedItem = visibleSelection;
            }
            finally { _suppressSelectionChanged = false; }
            if (!string.IsNullOrWhiteSpace(_pendingRecordId) && _recordsLoaded)
            {
                var targetId = _pendingRecordId;
                _pendingRecordId = string.Empty;
                var exact = _view.FirstOrDefault(x =>
                    string.Equals(x.Id, targetId, StringComparison.Ordinal));
                if (exact != null)
                {
                    _grid.SelectedItem = exact;
                    _grid.ScrollIntoView(exact);
                    _selected = exact;
                    _selectedFingerprint = KnowledgeEngineV2Repository.EditorRecordFingerprint(exact);
                    if (_count != null) _count.Text = "已定位到对应知识；当前显示 " + _view.Count + " 条";
                    return;
                }
                if (_count != null)
                    _count.Text = "没有找到这条文本知识（可能已删除或尚未同步）；不会自动选择相似条目。";
                return;
            }
            var visibleCount = (_all ?? new List<KnowledgeV2Record>())
                .Count(x => x != null && !string.Equals(x.Status, "deleted", StringComparison.OrdinalIgnoreCase));
            if (_count != null)
                _count.Text = !string.IsNullOrWhiteSpace(selectedId) && visibleSelection == null
                    ? "共 " + visibleCount + " 条知识，当前显示 " + _view.Count
                        + " 条；当前编辑记录被筛选隐藏，编辑内容仍保留。"
                    : "共 " + visibleCount + " 条知识，当前显示 " + _view.Count + " 条";
        }

        private static bool MatchesStatusFilter(KnowledgeV2Record item, string filter)
        {
            if (item == null || string.IsNullOrWhiteSpace(filter) || filter == "all") return true;
            var status = (item.Status ?? string.Empty).Trim();
            if (filter == "disabled")
                return !item.Enabled || string.Equals(status, "disabled", StringComparison.OrdinalIgnoreCase);
            if (filter == "active")
                return item.Enabled
                    && !string.Equals(status, "candidate", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(status, "disabled", StringComparison.OrdinalIgnoreCase);
            return true;
        }

        private static bool MatchesTypeFilter(KnowledgeV2Record item, string filter)
        {
            if (item == null || string.IsNullOrWhiteSpace(filter) || filter == "all") return true;
            var type = string.Equals(item.Type, "learning_candidate", StringComparison.OrdinalIgnoreCase)
                ? "business_fact" : item.Type;
            if (filter == "product_scope")
                return string.Equals(type, "product_knowledge", StringComparison.OrdinalIgnoreCase)
                    || (item.ProductIds != null && item.ProductIds.Count > 0);
            if (filter == "process_scope")
                return string.Equals(type, "procedure", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(type, "order_rule", StringComparison.OrdinalIgnoreCase);
            return string.Equals(type, filter, StringComparison.OrdinalIgnoreCase);
        }

        public void ApplyCategoryShortcut(string filter)
        {
            if (_typeFilter == null) return;
            var target = _typeFilter.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(x => string.Equals(Convert.ToString(x.Tag), filter ?? "all", StringComparison.Ordinal));
            if (target != null) _typeFilter.SelectedItem = target;
        }

        internal KnowledgeV2RecordsPageMode GetCreationMode()
        {
            if (_mode != KnowledgeV2RecordsPageMode.All) return _mode;
            var filter = GetComboRawValue(_typeFilter);
            if (filter == "product_scope") return KnowledgeV2RecordsPageMode.Product;
            if (filter == "process_scope") return KnowledgeV2RecordsPageMode.Process;
            return KnowledgeV2RecordsPageMode.All;
        }

        private bool MatchesMode(KnowledgeV2Record item)
        {
            if (item == null) return false;
            switch (_mode)
            {
                case KnowledgeV2RecordsPageMode.Product:
                    return item.Type == "product_knowledge" || (item.ProductIds != null && item.ProductIds.Count > 0);
                case KnowledgeV2RecordsPageMode.Process:
                    return item.Type == "procedure" || item.Type == "order_rule";
                default:
                    return true;
            }
        }

        private static bool MatchesQuery(KnowledgeV2Record item, string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return true;
            var haystack = string.Join(" ", new[]
            {
                item.Id, item.Title, item.Type, item.Intent, item.Subject, item.Predicate,
                item.Answer, item.ShortAnswer, item.SourceType, item.SourceId, item.Status, item.RiskLevel,
                string.Join(" ", item.Entities ?? new List<string>()),
                string.Join(" ", item.Aliases ?? new List<string>()),
                string.Join(" ", item.ProductIds ?? new List<string>()),
                string.Join(" ", item.Conditions ?? new List<string>()),
                string.Join(" ", item.Exclusions ?? new List<string>()),
                string.Join(" ", item.RequiredContext ?? new List<string>()),
                string.Join(" ", item.EvidenceImageKnowledgeIds ?? new List<string>()),
                string.Join(" ", item.EvidenceImageMessageRefs ?? new List<string>()),
                string.Join(" ", item.EvidenceOrderRefs ?? new List<string>())
            });
            var compactHaystack = KnowledgeEngineV2Semantics.Compact(haystack);
            foreach (var term in query.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (haystack.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0) continue;
                var compactTerm = KnowledgeEngineV2Semantics.Compact(term);
                if (compactTerm.Length == 0
                    || compactHaystack.IndexOf(compactTerm, StringComparison.OrdinalIgnoreCase) < 0) return false;
            }
            return true;
        }

        private void NewRecord()
        {
            if (!ConfirmDiscardEditorChanges("新增知识")) return;
            DiscardEditorChanges();
            _selected = new KnowledgeV2Record
            {
                Id = Guid.NewGuid().ToString("N"),
                Type = _mode == KnowledgeV2RecordsPageMode.Process ? "procedure" : "business_fact",
                Intent = "general",
                Predicate = "general",
                RiskLevel = "normal",
                Confidence = 0.80,
                Authority = 0.90,
                Enabled = true,
                Status = "active",
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now,
                LastVerifiedAt = DateTime.Now
            };
            ShowEditorWindow(_selected, "新增知识");
        }

        private void RollbackLastBotCorrection()
        {
            if (_selected == null || string.IsNullOrWhiteSpace(_selected.Id))
            {
                _count.Text = "请先选择需要回滚的文本知识。";
                return;
            }
            var id = _selected.Id;
            var answer = MessageBox.Show(Window.GetWindow(this),
                "确认回滚该知识最近一次来自Bot右键“修改”的人工纠错？"
                + "\n如果该知识此后已被其他人更新，系统将拒绝覆盖。",
                "回滚Bot人工纠错", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
            string reason = string.Empty;
            bool rolledBack;
            try { rolledBack = InShop(() => KnowledgeEngineV2Repository.TryRollbackLastBotCorrection(_seller, id, out reason)); }
            catch (Exception ex) { _count.Text = "回滚失败：" + ex.Message; return; }
            if (!rolledBack)
            {
                _count.Text = reason;
                return;
            }
            _pendingRecordId = id;
            RefreshView();
            _count.Text = reason;
        }

        private void LoadEditor(KnowledgeV2Record item)
        {
            if (_title == null)
            {
                _selected = item;
                _selectedFingerprint = item == null ? string.Empty
                    : (_all.Any(x => x != null && string.Equals(x.Id, item.Id, StringComparison.Ordinal))
                        ? KnowledgeEngineV2Repository.EditorRecordFingerprint(item) : string.Empty);
                _editorDirty = false;
                return;
            }
            _loadingEditor = true;
            try
            {
                if (item == null)
                {
                    _selected = null;
                    _selectedFingerprint = string.Empty;
                    _title.Text = string.Empty;
                    SetComboRawValue(_type, "business_fact");
                    _type.IsEnabled = true;
                    _type.ToolTip = "选择知识的业务用途；保存后直接按当前状态启用或停用。";
                    _intent.Text = string.Empty;
                    _subject.Text = string.Empty;
                    _predicate.Text = string.Empty;
                    _entities.Text = string.Empty;
                    _aliases.Text = string.Empty;
                    _answer.Text = string.Empty;
                    _shortAnswer.Text = string.Empty;
                    _conditions.Text = string.Empty;
                    _exclusions.Text = string.Empty;
                    _required.Text = string.Empty;
                    _products.Text = string.Empty;
                    _recordPolicy.Load(null);
                    SetComboRawValue(_risk, "normal");
                    _confidence.Text = "0.80";
                    _authority.Text = "0.90";
                    _enabled.IsChecked = false;
                    SetComboRawValue(_status, "active");
                    if (_sourceInfo != null) _sourceInfo.Text = "来源：尚未选择知识";
                    if (_evidenceInfo != null) _evidenceInfo.Text = "证据关联：尚未选择知识";
                    if (_usageSummary != null) _usageSummary.Text = "使用情况：尚未选择知识";
                    if (_copySourceButton != null) _copySourceButton.IsEnabled = false;
                    if (_sourceUsageButton != null) _sourceUsageButton.IsEnabled = false;
                    if (_editorHint != null)
                        _editorHint.Text = "未选择知识。请从左侧列表选择一条记录，或使用上方“新增知识”按钮。";
                    return;
                }

                // Capture the version being edited, not whichever version happens to
                // be present in a later refresh of the list.
                _selected = item;
                if (_editorHint != null) _editorHint.Text = "正在编辑：" + (item.Title ?? "未命名知识");
                _selectedFingerprint = _all.Any(x => x != null && string.Equals(x.Id, item.Id, StringComparison.Ordinal))
                    ? KnowledgeEngineV2Repository.EditorRecordFingerprint(item)
                    : string.Empty;
                _title.Text = item.Title ?? string.Empty;
                var legacyCandidate = string.Equals(item.Status, "candidate", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(item.Type, "learning_candidate", StringComparison.OrdinalIgnoreCase);
                SetComboRawValue(_type, legacyCandidate ? "business_fact" : item.Type);
                _type.IsEnabled = true;
                _type.ToolTip = "选择知识的业务用途；历史候选按停用知识处理，可直接改为正常使用。";
                _intent.Text = item.Intent ?? string.Empty;
                _subject.Text = item.Subject ?? string.Empty;
                _predicate.Text = item.Predicate ?? string.Empty;
                _entities.Text = Join(item.Entities);
                _aliases.Text = Join(item.Aliases);
                _answer.Text = item.Answer ?? string.Empty;
                _shortAnswer.Text = item.ShortAnswer ?? string.Empty;
                _conditions.Text = Join(item.Conditions);
                _exclusions.Text = Join(item.Exclusions);
                _required.Text = Join(item.RequiredContext);
                _products.Text = Join(item.ProductIds);
                _recordPolicy.Load(item.Policy);
                SetComboRawValue(_risk, string.IsNullOrWhiteSpace(item.RiskLevel) ? "normal" : item.RiskLevel);
                _confidence.Text = item.Confidence.ToString("0.00");
                _authority.Text = item.Authority.ToString("0.00");
                _enabled.IsChecked = item.Enabled;
                SetComboRawValue(_status, legacyCandidate ? "disabled"
                    : (string.IsNullOrWhiteSpace(item.Status) ? (item.Enabled ? "active" : "disabled") : item.Status));
                if (_sourceInfo != null)
                    _sourceInfo.Text = "来源：" + FriendlySourceLabel(item.SourceType)
                        + (string.IsNullOrWhiteSpace(item.SourceId) ? string.Empty : " · 来源编号 " + item.SourceId);
                if (_evidenceInfo != null)
                    _evidenceInfo.Text = "证据关联：图片知识 " + Count(item.EvidenceImageKnowledgeIds)
                        + " 条 · 图片消息 " + Count(item.EvidenceImageMessageRefs)
                        + " 条 · 订单引用 " + Count(item.EvidenceOrderRefs) + " 条";
                if (_copySourceButton != null)
                    _copySourceButton.IsEnabled = !string.IsNullOrWhiteSpace(item.SourceId);
                if (_sourceUsageButton != null)
                    _sourceUsageButton.IsEnabled = item.UseCount > 0 && _openReplySearch != null;
                if (_usageSummary != null)
                    _usageSummary.Text = "历史使用 " + item.UseCount + " 次 · 被采纳 " + item.AcceptedCount
                        + " 次 · 被纠正 " + item.CorrectionCount + " 次 · 被撤回 " + item.WithdrawCount + " 次";
            }
            finally
            {
                _loadingEditor = false;
                _editorDirty = false;
                UpdateEditorActionState();
            }
        }

        private void AttachEditorDirtyTracking()
        {
            var fields = new[]
            {
                _title, _intent, _subject, _predicate, _entities, _aliases,
                _answer, _shortAnswer, _conditions, _exclusions, _required,
                _products, _confidence, _authority
            };
            foreach (var field in fields)
                if (field != null) field.TextChanged += delegate
                {
                    if (!_loadingEditor) { _editorDirty = true; UpdateEditorActionState(); }
                };
            foreach (var combo in new[] { _type, _risk, _status })
                if (combo != null) combo.SelectionChanged += delegate
                {
                    if (!_loadingEditor) { _editorDirty = true; UpdateEditorActionState(); }
                };
            if (_enabled != null)
            {
                _enabled.Checked += delegate { if (!_loadingEditor) { _editorDirty = true; UpdateEditorActionState(); } };
                _enabled.Unchecked += delegate { if (!_loadingEditor) { _editorDirty = true; UpdateEditorActionState(); } };
            }
        }

        private void UpdateEditorActionState()
        {
            if (_editorSaveButton != null)
                _editorSaveButton.IsEnabled = _selected != null && _editorDirty && !_recordSaving;
            if (_editorCancelButton != null)
                _editorCancelButton.IsEnabled = _editorDirty && !_recordSaving;
        }

        private bool ConfirmDiscardEditorChanges(string action)
        {
            if (!_editorDirty) return true;
            return ShowDiscardConfirmation(
                "当前知识详情有未保存修改。继续" + action + "将放弃这些修改，是否继续？");
        }

        private bool ShowDiscardConfirmation(string message)
        {
            var dialog = new Window
            {
                Owner = _editorWindow ?? _owner,
                Title = "放弃修改",
                Width = 440,
                Height = 190,
                MinWidth = 400,
                MinHeight = 170,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(
                dialog, "KnowledgeV2.Editor.DiscardDialog");
            KnowledgeV2ControlStyle.ApplyWorkspaceWindow(dialog);

            var root = new DockPanel { Margin = new Thickness(18) };
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var keepEditing = Btn("继续编辑", 96);
            System.Windows.Automation.AutomationProperties.SetAutomationId(
                keepEditing, "KnowledgeV2.Editor.Discard.Cancel");
            keepEditing.IsCancel = true;
            keepEditing.Click += delegate { dialog.DialogResult = false; };
            var discard = Btn("放弃修改", 96);
            System.Windows.Automation.AutomationProperties.SetAutomationId(
                discard, "KnowledgeV2.Editor.Discard.Confirm");
            discard.Click += delegate { dialog.DialogResult = true; };
            actions.Children.Add(keepEditing);
            actions.Children.Add(discard);
            DockPanel.SetDock(actions, Dock.Bottom);
            root.Children.Add(actions);

            root.Children.Add(new TextBlock
            {
                Text = message ?? string.Empty,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 16)
            });
            dialog.Content = root;
            return dialog.ShowDialog() == true;
        }

        private void DiscardEditorChanges()
        {
            // The editor is created lazily when the user first opens a record.
            // NewRecord and navigation actions may call this before BuildEditor has
            // initialized any editor controls; in that state there is nothing to
            // discard and LoadEditor(null) would dereference uninitialized controls.
            if (_title == null)
            {
                _editorDirty = false;
                UpdateEditorActionState();
                return;
            }

            var selectedId = _selected == null ? string.Empty : (_selected.Id ?? string.Empty);
            var persisted = string.IsNullOrWhiteSpace(selectedId)
                ? null
                : (_all ?? new List<KnowledgeV2Record>()).FirstOrDefault(x =>
                    x != null
                    && !string.Equals(x.Status, "deleted", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.Id, selectedId, StringComparison.Ordinal));
            LoadEditor(persisted);
        }

        private void CancelCurrentEdit()
        {
            if (!_editorDirty) return;
            if (!ShowDiscardConfirmation("放弃当前知识详情的所有未保存修改？")) return;
            DiscardEditorChanges();
            if (_count != null) _count.Text = "已放弃未保存修改，恢复到当前已保存版本。";
            if (_editorWindow != null) _editorWindow.Close();
        }

        private static int Count(IEnumerable<string> values)
        {
            return values == null ? 0 : values.Count(x => !string.IsNullOrWhiteSpace(x));
        }

        private void CopySourceId()
        {
            if (_selected == null || string.IsNullOrWhiteSpace(_selected.SourceId)) return;
            try
            {
                Clipboard.SetText(_selected.SourceId);
                if (_count != null) _count.Text = "已复制来源编号。";
            }
            catch (Exception ex)
            {
                if (_count != null) _count.Text = "复制来源编号失败：" + ex.Message;
            }
        }

        private void OpenSourceUsage()
        {
            if (_selected == null || _openReplySearch == null || _selected.UseCount <= 0) return;
            _openReplySearch(_selected.Answer ?? string.Empty);
        }

        private void SaveCurrent()
        {
            if (string.IsNullOrWhiteSpace(_seller) || _recordSaving) return;
            if (_selected == null)
            {
                _count.Text = "请先选择一条知识，或使用上方“新增知识”按钮。";
                return;
            }
            if (_grid.SelectedItems.Count > 1) { _count.Text = "编辑时请只选择一条知识。"; return; }
            var selected = _selected;
            // Do not mutate the grid's selected object before validation or a successful commit.
            var expectedFingerprint = selected == null ? string.Empty : _selectedFingerprint;
            var record = selected == null
                ? new KnowledgeV2Record { Id = Guid.NewGuid().ToString("N"), CreatedAt = DateTime.Now }
                : JsonConvert.DeserializeObject<KnowledgeV2Record>(JsonConvert.SerializeObject(selected));
            record.Title = _title.Text.Trim();
            record.Type = GetComboRawValue(_type);
            record.Intent = _intent.Text.Trim();
            record.Subject = _subject.Text.Trim();
            record.Predicate = _predicate.Text.Trim();
            record.Entities = Split(_entities.Text);
            record.Aliases = Split(_aliases.Text);
            record.Answer = _answer.Text.Trim();
            record.ShortAnswer = _shortAnswer.Text.Trim();
            record.Conditions = Split(_conditions.Text);
            record.Exclusions = Split(_exclusions.Text);
            record.RequiredContext = Split(_required.Text);
            record.ProductIds = Split(_products.Text);
            // The initial short dialog checks risk before handoff, but the full
            // editor lets an operator revise both question and answer. Re-check
            // the final persisted text here so editing cannot bypass the gate.
            if (_requireDirectAnswerScopeCompletion
                && (KnowledgeEngineV2Semantics.IsHighRisk(record.Title)
                    || KnowledgeEngineV2Semantics.IsHighRisk(record.Answer)))
            {
                MessageBox.Show(_owner,
                    "问题或答案涉及高风险业务，不能保存为自动直答知识。请转人工安全流程处理。",
                    "禁止设置自动直答", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_requireDirectAnswerScopeCompletion
                && string.IsNullOrWhiteSpace(record.Subject)
                && record.Conditions.Count == 0
                && record.RequiredContext.Count == 0
                && record.ProductIds.Count == 0)
            {
                MessageBox.Show(_owner,
                    "该问题依赖上下文或缺少明确业务主体。请至少补充“业务主体”，或填写“适用条件 / 必需上下文 / 绑定商品ID”之一，再保存。",
                    "直答适用范围未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            string policyError;
            if (!_recordPolicy.ValidateInputs(false, out policyError))
            {
                MessageBox.Show(_owner, policyError, "知识策略", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            record.Policy = _recordPolicy.Read(false);
            var configurationWarnings = KnowledgeV2RecordPolicy.GetConfigurationWarnings(record, record.Policy);
            if (configurationWarnings.Count > 0 && MessageBox.Show(_owner,
                "以下策略缺少必要配置，保存后本知识不能通过对应的自动适用范围校验：\n" + string.Join("\n", configurationWarnings)
                + "\n仍要保存吗？", "知识策略配置提醒", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            record.RiskLevel = GetComboRawValue(_risk);
            double confidence;
            double authority;
            record.Confidence = double.TryParse(_confidence.Text, out confidence) ? confidence : 0.80;
            record.Authority = double.TryParse(_authority.Text, out authority) ? authority : 0.90;
            record.Enabled = _enabled.IsChecked == true;
            record.Status = GetComboRawValue(_status);
            if (string.IsNullOrWhiteSpace(record.Title) || string.IsNullOrWhiteSpace(record.Answer))
            {
                MessageBox.Show(_owner, "标题和标准答案不能为空。", "知识中心 V2", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _recordSaving = true;
            UpdateEditorActionState();
            _count.Text = "正在保存修改...";
            Task.Run(() =>
            {
                return InShop(() => KnowledgeEngineV2Repository.TrySaveEditorRecord(_seller, record, expectedFingerprint, _editorRevisionSource));
            }).ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
            {
                _recordSaving = false;
                UpdateEditorActionState();
                if (t.IsFaulted) MessageBox.Show(_owner, "保存失败：" + t.Exception.GetBaseException().Message);
                else if (!t.Result)
                {
                    _count.Text = "知识已被其他设备或自动学习更新，请刷新后重新编辑。未覆盖新版本。";
                    MessageBox.Show(_owner, _count.Text, "知识冲突", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else
                {
                    _selected = record;
                    _selectedFingerprint = KnowledgeEngineV2Repository.EditorRecordFingerprint(record);
                    _editorDirty = false;
                    if (_editorWindow != null) _editorWindow.Close();
                    _count.Text = "知识已保存。";
                    RefreshView();
                }
            })));
        }

        private void BulkEditCurrentResults()
        {
            BulkEditCurrentResults(false);
        }

        private void BulkEditCurrentResults(bool selectedOnly)
        {
            if (_recordSaving || _recordsRefreshFailed || _grid == null) return;
            var enteredQuery = (_search == null ? string.Empty : _search.Text ?? string.Empty).Trim();
            if (!string.Equals(enteredQuery, _globalSearch, StringComparison.Ordinal))
            {
                MessageBox.Show(_owner, "搜索内容已修改但尚未执行搜索，请先点击“搜索”后再批量修改。", "批量修改", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // _view is the exact visible result set after keyword, status and
            // category filters. Never widen a condition-only search to all _all rows.
            IEnumerable<KnowledgeV2Record> scope = _view.AsEnumerable();
            // Explicit selected-row mode never silently falls back to the full filter.
            if (selectedOnly)
                scope = _grid.SelectedItems.OfType<KnowledgeV2Record>().Where(x => _view.Contains(x));
            var targetRecords = scope
                .Where(x => x != null && !string.IsNullOrWhiteSpace(x.Id)
                    && !string.Equals(x.Status, "deleted", StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x.Id, StringComparer.Ordinal)
                .Select(g => g.First()).ToList();
            if (targetRecords.Count == 0)
            {
                MessageBox.Show(_owner, "当前操作范围没有可修改的文本知识。请先搜索或检查当前页面。", "批量修改", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!ConfirmDiscardEditorChanges("批量修改知识")) return;

            var scopeLabel = selectedOnly ? "当前筛选列表中明确选中的行"
                : string.IsNullOrWhiteSpace(_globalSearch)
                    ? "当前状态与分类筛选结果（关键词为空）"
                    : "当前关键词、状态与分类组合筛选结果";
            var expected = targetRecords.ToDictionary(x => x.Id,
                KnowledgeEngineV2Repository.EditorRecordFingerprint, StringComparer.Ordinal);
            var dialog = new Window
            {
                Owner = _owner,
                Title = "批量修改知识",
                Width = 500,
                Height = Math.Min(720, SystemParameters.WorkArea.Height - 40),
                MinWidth = 460,
                MinHeight = 420,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            KnowledgeV2ControlStyle.ApplyWorkspaceWindow(dialog);
            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(new TextBlock
            {
                Text = "操作范围：" + scopeLabel + "；共 " + targetRecords.Count
                    + " 条记录。所有操作均先校验记录版本；任意一条发生并发变化时整批拒绝，不会部分写入。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 14)
            });

            panel.Children.Add(new TextBlock { Text = "批量操作", FontWeight = FontWeights.SemiBold });
            var operation = new ComboBox { Height = 32, Margin = new Thickness(0, 4, 0, 12) };
            AddBulkOption(operation, "修改分类、风险和状态", "edit");
            AddBulkOption(operation, "替换适用范围与知识策略", "policy");
            AddBulkOption(operation, "启用所选知识", "enable");
            AddBulkOption(operation, "停用所选知识", "disable");
            AddBulkOption(operation, "删除所选知识", "delete");
            operation.SelectedIndex = 0;
            panel.Children.Add(operation);

            panel.Children.Add(new TextBlock { Text = "知识分类（仅修改分类时生效）", FontWeight = FontWeights.SemiBold });
            var type = new ComboBox { Height = 32, Margin = new Thickness(0, 4, 0, 12) };
            AddBulkOption(type, "保持不变", "");
            AddBulkOption(type, "普通业务知识", "business_fact");
            AddBulkOption(type, "商品知识", "product_knowledge");
            AddBulkOption(type, "操作流程", "procedure");
            AddBulkOption(type, "订单规则", "order_rule");
            AddBulkOption(type, "售前说明", "presale");
            AddBulkOption(type, "售后政策", "after_sale");
            AddBulkOption(type, "安全规则", "safety_rule");
            AddBulkOption(type, "固定回复", "fixed_reply");
            AddBulkOption(type, "临时知识", "temporary");
            type.SelectedIndex = 0;
            panel.Children.Add(type);

            panel.Children.Add(new TextBlock { Text = "风险等级（仅修改风险等级时生效）", FontWeight = FontWeights.SemiBold });
            var risk = new ComboBox { Height = 32, Margin = new Thickness(0, 4, 0, 14) };
            AddBulkOption(risk, "保持不变", "");
            AddBulkOption(risk, "普通", "normal");
            AddBulkOption(risk, "低", "low");
            AddBulkOption(risk, "中", "medium");
            AddBulkOption(risk, "高", "high");
            AddBulkOption(risk, "严重", "critical");
            risk.SelectedIndex = 0;
            panel.Children.Add(risk);

            panel.Children.Add(new TextBlock { Text = "状态（仅修改状态时生效）", FontWeight = FontWeights.SemiBold });
            var recordStatus = new ComboBox { Height = 32, Margin = new Thickness(0, 4, 0, 8) };
            AddBulkOption(recordStatus, "保持不变", "");
            AddBulkOption(recordStatus, "正常使用", "active");
            AddBulkOption(recordStatus, "已停用", "disabled");
            recordStatus.SelectedIndex = 0;
            panel.Children.Add(recordStatus);
            panel.Children.Add(new TextBlock
            {
                Text = "将状态改为“正常使用”即直接启用并参与检索；系统仍会校验记录版本和图片证据。已删除知识不能恢复。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(111, 123, 140)),
                FontSize = 11,
                Margin = new Thickness(0, 0, 0, 12)
            });

            var policyPanel = new StackPanel { Visibility = Visibility.Collapsed };
            policyPanel.Children.Add(new TextBlock
            {
                Text = "以下设置将完整替换本批知识的单条覆盖策略；横线表示继承上级策略，勾选表示启用限制，未勾选表示明确关闭限制。已有商品ID、条件、风险和证据关联不变。",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8)
            });
            var bulkPolicy = new RecordPolicyEditor(policyPanel, delegate { });
            bulkPolicy.Load(null);
            panel.Children.Add(policyPanel);

            operation.SelectionChanged += delegate
            {
                policyPanel.Visibility = GetBulkOptionValue(operation) == "policy" ? Visibility.Visible : Visibility.Collapsed;
                var editing = string.Equals(GetBulkOptionValue(operation), "edit", StringComparison.Ordinal);
                type.IsEnabled = editing;
                risk.IsEnabled = editing;
                recordStatus.IsEnabled = editing;
            };

            var previewBulkPolicy = Btn("预览批量影响", 112);
            previewBulkPolicy.Visibility = Visibility.Collapsed;
            previewBulkPolicy.Click += delegate
            {
                string previewError;
                if (!bulkPolicy.ValidateInputs(true, out previewError))
                {
                    MessageBox.Show(dialog, previewError, "批量策略预览", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                KnowledgeV2RecordPolicy previewPolicy;
                try { previewPolicy = bulkPolicy.Read(true); }
                catch (Exception ex)
                {
                    MessageBox.Show(dialog, "无法生成预览：" + ex.Message, "批量策略预览", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                var previewWarnings = targetRecords.Select(record => new
                {
                    Record = record,
                    Warnings = KnowledgeV2RecordPolicy.GetConfigurationWarnings(record, previewPolicy)
                }).ToList();
                var affected = previewWarnings.Count(x => x.Warnings.Count > 0);
                var warningSummary = previewWarnings.SelectMany(x => x.Warnings)
                    .GroupBy(x => x, StringComparer.Ordinal)
                    .OrderByDescending(x => x.Count())
                    .Select(x => x.Key + "：" + x.Count() + " 条");
                var examples = previewWarnings.Where(x => x.Warnings.Count > 0).Take(12)
                    .Select(x => "• " + (string.IsNullOrWhiteSpace(x.Record.Title) ? x.Record.Id : x.Record.Title)
                        + "：" + string.Join("；", x.Warnings));
                var report = "只读预览（未保存、未修改任何知识）\n"
                    + "操作范围：" + scopeLabel + "\n"
                    + "本批知识：" + targetRecords.Count + " 条\n"
                    + "配置后可能无法通过相应自动适用范围校验：" + affected + " 条\n"
                    + "预计无上述配置缺口：" + (targetRecords.Count - affected) + " 条\n\n"
                    + (warningSummary.Any() ? "配置缺口统计：\n" + string.Join("\n", warningSummary)
                        : "配置检查：未发现适用范围配置缺口")
                    + (examples.Any() ? "\n\n需要重点检查的知识（最多显示 12 条）：\n" + string.Join("\n", examples) : string.Empty);
                MessageBox.Show(dialog, report, "批量策略影响预览", MessageBoxButton.OK, MessageBoxImage.Information);
            };

            operation.SelectionChanged += delegate
            {
                previewBulkPolicy.Visibility = GetBulkOptionValue(operation) == "policy" ? Visibility.Visible : Visibility.Collapsed;
            };

            var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            var cancel = Btn("取消", 76);
            cancel.Click += delegate { dialog.DialogResult = false; };
            var apply = Btn("确认执行", 96);
            apply.Click += async delegate
            {
                var action = GetBulkOptionValue(operation);
                var nextType = GetBulkOptionValue(type);
                var nextRisk = GetBulkOptionValue(risk);
                var nextStatus = GetBulkOptionValue(recordStatus);
                if (action == "edit" && string.IsNullOrWhiteSpace(nextType)
                    && string.IsNullOrWhiteSpace(nextRisk) && string.IsNullOrWhiteSpace(nextStatus))
                {
                    MessageBox.Show(dialog, "至少选择一个需要修改的字段。", "批量修改", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                string policyError;
                if (action == "policy" && !bulkPolicy.ValidateInputs(true, out policyError))
                {
                    MessageBox.Show(dialog, policyError, "批量知识策略", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                var nextPolicy = action == "policy" ? bulkPolicy.Read(true) : null;
                var confirmation = string.Empty;
                if (action == "policy")
                {
                    var warningsByRecord = targetRecords.Select(x => KnowledgeV2RecordPolicy.GetConfigurationWarnings(x, nextPolicy))
                        .Where(x => x.Count > 0).ToList();
                    if (warningsByRecord.Count > 0)
                        confirmation = "\n\n注意：" + warningsByRecord.Count + " 条知识缺少所选策略的必要配置，将不能通过相应的自动适用范围校验。\n"
                            + string.Join("\n", warningsByRecord.SelectMany(x => x).GroupBy(x => x, StringComparer.Ordinal)
                                .OrderByDescending(x => x.Count()).Select(x => x.Key + "：" + x.Count() + " 条"));
                }
                var actionLabel = action == "enable" ? "启用" : action == "disable" ? "停用"
                    : action == "delete" ? "删除" : action == "policy" ? "替换策略" : "修改";
                if (MessageBox.Show(dialog, "确认对" + scopeLabel + "中的 " + expected.Count + " 条知识执行“" + actionLabel + "”？" + confirmation,
                    "批量操作确认", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

                // Do not discard the editor until the final batch confirmation.
                DiscardEditorChanges();
                apply.IsEnabled = false;
                dialog.IsEnabled = false;
                _recordSaving = true;
                try
                {
                    var changed = await Task.Run(() => InShop(() =>
                    {
                        if (action == "enable")
                            return KnowledgeEngineV2Repository.TrySetEditorRecordsEnabled(_seller, expected, true);
                        if (action == "disable")
                            return KnowledgeEngineV2Repository.TrySetEditorRecordsEnabled(_seller, expected, false);
                        if (action == "delete")
                            return KnowledgeEngineV2Repository.TryDeleteEditorRecords(_seller, expected);
                        if (action == "policy")
                            return KnowledgeEngineV2Repository.TryUpdateEditorRecordPolicies(_seller, expected, nextPolicy);
                        return KnowledgeEngineV2Repository.TryUpdateEditorRecords(_seller, expected, nextType, nextRisk, nextStatus);
                    }));
                    _recordSaving = false;
                    if (!changed)
                    {
                        dialog.IsEnabled = true;
                        apply.IsEnabled = true;
                        MessageBox.Show(dialog,
                            "整批未修改。请刷新后重试；如果仍失败，通常是记录版本发生并发变化、知识已删除，或启用记录的图片证据已失效。"
                            + "\n历史候选现在可直接通过“状态 → 正常使用”启用，不再需要单独确认入库。",
                            "批量操作未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    if (action == "delete") LoadEditor(null);
                    dialog.DialogResult = true;
                    RefreshView();
                }
                catch (Exception ex)
                {
                    _recordSaving = false;
                    dialog.IsEnabled = true;
                    apply.IsEnabled = true;
                    MessageBox.Show(dialog, "批量操作失败：" + ex.Message, "批量修改", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            };
            buttons.Children.Add(previewBulkPolicy);
            buttons.Children.Add(cancel);
            buttons.Children.Add(apply);
            panel.Children.Add(buttons);
            dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            dialog.ShowDialog();
        }

        private static string FlagText(bool? value)
        {
            return !value.HasValue ? "继承/未设置" : value.Value ? "允许/是" : "禁止/否";
        }

        private void OpenShopStrategyEditor()
        {
            if (!ConfirmDiscardBeforeAction("编辑店铺策略")) return;
            List<KnowledgeV2StrategyRule> rules;
            try { rules = InShop(() => KnowledgeEngineV2Repository.LoadStrategyRulesForManagement(_seller)); }
            catch (Exception ex)
            {
                MessageBox.Show(_owner, "读取店铺策略失败，未修改任何配置：" + ex.Message,
                    "店铺策略", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            var dialog = new Window
            {
                Owner = _owner, Title = "店铺策略管理", Width = 540, Height = 680,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.CanResize
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(dialog, "KnowledgeV2.Strategy.Window");
            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(new TextBlock
            {
                Text = "策略按 店铺默认 → 分类 → 商品 继承。单项选择“继承”时沿用上一级；保存时使用版本号防止覆盖他人更新。",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
            });
            var syncStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 3) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(syncStatus, "KnowledgeV2.Strategy.SyncStatus");
            Action refreshSyncStatus = () =>
            {
                try
                {
                    var status = KnowledgeV2CloudSyncService.GetStrategySyncStatus(RequireShop());
                    switch (status)
                    {
                        case "disabled": syncStatus.Text = "策略云同步：未启用"; break;
                        case "syncing": syncStatus.Text = "策略云同步：正在同步"; break;
                        case "pending": syncStatus.Text = "策略云同步：尚有待同步版本，将继续处理"; break;
                        case "synced": syncStatus.Text = "策略云同步：最近一次已完成"; break;
                        case "conflict": syncStatus.Text = "策略云同步：同版本冲突，已保留本地版本；请勿继续覆盖修改，等待冲突处理"; break;
                        case "credentials_missing": syncStatus.Text = "策略云同步：店铺连接配置缺失"; break;
                        case "failed": syncStatus.Text = "策略云同步：最近一次失败"; break;
                        default: syncStatus.Text = "策略云同步：本进程暂无同步结果"; break;
                    }
                }
                catch { syncStatus.Text = "策略云同步：状态暂不可用"; }
                System.Windows.Automation.AutomationProperties.SetName(syncStatus, syncStatus.Text);
            };
            var refreshStatus = new Button { Content = "刷新同步状态", VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 0, 0, 0) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(refreshStatus, "KnowledgeV2.Strategy.RefreshSyncStatus");
            refreshStatus.Click += delegate { refreshSyncStatus(); };
            var syncRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            DockPanel.SetDock(refreshStatus, Dock.Right);
            syncRow.Children.Add(refreshStatus);
            syncRow.Children.Add(syncStatus);
            panel.Children.Add(syncRow);
            refreshSyncStatus();

            panel.Children.Add(new TextBlock { Text = "已有策略（包含已停用规则）" });
            var existing = new ComboBox { MinHeight = 30, Margin = new Thickness(0, 3, 0, 8) };
            existing.Items.Add(new ComboBoxItem { Content = "新建策略", Tag = null });
            foreach (var rule in rules.OrderBy(x => x.Scope, StringComparer.Ordinal).ThenBy(x => x.TargetId, StringComparer.Ordinal))
                existing.Items.Add(new ComboBoxItem
                {
                    Content = (rule.Scope == "shop_default" ? "店铺默认" : rule.Scope == "category" ? "分类" : "商品")
                        + " · " + (string.IsNullOrWhiteSpace(rule.TargetId) ? "全部" : rule.TargetId)
                        + " · revision " + rule.Revision + (rule.Enabled ? " · 已启用" : " · 已停用"),
                    Tag = rule
                });
            existing.SelectedIndex = 0;
            panel.Children.Add(existing);

            var bulkStrategyButton = Btn("批量启用/停用策略", 142);
            System.Windows.Automation.AutomationProperties.SetAutomationId(bulkStrategyButton, "KnowledgeV2.Strategy.BulkToggle");
            bulkStrategyButton.ToolTip = "跨店铺默认、商品和分类规则批量启用或停用；整批使用版本校验和单事务保存。";
            bulkStrategyButton.Click += delegate
            {
                var bulkDialog = new Window
                {
                    Owner = dialog, Title = "批量启用/停用策略", Width = 560, Height = 560,
                    MinWidth = 480, MinHeight = 420,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    ResizeMode = ResizeMode.CanResize
                };
                KnowledgeV2ControlStyle.ApplyWorkspaceWindow(bulkDialog);
                var bulkPanel = new StackPanel { Margin = new Thickness(16) };
                bulkPanel.Children.Add(new TextBlock
                {
                    Text = "按住 Ctrl/Shift 多选策略，可跨店铺默认、商品和分类范围。执行前会校验每条策略的 ShopId、当前 revision 和快照完整性；任意一条冲突都会整批拒绝。",
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
                });
                var bulkList = new ListBox { SelectionMode = SelectionMode.Extended, MinHeight = 240 };
                System.Windows.Automation.AutomationProperties.SetAutomationId(bulkList, "KnowledgeV2.Strategy.BulkList");
                foreach (var rule in rules.OrderBy(x => x.Scope, StringComparer.Ordinal).ThenBy(x => x.TargetId, StringComparer.Ordinal))
                {
                    var scopeLabel = rule.Scope == "shop_default" ? "店铺默认" : rule.Scope == "category" ? "分类" : "商品";
                    bulkList.Items.Add(new ListBoxItem
                    {
                        Tag = rule,
                        Content = scopeLabel + " · " + (string.IsNullOrWhiteSpace(rule.TargetId) ? "全部" : rule.TargetId)
                            + " · revision " + rule.Revision + (rule.Enabled ? " · 已启用" : " · 已停用")
                    });
                }
                bulkPanel.Children.Add(bulkList);
                bulkPanel.Children.Add(new TextBlock { Text = "操作审计标识（必填）", Margin = new Thickness(0, 10, 0, 3) });
                var bulkOperator = new TextBox { MinHeight = 30, MaxLength = 160 };
                bulkPanel.Children.Add(bulkOperator);
                var bulkButtons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
                Action<bool> applyBulkToggle = turnOn =>
                {
                    var selectedRules = bulkList.SelectedItems.Cast<ListBoxItem>()
                        .Select(x => x.Tag as KnowledgeV2StrategyRule).Where(x => x != null).ToList();
                    if (selectedRules.Count == 0)
                    {
                        MessageBox.Show(bulkDialog, "请至少选择一条策略。", "批量策略", MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(bulkOperator.Text))
                    {
                        MessageBox.Show(bulkDialog, "请填写操作审计标识。", "批量策略", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    var actionLabel = turnOn ? "启用" : "停用";
                    if (MessageBox.Show(bulkDialog,
                        "确认" + actionLabel + "选中的 " + selectedRules.Count + " 条策略？所有策略及历史快照将作为一个事务提交。",
                        "确认批量策略操作", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                    int updatedCount = 0; string reason = string.Empty; bool ok;
                    try
                    {
                        ok = InShop(() => KnowledgeEngineV2Repository.TrySetStrategyRulesEnabledBatch(
                            _seller, selectedRules, turnOn, bulkOperator.Text.Trim(), out updatedCount, out reason));
                    }
                    catch (Exception ex) { ok = false; reason = ex.Message; }
                    if (!ok)
                    {
                        MessageBox.Show(bulkDialog, "批量操作失败，未修改任何策略：" + reason,
                            "批量策略", MessageBoxButton.OK, MessageBoxImage.Error);
                        return;
                    }
                    MessageBox.Show(bulkDialog, updatedCount == 0
                        ? "所选策略已全部处于目标状态，没有产生新版本。"
                        : "批量操作成功，更新 " + updatedCount + " 条策略；每条均创建了新的历史 revision。",
                        "批量策略", MessageBoxButton.OK, MessageBoxImage.Information);
                    bulkDialog.DialogResult = true;
                };
                var enableBulk = Btn("批量启用", 96);
                System.Windows.Automation.AutomationProperties.SetAutomationId(enableBulk, "KnowledgeV2.Strategy.BulkEnable");
                enableBulk.Click += delegate { applyBulkToggle(true); };
                var disableBulk = Btn("批量停用", 96);
                System.Windows.Automation.AutomationProperties.SetAutomationId(disableBulk, "KnowledgeV2.Strategy.BulkDisable");
                disableBulk.Click += delegate { applyBulkToggle(false); };
                var closeBulk = Btn("取消", 76);
                closeBulk.Click += delegate { bulkDialog.Close(); };
                bulkButtons.Children.Add(enableBulk);
                bulkButtons.Children.Add(disableBulk);
                bulkButtons.Children.Add(closeBulk);
                bulkPanel.Children.Add(bulkButtons);
                bulkDialog.Content = bulkPanel;
                bulkDialog.ShowDialog();
                if (bulkDialog.DialogResult == true) dialog.DialogResult = true;
            };
            panel.Children.Add(bulkStrategyButton);

            panel.Children.Add(new TextBlock { Text = "策略范围" });
            var scope = new ComboBox { MinHeight = 30, Margin = new Thickness(0, 3, 0, 8) };
            scope.Items.Add(new ComboBoxItem { Content = "店铺默认", Tag = "shop_default" });
            scope.Items.Add(new ComboBoxItem { Content = "商品", Tag = "product" });
            scope.Items.Add(new ComboBoxItem { Content = "分类", Tag = "category" });
            scope.SelectedIndex = 0;
            panel.Children.Add(scope);
            panel.Children.Add(new TextBlock { Text = "目标 ID（店铺默认留空；商品/分类填写精确 ID）" });
            var target = new TextBox { MinHeight = 30, Margin = new Thickness(0, 3, 0, 8), IsEnabled = false };
            panel.Children.Add(target);
            var current = new TextBlock { Text = "当前版本：新建（revision 0）", Margin = new Thickness(0, 0, 0, 10) };
            panel.Children.Add(current);

            Func<string, CheckBox> addFlag = label =>
            {
                var box = new CheckBox { Content = label, IsThreeState = true, Margin = new Thickness(0, 5, 0, 5) };
                panel.Children.Add(box);
                return box;
            };
            var semantic = addFlag("允许语义相似匹配（未设置则继承）");
            var context = addFlag("允许继承对话上下文（未设置则继承）");
            var autoReply = addFlag("允许自动回复（未设置则继承）");
            var manual = addFlag("必须人工处理（未设置则继承）");
            Func<string, TextBox> addScore = label =>
            {
                panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 7, 0, 2) });
                var box = new TextBox { MinHeight = 28 };
                panel.Children.Add(box);
                return box;
            };
            var minSemantic = addScore("最低语义匹配分数（0～1，留空继承）");
            var minConfidence = addScore("最低候选置信度（0～1，留空继承）");
            panel.Children.Add(new TextBlock { Text = "操作审计标识（必填）", Margin = new Thickness(0, 8, 0, 2) });
            var operatorRef = new TextBox { MinHeight = 28, MaxLength = 160 };
            panel.Children.Add(operatorRef);
            var enabled = new CheckBox { Content = "启用此策略（取消勾选将创建停用版本）", IsChecked = true, Margin = new Thickness(0, 10, 0, 8) };
            panel.Children.Add(enabled);

            long expectedRevision = 0;
            bool loading = false;
            bool creatingNew = true;
            Action load = () =>
            {
                loading = true;
                var selectedScope = (scope.SelectedItem as ComboBoxItem).Tag as string;
                var selectedTarget = selectedScope == "shop_default" ? string.Empty : target.Text.Trim();
                var rule = creatingNew ? null : rules.FirstOrDefault(x => x != null
                    && string.Equals(x.Scope, selectedScope, StringComparison.Ordinal)
                    && string.Equals(x.TargetId ?? string.Empty, selectedTarget, StringComparison.Ordinal));
                var policy = rule == null ? null : rule.Policy;
                expectedRevision = rule == null ? 0 : rule.Revision;
                current.Text = rule == null ? "当前版本：新建（revision 0）"
                    : "当前版本：revision " + rule.Revision;
                semantic.IsChecked = policy == null ? (bool?)null : policy.AllowSemanticMatch;
                context.IsChecked = policy == null ? (bool?)null : policy.AllowContextInheritance;
                autoReply.IsChecked = policy == null ? (bool?)null : policy.AllowAutoDirectReply;
                manual.IsChecked = policy == null ? (bool?)null : policy.RequireManualReview;
                minSemantic.Text = policy == null || !policy.MinSemanticScore.HasValue ? string.Empty
                    : policy.MinSemanticScore.Value.ToString("0.###", CultureInfo.InvariantCulture);
                minConfidence.Text = policy == null || !policy.MinConfidence.HasValue ? string.Empty
                    : policy.MinConfidence.Value.ToString("0.###", CultureInfo.InvariantCulture);
                enabled.IsChecked = rule == null || rule.Enabled;
                loading = false;
            };
            scope.SelectionChanged += delegate
            {
                if (loading) return;
                creatingNew = true;
                var selectedScope = (scope.SelectedItem as ComboBoxItem).Tag as string;
                target.IsEnabled = selectedScope != "shop_default";
                if (!target.IsEnabled) target.Text = string.Empty;
                load();
            };
            target.TextChanged += delegate
            {
                if (loading || !target.IsEnabled) return;
                creatingNew = true;
                load();
            };
            existing.SelectionChanged += delegate
            {
                if (loading) return;
                var item = existing.SelectedItem as ComboBoxItem;
                var selectedRule = item == null ? null : item.Tag as KnowledgeV2StrategyRule;
                creatingNew = selectedRule == null;
                loading = true;
                if (selectedRule == null)
                {
                    scope.SelectedIndex = 0;
                    target.IsEnabled = false;
                    target.Text = string.Empty;
                }
                else
                {
                    scope.SelectedItem = scope.Items.Cast<ComboBoxItem>()
                        .FirstOrDefault(x => string.Equals(x.Tag as string, selectedRule.Scope, StringComparison.Ordinal));
                    target.IsEnabled = selectedRule.Scope != "shop_default";
                    target.Text = selectedRule.TargetId ?? string.Empty;
                }
                loading = false;
                load();
            };
            load();

            var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            var historyButton = new Button { Content = "历史版本/回滚", MinWidth = 112, MinHeight = 32, Margin = new Thickness(4) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(historyButton, "KnowledgeV2.Strategy.History");
            historyButton.Click += delegate
            {
                var historyScope = (scope.SelectedItem as ComboBoxItem).Tag as string;
                var historyTarget = historyScope == "shop_default" ? string.Empty : target.Text.Trim();
                if (historyScope != "shop_default" && historyTarget.Length == 0)
                {
                    MessageBox.Show(dialog, "商品或分类策略必须填写精确目标 ID。", "策略历史", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                List<KnowledgeV2StrategyRuleHistoryRow> history;
                try { history = InShop(() => KnowledgeEngineV2Repository.LoadStrategyRuleHistory(_seller, historyScope, historyTarget)); }
                catch (Exception ex)
                {
                    MessageBox.Show(dialog, "读取策略历史失败：" + ex.Message, "策略历史", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
                var historyWindow = new Window
                {
                    Owner = dialog, Title = "策略历史版本 · " + historyScope,
                    Width = 660, Height = 440, MinWidth = 560, MinHeight = 320,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner
                };
                System.Windows.Automation.AutomationProperties.SetAutomationId(historyWindow, "KnowledgeV2.Strategy.HistoryWindow");
                KnowledgeV2ControlStyle.ApplyWorkspaceWindow(historyWindow);
                var historyPanel = new DockPanel { Margin = new Thickness(14) };
                var historyList = new ListBox { MinHeight = 220 };
                System.Windows.Automation.AutomationProperties.SetAutomationId(historyList, "KnowledgeV2.Strategy.HistoryList");
                foreach (var entry in history)
                {
                    var when = string.Empty;
                    try { when = new DateTime(entry.UpdatedAtTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"); }
                    catch { when = "时间不可用"; }
                    var stateLabel = entry.Enabled ? "启用" : "停用";
                    historyList.Items.Add(new ListBoxItem
                    {
                        Tag = entry,
                        Content = "revision " + entry.Revision + " · " + stateLabel + " · " + when
                            + " · 操作人：" + (entry.UpdatedBy ?? "(未记录)")
                    });
                }
                if (historyList.Items.Count > 0) historyList.SelectedIndex = 0;
                DockPanel.SetDock(historyList, Dock.Top);
                historyPanel.Children.Add(historyList);
                var note = new TextBlock
                {
                    Text = "历史快照只读。回滚不会删除历史，而是以当前版本号为 CAS 基准创建一个新的 revision；并发版本变化时会拒绝回滚。",
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 10)
                };
                DockPanel.SetDock(note, Dock.Top);
                historyPanel.Children.Add(note);
                var historyButtons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
                var restore = Btn("恢复所选版本", 112);
                System.Windows.Automation.AutomationProperties.SetAutomationId(restore, "KnowledgeV2.Strategy.Restore");
                restore.IsEnabled = historyList.Items.Count > 0;
                restore.Click += delegate
                {
                    var selectedItem = historyList.SelectedItem as ListBoxItem;
                    var selectedHistory = selectedItem == null ? null : selectedItem.Tag as KnowledgeV2StrategyRuleHistoryRow;
                    if (selectedHistory == null) return;
                    if (string.IsNullOrWhiteSpace(operatorRef.Text))
                    {
                        MessageBox.Show(historyWindow, "请先填写操作审计标识，再执行回滚。", "策略回滚", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    if (MessageBox.Show(historyWindow,
                        "确认将历史 revision " + selectedHistory.Revision + " 恢复为新版本？\n当前预期版本：revision " + expectedRevision
                        + "\n回滚会保留全部历史，并创建新的 revision。",
                        "确认策略回滚", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                    long restoredRevision = 0; string restoreReason = string.Empty; bool restored;
                    try
                    {
                        restored = InShop(() => KnowledgeEngineV2Repository.TryRestoreStrategyRuleRevision(
                            _seller, historyScope, historyTarget, selectedHistory.Revision, expectedRevision,
                            operatorRef.Text.Trim(), out restoredRevision, out restoreReason));
                    }
                    catch (Exception ex) { restored = false; restoreReason = ex.Message; }
                    if (!restored)
                    {
                        MessageBox.Show(historyWindow, "回滚失败：" + restoreReason, "策略回滚", MessageBoxButton.OK, MessageBoxImage.Error);
                        return;
                    }
                    MessageBox.Show(historyWindow, "已恢复历史配置，新 revision：" + restoredRevision, "策略回滚", MessageBoxButton.OK, MessageBoxImage.Information);
                    historyWindow.DialogResult = true;
                    dialog.DialogResult = true;
                };
                var closeHistory = Btn("关闭", 76);
                closeHistory.Click += delegate { historyWindow.Close(); };
                historyButtons.Children.Add(restore); historyButtons.Children.Add(closeHistory);
                DockPanel.SetDock(historyButtons, Dock.Bottom);
                historyPanel.Children.Add(historyButtons);
                historyWindow.Content = historyPanel;
                historyWindow.ShowDialog();
            };
            buttons.Children.Add(historyButton);

            var preview = new Button { Content = "预览生效策略", MinWidth = 112, MinHeight = 32, Margin = new Thickness(4) };
            preview.Click += delegate
            {
                var previewScope = (scope.SelectedItem as ComboBoxItem).Tag as string;
                var previewTarget = previewScope == "shop_default" ? string.Empty : target.Text.Trim();
                if (previewScope != "shop_default" && previewTarget.Length == 0)
                {
                    MessageBox.Show(dialog, "商品或分类策略必须填写精确目标 ID 后才能预览。", "策略预览", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                double? semanticValue = null, confidenceValue = null;
                double parsedValue;
                var semanticInput = minSemantic.Text.Trim();
                var confidenceInput = minConfidence.Text.Trim();
                if ((semanticInput.Length > 0 && (!double.TryParse(semanticInput, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedValue) || double.IsNaN(parsedValue) || parsedValue < 0 || parsedValue > 1))
                    || (confidenceInput.Length > 0 && (!double.TryParse(confidenceInput, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedValue) || double.IsNaN(parsedValue) || parsedValue < 0 || parsedValue > 1)))
                {
                    MessageBox.Show(dialog, "分数必须是 0～1 的数字，或留空继承。", "策略预览", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (semanticInput.Length > 0) semanticValue = double.Parse(semanticInput, CultureInfo.InvariantCulture);
                if (confidenceInput.Length > 0) confidenceValue = double.Parse(confidenceInput, CultureInfo.InvariantCulture);
                var draft = new KnowledgeV2RecordPolicy
                {
                    Version = 1, Scope = "general", StrategyScope = previewScope, StrategyTargetId = previewTarget,
                    AllowSemanticMatch = semantic.IsChecked, AllowContextInheritance = context.IsChecked,
                    AllowAutoDirectReply = autoReply.IsChecked, RequireManualReview = manual.IsChecked,
                    MinSemanticScore = semanticValue, MinConfidence = confidenceValue
                };
                try
                {
                    var resolved = InShop(() => KnowledgeEngineV2Repository.PreviewStrategyRule(
                        _seller, previewScope, previewTarget, draft, enabled.IsChecked == true));
                    if (resolved == null || !resolved.IsValid)
                    {
                        MessageBox.Show(dialog, "当前配置无法安全解析：\n" + (resolved == null ? "无预览结果" : resolved.RejectionReason),
                            "策略预览", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    var effective = resolved.Policy ?? KnowledgeV2RecordPolicy.GeneralDefault();
                    var source = (resolved.SourceScope ?? "general") + (string.IsNullOrWhiteSpace(resolved.SourceTargetId) ? string.Empty : " · " + resolved.SourceTargetId);
                    MessageBox.Show(dialog,
                        "只读预览（未保存、未改变运行时策略）\n生效来源：" + source + "\n来源版本：" + resolved.Revision
                        + "\n允许语义匹配：" + FlagText(effective.AllowSemanticMatch)
                        + "\n允许上下文继承：" + FlagText(effective.AllowContextInheritance)
                        + "\n允许自动回复：" + FlagText(effective.AllowAutoDirectReply)
                        + "\n必须人工处理：" + FlagText(effective.RequireManualReview)
                        + "\n最低语义分数：" + (effective.MinSemanticScore.HasValue ? effective.MinSemanticScore.Value.ToString("0.###", CultureInfo.InvariantCulture) : "未限制")
                        + "\n最低置信度：" + (effective.MinConfidence.HasValue ? effective.MinConfidence.Value.ToString("0.###", CultureInfo.InvariantCulture) : "未限制"),
                        "策略生效预览", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(dialog, "预览失败，未修改任何策略：" + ex.Message, "策略预览", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            };
            buttons.Children.Add(preview);

            var save = new Button { Content = "保存策略", MinWidth = 96, MinHeight = 32, Margin = new Thickness(4) };
            save.Click += delegate
            {
                if (target.IsEnabled && string.IsNullOrWhiteSpace(target.Text))
                {
                    MessageBox.Show(dialog, "商品或分类策略必须填写精确目标 ID。", "店铺策略", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (string.IsNullOrWhiteSpace(operatorRef.Text))
                {
                    MessageBox.Show(dialog, "请填写操作审计标识。", "店铺策略", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (enabled.IsChecked != true && expectedRevision == 0)
                {
                    MessageBox.Show(dialog, "新建策略不能直接创建停用记录；请先保存启用版本，再停用。", "店铺策略", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                double? semanticFloor, confidenceFloor;
                double parsed;
                var semanticText = minSemantic.Text.Trim();
                var confidenceText = minConfidence.Text.Trim();
                if ((semanticText.Length > 0 && (!double.TryParse(semanticText, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) || double.IsNaN(parsed) || parsed < 0 || parsed > 1))
                    || (confidenceText.Length > 0 && (!double.TryParse(confidenceText, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) || double.IsNaN(parsed) || parsed < 0 || parsed > 1)))
                {
                    MessageBox.Show(dialog, "分数必须是 0～1 的数字，或留空继承。", "店铺策略", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                semanticFloor = semanticText.Length == 0 ? (double?)null : double.Parse(semanticText, CultureInfo.InvariantCulture);
                confidenceFloor = confidenceText.Length == 0 ? (double?)null : double.Parse(confidenceText, CultureInfo.InvariantCulture);
                var selectedScope = (scope.SelectedItem as ComboBoxItem).Tag as string;
                var selectedTarget = selectedScope == "shop_default" ? string.Empty : target.Text.Trim();
                var policy = new KnowledgeV2RecordPolicy
                {
                    Version = 1, Scope = "general", StrategyScope = selectedScope,
                    StrategyTargetId = selectedTarget,
                    AllowSemanticMatch = semantic.IsChecked,
                    AllowContextInheritance = context.IsChecked,
                    AllowAutoDirectReply = autoReply.IsChecked,
                    RequireManualReview = manual.IsChecked,
                    MinSemanticScore = semanticFloor, MinConfidence = confidenceFloor
                };
                long nextRevision = 0; string reason = string.Empty;
                bool ok;
                try
                {
                    ok = InShop(() => KnowledgeEngineV2Repository.TrySaveStrategyRule(
                        _seller, selectedScope, selectedTarget, policy, expectedRevision,
                        operatorRef.Text.Trim(), enabled.IsChecked == true, out nextRevision, out reason));
                }
                catch (Exception ex) { ok = false; nextRevision = 0; reason = ex.Message; }
                if (!ok)
                {
                    MessageBox.Show(dialog, "保存失败：" + reason, "店铺策略", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
                MessageBox.Show(dialog, "策略已保存，revision " + nextRevision + "。新消息决策将加载新策略快照。", "店铺策略",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                dialog.DialogResult = true;
            };
            var cancel = new Button { Content = "关闭", MinWidth = 76, MinHeight = 32, Margin = new Thickness(4) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(cancel, "KnowledgeV2.Strategy.Close");
            cancel.Click += delegate { dialog.Close(); };
            buttons.Children.Add(save); buttons.Children.Add(cancel);
            panel.Children.Add(buttons);
            dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            dialog.ShowDialog();
            if (dialog.DialogResult == true) RefreshView();
        }

        private sealed class RecordPolicyEditor
        {
            private readonly CheckBox _manual, _exact, _noContext, _product, _conditions, _order, _image;
            private readonly TextBox _imageIds, _minSemantic, _minConfidence;
            private KnowledgeV2RecordPolicy _original;
            private bool _changed, _loading;
            private readonly Action _onChange;

            internal RecordPolicyEditor(Panel panel, Action onChange)
            {
                _onChange = onChange;
                panel.Children.Add(new TextBlock
                {
                    Text = "三态设置：横线 = 继承店铺/商品/分类策略；勾选 = 启用该限制；未勾选 = 明确关闭该限制。新知识默认继承，不会意外覆盖上级策略。",
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 8),
                    Foreground = new SolidColorBrush(Color.FromRgb(111, 123, 140)),
                    FontSize = 11
                });
                _manual = Add(panel, "必须人工处理（不参与自动回答）");
                _exact = Add(panel, "只匹配已保存的原问法，不使用相似问法");
                _noContext = Add(panel, "不继承对话上下文");
                _product = Add(panel, "必须匹配绑定商品ID");
                _conditions = Add(panel, "必须配置并满足适用条件或必要上下文");
                _order = Add(panel, "必须核验当前订单（唯一订单、商品或SKU编号）");
                _image = Add(panel, "必须匹配已核验图片知识");
                panel.Children.Add(new TextBlock { Text = "适用图片知识ID（每行一个；留空使用本条已关联的图片知识）", TextWrapping = TextWrapping.Wrap });
                _imageIds = new TextBox { AcceptsReturn = true, MinHeight = 44, MaxHeight = 100,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap };
                _imageIds.TextChanged += delegate { if (!_loading) { _changed = true; _onChange(); } };
                panel.Children.Add(_imageIds);
                _minSemantic = AddScore(panel, "最低语义匹配分数（0～1，留空使用默认策略）", "KnowledgeV2.Policy.MinSemanticScore");
                _minConfidence = AddScore(panel, "最低候选置信度（0～1，留空使用默认策略）", "KnowledgeV2.Policy.MinConfidence");
            }

            private TextBox AddScore(Panel panel, string label, string automationId)
            {
                panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
                var box = new TextBox { MinHeight = 28, Margin = new Thickness(0, 2, 0, 5) };
                System.Windows.Automation.AutomationProperties.SetAutomationId(box, automationId);
                box.TextChanged += delegate { if (!_loading) { _changed = true; _onChange(); } };
                panel.Children.Add(box);
                return box;
            }

            private static bool TryScore(TextBox box, out double? value)
            {
                value = null;
                var text = (box.Text ?? string.Empty).Trim();
                if (text.Length == 0) return true;
                double score;
                if ((!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out score)
                    && !double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out score))
                    || double.IsNaN(score) || score < 0 || score > 1) return false;
                value = score;
                return true;
            }

            internal bool ValidateInputs(bool replace, out string reason)
            {
                reason = string.Empty;
                if (!replace && !_changed) return true;
                double? score;
                if (!TryScore(_minSemantic, out score) || !TryScore(_minConfidence, out score))
                { reason = "最低语义匹配分数与最低候选置信度必须为 0～1 的数字，或者留空。"; return false; }
                var ids = ReadImageIds();
                if (ids.Count > 32 || ids.Any(x => x.Length > 160))
                { reason = "适用图片知识ID最多可设置32个，每个ID最多160个字符。"; return false; }
                return true;
            }

            private List<string> ReadImageIds()
            {
                return (_imageIds.Text ?? "").Split(new[] { '\r', '\n', ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            }

            private CheckBox Add(Panel panel, string label)
            {
                var box = new CheckBox
                {
                    Content = label,
                    Margin = new Thickness(0, 4, 0, 4),
                    IsThreeState = true,
                    ToolTip = "勾选=启用限制；未勾选=明确关闭限制；横线=继承店铺/商品/分类策略。"
                };
                RoutedEventHandler changed = delegate
                {
                    if (_loading) return;
                    _changed = true;
                    _onChange();
                };
                box.Checked += changed; box.Unchecked += changed; box.Indeterminate += changed;
                panel.Children.Add(box);
                return box;
            }

            internal void Load(KnowledgeV2RecordPolicy policy)
            {
                _loading = true;
                try
                {
                    _original = policy;
                    var value = policy ?? KnowledgeV2RecordPolicy.GeneralDefault();
                    _manual.IsChecked = !value.IsValid() ? true
                        : value.RequireManualReview == true || value.AllowAutoDirectReply == false ? true
                        : value.RequireManualReview == false || value.AllowAutoDirectReply == true ? false
                        : (bool?)null;
                    _exact.IsChecked = value.AllowSemanticMatch.HasValue
                        ? !value.AllowSemanticMatch.Value : (bool?)null;
                    _noContext.IsChecked = value.AllowContextInheritance.HasValue
                        ? !value.AllowContextInheritance.Value : (bool?)null;
                    _product.IsChecked = value.RequireProductMatch;
                    _conditions.IsChecked = value.RequireConditions;
                    _order.IsChecked = value.RequireOrderMatch;
                    _image.IsChecked = value.RequireImageEvidence;
                    _imageIds.Text = string.Join(Environment.NewLine, value.RequiredImageKnowledgeIds ?? new List<string>());
                    _minSemantic.Text = value.MinSemanticScore.HasValue ? value.MinSemanticScore.Value.ToString("R", CultureInfo.InvariantCulture) : string.Empty;
                    _minConfidence.Text = value.MinConfidence.HasValue ? value.MinConfidence.Value.ToString("R", CultureInfo.InvariantCulture) : string.Empty;
                    _changed = false;
                }
                finally { _loading = false; }
            }

            internal KnowledgeV2RecordPolicy Read(bool replace)
            {
                if (!replace && !_changed) return _original;
                var value = !replace && _original != null && _original.IsValid()
                    ? KnowledgeV2RecordPolicy.Copy(_original) : KnowledgeV2RecordPolicy.GeneralDefault();
                value.RequireManualReview = _manual.IsChecked;
                value.AllowAutoDirectReply = _manual.IsChecked.HasValue
                    ? !_manual.IsChecked.Value : (bool?)null;
                value.AllowSemanticMatch = _exact.IsChecked.HasValue
                    ? !_exact.IsChecked.Value : (bool?)null;
                value.AllowContextInheritance = _noContext.IsChecked.HasValue
                    ? !_noContext.IsChecked.Value : (bool?)null;
                value.RequireProductMatch = _product.IsChecked;
                value.RequireConditions = _conditions.IsChecked;
                value.RequireOrderMatch = _order.IsChecked;
                value.RequireImageEvidence = _image.IsChecked;
                var imageIds = ReadImageIds();
                value.RequiredImageKnowledgeIds = imageIds.Count == 0 ? null : imageIds;
                double? score;
                if (!TryScore(_minSemantic, out score)) throw new InvalidOperationException("Invalid semantic score");
                value.MinSemanticScore = score;
                if (!TryScore(_minConfidence, out score)) throw new InvalidOperationException("Invalid confidence score");
                value.MinConfidence = score;
                return value;
            }
        }

        private static void AddBulkOption(ComboBox combo, string label, string value)
        {
            combo.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        }

        private static string GetBulkOptionValue(ComboBox combo)
        {
            var item = combo == null ? null : combo.SelectedItem as ComboBoxItem;
            return item == null ? string.Empty : Convert.ToString(item.Tag) ?? string.Empty;
        }

        private static List<string> Split(string value)
        {
            return (value ?? string.Empty).Split(new[] { ',', '，', ';', '；', '|', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string Join(IEnumerable<string> values)
        {
            return string.Join(Environment.NewLine, values ?? Enumerable.Empty<string>());
        }

        private static Button Btn(string text, double width)
        {
            return KnowledgeV2ControlStyle.Button(text, width, true);
        }

        private static DataGridTextColumn Col(string header, string path, double width)
        {
            return new DataGridTextColumn { Header = header, Binding = new Binding(path), Width = width };
        }
    }

    internal sealed class ConditionalBusinessAdviceReconciliationWindow : Window
    {
        private readonly string _shopId;
        private readonly string _seller;
        private readonly ObservableCollection<ConditionalBusinessAdviceReconciliationItem> _items =
            new ObservableCollection<ConditionalBusinessAdviceReconciliationItem>();
        private DataGrid _grid;
        private TextBox _search;
        private TextBlock _status;

        public ConditionalBusinessAdviceReconciliationWindow(Window owner, string shopId, string seller)
        {
            _shopId = (shopId ?? string.Empty).Trim();
            _seller = (seller ?? string.Empty).Trim();
            KnowledgeV2ControlStyle.ApplyWorkspaceWindow(this);
            Title = "条件性建议发送状态核对";
            Width = 860;
            Height = 520;
            MinWidth = 700;
            MinHeight = 420;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            if (owner != null) Owner = owner;

            var root = new DockPanel { Margin = new Thickness(14) };
            var header = new StackPanel { Orientation = Orientation.Vertical };
            header.Children.Add(new TextBlock
            {
                Text = "以下记录表示发送结果不确定。请先核对千牛中该买家的真实聊天记录，再选择确认已发送或确认未发送。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6)
            });
            header.Children.Add(new TextBlock
            {
                Text = "跨设备发送锁由服务端按ShopId共享；所有设备必须连接同一控制面及持久化数据库。发送前会续租，租约过期后转入人工核对，不会自动释放。服务端不可用时条件性建议将被阻止。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.DarkRed,
                Margin = new Thickness(0, 0, 0, 10)
            });
            _search = new TextBox
            {
                Height = 30,
                Margin = new Thickness(0, 0, 0, 8),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "搜索买家、订单、文本知识、来源或更新时间"
            };
            _search.TextChanged += delegate { ApplySearch(); };
            header.Children.Add(_search);
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            _grid = new DataGrid
            {
                AutoGenerateColumns = false,
                IsReadOnly = true,
                CanUserAddRows = false,
                SelectionMode = DataGridSelectionMode.Single,
                ItemsSource = _items
            };
            _grid.Columns.Add(new DataGridTextColumn { Header = "买家", Binding = new Binding("Buyer"), Width = 150 });
            _grid.Columns.Add(new DataGridTextColumn { Header = "订单号", Binding = new Binding("OrderId"), Width = 170 });
            _grid.Columns.Add(new DataGridTextColumn { Header = "文本知识", Binding = new Binding("AdviceKey"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            _grid.Columns.Add(new DataGridTextColumn { Header = "记录来源", Binding = new Binding("SourceLabel"), Width = 120 });
            _grid.Columns.Add(new DataGridTextColumn { Header = "状态更新时间", Binding = new Binding("UpdatedAt"), Width = 160 });
            root.Children.Add(_grid);

            var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            _status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.DimGray };
            footer.Children.Add(_status);
            var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            var refresh = KnowledgeV2ControlStyle.Button("刷新", 70, true);
            refresh.Click += delegate { RefreshItems(); };
            var delivered = KnowledgeV2ControlStyle.Button("确认已发送", 100, true);
            delivered.Click += delegate { ResolveSelected(true); };
            var notDelivered = KnowledgeV2ControlStyle.Button("确认未发送并允许重试", 160, true);
            notDelivered.Click += delegate { ResolveSelected(false); };
            var close = KnowledgeV2ControlStyle.Button("关闭", 70, true);
            close.Click += delegate { Close(); };
            buttons.Children.Add(refresh);
            buttons.Children.Add(delivered);
            buttons.Children.Add(notDelivered);
            buttons.Children.Add(close);
            DockPanel.SetDock(buttons, Dock.Right);
            footer.Children.Add(buttons);
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);
            Content = root;
            Loaded += delegate { RefreshItems(); };
        }

        private void RefreshItems()
        {
            _status.Text = "正在读取待核对记录…";
            Task.Run(() =>
            {
                string remoteStatus;
                var items = ConditionalBusinessAdviceService.GetPendingReconciliationRecords(
                    _shopId, _seller, out remoteStatus);
                return new { Items = items, RemoteStatus = remoteStatus ?? string.Empty };
            }).ContinueWith(task => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (task.IsFaulted)
                {
                    _status.Text = "读取失败：" + task.Exception.GetBaseException().Message;
                    _status.Foreground = Brushes.DarkRed;
                    return;
                }
                _items.Clear();
                foreach (var item in task.Result.Items ?? new List<ConditionalBusinessAdviceReconciliationItem>())
                    _items.Add(item);
                ApplySearch();
                _status.Text = "待核对记录：" + _items.Count + "；" + task.Result.RemoteStatus;
                _status.Foreground = task.Result.RemoteStatus.IndexOf(
                    "失败", StringComparison.Ordinal) >= 0
                    || task.Result.RemoteStatus.IndexOf("无法", StringComparison.Ordinal) >= 0
                    ? Brushes.DarkRed
                    : Brushes.DimGray;
            })));
        }

        private void ApplySearch()
        {
            if (_grid == null) return;
            var query = (_search == null ? string.Empty : _search.Text ?? string.Empty).Trim();
            var view = CollectionViewSource.GetDefaultView(_items);
            if (view == null) return;
            view.Filter = value =>
            {
                var item = value as ConditionalBusinessAdviceReconciliationItem;
                if (item == null) return false;
                if (query.Length == 0) return true;
                var haystack = string.Join(" ", new[]
                {
                    item.Buyer, item.OrderId, item.AdviceKey, item.SourceLabel,
                    item.UpdatedAt.ToString("yyyy-MM-dd HH:mm:ss")
                });
                return haystack.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            };
            view.Refresh();
        }

        private void ResolveSelected(bool confirmedDelivered)
        {
            var item = _grid.SelectedItem as ConditionalBusinessAdviceReconciliationItem;
            if (item == null)
            {
                MessageBox.Show(this, "请先选择一条待核对记录。", "条件性建议发送核对",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var prompt = confirmedDelivered
                ? "请确认你已在千牛聊天记录中看到这条建议确实发送给该买家。确认后将永久保留防重复发送标记。"
                : "请确认你已在千牛聊天记录中核实这条建议没有发送给该买家。确认后会解除幂等锁，但下一次发送仍必须重新通过图片、商品和订单证据校验。";
            if (MessageBox.Show(this, prompt, "请核对真实聊天记录",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            _status.Text = "正在保存人工核对结果…";
            Task.Run(() =>
            {
                string reason;
                var ok = ConditionalBusinessAdviceService.ResolveUncertainDelivery(
                    _shopId, _seller, item.Buyer, item.OrderId, item.AdviceKey,
                    item.ScopeHash, confirmedDelivered, out reason);
                return new { Ok = ok, Reason = reason };
            }).ContinueWith(task => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (task.IsFaulted)
                {
                    _status.Text = "核对失败：" + task.Exception.GetBaseException().Message;
                    return;
                }
                _status.Text = task.Result.Reason;
                if (task.Result.Ok) RefreshItems();
            })));
        }
    }


    internal sealed class KnowledgeV2TypeLabelConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            switch ((value ?? string.Empty).ToString().Trim().ToLowerInvariant())
            {
                case "business_fact": return "普通业务";
                case "product_knowledge": return "商品知识";
                case "procedure": return "操作流程";
                case "order_rule": return "订单规则";
                case "presale": return "售前说明";
                case "after_sale": return "售后政策";
                case "safety_rule": return "安全规则";
                case "fixed_reply": return "固定回复";
                case "learning_candidate": return "普通业务";
                case "temporary": return "临时知识";
                default: return string.IsNullOrWhiteSpace(System.Convert.ToString(value)) ? "未分类" : value.ToString();
            }
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            return value;
        }
    }

    internal sealed class KnowledgeV2ProductScopeConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            var ids = value as IEnumerable<string>;
            var values = (ids ?? Enumerable.Empty<string>())
                .Select(x => (x ?? string.Empty).Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (values.Count == 0) return "全店通用";
            if (values.Count == 1) return values[0];
            return values[0] + " 等 " + values.Count + " 个商品";
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            return value;
        }
    }

    internal sealed class KnowledgeV2StatusLabelConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            var status = (value ?? string.Empty).ToString().Trim();
            if (string.Equals(status, "active", StringComparison.OrdinalIgnoreCase)) return "正常使用";
            if (string.Equals(status, "candidate", StringComparison.OrdinalIgnoreCase)) return "已停用";
            if (string.Equals(status, "disabled", StringComparison.OrdinalIgnoreCase)) return "已停用";
            return status.Length == 0 ? "未设置" : status;
        }

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            return value;
        }
    }

}
