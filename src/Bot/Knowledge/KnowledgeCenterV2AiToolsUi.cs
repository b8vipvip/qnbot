using Bot.ChromeNs;
using Bot.ShopScope;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace Bot.Knowledge
{
    internal sealed class KnowledgeV2SmartImportPage : UserControl, IKnowledgeV2Refreshable
    {
        private readonly Window _owner;
        private readonly string _seller;
        private readonly string _shopKey;
        private TextBox _text;
        private TextBox _timeout;
        private TextBlock _summary;
        private TextBlock _status;
        private ListBox _media;
        private TextBox _mediaSearch;
        private Button _start;
        private Button _cancel;
        private ClipboardKnowledgeData _data;
        private CancellationTokenSource _cts;
        private SmartImportCancelSource _cancelSource;

        public KnowledgeV2SmartImportPage(Window owner, string seller, string shopKey)
        {
            _owner = owner;
            _seller = seller ?? string.Empty;
            _shopKey = (shopKey ?? string.Empty).Trim();
            _data = new ClipboardKnowledgeData();
            Build();
            PreviewKeyDown += OnKeyDown;
            Unloaded += delegate
            {
                if (_cts == null) return;
                _cancelSource = SmartImportCancelSource.WindowClosed;
                _cts.Cancel();
            };
        }

        public void RefreshView()
        {
            RefreshSummary();
        }

        private void Build()
        {
            var root = new DockPanel { Margin = new Thickness(12) };
            Content = root;

            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            header.Children.Add(new TextBlock
            {
                Text = "智能导入",
                FontSize = 20,
                FontWeight = FontWeights.SemiBold
            });
            header.Children.Add(new TextBlock
            {
                Text = "将文字和图片整理为 Knowledge V2 结构化记录，按当前 ShopId 去重并写入 V2 SQLite。只接受 V2 records 格式，不读取旧版知识数据。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.DimGray,
                Margin = new Thickness(0, 4, 0, 0)
            });
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            var buttons = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            var read = Button("从剪贴板读取", 120);
            read.Click += delegate { ReadClipboard(); };
            var clear = Button("清空", 70);
            clear.Click += delegate { Clear(); };
            buttons.Children.Add(read);
            buttons.Children.Add(clear);
            buttons.Children.Add(new TextBlock
            {
                Text = "AI分析超时：",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 2, 0)
            });
            _timeout = new TextBox
            {
                Width = 58,
                Height = 32,
                Text = BotFeatureStore.GetSmartImportTimeoutSeconds().ToString()
            };
            KnowledgeV2ControlStyle.ApplyTextBox(_timeout);
            buttons.Children.Add(_timeout);
            buttons.Children.Add(new TextBlock
            {
                Text = " 秒",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 8, 0)
            });
            _start = Button("开始智能导入", 130);
            _start.Click += async delegate { await StartImport(); };
            buttons.Children.Add(_start);
            _cancel = Button("取消", 70);
            _cancel.IsEnabled = false;
            _cancel.Click += delegate
            {
                _cancelSource = SmartImportCancelSource.UserCancel;
                if (_cts != null) _cts.Cancel();
            };
            buttons.Children.Add(_cancel);
            DockPanel.SetDock(buttons, Dock.Top);
            root.Children.Add(buttons);

            _summary = new TextBlock
            {
                Text = "已识别：文字：0 字，图片：0 张，视频：0 个",
                Margin = new Thickness(0, 0, 0, 8),
                FontWeight = FontWeights.Bold
            };
            DockPanel.SetDock(_summary, Dock.Top);
            root.Children.Add(_summary);

            _status = new TextBlock
            {
                Foreground = Brushes.RoyalBlue,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0)
            };
            DockPanel.SetDock(_status, Dock.Bottom);
            root.Children.Add(_status);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.Children.Add(grid);

            _text = new TextBox
            {
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 12,
                Padding = new Thickness(7, 5, 7, 5),
                AllowDrop = true
            };
            KnowledgeV2ControlStyle.ApplyTextBox(_text);
            _text.TextChanged += delegate { RefreshSummary(); };
            Grid.SetColumn(_text, 0);
            grid.Children.Add(_text);

            var side = new DockPanel { Margin = new Thickness(10, 0, 0, 0) };
            Grid.SetColumn(side, 1);
            grid.Children.Add(side);
            var sideTitle = new TextBlock
            {
                Text = "媒体列表（选中后可删除）",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 6)
            };
            DockPanel.SetDock(sideTitle, Dock.Top);
            side.Children.Add(sideTitle);
            var del = Button("删除选中媒体", 120);
            del.Click += delegate { DeleteSelected(); };
            DockPanel.SetDock(del, Dock.Bottom);
            side.Children.Add(del);
            _mediaSearch = new TextBox
            {
                Height = 30,
                Margin = new Thickness(0, 6, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "搜索待导入图片或视频文件名"
            };
            _mediaSearch.TextChanged += delegate { ApplyMediaSearch(); };
            DockPanel.SetDock(_mediaSearch, Dock.Top);
            side.Children.Add(_mediaSearch);
            _media = new ListBox { Margin = new Thickness(0, 6, 0, 8) };
            side.Children.Add(_media);
        }

        private static Button Button(string text, double width)
        {
            return KnowledgeV2ControlStyle.Button(text, width);
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && e.Key == Key.V)
            {
                ReadClipboard();
                e.Handled = true;
            }
        }

        private void ReadClipboard()
        {
            try
            {
                _status.Text = "正在读取剪贴板...";
                _data = KnowledgeClipboardParser.ReadClipboard();
                _text.Text = _data.Text;
                RefreshSummary();
                _status.Text = "剪贴板读取完成，尚未写入文本知识。";
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "读取剪贴板失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void Clear()
        {
            _data = new ClipboardKnowledgeData();
            _text.Clear();
            RefreshSummary();
            _status.Text = "已清空。";
        }

        private void RefreshSummary()
        {
            if (_data == null) _data = new ClipboardKnowledgeData();
            if (_text != null) _data.Text = _text.Text;
            if (_summary != null)
            {
                _summary.Text = string.Format("已识别：文字：{0:N0} 字，图片：{1} 张，视频：{2} 个",
                    (_data.Text ?? string.Empty).Length,
                    _data.Images == null ? 0 : _data.Images.Count,
                    _data.Videos == null ? 0 : _data.Videos.Count);
            }
            if (_media != null)
            {
                var list = new ObservableCollection<KnowledgeMediaItem>();
                if (_data.Images != null) foreach (var item in _data.Images) list.Add(item);
                if (_data.Videos != null) foreach (var item in _data.Videos) list.Add(item);
                _media.ItemsSource = list;
                ApplyMediaSearch();
            }
        }

        private void ApplyMediaSearch()
        {
            if (_media == null || _media.ItemsSource == null) return;
            var query = (_mediaSearch == null ? string.Empty : _mediaSearch.Text ?? string.Empty).Trim();
            var view = System.Windows.Data.CollectionViewSource.GetDefaultView(_media.ItemsSource);
            if (view == null) return;
            view.Filter = value =>
            {
                var item = value as KnowledgeMediaItem;
                if (item == null) return false;
                if (query.Length == 0) return true;
                return ((item.Name ?? string.Empty) + " " + (item.Source ?? string.Empty))
                    .IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            };
            view.Refresh();
        }

        private void DeleteSelected()
        {
            var item = _media == null ? null : _media.SelectedItem as KnowledgeMediaItem;
            if (item == null || _data == null) return;
            if (_data.Images != null) _data.Images.Remove(item);
            if (_data.Videos != null) _data.Videos.Remove(item);
            RefreshSummary();
        }

        private bool ConfirmSkipVideo()
        {
            var count = _data == null || _data.Videos == null ? 0 : _data.Videos.Count;
            return MessageBox.Show(
                "检测到 " + count + " 个视频文件。\n\n当前 AI 接口不支持直接视频理解。是否跳过视频，仅分析文字和图片并写入文本知识？",
                "检测到视频", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
        }

        private async Task StartImport()
        {
            RefreshSummary();
            if (string.IsNullOrWhiteSpace(_seller) || string.IsNullOrWhiteSpace(_shopKey))
            {
                MessageBox.Show("当前未识别店铺，不能执行智能导入。", "智能导入", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            int timeout;
            if (!int.TryParse(_timeout.Text, out timeout)) timeout = 600;
            timeout = KnowledgeAiService.ClampTimeout(timeout);
            _timeout.Text = timeout.ToString();
            BotFeatureStore.SaveSmartImportTimeoutSeconds(timeout);
            if (_data == null || !_data.HasAnalyzableContent)
            {
                MessageBox.Show("没有检测到可导入的文字、图片或媒体内容。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var service = new KnowledgeV2SmartImportService();
            if (_data.Videos != null && _data.Videos.Count > 0 && !service.SupportsDirectVideo && !ConfirmSkipVideo()) return;
            if (_cts != null)
            {
                _cancelSource = SmartImportCancelSource.ReplacedByNewTask;
                _cts.Cancel();
                _cts.Dispose();
            }
            _cts = new CancellationTokenSource();
            _cancelSource = SmartImportCancelSource.None;
            _start.IsEnabled = false;
            _cancel.IsEnabled = true;

            try
            {
                var result = await service.ImportAsync(_seller, _shopKey, _data, timeout, _cts.Token,
                    () => _cancelSource,
                    progressText => Dispatcher.Invoke(() => _status.Text = progressText));
                _status.Text = "智能导入完成，结果已写入 Knowledge Center V2。";
                var resultMessage = string.Format(
                    "文本知识智能导入成功\n\n本次分析：\n文字：{0:N0} 字\n图片：{1} 张\n跳过视频：{2} 个\n\nAI生成问答：{3} 条\n成功写入文本知识：{4} 条\n重复跳过：{5} 条",
                    result.TextChars, result.ImageCount, result.VideoSkipped, result.AiGenerated,
                    result.Added, result.DuplicateSkipped);
                if (result.UnsupportedImageSkipped > 0)
                    resultMessage += "\n\n有 " + result.UnsupportedImageSkipped + " 张图片因当前 AI 接口不支持图片理解而未参与分析。";
                resultMessage += "\n\n本次操作已经写入“AI优化记录”。";
                MessageBox.Show(resultMessage, "智能导入完成", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (SmartImportException ex)
            {
                if (ex.Source != SmartImportCancelSource.WindowClosed)
                    MessageBox.Show(ex.Message, "智能导入停止", MessageBoxButton.OK, MessageBoxImage.Warning);
                _status.Text = ex.Message;
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "智能导入失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                _status.Text = "导入失败：" + ex.Message;
            }
            finally
            {
                _start.IsEnabled = true;
                _cancel.IsEnabled = false;
                if (_cts != null)
                {
                    _cts.Dispose();
                    _cts = null;
                }
            }
        }
    }

    internal sealed class KnowledgeV2AiOptimizationHistoryPage : UserControl, IKnowledgeV2Refreshable, IKnowledgeV2Searchable
    {
        private sealed class HistoryItem
        {
            public string Time { get; set; }
            public string Type { get; set; }
            public string Target { get; set; }
            public string Summary { get; set; }
            public string Result { get; set; }
            public DateTime SortAt { get; set; }
        }

        private readonly string _seller;
        private readonly string _shopKey;
        private readonly DataGrid _grid;
        private readonly ComboBox _filter;
        private readonly ComboBox _resultFilter;
        private readonly TextBox _search;
        private readonly TextBlock _status;
        private List<KnowledgeV2GovernanceAuditEntry> _all = new List<KnowledgeV2GovernanceAuditEntry>();
        private List<ConversationSessionLearningReportView> _sessions = new List<ConversationSessionLearningReportView>();

        public KnowledgeV2AiOptimizationHistoryPage(Window owner, string seller, string shopKey = "")
        {
            _seller = (seller ?? string.Empty).Trim();
            _shopKey = string.IsNullOrWhiteSpace(shopKey)
                ? KnowledgeCenterV2Context.ResolveShopKey(owner, _seller)
                : shopKey.Trim();
            var root = new DockPanel { Margin = new Thickness(12) };
            Content = root;

            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            header.Children.Add(new TextBlock
            {
                Text = "优化记录",
                FontSize = 20,
                FontWeight = FontWeights.SemiBold
            });
            header.Children.Add(new TextBlock
            {
                Text = "汇总当前店铺 AI 优化、自动学习和人工添加/修订直答的历史，支持关键词与结果筛选。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.DimGray,
                Margin = new Thickness(0, 4, 0, 0)
            });
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            var tools = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            _filter = new ComboBox { Width = 150, Height = 32, Margin = new Thickness(0, 0, 8, 0), FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 12 };
            _filter.Items.Add("全部记录");
            _filter.Items.Add("AI优化");
            _filter.Items.Add("人工优化");
            _filter.Items.Add("智能导入");
            _filter.Items.Add("会话自动学习");
            _filter.SelectedIndex = 0;
            _filter.SelectionChanged += delegate { ApplyFilter(); };
            tools.Children.Add(_filter);
            _resultFilter = new ComboBox { Width = 108, Height = 32,
                Margin = new Thickness(0, 0, 8, 0), FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 12 };
            foreach (var item in new[] { "全部结果", "成功", "失败", "跳过", "进行中" })
                _resultFilter.Items.Add(item);
            _resultFilter.SelectedIndex = 0;
            _resultFilter.SelectionChanged += delegate { ApplyFilter(); };
            tools.Children.Add(_resultFilter);
            _search = new TextBox { Width = 270, Height = 32,
                Margin = new Thickness(0, 0, 8, 0),
                ToolTip = "可按问题、操作类别、记录内容、知识ID或结果关键字查询" };
            KnowledgeV2ControlStyle.ApplyTextBox(_search);
            _search.TextChanged += delegate { ApplyFilter(); };
            tools.Children.Add(_search);
            DockPanel.SetDock(tools, Dock.Top);
            root.Children.Add(tools);

            _status = new TextBlock { Foreground = Brushes.DimGray, Margin = new Thickness(0, 0, 0, 8) };
            DockPanel.SetDock(_status, Dock.Top);
            root.Children.Add(_status);

            _grid = new DataGrid
            {
                AutoGenerateColumns = false,
                IsReadOnly = true,
                CanUserAddRows = false,
                SelectionMode = DataGridSelectionMode.Single,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal
            };
            _grid.Columns.Add(new DataGridTextColumn { Header = "时间", Width = 145, Binding = new Binding("Time") });
            _grid.Columns.Add(new DataGridTextColumn { Header = "类型", Width = 110, Binding = new Binding("Type") });
            _grid.Columns.Add(new DataGridTextColumn { Header = "对象", Width = 180, Binding = new Binding("Target") });
            _grid.Columns.Add(new DataGridTextColumn { Header = "结果", Width = 70, Binding = new Binding("Result") });
            _grid.Columns.Add(new DataGridTextColumn { Header = "记录", Width = new DataGridLength(1, DataGridLengthUnitType.Star), Binding = new Binding("Summary") });
            root.Children.Add(_grid);

            KnowledgeV2PageLifecycle.LoadOnce(this, RefreshView);
        }

        public void RefreshView()
        {
            if (string.IsNullOrWhiteSpace(_seller) || string.IsNullOrWhiteSpace(_shopKey))
            {
                _all = new List<KnowledgeV2GovernanceAuditEntry>();
                _sessions = new List<ConversationSessionLearningReportView>();
                _grid.ItemsSource = null;
                _status.Text = "当前未确认店铺身份（ShopId），无法读取优化记录。";
                return;
            }
            try
            {
                var shop = ShopContextLocator.ResolveRuntimeByShopKey(_shopKey);
                var sellerMatches = string.Equals(shop.SellerNick, _seller, StringComparison.Ordinal)
                    || (shop.HasStableSellerId && string.IsNullOrWhiteSpace(shop.SellerNick));
                if (!sellerMatches && !shop.HasStableSellerId
                    && !string.IsNullOrWhiteSpace(shop.SellerNick))
                    sellerMatches = string.Equals(
                        ShopKeyGenerator.NormalizeFallbackNickname(shop.SellerNick),
                        ShopKeyGenerator.NormalizeFallbackNickname(_seller),
                        StringComparison.Ordinal);
                if (!sellerMatches)
                    throw new InvalidOperationException("卖家昵称与目标ShopId不匹配。");

                using (ShopSettingsScope.Enter(shop))
                {
                    _all = KnowledgeEngineV2GovernanceAuditService.GetEntries(_seller, 800)
                        .Where(IsOptimizationHistory)
                        .ToList();
                    _sessions = ConversationSessionLearningService.GetReportsForShop(
                        _shopKey, _seller, 1000);
                }
                ApplyFilter();
            }
            catch (Exception ex)
            {
                _all = new List<KnowledgeV2GovernanceAuditEntry>();
                _sessions = new List<ConversationSessionLearningReportView>();
                _grid.ItemsSource = null;
                _status.Text = "读取优化记录失败：" + ex.Message;
            }
        }

        public void ApplyGlobalSearch(string text)
        {
            _search.Text = text ?? string.Empty;
        }

        private void ApplyFilter()
        {
            if (_grid == null || _filter == null) return;
            var mode = _filter.SelectedItem as string ?? "全部记录";
            var resultMode = _resultFilter.SelectedItem as string ?? "全部结果";
            var query = (_search.Text ?? string.Empty).Trim();
            IEnumerable<KnowledgeV2GovernanceAuditEntry> source = _all;
            if (mode == "智能导入")
                source = source.Where(x => string.Equals(x.ActionType, "ai_smart_import",
                    StringComparison.OrdinalIgnoreCase));
            else if (mode == "AI优化")
                source = source.Where(x => IsAiAction(x.ActionType));
            else if (mode == "人工优化")
                source = source.Where(x => IsManualAction(x.ActionType));
            else if (mode == "会话自动学习")
                source = Enumerable.Empty<KnowledgeV2GovernanceAuditEntry>();

            var items = source.Select(x => new HistoryItem
            {
                Time = x.CreatedAtText,
                Type = ActionText(x.ActionType),
                Target = string.IsNullOrWhiteSpace(x.TargetTitle) ? x.KnowledgeId : x.TargetTitle,
                Summary = (x.Summary ?? string.Empty)
                    + (string.IsNullOrWhiteSpace(x.KnowledgeId) ? string.Empty : " [知识ID:" + x.KnowledgeId + "]"),
                Result = NormalizeResult(x.Result),
                SortAt = x.CreatedAt
            }).ToList();
            if (mode == "全部记录" || mode == "AI优化" || mode == "会话自动学习")
            {
                items.AddRange(_sessions.Select(x => new HistoryItem
                {
                    SortAt = x.CompletedAt != DateTime.MinValue ? x.CompletedAt : x.LastBuyerAt,
                    Time = (x.CompletedAt != DateTime.MinValue ? x.CompletedAt : x.LastBuyerAt)
                        .ToString("yyyy-MM-dd HH:mm:ss"),
                    Type = "会话自动学习",
                    Target = x.Buyer ?? "-",
                    Summary = (x.Summary ?? string.Empty) + " [应用 " + x.AppliedCount
                        + " / 跳过 " + x.SkippedCount + "] [覆盖：" + x.InputCoverageSummary + "] "
                        + (string.IsNullOrWhiteSpace(x.Error) ? string.Empty : "原因：" + x.Error),
                    Result = NormalizeResult(x.Status),
                }));
            }
            if (resultMode != "全部结果")
                items = items.Where(x => string.Equals(x.Result, resultMode,
                    StringComparison.OrdinalIgnoreCase)).ToList();
            if (query.Length > 0)
                items = items.Where(x => new[] { x.Time, x.Type, x.Target, x.Result, x.Summary }
                    .Any(value => (value ?? string.Empty).IndexOf(query,
                        StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
            _grid.ItemsSource = items.OrderByDescending(x => x.SortAt).Take(800).ToList();
            _status.Text = "符合条件 " + items.Count + " 条；显示最近800条（按店铺隔离）。";
        }

        private static string NormalizeResult(string status)
        {
            var value = (status ?? string.Empty).Trim().ToLowerInvariant();
            if (value == "success" || value == "completed" || value == "done"
                || value == "成功" || value == "已完成") return "成功";
            if (value == "error" || value == "failed" || value == "failure"
                || value == "失败" || value == "异常") return "失败";
            if (value == "skipped" || value == "skip" || value == "跳过") return "跳过";
            if (value == "pending" || value == "running" || value == "processing"
                || value == "进行中") return "进行中";
            return status ?? "-";
        }

        private static bool IsAiAction(string action)
        {
            action = (action ?? string.Empty).Trim().ToLowerInvariant();
            return action == "ai_smart_import"
                || action == "ai_buyer_top_questions"
                || action == "generate_revision_candidates"
                || action == "apply_revision"
                || action == "reject_revision"
                || action == "rollback_revision";
        }

        private static bool IsManualAction(string action)
        {
            action = (action ?? string.Empty).Trim().ToLowerInvariant();
            return action == "manual_direct_answer_add"
                || action == "manual_bot_answer_correction"
                || action == "manual_knowledge_update";
        }

        private static bool IsOptimizationHistory(KnowledgeV2GovernanceAuditEntry entry)
        {
            return entry != null
                && (IsAiAction(entry.ActionType) || IsManualAction(entry.ActionType));
        }

        private static string ActionText(string action)
        {
            switch ((action ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "ai_smart_import": return "智能导入";
                case "ai_buyer_top_questions": return "高频买家消息AI优化";
                case "generate_revision_candidates": return "AI生成修订";
                case "apply_revision": return "应用修订";
                case "reject_revision": return "驳回修订";
                case "rollback_revision": return "回滚修订";
                case "manual_direct_answer_add": return "人工新增直答";
                case "manual_bot_answer_correction": return "人工修改Bot答案";
                case "manual_knowledge_update": return "人工优化知识";
                default: return action ?? string.Empty;
            }
        }
    }
}
