using Bot.ChromeNs;
using Bot.ShopScope;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Input;

namespace Bot.Knowledge
{
    internal sealed class KnowledgeV2BotReplyManagementPage : UserControl, IKnowledgeV2Searchable, IKnowledgeV2Refreshable
    {
        private readonly Window _owner;
        private readonly string _seller;
        private readonly string _shopKey;
        private readonly bool _presetManagerOnly;
        private readonly TabControl _tabs = new TabControl();
        private readonly ObservableCollection<BotReplySourceRow> _sourceView = new ObservableCollection<BotReplySourceRow>();
        private readonly ObservableCollection<BotReplyPreset> _presetView = new ObservableCollection<BotReplyPreset>();
        private readonly ObservableCollection<BotReplyKnowledgeResult> _knowledgeView = new ObservableCollection<BotReplyKnowledgeResult>();
        private List<BotConversationHistoryEntity> _sourceAll = new List<BotConversationHistoryEntity>();
        private List<BotReplyPreset> _presets = new List<BotReplyPreset>();
        private string _globalSearch = string.Empty;
        private TextBox _sourceSearch, _sourceQuestion, _sourceAnswer, _sourceEditor;
        private TextBlock _sourceStatus;
        private DataGrid _sourceGrid;
        private Button _saveSourceButton;
        private Button _findSourceButton;
        private Button _correctSourceButton;
        private BotConversationHistoryEntity _selectedSource;
        private string _pendingSourceRecordId = string.Empty;
        private bool _sourcesLoading;
        private string _pinnedPresetId = string.Empty;
        private TextBox _presetSearch, _presetName, _presetText, _presetTrigger, _presetDescription;
        private CheckBox _presetEnabled;
        private TextBlock _presetStatus;
        private DataGrid _presetGrid;
        private Button _deletePresetButton;
        private BotReplyPreset _selectedPreset;
        private bool _suppressPresetSelectionChanged;
        private bool _isPresetDraft;
        private bool _presetCatalogLoaded;
        private TextBox _kbQuestion, _kbReply, _kbDetail, _kbSearch;
        private DataGrid _kbGrid;
        private TextBlock _kbStatus;

        public KnowledgeV2BotReplyManagementPage(
            Window owner, string seller, string shopKey = "", bool presetManagerOnly = false)
        {
            _owner = owner;
            _seller = (seller ?? string.Empty).Trim();
            _shopKey = (shopKey ?? string.Empty).Trim();
            _presetManagerOnly = presetManagerOnly;
            Build();
            KnowledgeV2PageLifecycle.LoadOnce(this, RefreshView);
        }

        public void ApplyGlobalSearch(string text)
        {
            _globalSearch = (text ?? string.Empty).Trim();
            if (_presetManagerOnly) FilterPresets();
            else FilterSources();
        }

        public void RefreshView()
        {
            if (_presetManagerOnly) RefreshPresets();
            else RefreshSources();
        }

        public void OpenSourceById(string recordId, string answer)
        {
            _tabs.SelectedIndex = 0;
            _pendingSourceRecordId = (recordId ?? string.Empty).Trim();
            _globalSearch = string.Empty;
            // Do not filter by answer: identical Bot replies are separate records.
            _sourceSearch.Text = string.Empty;
            RefreshSources();
        }

        public bool OpenPresetById(string presetId)
        {
            if (!_presetManagerOnly) return false;
            _tabs.SelectedIndex = 0;
            presetId = (presetId ?? string.Empty).Trim();
            if (presetId.Length == 0) return false;
            _pinnedPresetId = presetId;
            _globalSearch = string.Empty;
            _presetSearch.Text = string.Empty;
            RefreshPresets();
            if (!_presetCatalogLoaded) return false;
            var exact = _presets.FirstOrDefault(x =>
                string.Equals(x.Id, presetId, StringComparison.Ordinal));
            if (exact == null) return false;
            _presetSearch.Text = string.Empty;
            FilterPresets();
            var row = _presetView.FirstOrDefault(x =>
                string.Equals(x.Id, presetId, StringComparison.Ordinal));
            if (row == null) return false;
            _presetGrid.SelectedItem = row;
            _presetGrid.ScrollIntoView(row);
            LoadPresetEditor(row);
            _presetStatus.Text = "已定位原始话术ID：" + presetId
                + "；编辑并保存会影响后续回复，不会改写历史消息。";
            return true;
        }

        public void OpenSourceSearch(string answer)
        {
            _tabs.SelectedIndex = 0;
            _sourceSearch.Text = answer ?? string.Empty;
            FilterSources();
        }

        public void OpenPresetSearch(string answer)
        {
            if (!_presetManagerOnly) return;
            _tabs.SelectedIndex = 0;
            _presetSearch.Text = answer ?? string.Empty;
            FilterPresets();
        }

        public void OpenKnowledgeSearch(string question, string answer)
        {
            if (_presetManagerOnly) return;
            _kbQuestion.Text = question ?? string.Empty;
            _kbReply.Text = answer ?? string.Empty;
            _tabs.SelectedIndex = 1;
            SearchKnowledge();
        }

        private void Build()
        {
            var root = new Grid { Margin = new Thickness(2) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var intro = new TextBlock
            {
                Text = _presetManagerOnly
                    ? "管理当前店铺的内置固定话术，包括商品链接通用话术和指定商品话术。修改、启停或删除只影响后续新消息，不会改写历史回复。"
                    : "查看已发送 Bot 回复来自哪条知识或固定话术。选中已发送回复后，可点击“修改回复并设为直答”；"
                        + "若要修改 Knowledge V2 标准答案，请使用“用该回复检索知识”定位原知识。历史已发送内容不会被覆盖或重新发送。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.DimGray,
                Margin = new Thickness(4, 2, 4, 10)
            };
            Grid.SetRow(intro, 0);
            root.Children.Add(intro);

            _tabs.Margin = new Thickness(0, 0, 0, 0);
            if (_presetManagerOnly)
            {
                _tabs.Items.Add(new TabItem { Header = "内置固定话术", Content = BuildPresetTab() });
            }
            else
            {
                _tabs.Items.Add(new TabItem { Header = "已发送回复来源", Content = BuildSourceTab() });
                _tabs.Items.Add(new TabItem { Header = "用Bot回复检索知识", Content = BuildKnowledgeSearchTab() });
            }
            Grid.SetRow(_tabs, 1);
            root.Children.Add(_tabs);
            Content = root;
        }

        private UIElement BuildSourceTab()
        {
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star) });

            var toolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            _sourceSearch = new TextBox { Width = 230, Height = 32, Margin = new Thickness(0, 0, 8, 0), ToolTip = "搜索买家、问题、回复内容或来源" };
            KnowledgeV2ControlStyle.ApplyTextBox(_sourceSearch);
            _sourceSearch.TextChanged += delegate { FilterSources(); };
            toolbar.Children.Add(_sourceSearch);
            _saveSourceButton = Button("保存来源", 84);
            _saveSourceButton.Visibility = Visibility.Collapsed;
            _saveSourceButton.Click += delegate { SaveSource(); };
            _findSourceButton = Button("用该回复检索知识", 140);
            _findSourceButton.Visibility = Visibility.Collapsed;
            _findSourceButton.Click += delegate { SearchKnowledgeFromSelected(); };
            _correctSourceButton = Button("修改回复并设为直答", 154);
            _correctSourceButton.IsEnabled = false;
            _correctSourceButton.Visibility = Visibility.Collapsed;
            _correctSourceButton.Click += delegate { CorrectSelectedReplyAsDirect(); };
            toolbar.Children.Add(_saveSourceButton);
            toolbar.Children.Add(_findSourceButton);
            toolbar.Children.Add(_correctSourceButton);
            Grid.SetRow(toolbar, 0); root.Children.Add(toolbar);

            _sourceGrid = new DataGrid
            {
                AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
                SelectionMode = DataGridSelectionMode.Single, ItemsSource = _sourceView,
                HeadersVisibility = DataGridHeadersVisibility.Column, Margin = new Thickness(0, 0, 0, 8)
            };
            _sourceGrid.Columns.Add(Col("发送时间", "Time", 132));
            _sourceGrid.Columns.Add(Col("买家", "Buyer", 110));
            _sourceGrid.Columns.Add(Col("状态", "Status", 75));
            _sourceGrid.Columns.Add(Col("买家问题", "QuestionPreview", 210));
            _sourceGrid.Columns.Add(Col("Bot回复", "AnswerPreview", 250));
            _sourceGrid.Columns.Add(Col("来源", "Source", 220));
            _sourceGrid.SelectionChanged += delegate
            {
                var row = _sourceGrid.SelectedItem as BotReplySourceRow;
                _selectedSource = row == null ? null : row.Entity;
                LoadSourceEditor(_selectedSource);
                UpdateSourceActions();
            };
            // Select the row under the pointer BEFORE opening the menu. A
            // previously selected row must never receive a correction by mistake.
            _sourceGrid.PreviewMouseRightButtonDown += (sender, args) =>
            {
                var target = args.OriginalSource as DependencyObject;
                var row = FindSourceRow(target);
                if (row == null)
                {
                    _sourceGrid.SelectedItem = null;
                    return;
                }
                row.IsSelected = true;
                row.Focus();
            };
            var sourceMenu = new ContextMenu();
            var correctReply = new MenuItem { Header = "修改 Bot 回复并设为直答" };
            correctReply.Click += delegate { CorrectSelectedReplyAsDirect(); };
            sourceMenu.Items.Add(correctReply);
            var findFromMenu = new MenuItem { Header = "用该回复检索知识" };
            findFromMenu.Click += delegate { SearchKnowledgeFromSelected(); };
            sourceMenu.Items.Add(findFromMenu);
            _sourceGrid.ContextMenu = sourceMenu;
            _sourceGrid.ContextMenuOpening += (sender, args) =>
            {
                var chosen = _sourceGrid.SelectedItem as BotReplySourceRow;
                if (chosen == null || chosen.Entity == null)
                {
                    args.Handled = true;
                    return;
                }
                correctReply.IsEnabled = IsSentBotReply(chosen.Entity);
            };
            Grid.SetRow(_sourceGrid, 1); root.Children.Add(_sourceGrid);

            var editor = new Grid();
            editor.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            editor.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            editor.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            editor.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var left = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            left.Children.Add(Label("对应买家问题"));
            _sourceQuestion = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 66 };
            KnowledgeV2ControlStyle.ApplyTextBox(_sourceQuestion);
            left.Children.Add(_sourceQuestion);
            left.Children.Add(Label("Bot实际回复"));
            _sourceAnswer = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 66 };
            KnowledgeV2ControlStyle.ApplyTextBox(_sourceAnswer);
            left.Children.Add(_sourceAnswer);
            Grid.SetColumn(left, 0); Grid.SetRow(left, 1); editor.Children.Add(left);

            var right = new StackPanel();
            right.Children.Add(Label("来源标签（可修改并持久保存）"));
            _sourceEditor = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 66 };
            KnowledgeV2ControlStyle.ApplyTextBox(_sourceEditor);
            right.Children.Add(_sourceEditor);
            _sourceStatus = new TextBlock { Text = "选择一条已发送的 Bot 回复后可查看或修改来源。", Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
            right.Children.Add(_sourceStatus);
            Grid.SetColumn(right, 1); Grid.SetRow(right, 1); editor.Children.Add(right);
            Grid.SetRow(editor, 2); root.Children.Add(editor);
            return root;
        }

        private UIElement BuildPresetTab()
        {
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var toolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            _presetSearch = new TextBox { Width = 230, Height = 32, Margin = new Thickness(0, 0, 8, 0), ToolTip = "筛选话术" };
            KnowledgeV2ControlStyle.ApplyTextBox(_presetSearch);
            _presetSearch.TextChanged += delegate { FilterPresets(); };
            toolbar.Children.Add(_presetSearch);
            var add = Button("新增话术", 84); add.Click += delegate { NewPreset(); };
            _deletePresetButton = Button("删除话术", 84);
            _deletePresetButton.IsEnabled = false;
            _deletePresetButton.ToolTip = "选择一条已保存的话术后才能删除";
            _deletePresetButton.Click += delegate { DeletePreset(); };
            toolbar.Children.Add(add); toolbar.Children.Add(_deletePresetButton);
            Grid.SetRow(toolbar, 0); root.Children.Add(toolbar);

            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5, GridUnitType.Star) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5, GridUnitType.Star) });
            _presetGrid = new DataGrid
            {
                AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
                SelectionMode = DataGridSelectionMode.Single, ItemsSource = _presetView,
                HeadersVisibility = DataGridHeadersVisibility.Column, Margin = new Thickness(0, 0, 8, 0)
            };
            _presetGrid.Columns.Add(Col("名称", "Name", 130));
            _presetGrid.Columns.Add(Col("触发条件", "Trigger", 150));
            _presetGrid.Columns.Add(Col("启用", "Enabled", 55));
            _presetGrid.Columns.Add(Col("话术内容", "Text", 250));
            _presetGrid.SelectionChanged += delegate
            {
                if (_suppressPresetSelectionChanged) return;
                var selected = _presetGrid.SelectedItem as BotReplyPreset;
                if (selected != null)
                {
                    _selectedPreset = selected;
                    _isPresetDraft = false;
                    LoadPresetEditor(_selectedPreset);
                }
                // Clicking empty grid space hides the destructive action but does
                // not discard the current editor identity or turn Save into Add.
                if (_deletePresetButton != null)
                    _deletePresetButton.IsEnabled = selected != null;
            };
            Grid.SetColumn(_presetGrid, 0); body.Children.Add(_presetGrid);

            var editor = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
            editor.Children.Add(Label("话术名称"));
            _presetName = new TextBox { Height = 32 };
            KnowledgeV2ControlStyle.ApplyTextBox(_presetName);
            editor.Children.Add(_presetName);
            editor.Children.Add(Label("触发条件"));
            _presetTrigger = new TextBox { Height = 32,
                ToolTip = "通用：买家消息包含商品链接；指定商品：商品ID:1234567890123，"
                    + "或直接粘贴含id参数的淘宝/天猫完整商品链接。专属规则优先于通用话术。" };
            KnowledgeV2ControlStyle.ApplyTextBox(_presetTrigger);
            editor.Children.Add(_presetTrigger);
            editor.Children.Add(Label("话术内容"));
            _presetText = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 120 };
            KnowledgeV2ControlStyle.ApplyTextBox(_presetText);
            editor.Children.Add(_presetText);
            editor.Children.Add(Label("备注"));
            _presetDescription = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 55 };
            KnowledgeV2ControlStyle.ApplyTextBox(_presetDescription);
            editor.Children.Add(_presetDescription);
            _presetEnabled = new CheckBox { Content = "启用此话术", Margin = new Thickness(0, 8, 0, 5) };
            editor.Children.Add(_presetEnabled);
            var save = Button("保存话术", 115);
            save.HorizontalAlignment = HorizontalAlignment.Left;
            save.Margin = new Thickness(0, 7, 0, 7);
            save.Click += delegate { SavePreset(); };
            editor.Children.Add(save);
            _presetStatus = new TextBlock { Text = "支持按店铺独立编辑、启用/停用、添加或删除；保存后新请求立即生效。", Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap };
            editor.Children.Add(_presetStatus);
            Grid.SetColumn(editor, 1); body.Children.Add(editor);
            Grid.SetRow(body, 1); root.Children.Add(body);
            var note = new TextBlock
            {
                Text = "说明：填“商品ID:1234567890123”或直接粘贴带id参数的淘宝/天猫完整商品链接，"
                    + "即可只匹配这件商品，并优先于所有通用商品链接话术。"
                    + "保留其他通用话术即可继续回复不同商品。必须使用商品卡片的真实ID或可识别的淘宝/天猫商品链接；"
                    + "短链接若未携带商品ID则回退通用话术。只影响后续消息，不修改历史消息。",
                Foreground = Brushes.DimGray, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap
            };
            Grid.SetRow(note, 2); root.Children.Add(note);
            return root;
        }

        private UIElement BuildKnowledgeSearchTab()
        {
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star) });
            var toolbar = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            var qrow = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            qrow.Children.Add(Label("买家问题"));
            _kbQuestion = new TextBox { Width = 380, Height = 32, Margin = new Thickness(8, 0, 10, 0), ToolTip = "原始买家问题，可选" };
            KnowledgeV2ControlStyle.ApplyTextBox(_kbQuestion);
            qrow.Children.Add(_kbQuestion);
            toolbar.Children.Add(qrow);
            var arow = new WrapPanel();
            arow.Children.Add(Label("Bot回复"));
            _kbReply = new TextBox { Width = 520, Height = 32, Margin = new Thickness(8, 0, 10, 0), ToolTip = "粘贴完整 Bot 回复，反查可能对应的知识问题" };
            KnowledgeV2ControlStyle.ApplyTextBox(_kbReply);
            arow.Children.Add(_kbReply);
            var search = Button("检索对应问题", 110); search.Click += delegate { SearchKnowledge(); };
            arow.Children.Add(search);
            _kbSearch = new TextBox
            {
                Width = 210,
                Height = 30,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "在当前检索结果中搜索标题、答案、来源或匹配依据"
            };
            KnowledgeV2ControlStyle.ApplyTextBox(_kbSearch);
            _kbSearch.TextChanged += delegate { ApplyKnowledgeResultFilter(); };
            arow.Children.Add(_kbSearch);
            toolbar.Children.Add(arow);
            Grid.SetRow(toolbar, 0); root.Children.Add(toolbar);

            _kbGrid = new DataGrid
            {
                AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
                SelectionMode = DataGridSelectionMode.Single, ItemsSource = _knowledgeView,
                HeadersVisibility = DataGridHeadersVisibility.Column, Margin = new Thickness(0, 0, 0, 8)
            };
            _kbGrid.Columns.Add(Col("匹配度", "ScoreText", 75));
            _kbGrid.Columns.Add(Col("对应问题/标题", "Title", 260));
            _kbGrid.Columns.Add(Col("类型", "Type", 105));
            _kbGrid.Columns.Add(Col("状态", "Status", 80));
            _kbGrid.Columns.Add(Col("标准答案", "AnswerPreview", 340));
            _kbGrid.SelectionChanged += delegate
            {
                var row = _kbGrid.SelectedItem as BotReplyKnowledgeResult;
                _kbDetail.Text = row == null ? string.Empty
                    : "对应问题：\n" + row.Record.Title
                        + "\n\n知识类型：" + row.Record.Type
                        + "\n来源：" + (row.Record.SourceType ?? string.Empty)
                        + "\n\n标准答案：\n" + (row.Record.Answer ?? string.Empty)
                        + "\n\n匹配依据：" + row.Reason;
            };
            Grid.SetRow(_kbGrid, 1); root.Children.Add(_kbGrid);

            var detailPanel = new StackPanel();
            _kbStatus = new TextBlock { Text = "输入 Bot 回复后检索标准答案相似度，并结合买家问题为候选知识排序。只检索，不会自动修改知识或自动入库。", Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
            detailPanel.Children.Add(_kbStatus);
            _kbDetail = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 90 };
            KnowledgeV2ControlStyle.ApplyTextBox(_kbDetail);
            detailPanel.Children.Add(_kbDetail);
            Grid.SetRow(detailPanel, 2); root.Children.Add(detailPanel);
            return root;
        }

        private void RefreshSources()
        {
            if (_sourcesLoading) return;
            if (string.IsNullOrWhiteSpace(_seller) || string.IsNullOrWhiteSpace(_shopKey))
            {
                _sourceStatus.Text = "无法确认当前店铺 ShopId，已阻止跨店读取 Bot 回复来源。";
                return;
            }
            ShopContext shop;
            try { shop = KnowledgeCenterV2Context.RequireExactShop(_seller, _shopKey); }
            catch (Exception ex)
            {
                _sourceStatus.Text = "无法恢复当前店铺身份：" + ex.Message;
                return;
            }
            _sourcesLoading = true;
            _sourceStatus.Text = "正在读取 Bot 回复来源…";
            Task.Run(() =>
            {
                using (ShopSettingsScope.Enter(shop))
                    return BotConversationHistoryStore.LoadRecentBySeller(_shopKey, _seller, 2000);
            })
                .ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
                {
                    _sourcesLoading = false;
                    if (t.IsFaulted)
                    {
                        _sourceStatus.Text = "读取失败：" + t.Exception.GetBaseException().Message;
                        return;
                    }
                    _sourceAll = t.Result ?? new List<BotConversationHistoryEntity>();
                    FilterSources();
                    if (!string.IsNullOrWhiteSpace(_pendingSourceRecordId))
                    {
                        var recordId = _pendingSourceRecordId;
                        var exact = _sourceView.FirstOrDefault(x =>
                            string.Equals(x.Entity.EntityId, recordId, StringComparison.Ordinal));
                        _pendingSourceRecordId = string.Empty;
                        if (exact != null)
                        {
                            _sourceGrid.SelectedItem = exact;
                            _sourceGrid.ScrollIntoView(exact);
                            _sourceStatus.Text = "已定位到这条Bot消息的唯一来源记录，可在右侧修改来源标签。";
                        }
                        else
                        {
                            _sourceStatus.Text = "该消息的唯一来源记录未找到或超出90天保留期限，"
                                + "不能自动选择另一条内容相似的消息。";
                        }
                    }
                    else
                    {
                        _sourceStatus.Text = "已加载 " + _sourceAll.Count
                            + " 条已发送/回显记录；历史保留期限为 90 天。";
                    }
                })));
        }

        private void FilterSources()
        {
            if (_sourceView == null) return;
            var query = ((_sourceSearch == null ? string.Empty : _sourceSearch.Text) + " " + _globalSearch).Trim();
            _sourceView.Clear();
            foreach (var entity in (_sourceAll ?? new List<BotConversationHistoryEntity>())
                .Where(x => MatchesSource(x, query))
                .Take(2000))
            {
                _sourceView.Add(new BotReplySourceRow(entity));
            }
            UpdateSourceActions();
        }

        private void UpdateSourceActions()
        {
            var hasSelection = _selectedSource != null;
            var canCorrect = hasSelection && IsSentBotReply(_selectedSource);
            if (_saveSourceButton != null)
                _saveSourceButton.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;
            if (_findSourceButton != null)
                _findSourceButton.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;
            if (_correctSourceButton != null)
            {
                _correctSourceButton.Visibility = canCorrect ? Visibility.Visible : Visibility.Collapsed;
                _correctSourceButton.IsEnabled = canCorrect;
            }
        }

        private static bool MatchesSource(BotConversationHistoryEntity x, string query)
        {
            if (x == null) return false;
            if (string.IsNullOrWhiteSpace(query)) return true;
            var haystack = string.Join(" ", new[]
            {
                x.Buyer, x.Question, x.Answer, x.AnswerSource, x.StatusText, x.StatusDetail
            });
            return query.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .All(term => haystack.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private void LoadSourceEditor(BotConversationHistoryEntity entity)
        {
            _sourceQuestion.Text = entity == null ? string.Empty : entity.Question ?? string.Empty;
            _sourceAnswer.Text = entity == null ? string.Empty : entity.Answer ?? string.Empty;
            _sourceEditor.Text = entity == null ? string.Empty : entity.AnswerSource ?? string.Empty;
            if (_sourceStatus != null && entity != null)
                _sourceStatus.Text = "已选择 " + entity.Buyer + " 的回复记录；修改来源仅调整本地溯源元数据，不会编辑或重发买家已收到的消息。";
        }

        private void SaveSource()
        {
            if (_selectedSource == null)
            {
                MessageBox.Show(_owner, "请先选择一条 Bot 回复记录。", "Bot回复管理", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var source = (_sourceEditor.Text ?? string.Empty).Trim();
            if (source.Length == 0)
            {
                MessageBox.Show(_owner, "来源不能为空。未知来源请明确填写“来源未记录（需人工补录）”。", "Bot回复管理", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!BotConversationHistoryStore.UpdateAnswerSource(
                _shopKey, _seller, _selectedSource.EntityId, source))
            {
                MessageBox.Show(_owner, "来源保存失败，请刷新后重试。", "Bot回复管理", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            // Only the selected transport message is corrected. Future answers
            // must use their own generation evidence instead of this manual label.
            _selectedSource.AnswerSource = source;
            _sourceStatus.Text = "来源已保存至当前消息；其他消息与后续回复不受影响。";
            FilterSources();
        }

        private static DataGridRow FindSourceRow(DependencyObject target)
        {
            while (target != null && !(target is DataGridRow))
                target = VisualTreeHelper.GetParent(target);
            return target as DataGridRow;
        }

        private static bool IsSentBotReply(BotConversationHistoryEntity entity)
        {
            return entity != null && !string.IsNullOrWhiteSpace(entity.EntityId)
                && !string.IsNullOrWhiteSpace(entity.Answer)
                && (string.Equals(entity.StatusKind, "sent", StringComparison.OrdinalIgnoreCase)
                    || entity.EntityId.StartsWith("bot-echo-", StringComparison.Ordinal));
        }

        private void CorrectSelectedReplyAsDirect()
        {
            var selected = _sourceGrid.SelectedItem as BotReplySourceRow;
            var entity = selected == null ? null : selected.Entity;
            if (!IsSentBotReply(entity) || string.IsNullOrWhiteSpace(_seller))
            {
                MessageBox.Show(_owner, "只能选中当前店铺已发送或回显的 Bot 回复后进行直答纠正。",
                    "修改 Bot 回复", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            // The source record is immutable evidence, not the future answer.
            // A picture/link placeholder must never become a global direct rule.
            string completeQuestion, reviewedAnswer;
            if (!BotReplyDirectReviewWindow.Edit(_owner, entity, out completeQuestion, out reviewedAnswer))
                return;
            if (!BotReplyDirectReviewWindow.IsStandaloneQuestion(completeQuestion))
            {
                MessageBox.Show(_owner, "请填写独立、完整的买家问题，明确商品或业务场景。"
                    + "不能使用 [图片]、[链接] 或“这个可以吗”等上下文占位问题建立通用直答。",
                    "不能建立无条件直答", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            // Historical transport messages and their provenance remain
            // immutable evidence; only future knowledge answers are corrected.
            string outcome = string.Empty, id = string.Empty;
            bool saved;
            try
            {
                var shop = ShopContextLocator.ResolveRuntimeByShopId(_shopKey);
                using (ShopSettingsScope.Enter(shop))
                    saved = KnowledgeEngineV2Repository.TrySaveReviewedDirectAnswer(
                        _seller, completeQuestion, reviewedAnswer, entity.EntityId, out outcome, out id);
            }
            catch (Exception ex)
            {
                outcome = "无法确认本店 ShopId：" + ex.Message;
                saved = false;
            }
            if (!saved)
            {
                MessageBox.Show(_owner, outcome, "保存直答失败",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                _sourceStatus.Text = "直答未更新：" + outcome;
                return;
            }
            _sourceStatus.Text = "已立即启用本店直答：" + completeQuestion
                + "（知识ID：" + id + "）；历史已发送消息保持不变。";
            MessageBox.Show(_owner, outcome
                + "\n\n该直答仅匹配完整独立的问题，图片识别、订单状态及业务安全规则仍优先判断。"
                + "\n当前历史 Bot 回复原文不变，也不会重新发送旧消息。",
                "直答已保存", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void SearchKnowledgeFromSelected()
        {
            if (_selectedSource == null)
            {
                MessageBox.Show(_owner, "请先选择一条 Bot 回复记录。", "Bot回复管理", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            OpenKnowledgeSearch(_selectedSource.Question, _selectedSource.Answer);
        }

        private void RefreshPresets()
        {
            if (!_presetManagerOnly) return;
            _presetCatalogLoaded = false;
            if (string.IsNullOrWhiteSpace(_seller) || string.IsNullOrWhiteSpace(_shopKey))
            {
                _presetStatus.Text = "当前未识别店铺，固定话术只读。";
                return;
            }
            try
            {
                var shop = KnowledgeCenterV2Context.RequireExactShop(_seller, _shopKey);
                using (ShopSettingsScope.Enter(shop))
                    _presets = BotReplyPresetService.GetPresets(shop.SellerNick, true);
                _presetCatalogLoaded = true;
                FilterPresets();
                if (!string.IsNullOrWhiteSpace(_pinnedPresetId))
                {
                    var pinned = _presetView.FirstOrDefault(x =>
                        string.Equals(x.Id, _pinnedPresetId, StringComparison.Ordinal));
                    if (pinned != null)
                    {
                        _presetGrid.SelectedItem = pinned;
                        _presetGrid.ScrollIntoView(pinned);
                        LoadPresetEditor(pinned);
                    }
                }
                _presetStatus.Text = "已加载 " + _presets.Count + " 条店铺内置话术；更改只影响后续新消息。";
            }
            catch (Exception ex)
            {
                _presetCatalogLoaded = false;
                _presetStatus.Text = "读取失败，已禁止修改，刷新后重试：" + ex.Message;
            }
        }

        private void FilterPresets()
        {
            if (!_presetManagerOnly || _presetGrid == null) return;
            var keep = _selectedPreset;
            var keepId = keep == null ? string.Empty : (keep.Id ?? string.Empty);
            if (!_isPresetDraft && keepId.Length > 0)
            {
                keep = (_presets ?? new List<BotReplyPreset>())
                    .FirstOrDefault(x => x != null && string.Equals(x.Id, keepId, StringComparison.Ordinal));
                if (keep == null)
                {
                    // A refresh proved that another operation removed this preset.
                    // Do not let a stale editor silently recreate it on the next save.
                    _selectedPreset = null;
                    _isPresetDraft = false;
                    keepId = string.Empty;
                    _presetName.Text = _presetText.Text = _presetTrigger.Text = _presetDescription.Text = string.Empty;
                    _presetEnabled.IsChecked = false;
                }
            }

            var query = ((_presetSearch == null ? string.Empty : _presetSearch.Text) + " " + _globalSearch).Trim();
            var filtered = (_presets ?? new List<BotReplyPreset>())
                .Where(x => string.IsNullOrWhiteSpace(query)
                    || (x.Name + " " + x.Text + " " + x.Trigger + " " + x.Description).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();
            _suppressPresetSelectionChanged = true;
            try
            {
                _presetView.Clear();
                foreach (var item in filtered) _presetView.Add(item);
                var visible = keepId.Length == 0 ? null : _presetView.FirstOrDefault(x =>
                    string.Equals(x.Id, keepId, StringComparison.Ordinal));
                _presetGrid.SelectedItem = visible;
                // Filtering must not clear the editor's identity or turn an edit into
                // an accidental new preset when the selected row is temporarily hidden.
                _selectedPreset = keep;
                if (_deletePresetButton != null)
                    _deletePresetButton.IsEnabled = visible != null && keep != null && !_isPresetDraft;
            }
            finally { _suppressPresetSelectionChanged = false; }
        }

        private bool CanEditPresetCatalog()
        {
            if (_presetManagerOnly && _presetCatalogLoaded) return true;
            if (_presetStatus != null) _presetStatus.Text = "话术配置尚未成功读取，请刷新后重试。";
            return false;
        }

        private void NewPreset()
        {
            if (!CanEditPresetCatalog()) return;
            _selectedPreset = new BotReplyPreset
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = string.Empty,
                Text = string.Empty,
                Trigger = "买家消息包含商品链接",
                Description = string.Empty,
                Enabled = true,
                UpdatedAt = DateTime.Now
            };
            _isPresetDraft = true;
            _suppressPresetSelectionChanged = true;
            try { _presetGrid.SelectedItem = null; }
            finally { _suppressPresetSelectionChanged = false; }
            if (_deletePresetButton != null) _deletePresetButton.IsEnabled = false;
            LoadPresetEditor(_selectedPreset);
            _presetName.Focus();
            _presetStatus.Text = "正在新增话术；填写名称和内容后点击“保存话术”。";
        }

        private void LoadPresetEditor(BotReplyPreset item)
        {
            if (item == null) return;
            _presetName.Text = item.Name ?? string.Empty;
            _presetText.Text = item.Text ?? string.Empty;
            _presetTrigger.Text = item.Trigger ?? string.Empty;
            _presetDescription.Text = item.Description ?? string.Empty;
            _presetEnabled.IsChecked = item.Enabled;
        }

        private void SavePreset()
        {
            if (!CanEditPresetCatalog()) return;
            if (string.IsNullOrWhiteSpace(_seller))
            {
                MessageBox.Show(_owner, "未识别当前店铺，不能保存店铺级固定话术。", "Bot回复管理", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (string.IsNullOrWhiteSpace(_presetName.Text) || string.IsNullOrWhiteSpace(_presetText.Text))
            {
                MessageBox.Show(_owner, "话术名称和话术内容不能为空。", "Bot回复管理", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            // The grid selection handler clears _selectedPreset during RefreshPresets.
            // Capture the ID before refreshing, never dereference the mutable selected
            // field after DataGrid.ItemsSource or SelectionChanged changes it.
            var editing = _selectedPreset;
            if (editing == null && !_isPresetDraft)
            {
                MessageBox.Show(_owner, "请先选择一条现有话术，或点击“新增话术”后再保存。", "Bot回复管理",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var id = editing == null || string.IsNullOrWhiteSpace(editing.Id)
                ? Guid.NewGuid().ToString("N") : editing.Id;
            var updated = new BotReplyPreset
            {
                Id = id,
                Name = _presetName.Text.Trim(),
                Text = _presetText.Text.Trim(),
                Trigger = string.IsNullOrWhiteSpace(_presetTrigger.Text)
                    ? "买家消息包含商品链接" : _presetTrigger.Text.Trim(),
                Description = (_presetDescription.Text ?? string.Empty).Trim(),
                Enabled = _presetEnabled.IsChecked == true,
                UpdatedAt = DateTime.Now
            };
            var candidate = _presets.Where(x => !string.Equals(x.Id, id, StringComparison.Ordinal))
                .Concat(new[] { updated }).ToList();
            try
            {
                // Validate/persist first; do not mutate the visible catalog on failure.
                var shop = KnowledgeCenterV2Context.RequireExactShop(_seller, _shopKey);
                using (ShopSettingsScope.Enter(shop))
                    BotReplyPresetService.SavePresets(shop.SellerNick, candidate, _presets);
                // Keep the committed catalog as the recovery baseline even if the
                // immediate readback refresh is temporarily unavailable.
                _presets = candidate;
                _selectedPreset = updated;
                _isPresetDraft = false;
                _pinnedPresetId = id;
                FilterPresets();
                RefreshPresets();
                var restored = _presetView.FirstOrDefault(x => x.Id == id);
                if (restored != null)
                {
                    _presetGrid.SelectedItem = restored;
                    _presetGrid.ScrollIntoView(restored);
                    _selectedPreset = restored;
                }
                if (_presetCatalogLoaded)
                    _presetStatus.Text = "保存成功，新请求立即使用最新配置；历史消息不会被修改。";
            }
            catch (Exception ex)
            {
                _presetStatus.Text = "保存失败：" + ex.Message;
                MessageBox.Show(_owner, "保存话术失败：" + ex.Message, "Bot回复管理", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void DeletePreset()
        {
            if (!CanEditPresetCatalog()) return;
            if (_selectedPreset == null || _presetGrid.SelectedItem == null
                || !string.Equals((_presetGrid.SelectedItem as BotReplyPreset)?.Id, _selectedPreset.Id, StringComparison.Ordinal))
            {
                MessageBox.Show(_owner, "请先在当前列表中选择一条话术。", "Bot回复管理", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (MessageBox.Show(_owner, "确定删除话术“" + _selectedPreset.Name + "”？已发送消息不会受影响。",
                "删除内置话术", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var deletingId = _selectedPreset.Id;
            var candidate = _presets
                .Where(x => x != null && !string.Equals(x.Id, deletingId, StringComparison.Ordinal))
                .ToList();
            try
            {
                // Persist the candidate catalog before changing the in-memory list.
                // If storage fails, the selected preset and visible editor must remain
                // intact so a later save cannot accidentally commit a failed deletion.
                var shop = KnowledgeCenterV2Context.RequireExactShop(_seller, _shopKey);
                using (ShopSettingsScope.Enter(shop))
                    BotReplyPresetService.SavePresets(shop.SellerNick, candidate, _presets);
                _presets = candidate;
                _selectedPreset = null;
                _isPresetDraft = false;
                if (string.Equals(_pinnedPresetId, deletingId, StringComparison.Ordinal))
                    _pinnedPresetId = string.Empty;
                FilterPresets();
                RefreshPresets();
                _presetName.Text = _presetText.Text = _presetTrigger.Text = _presetDescription.Text = string.Empty;
                _presetEnabled.IsChecked = false;
                if (_presetCatalogLoaded)
                    _presetStatus.Text = "话术已删除。新消息不再使用此话术。";
            }
            catch (Exception ex)
            {
                _presetStatus.Text = "删除失败：" + ex.Message;
                MessageBox.Show(_owner, "删除话术失败：" + ex.Message, "Bot回复管理", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void SearchKnowledge()
        {
            var question = (_kbQuestion.Text ?? string.Empty).Trim();
            var answer = (_kbReply.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(_seller))
            {
                _kbStatus.Text = "当前未识别店铺，不能检索店铺级 Knowledge Center V2。";
                return;
            }
            if (question.Length == 0 && answer.Length == 0)
            {
                _kbStatus.Text = "请粘贴一条 Bot 回复，或同时提供买家问题。";
                return;
            }
            _kbStatus.Text = "正在检索 Knowledge Center V2…";
            _knowledgeView.Clear();
            Task.Run(() => RankKnowledge(_seller, question, answer))
                .ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (t.IsFaulted)
                    {
                        _kbStatus.Text = "检索失败：" + t.Exception.GetBaseException().Message;
                        return;
                    }
                    _knowledgeView.Clear();
                    foreach (var item in t.Result) _knowledgeView.Add(item);
                    ApplyKnowledgeResultFilter();
                    _kbStatus.Text = "检索完成，共 " + _knowledgeView.Count
                        + " 个候选。优先查看匹配度高、问题标题与买家问题相符的记录；本操作不会自动修改知识。";
                    if (_kbGrid.Items.Count > 0) _kbGrid.SelectedIndex = 0;
                })));
        }

        private void ApplyKnowledgeResultFilter()
        {
            if (_kbGrid == null) return;
            var query = (_kbSearch == null ? string.Empty : _kbSearch.Text ?? string.Empty).Trim();
            var view = System.Windows.Data.CollectionViewSource.GetDefaultView(_knowledgeView);
            if (view == null) return;
            view.Filter = value =>
            {
                var item = value as BotReplyKnowledgeResult;
                if (item == null || item.Record == null) return false;
                if (query.Length == 0) return true;
                var record = item.Record;
                var haystack = string.Join(" ", new[]
                {
                    record.Title, record.Subject, record.Predicate, record.Answer,
                    record.ShortAnswer, record.SourceType, item.Reason, item.Score.ToString("0.000")
                });
                return haystack.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            };
            view.Refresh();
        }

        private static List<BotReplyKnowledgeResult> RankKnowledge(string seller, string question, string answer)
        {
            var records = KnowledgeEngineV2Repository.LoadAll(seller);
            return records.Where(x => x != null && x.Enabled
                    && !string.Equals(x.Status, "deleted", StringComparison.OrdinalIgnoreCase)
                    && !KnowledgeV2AuthorityPolicy.IsCandidate(x)
                    && !string.IsNullOrWhiteSpace(x.Title))
                .Select(record =>
                {
                    var titleFields = string.Join(" ", new[]
                    {
                        record.Title, record.Subject, record.Predicate,
                        string.Join(" ", record.Aliases ?? new List<string>()),
                        string.Join(" ", record.Entities ?? new List<string>()),
                        string.Join(" ", record.Conditions ?? new List<string>())
                    });
                    var answerFields = (record.Answer ?? string.Empty) + " " + (record.ShortAnswer ?? string.Empty);
                    var answerScore = Similarity(answer, answerFields);
                    var questionScore = Similarity(question, titleFields);
                    var answerToQuestionScore = Similarity(answer, titleFields);
                    var score = answer.Length == 0
                        ? questionScore
                        : Math.Max(answerScore * 0.68 + questionScore * 0.32,
                            Math.Max(answerScore * 0.78 + answerToQuestionScore * 0.22, questionScore * 0.72));
                    var reason = "答案匹配 " + answerScore.ToString("0.00")
                        + "；问题匹配 " + questionScore.ToString("0.00")
                        + "；回复与标题匹配 " + answerToQuestionScore.ToString("0.00");
                    return new BotReplyKnowledgeResult { Record = record, Score = score, Reason = reason };
                })
                .Where(x => x.Score >= 0.25)
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.Record.Confidence)
                .Take(100)
                .ToList();
        }

        private static double Similarity(string query, string target)
        {
            var left = NormalizeSearch(query);
            var right = NormalizeSearch(target);
            if (left.Length == 0 || right.Length == 0) return 0;
            if (string.Equals(left, right, StringComparison.Ordinal)) return 1.0;
            if (left.Length >= 3 && right.IndexOf(left, StringComparison.Ordinal) >= 0) return 0.98;
            if (right.Length >= 3 && left.IndexOf(right, StringComparison.Ordinal) >= 0)
                return Math.Min(0.92, 0.70 + (double)right.Length / Math.Max(1, left.Length) * 0.22);

            var leftGrams = CharacterGrams(left);
            var rightGrams = CharacterGrams(right);
            if (leftGrams.Count == 0 || rightGrams.Count == 0) return 0;
            var intersection = leftGrams.Count(x => rightGrams.Contains(x));
            var dice = (2.0 * intersection) / (leftGrams.Count + rightGrams.Count);
            return Math.Max(0, Math.Min(0.90, dice));
        }

        private static HashSet<string> CharacterGrams(string text)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(text)) return result;
            if (text.Length == 1) { result.Add(text); return result; }
            for (var i = 0; i < text.Length - 1; i++)
                result.Add(text.Substring(i, 2));
            return result;
        }

        private static string NormalizeSearch(string text)
        {
            text = (text ?? string.Empty).Trim().ToLowerInvariant();
            return Regex.Replace(text, @"[\s\p{P}\p{S}]+", string.Empty);
        }

        private static Button Button(string text, double width)
        {
            return KnowledgeV2ControlStyle.Button(text, width);
        }

        private static TextBlock Label(string text)
        {
            return new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 7, 0, 3) };
        }

        private static DataGridTextColumn Col(string header, string path, double width)
        {
            return new DataGridTextColumn
            {
                Header = header,
                Binding = new Binding(path),
                Width = width,
                IsReadOnly = true
            };
        }

        private sealed class BotReplySourceRow
        {
            public BotConversationHistoryEntity Entity { get; private set; }
            public string Time { get; private set; }
            public string Buyer { get { return Entity.Buyer ?? string.Empty; } }
            public string Status { get { return Entity.StatusKind ?? string.Empty; } }
            public string QuestionPreview { get { return Clip(Entity.Question, 72); } }
            public string AnswerPreview { get { return Clip(Entity.Answer, 100); } }
            public string Source { get { return Entity.AnswerSource ?? string.Empty; } }

            public BotReplySourceRow(BotConversationHistoryEntity entity)
            {
                Entity = entity;
                DateTime time;
                try { time = entity.CreatedAtTicks > 0 ? new DateTime(entity.CreatedAtTicks) : DateTime.MinValue; }
                catch { time = DateTime.MinValue; }
                Time = time == DateTime.MinValue ? "时间未记录" : time.ToString("yyyy-MM-dd HH:mm:ss.fff");
            }

            private static string Clip(string value, int max)
            {
                value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
                return value.Length <= max ? value : value.Substring(0, max) + "…";
            }
        }

        private sealed class BotReplyKnowledgeResult
        {
            public KnowledgeV2Record Record { get; set; }
            public double Score { get; set; }
            public string ScoreText { get { return (Score * 100).ToString("0.0") + "%"; } }
            public string Title { get { return Record == null ? string.Empty : Record.Title ?? string.Empty; } }
            public string Type { get { return Record == null ? string.Empty : Record.Type ?? string.Empty; } }
            public string Status { get { return Record == null ? string.Empty : Record.Status ?? string.Empty; } }
            public string AnswerPreview
            {
                get
                {
                    var value = Record == null ? string.Empty : Record.Answer ?? string.Empty;
                    value = value.Replace("\r", " ").Replace("\n", " ").Trim();
                    return value.Length <= 130 ? value : value.Substring(0, 130) + "…";
                }
            }
            public string Reason { get; set; }
        }
    }

    internal static class BotReplyDirectReviewWindow
    {
        internal static bool IsStandaloneQuestion(string question)
        {
            question = (question ?? string.Empty).Trim();
            if (question.Length < 5 || question.Length > 500) return false;
            // A redacted image/link or one-line conversational shorthand is not
            // sufficient to create a globally applicable exact-match response.
            if (question == "[图片]" || question == "[链接]"
                || question.StartsWith("[图片]", StringComparison.Ordinal)
                || question.StartsWith("[链接]", StringComparison.Ordinal)
                || KnowledgeEngineV2Semantics.IsContextDependent(question)
                || KnowledgeEngineV2Semantics.IsHighRisk(question))
                return false;
            return true;
        }

        public static bool Edit(Window owner, BotConversationHistoryEntity source,
            out string question, out string answer)
        {
            question = null; answer = null;
            if (source == null) return false;
            var dialog = new Window
            {
                Title = "修改 Bot 回复 · 人工审核后立即设为直答",
                Width = 770, Height = 620, MinWidth = 560, MinHeight = 510,
                WindowStartupLocation = owner == null
                    ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false
            };
            if (owner != null) dialog.Owner = owner;
            var content = new DockPanel { Margin = new Thickness(14) };
            var note = new TextBlock
            {
                Text = "将纠正后的答案保存为当前店铺的最高优先人工审核直答。"
                    + "下次匹配到完整独立的相同问题时优先使用；不会更改或重发历史消息。"
                    + "如果原消息为图片/链接，请把图片或商品场景转写为准确、独立的文字问题，"
                    + "否则不得设为无条件直答。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10),
                Foreground = Brushes.DimGray
            };
            DockPanel.SetDock(note, Dock.Top); content.Children.Add(note);
            var footer = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 10, 0, 0)
            };
            var save = KnowledgeV2ControlStyle.Button("确认并立即设为直答", 165);
            save.Margin = new Thickness(0, 0, 9, 0);
            var cancel = KnowledgeV2ControlStyle.Button("取消", 85);
            cancel.Margin = new Thickness(0);
            footer.Children.Add(save); footer.Children.Add(cancel);
            DockPanel.SetDock(footer, Dock.Bottom); content.Children.Add(footer);

            var editor = new Grid();
            editor.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            editor.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            editor.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            editor.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            editor.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            editor.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.35, GridUnitType.Star) });
            editor.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var oldQuestion = new TextBlock
            {
                Text = "原买家消息（只读）：" + (source.Question ?? ""),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 9)
            };
            Grid.SetRow(oldQuestion, 0); editor.Children.Add(oldQuestion);
            var questionLabel = new TextBlock
            {
                Text = "完整独立的匹配问题（可修改）",
                FontWeight = FontWeights.SemiBold
            };
            Grid.SetRow(questionLabel, 1); editor.Children.Add(questionLabel);
            var questionInput = new TextBox
            {
                Text = source.Question ?? string.Empty, AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MinHeight = 66, Margin = new Thickness(0, 5, 0, 10)
            };
            Grid.SetRow(questionInput, 3); editor.Children.Add(questionInput);
            var questionHint = new TextBlock
            {
                Text = "例如：投影仪 A 型号是否支持某应用？（不要只写 [图片]）",
                Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap
            };
            Grid.SetRow(questionHint, 2); editor.Children.Add(questionHint);
            var answerLabel = new TextBlock
            {
                Text = "纠正后的 Bot 直答（初始值为当时实际发送内容）",
                FontWeight = FontWeights.SemiBold
            };
            Grid.SetRow(answerLabel, 4); editor.Children.Add(answerLabel);
            var answerInput = new TextBox
            {
                Text = source.Answer ?? string.Empty, AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MinHeight = 125, Margin = new Thickness(0, 5, 0, 5)
            };
            Grid.SetRow(answerInput, 5); editor.Children.Add(answerInput);
            var warning = new TextBlock
            {
                Text = "请确认商品事实和答案准确性。历史回复、来源记录与实际发送日志不会改写。",
                Foreground = Brushes.DarkOrange, TextWrapping = TextWrapping.Wrap
            };
            Grid.SetRow(warning, 6); editor.Children.Add(warning);
            content.Children.Add(editor);
            string approvedQuestion = null;
            string approvedAnswer = null;
            cancel.Click += delegate { dialog.DialogResult = false; };
            save.Click += delegate
            {
                var q = (questionInput.Text ?? "").Trim();
                var a = (answerInput.Text ?? "").Trim();
                if (!IsStandaloneQuestion(q) || a.Length < 2 || a.Length > 4000)
                {
                    MessageBox.Show(dialog,
                        "请填写完整独立的问题（5～500 字）与明确答案（2～4000 字）。"
                        + "图片/链接占位符或依赖上下文的短句不能直接成为无条件直答。",
                        "直答校验失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (MessageBox.Show(dialog,
                    "确认在当前店铺立即启用以下直答？\n\n问题：" + q
                        + "\n\n新答案：" + a
                        + "\n\n注意：保存后影响后续符合匹配条件的真实买家消息，"
                        + "不重发、不修改任何历史消息。",
                    "最终确认 · 启用生产直答",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
                approvedQuestion = q;
                approvedAnswer = a;
                dialog.DialogResult = true;
            };
            dialog.Content = content;
            var confirmed = dialog.ShowDialog() == true;
            if (confirmed)
            {
                question = approvedQuestion;
                answer = approvedAnswer;
            }
            return confirmed;
        }
    }

    internal static class BotReplySourceEditorWindow
    {
        public static string Edit(Window owner, string current)
        {
            var window = new Window
            {
                Title = "编辑 Bot 消息来源",
                Width = 560,
                Height = 300,
                MinWidth = 480,
                MinHeight = 250,
                ResizeMode = ResizeMode.CanResize,
                WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
            };
            if (owner != null) window.Owner = owner;
            var root = new Grid { Margin = new Thickness(14) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.Children.Add(new TextBlock
            {
                Text = "填写真实的生成来源或明确的待核实说明。此操作只修改本地来源元数据，不会修改已发送给买家的消息。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            });
            var editor = new TextBox
            {
                Text = current ?? string.Empty,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(0, 0, 0, 10)
            };
            KnowledgeV2ControlStyle.ApplyTextBox(editor);
            Grid.SetRow(editor, 1); root.Children.Add(editor);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var save = KnowledgeV2ControlStyle.Button("保存来源", 90);
            var cancel = KnowledgeV2ControlStyle.Button("取消", 80);
            cancel.Margin = new Thickness(0);
            save.Click += delegate
            {
                if (string.IsNullOrWhiteSpace(editor.Text))
                {
                    MessageBox.Show(window, "来源不能为空。", "来源管理", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                window.DialogResult = true;
            };
            cancel.Click += delegate { window.DialogResult = false; };
            buttons.Children.Add(save); buttons.Children.Add(cancel);
            Grid.SetRow(buttons, 2); root.Children.Add(buttons);
            window.Content = root;
            return window.ShowDialog() == true ? (editor.Text ?? string.Empty).Trim() : null;
        }
    }
}
