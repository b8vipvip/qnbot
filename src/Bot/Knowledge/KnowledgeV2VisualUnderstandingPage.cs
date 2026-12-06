using Bot.ChromeNs;
using BotLib;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;

namespace Bot.Knowledge
{
    /// <summary>
    /// Operator-managed image knowledge. The page is list-first; adding or editing
    /// opens a focused dialog. Original images are loaded only after an explicit view action.
    /// </summary>
    internal sealed class KnowledgeV2VisualUnderstandingPage : UserControl, IKnowledgeV2Refreshable
    {
        private readonly string _seller;
        private readonly string _shopKey;
        private readonly ObservableCollection<VisualImageKnowledgeEntry> _items =
            new ObservableCollection<VisualImageKnowledgeEntry>();
        private DataGrid _grid;
        private TextBox _search;
        private Button _searchButton;
        private Button _newButton;
        private TextBlock _listStatus;
        private Window _editorWindow;
        private Window _previewWindow;
        private TextBox _ocrText;
        private TextBox _hitInfo;
        private TextBox _description;
        private TextBox _imageName;
        private TextBlock _status;
        private Button _uploadButton;
        private Button _viewImageButton;
        private Button _saveButton;
        private Button _deleteButton;
        private Button _relatedKnowledgeButton;
        private Button _cancelButton;
        private bool _dirty;
        private bool _loading;
        private int _loadGeneration;
        private readonly Action<string> _openKnowledgeSearch;
        private VisualImageKnowledgeEntry _selected;
        private string _currentImagePath = string.Empty;
        private string _currentImageSha256 = string.Empty;
        private string _appliedSearch = string.Empty;
        private bool _ocrRecognized;
        private bool _operationInProgress;
        private bool _listLoading;
        private bool _autoImportSubscribed;
        private bool _autoImportRefreshPending;
        private int _ocrGeneration;

        public KnowledgeV2VisualUnderstandingPage(string seller, string shopKey, Action<string> openKnowledgeSearch = null)
        {
            _seller = (seller ?? string.Empty).Trim();
            _shopKey = (shopKey ?? string.Empty).Trim();
            _openKnowledgeSearch = openKnowledgeSearch;
            Build();
            Loaded += delegate
            {
                SubscribeAutoImportNotifications();
                RefreshAutomatically();
            };
            Unloaded += delegate { UnsubscribeAutoImportNotifications(); };
        }

        public void RefreshView()
        {
            RefreshList(true);
        }

        private void RefreshAutomatically()
        {
            // Automatic list synchronization is intentionally non-destructive.
            // Keep the editor open and let the user finish any in-progress changes.
            if (_editorWindow != null && _editorWindow.IsVisible) return;
            RefreshList(false);
        }

        private void SubscribeAutoImportNotifications()
        {
            if (_autoImportSubscribed) return;
            VisualImageKnowledgeAutoImportService.KnowledgeCreated += OnAutoImageKnowledgeCreated;
            _autoImportSubscribed = true;
        }

        private void UnsubscribeAutoImportNotifications()
        {
            if (!_autoImportSubscribed) return;
            VisualImageKnowledgeAutoImportService.KnowledgeCreated -= OnAutoImageKnowledgeCreated;
            _autoImportSubscribed = false;
        }

        private void OnAutoImageKnowledgeCreated(string shopKey)
        {
            if (!string.Equals(_shopKey, shopKey ?? string.Empty, StringComparison.Ordinal)) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsLoaded) return;
                if (_editorWindow != null && _editorWindow.IsVisible)
                {
                    _autoImportRefreshPending = true;
                    return;
                }
                RefreshAutomatically();
            }));
        }

        private void RefreshList(bool allowEditorClose)
        {
            if (_listStatus == null) return;
            if (_operationInProgress)
            {
                if (allowEditorClose) _listStatus.Text = "图片识别、保存或删除正在进行，完成后再刷新。";
                return;
            }
            if (_listLoading) return;
            if (_editorWindow != null && _editorWindow.IsVisible)
            {
                if (!allowEditorClose) return;
                if (_dirty && !ConfirmDiscardChanges("刷新图片知识列表")) return;
                _dirty = false;
                _editorWindow.Close();
            }

            // Invalidate any delayed OCR callback before a list reload can replace
            // the editor's selected image state.
            ++_ocrGeneration;
            _listLoading = true;
            var generation = ++_loadGeneration;
            _listStatus.Text = "正在读取当前店铺的图片知识…";
            SetListEnabled(false);
            Task.Run(() => VisualImageKnowledgeService.Load(_shopKey, _seller))
                .ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (generation != _loadGeneration) return;
                    _listLoading = false;
                    SetListEnabled(true);
                    if (t.IsFaulted)
                    {
                        _listStatus.Text = "读取图片知识失败：" + t.Exception.GetBaseException().Message;
                        return;
                    }

                    var selectedId = _selected == null ? string.Empty : _selected.EntityId;
                    _items.Clear();
                    foreach (var item in t.Result ?? new System.Collections.Generic.List<VisualImageKnowledgeEntry>())
                        _items.Add(item);
                    _selected = _items.FirstOrDefault(x =>
                        !string.IsNullOrWhiteSpace(selectedId)
                        && string.Equals(x.EntityId, selectedId, StringComparison.Ordinal));
                    ApplySearch();
                    UpdateListStatus();
                })));
        }

        private void Build()
        {
            var root = new Grid { Margin = new Thickness(4), Background = Brushes.White };
            System.Windows.Automation.AutomationProperties.SetAutomationId(root, "KnowledgeV2.ImageKnowledge.Root");
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var heading = new StackPanel { Margin = new Thickness(2, 0, 2, 10) };
            heading.Children.Add(new TextBlock
            {
                Text = "图片知识",
                FontSize = 22,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(31, 42, 58))
            });
            heading.Children.Add(new TextBlock
            {
                Text = "统一查看图片、OCR 识别结果和 AI 整理信息；新增或编辑时再打开详情窗口。",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(111, 123, 140)),
                Margin = new Thickness(0, 4, 0, 0)
            });
            Grid.SetRow(heading, 0);
            root.Children.Add(heading);

            var toolbar = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 8) };
            _search = new TextBox
            {
                Width = 280,
                Height = 34,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "搜索图片名称、图片说明、命中信息、OCR 内容或图片 ID；按 Enter 或点击搜索"
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(_search, "KnowledgeV2.ImageKnowledge.Search");
            _search.KeyDown += delegate(object sender, System.Windows.Input.KeyEventArgs e)
            {
                if (e.Key != System.Windows.Input.Key.Enter) return;
                SearchImages();
                e.Handled = true;
            };
            DockPanel.SetDock(_search, Dock.Left);
            toolbar.Children.Add(_search);

            _searchButton = CreateButton("搜索");
            System.Windows.Automation.AutomationProperties.SetAutomationId(_searchButton, "KnowledgeV2.ImageKnowledge.SearchButton");
            _searchButton.Width = 72;
            _searchButton.Margin = new Thickness(0, 0, 8, 0);
            _searchButton.Click += delegate { SearchImages(); };
            DockPanel.SetDock(_searchButton, Dock.Left);
            toolbar.Children.Add(_searchButton);

            _newButton = CreateButton("新增图片知识");
            System.Windows.Automation.AutomationProperties.SetAutomationId(_newButton, "KnowledgeV2.ImageKnowledge.Add");
            _newButton.Width = 112;
            _newButton.Click += delegate { OpenEditorWindow(null); };
            DockPanel.SetDock(_newButton, Dock.Left);
            toolbar.Children.Add(_newButton);
            Grid.SetRow(toolbar, 1);
            root.Children.Add(toolbar);

            _grid = new DataGrid
            {
                AutoGenerateColumns = false,
                IsReadOnly = true,
                CanUserAddRows = false,
                ItemsSource = _items,
                SelectionMode = DataGridSelectionMode.Single,
                SelectionUnit = DataGridSelectionUnit.FullRow,
                RowHeight = 48,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                AlternationCount = 2
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(_grid, "KnowledgeV2.ImageKnowledge.Grid");
            _grid.Columns.Add(TextColumn("图片名称", "ImageName", 1.1));
            _grid.Columns.Add(TextColumn("图片说明", "Description", 1.35));
            _grid.Columns.Add(TextColumn("命中信息", "HitInfo", 1.45));
            _grid.Columns.Add(TextColumn("OCR 内容预览", "OcrText", 1.65));
            _grid.Columns.Add(ButtonColumn("原图", "查看", 76, ViewOriginalClicked,
                "KnowledgeV2.ImageKnowledge.ViewOriginal"));
            _grid.Columns.Add(ButtonColumn("操作", "编辑", 76, EditClicked,
                "KnowledgeV2.ImageKnowledge.Edit"));
            Grid.SetRow(_grid, 2);
            root.Children.Add(_grid);

            _listStatus = new TextBlock
            {
                Margin = new Thickness(2, 8, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(111, 123, 140)),
                FontSize = 12,
                Text = "正在读取图片知识…"
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(
                _listStatus, "KnowledgeV2.ImageKnowledge.Status");
            Grid.SetRow(_listStatus, 3);
            root.Children.Add(_listStatus);
            Content = root;
        }

        private static DataGridTextColumn TextColumn(string header, string binding, double starWeight)
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            style.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center));
            style.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(5, 0, 5, 0)));
            return new DataGridTextColumn
            {
                Header = header,
                Binding = new System.Windows.Data.Binding(binding),
                Width = new DataGridLength(starWeight, DataGridLengthUnitType.Star),
                ElementStyle = style
            };
        }

        private static DataGridTemplateColumn ButtonColumn(
            string header, string caption, double width, RoutedEventHandler click, string automationId)
        {
            var factory = new FrameworkElementFactory(typeof(Button));
            factory.SetValue(Button.ContentProperty, caption);
            factory.SetValue(Button.WidthProperty, 56d);
            factory.SetValue(Button.HeightProperty, 28d);
            factory.SetValue(Button.MarginProperty, new Thickness(3, 2, 3, 2));
            factory.SetValue(Button.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            factory.SetValue(System.Windows.Automation.AutomationProperties.AutomationIdProperty,
                automationId ?? string.Empty);
            // Bind the complete row object explicitly. DataContext inheritance can be
            // lost when a DataGrid template is recycled by the virtualizing panel.
            factory.SetBinding(FrameworkElement.TagProperty, new System.Windows.Data.Binding());
            // The DataGrid may mark mouse input handled while it selects/recycles a cell.
            // Observe handled Click events as well so row actions still reach the page handler.
            factory.AddHandler(Button.ClickEvent, click, true);
            return new DataGridTemplateColumn
            {
                Header = header,
                Width = new DataGridLength(width),
                CellTemplate = new DataTemplate { VisualTree = factory }
            };
        }

        private void SetListEnabled(bool enabled)
        {
            if (_grid != null) _grid.IsEnabled = enabled;
            if (_search != null) _search.IsEnabled = enabled;
            if (_searchButton != null) _searchButton.IsEnabled = enabled;
            if (_newButton != null) _newButton.IsEnabled = enabled;
        }

        private void SearchImages()
        {
            _appliedSearch = (_search == null ? string.Empty : _search.Text ?? string.Empty).Trim();
            ApplySearch();
            UpdateListStatus();
        }

        private void ApplySearch()
        {
            if (_grid == null) return;
            var query = _appliedSearch ?? string.Empty;
            var view = CollectionViewSource.GetDefaultView(_items);
            if (view == null) return;
            view.Filter = value =>
            {
                var item = value as VisualImageKnowledgeEntry;
                if (item == null) return false;
                if (query.Length == 0) return true;
                var haystack = string.Join(" ", new[]
                {
                    item.EntityId, item.ImageName, item.Description, item.HitInfo, item.OcrText
                });
                var compactHaystack = KnowledgeEngineV2Semantics.Compact(haystack);
                foreach (var term in query.Split(new[] { ' ', '\t', '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries))
                {
                    if (haystack.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    var compactTerm = KnowledgeEngineV2Semantics.Compact(term);
                    if (compactTerm.Length == 0
                        || compactHaystack.IndexOf(compactTerm, StringComparison.OrdinalIgnoreCase) < 0)
                        return false;
                }
                return true;
            };
            view.Refresh();
        }

        private void UpdateListStatus()
        {
            if (_listStatus == null) return;
            var visible = _grid == null ? _items.Count : _grid.Items.Count;
            _listStatus.Text = "共 " + _items.Count + " 条图片知识，当前显示 " + visible + " 条；仅当前店铺可用。";
        }

        private static VisualImageKnowledgeEntry ResolveRowEntry(object sender)
        {
            var button = sender as Button;
            if (button == null) return null;
            // Tag is explicitly bound to the row item by ButtonColumn. Keep
            // DataContext as a compatibility fallback for existing templates.
            return button.Tag as VisualImageKnowledgeEntry
                ?? button.DataContext as VisualImageKnowledgeEntry;
        }

        private void EditClicked(object sender, RoutedEventArgs e)
        {
            var item = ResolveRowEntry(sender);
            if (item == null)
            {
                if (_listStatus != null) _listStatus.Text = "无法读取当前图片知识记录，请刷新列表后重试。";
                e.Handled = true;
                return;
            }
            _grid.SelectedItem = item;
            OpenEditorWindow(item);
            e.Handled = true;
        }

        private void ViewOriginalClicked(object sender, RoutedEventArgs e)
        {
            var item = ResolveRowEntry(sender);
            if (item == null)
            {
                if (_listStatus != null) _listStatus.Text = "无法读取当前图片知识记录，请刷新列表后重试。";
                e.Handled = true;
                return;
            }

            _grid.SelectedItem = item;
            if (string.IsNullOrWhiteSpace(item.ImagePath) || !File.Exists(item.ImagePath))
            {
                if (_listStatus != null)
                    _listStatus.Text = "这条图片知识没有可用的本地原图；请打开编辑并重新上传原图，或等待图片同步完成。";
                e.Handled = true;
                return;
            }

            ShowImagePreview(item.ImagePath, item.ImageName);
            e.Handled = true;
        }

        private void OpenEditorWindow(VisualImageKnowledgeEntry item, string initialImagePath = null)
        {
            if (_operationInProgress) return;
            if (_editorWindow != null && _editorWindow.IsVisible)
            {
                if (_dirty && !ConfirmDiscardChanges("切换图片知识")) return;
                _dirty = false;
                _editorWindow.Close();
            }
            _selected = item;
            var owner = Window.GetWindow(this);
            var window = new Window
            {
                Title = item == null ? "新增图片知识" : "编辑图片知识",
                Width = 860,
                Height = 760,
                MinWidth = 720,
                MinHeight = 620,
                WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.CanResize
            };
            if (owner != null) window.Owner = owner;
            _editorWindow = window;
            KnowledgeV2ControlStyle.ApplyWorkspaceWindow(window);
            System.Windows.Automation.AutomationProperties.SetAutomationId(
                window, "KnowledgeV2.ImageKnowledge.Editor.Window");
            window.Content = BuildEditorContent();
            LoadEditor(item);
            AttachDirtyTracking();
            window.Closing += delegate(object sender, CancelEventArgs e)
            {
                if (_operationInProgress)
                {
                    e.Cancel = true;
                    if (_status != null) _status.Text = "图片正在识别或保存，完成后才能关闭编辑窗口。";
                    return;
                }
                if (!_dirty) return;
                if (!ConfirmDiscardChanges("关闭编辑窗口"))
                {
                    e.Cancel = true;
                    return;
                }
                _dirty = false;
            };
            window.Closed += delegate
            {
                if (ReferenceEquals(_editorWindow, window)) _editorWindow = null;
                if (IsLoaded && _autoImportRefreshPending)
                {
                    _autoImportRefreshPending = false;
                    RefreshAutomatically();
                }
            };

            if (!string.IsNullOrWhiteSpace(initialImagePath))
            {
                BeginImage(initialImagePath);
                _ = RecognizeImageAsync();
            }
            window.ShowDialog();
        }

        private UIElement BuildEditorContent()
        {
            var root = new Grid { Margin = new Thickness(16), Background = Brushes.White };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var imageRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 10) };
            _uploadButton = CreateButton("上传图片");
            _uploadButton.Width = 92;
            _uploadButton.Click += async delegate { await UploadImageAsync(); };
            DockPanel.SetDock(_uploadButton, Dock.Left);
            imageRow.Children.Add(_uploadButton);

            _viewImageButton = CreateButton("查看图片");
            _viewImageButton.Width = 92;
            _viewImageButton.Margin = new Thickness(8, 0, 0, 0);
            _viewImageButton.Click += delegate { ShowCurrentImagePreview(); };
            System.Windows.Automation.AutomationProperties.SetAutomationId(
                _viewImageButton, "KnowledgeV2.ImageKnowledge.Editor.ViewOriginal");
            DockPanel.SetDock(_viewImageButton, Dock.Right);
            imageRow.Children.Add(_viewImageButton);

            _imageName = new TextBox
            {
                Height = 34,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "图片名称；留空时自动使用上传文件名"
            };
            KnowledgeV2ControlStyle.ApplyTextBox(_imageName);
            imageRow.Children.Add(_imageName);
            Grid.SetRow(imageRow, 0);
            root.Children.Add(imageRow);

            var fields = new StackPanel();
            fields.Children.Add(Label("OCR 识别结果（可编辑、可删除文字）"));
            _ocrText = Multi(190);
            fields.Children.Add(_ocrText);
            var hitInfoHeader = new DockPanel
            {
                LastChildFill = true,
                Margin = new Thickness(0, 8, 0, 4)
            };
            var normalizeHitInfoButton = CreateButton("自动整理");
            normalizeHitInfoButton.Width = 84;
            normalizeHitInfoButton.Height = 26;
            normalizeHitInfoButton.Margin = new Thickness(8, 0, 0, 0);
            normalizeHitInfoButton.ToolTip = "将每行内的空格整理为 |，保留原有换行；行内为且条件，行间为或条件。";
            System.Windows.Automation.AutomationProperties.SetAutomationId(
                normalizeHitInfoButton, "KnowledgeV2.ImageKnowledge.NormalizeHitInfo");
            normalizeHitInfoButton.Click += delegate { NormalizeHitInfo(); };
            DockPanel.SetDock(normalizeHitInfoButton, Dock.Right);
            hitInfoHeader.Children.Add(normalizeHitInfoButton);
            var hitInfoLabel = Label("命中信息（每行一组或条件；行内关键词必须全部命中）");
            hitInfoLabel.Margin = new Thickness(0);
            hitInfoHeader.Children.Add(hitInfoLabel);
            fields.Children.Add(hitInfoHeader);
            _hitInfo = Multi(112);
            System.Windows.Automation.AutomationProperties.SetAutomationId(
                _hitInfo, "KnowledgeV2.ImageKnowledge.HitInfo");
            _hitInfo.ToolTip = "每行是一组规则，行与行之间是或；同一行用 | 分隔关键词，表示这些关键词必须同时出现在买家图片 OCR 中。满足任意一行即命中。不再使用必须包含/任一/排除前缀。";
            fields.Children.Add(_hitInfo);
            fields.Children.Add(Label("图片说明（用于后续图片匹配和上下文理解）"));
            _description = Multi(100);
            System.Windows.Automation.AutomationProperties.SetAutomationId(
                _description, "KnowledgeV2.ImageKnowledge.Description");
            fields.Children.Add(_description);
            fields.Children.Add(new TextBlock
            {
                Text = "图片说明允许留空；上游 AI 不可用时会自动使用 OCR 结果填充。",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(125, 136, 151)),
                Margin = new Thickness(0, 0, 0, 8)
            });

            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = fields
            };
            Grid.SetRow(scroll, 1);
            root.Children.Add(scroll);

            var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = true };
            var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            _saveButton = CreateButton("保存");
            System.Windows.Automation.AutomationProperties.SetAutomationId(
                _saveButton, "KnowledgeV2.ImageKnowledge.Save");
            _saveButton.Click += async delegate { await SaveAsync(); };
            _cancelButton = CreateButton("放弃修改");
            _cancelButton.Click += delegate { CancelEdit(); };
            _deleteButton = CreateButton("删除");
            _deleteButton.Click += async delegate { await DeleteAsync(); };
            _relatedKnowledgeButton = CreateButton("查看关联知识");
            _relatedKnowledgeButton.ToolTip = "按当前图片知识 ID 查找引用它的 Knowledge V2 记录";
            _relatedKnowledgeButton.Click += delegate
            {
                if (_selected == null || _openKnowledgeSearch == null) return;
                if (!ConfirmDiscardChanges("查看关联知识")) return;
                _dirty = false;
                try
                {
                    _openKnowledgeSearch(_selected.EntityId);
                    if (_editorWindow != null) _editorWindow.Close();
                }
                catch (Exception ex) { _status.Text = "打开关联知识失败：" + ex.Message; }
            };
            actions.Children.Add(_saveButton);
            actions.Children.Add(_cancelButton);
            actions.Children.Add(_deleteButton);
            actions.Children.Add(_relatedKnowledgeButton);
            DockPanel.SetDock(actions, Dock.Right);
            footer.Children.Add(actions);

            _status = new TextBlock
            {
                Text = "上传图片后自动执行服务端 OCR 和视觉 AI 分析；AI 不可用时自动使用 OCR 结果填充。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(111, 123, 140)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0)
            };
            footer.Children.Add(_status);
            Grid.SetRow(footer, 2);
            root.Children.Add(footer);
            return root;
        }

        private void LoadEditor(VisualImageKnowledgeEntry item)
        {
            _loading = true;
            _selected = item;
            _currentImagePath = item == null ? string.Empty : item.ImagePath ?? string.Empty;
            _currentImageSha256 = item == null ? string.Empty : item.ImageSha256 ?? string.Empty;
            _ocrRecognized = item != null;
            _imageName.Text = item == null ? string.Empty
                : (!string.IsNullOrWhiteSpace(item.ImageName) ? item.ImageName : Path.GetFileName(item.ImagePath ?? string.Empty));
            _ocrText.Text = item == null ? string.Empty : item.OcrText ?? string.Empty;
            _hitInfo.Text = item == null ? string.Empty : item.HitInfo ?? string.Empty;
            _description.Text = item == null ? string.Empty : item.Description ?? string.Empty;
            _status.Text = item == null
                ? "选择图片后自动执行服务端 OCR 和视觉 AI 分析。"
                : "已载入图片知识；可修改 OCR、命中信息或图片说明后保存。";
            _loading = false;
            _dirty = false;
            UpdateEditorActions();
        }

        internal static string OrganizeHitInfoSeparators(string value)
        {
            // Split with captured line endings so CRLF/LF/CR are preserved exactly.
            // Horizontal whitespace becomes one separator; repeated separators are
            // collapsed so an existing " | " does not create empty AND terms.
            var parts = Regex.Split(value ?? string.Empty, @"(\r\n|\r|\n)");
            for (var i = 0; i < parts.Length; i += 2)
            {
                var line = Regex.Replace(parts[i], @"^[^\S\r\n]+|[^\S\r\n]+$", string.Empty);
                line = Regex.Replace(line, @"[^\S\r\n]+", "|");
                parts[i] = Regex.Replace(line, @"\|{2,}", "|");
            }
            return string.Concat(parts);
        }

        private void NormalizeHitInfo()
        {
            if (_hitInfo == null) return;
            var original = _hitInfo.Text ?? string.Empty;
            var organized = OrganizeHitInfoSeparators(original);
            if (string.Equals(original, organized, StringComparison.Ordinal))
            {
                if (_status != null) _status.Text = "命中信息无需整理；原有换行保持不变。";
                return;
            }

            var caret = _hitInfo.CaretIndex;
            _hitInfo.Text = organized;
            _hitInfo.CaretIndex = Math.Min(caret, organized.Length);
            _hitInfo.Focus();
            if (_status != null)
                _status.Text = "已将每行内的空格整理为“|”，原有换行保持不变；请核对后保存。";
        }

        private void AttachDirtyTracking()
        {
            foreach (var field in new[] { _imageName, _ocrText, _hitInfo, _description })
                field.TextChanged += delegate
                {
                    if (!_loading)
                    {
                        _dirty = true;
                        UpdateEditorActions();
                    }
                };
        }

        private void BeginImage(string path)
        {
            _loading = true;
            _currentImagePath = path;
            _currentImageSha256 = string.Empty;
            _ocrRecognized = false;
            _imageName.Text = Path.GetFileName(path);
            _ocrText.Clear();
            _hitInfo.Clear();
            _description.Clear();
            _loading = false;
            _dirty = true;
            _status.Text = "图片已选择，正在自动执行服务端 OCR…";
            UpdateEditorActions();
        }

        private async Task UploadImageAsync()
        {
            if (_operationInProgress) return;
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择要建立图片知识的图片",
                Filter = "图片文件 (*.jpg;*.jpeg;*.png;*.webp;*.gif)|*.jpg;*.jpeg;*.png;*.webp;*.gif"
            };
            if (dialog.ShowDialog(_editorWindow) != true) return;
            try
            {
                ValidateImageFile(dialog.FileName);
                if (!ConfirmDiscardChanges("替换图片")) return;
                BeginImage(dialog.FileName);
                await RecognizeImageAsync();
            }
            catch (Exception ex)
            {
                _status.Text = "选择图片失败：" + ex.Message;
            }
        }

        private static void ValidateImageFile(string path)
        {
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > VisualImageKnowledgeService.MaxImageBytes)
                throw new InvalidOperationException("图片大小必须在 1 字节至 8 MB 之间。");
            var extension = (Path.GetExtension(path) ?? string.Empty).ToLowerInvariant();
            if (extension != ".jpg" && extension != ".jpeg" && extension != ".png"
                && extension != ".webp" && extension != ".gif")
                throw new InvalidOperationException("仅支持 JPG、PNG、WEBP、GIF 图片。");
        }

        private async Task RecognizeImageAsync()
        {
            if (_operationInProgress) return;
            var imagePath = _currentImagePath;
            if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            {
                _status.Text = "请先上传或选择一张图片。";
                return;
            }

            var generation = ++_ocrGeneration;
            _operationInProgress = true;
            SetEditorEnabled(false);
            _status.Text = "正在上传图片并调用服务端 OCR，请稍候…";
            try
            {
                var result = await LocalOcrService.TryRecognizeAsync(
                    imagePath, _seller, _shopKey, CancellationToken.None);
                if (generation != _ocrGeneration
                    || !string.Equals(_currentImagePath, imagePath, StringComparison.Ordinal))
                    return;
                if (result == null || !result.Success)
                {
                    _ocrRecognized = false;
                    _status.Text = "服务端 OCR 识别失败：" + (result == null ? "未返回结果" : result.Error);
                    return;
                }

                _ocrText.Text = result.Text ?? string.Empty;
                _currentImageSha256 = result.ImageSha256 ?? string.Empty;
                _ocrRecognized = true;
                _status.Text = "OCR 识别成功，正在调用视觉 AI 自动生成命中信息和图片说明…";

                var metadata = await VisualImageKnowledgeAutoImportService.AnalyzeForManualAsync(
                    _shopKey, _seller, imagePath, _ocrText.Text);
                if (generation != _ocrGeneration
                    || !string.Equals(_currentImagePath, imagePath, StringComparison.Ordinal))
                    return;
                _hitInfo.Text = metadata == null ? string.Empty : metadata.Item2 ?? string.Empty;
                _description.Text = metadata == null ? string.Empty : metadata.Item3 ?? string.Empty;
                _dirty = true;
                _status.Text = metadata != null && metadata.Item1
                    ? "OCR 与视觉 AI 分析完成，已自动填充命中信息和图片说明；核对后保存即可。"
                    : "上游视觉 AI 不可用，已按完整 OCR 结果自动填充命中信息，图片说明留空；核对后保存即可。";
            }
            catch (Exception ex)
            {
                _ocrRecognized = false;
                _status.Text = "服务端 OCR 或视觉 AI 处理异常：" + ex.Message;
            }
            finally
            {
                if (generation == _ocrGeneration)
                {
                    _operationInProgress = false;
                    SetEditorEnabled(true);
                }
            }
        }

        private void SetEditorEnabled(bool enabled)
        {
            if (_uploadButton != null) _uploadButton.IsEnabled = enabled;
            if (_viewImageButton != null)
                _viewImageButton.IsEnabled = enabled && !string.IsNullOrWhiteSpace(_currentImagePath)
                    && File.Exists(_currentImagePath);
            if (_imageName != null) _imageName.IsEnabled = enabled;
            if (_ocrText != null) _ocrText.IsEnabled = enabled;
            if (_hitInfo != null) _hitInfo.IsEnabled = enabled;
            if (_description != null) _description.IsEnabled = enabled;
            UpdateEditorActions();
        }

        private void UpdateEditorActions()
        {
            if (_saveButton != null)
                _saveButton.IsEnabled = !_operationInProgress && _ocrRecognized
                    && !string.IsNullOrWhiteSpace(_currentImagePath) && File.Exists(_currentImagePath);
            if (_cancelButton != null) _cancelButton.IsEnabled = !_operationInProgress;
            if (_deleteButton != null) _deleteButton.IsEnabled = !_operationInProgress && _selected != null;
            if (_relatedKnowledgeButton != null)
                _relatedKnowledgeButton.IsEnabled = !_operationInProgress
                    && _selected != null && _openKnowledgeSearch != null;
            if (_viewImageButton != null)
                _viewImageButton.IsEnabled = !_operationInProgress
                    && !string.IsNullOrWhiteSpace(_currentImagePath) && File.Exists(_currentImagePath);
        }

        private bool ConfirmDiscardChanges(string action)
        {
            if (!_dirty) return true;
            var owner = _editorWindow ?? Window.GetWindow(this);
            return MessageBox.Show(owner,
                "当前图片知识有未保存修改。继续" + action + "将放弃这些修改，是否继续？",
                "放弃未保存修改", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
        }

        private void CancelEdit()
        {
            if (_dirty && !ConfirmDiscardChanges("放弃修改")) return;
            _dirty = false;
            if (_editorWindow != null) _editorWindow.Close();
        }

        private async Task SaveAsync()
        {
            if (_operationInProgress) return;
            var imagePath = _currentImagePath;
            var imageSha256 = _currentImageSha256;
            if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            {
                _status.Text = "请先上传一张有效图片。";
                return;
            }
            if (!_ocrRecognized)
            {
                _status.Text = "图片尚未完成服务端 OCR，识别成功后才能保存。";
                return;
            }

            var item = new VisualImageKnowledgeEntry
            {
                EntityId = _selected == null ? string.Empty : _selected.EntityId,
                ImageSha256 = imageSha256,
                ImageName = _imageName == null ? string.Empty : _imageName.Text,
                OcrText = _ocrText.Text,
                HitInfo = _hitInfo.Text,
                Description = _description.Text
            };
            _operationInProgress = true;
            SetEditorEnabled(false);
            _status.Text = "正在保存图片、OCR 结果、命中信息和图片说明…";
            var closeEditor = false;
            try
            {
                var saved = await Task.Run(() =>
                    VisualImageKnowledgeService.Save(_shopKey, _seller, item, imagePath));
                _selected = saved;
                _currentImagePath = saved.ImagePath;
                _currentImageSha256 = saved.ImageSha256;
                _ocrRecognized = true;
                _dirty = false;

                string revocationError = string.Empty;
                try
                {
                    await Task.Run(() =>
                        VisualImageKnowledgeService.ReconcilePendingEvidenceRevocations(_shopKey, _seller));
                }
                catch (Exception ex)
                {
                    revocationError = ex.Message;
                }

                _status.Text = string.IsNullOrWhiteSpace(revocationError)
                    ? "图片知识已保存并启用，后续买家图片会先按命中信息匹配，再结合当前对话和知识库判断。"
                    : "图片知识已保存；关联知识证据撤销尚未完成，系统会在后续同步中重试：" + revocationError;
                _listStatus.Text = "图片知识已保存。";
                closeEditor = true;
            }
            catch (Exception ex)
            {
                _status.Text = "保存图片知识失败：" + ex.Message;
            }
            finally
            {
                _operationInProgress = false;
                SetEditorEnabled(true);
                if (closeEditor)
                {
                    _dirty = false;
                    if (_editorWindow != null) _editorWindow.Close();
                    RefreshView();
                }
            }
        }

        private async Task DeleteAsync()
        {
            if (_operationInProgress || _selected == null) return;
            if (MessageBox.Show(
                _editorWindow,
                "确定删除选中的图片知识及其本地图片文件吗？",
                "删除图片知识",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            if (!ConfirmDiscardChanges("删除图片知识")) return;

            var id = _selected.EntityId;
            _operationInProgress = true;
            SetEditorEnabled(false);
            var closeEditor = false;
            try
            {
                var deleted = await Task.Run(() =>
                    VisualImageKnowledgeService.Delete(_shopKey, _seller, id));
                _dirty = false;
                _selected = null;
                _listStatus.Text = deleted ? "图片知识已删除。" : "图片知识不存在或已被删除。";
                closeEditor = true;
            }
            catch (Exception ex)
            {
                _status.Text = "删除图片知识失败：" + ex.Message;
            }
            finally
            {
                _operationInProgress = false;
                SetEditorEnabled(true);
                if (closeEditor)
                {
                    if (_editorWindow != null) _editorWindow.Close();
                    RefreshView();
                }
            }
        }

        internal void ImportImageFile(string path)
        {
            if (_operationInProgress || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            try
            {
                ValidateImageFile(path);
                OpenEditorWindow(null, path);
            }
            catch (Exception ex)
            {
                if (_listStatus != null) _listStatus.Text = "导入买家图片失败：" + ex.Message;
            }
        }

        private void ShowCurrentImagePreview()
        {
            ShowImagePreview(_currentImagePath, _imageName == null ? "图片预览" : _imageName.Text);
        }

        private void SetPreviewStatus(string message)
        {
            if (_status != null) _status.Text = message;
            else if (_listStatus != null) _listStatus.Text = message;
        }

        private void ShowImagePreview(string path, string name)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                SetPreviewStatus("原图文件不存在，可能已被清理或尚未同步。");
                return;
            }

            BitmapSource source;
            try
            {
                source = LoadBitmap(path);
            }
            catch (Exception ex)
            {
                Log.Info("图片知识原图解码失败：file=" + Path.GetFileName(path) + "; exception=" + ex);
                SetPreviewStatus("图片文件无法解码：" + ex.GetType().Name + " - " + ex.Message);
                return;
            }

            try
            {
                var owner = _editorWindow ?? Window.GetWindow(this);
                var title = "图片预览 · " + (string.IsNullOrWhiteSpace(name) ? Path.GetFileName(path) : name);
                if (_previewWindow != null && _previewWindow.IsVisible
                    && ReferenceEquals(_previewWindow.Owner, owner))
                {
                    _previewWindow.Title = title;
                    _previewWindow.Content = BuildPreviewContent(source, _previewWindow);
                    _previewWindow.Activate();
                    return;
                }
                if (_previewWindow != null && _previewWindow.IsVisible)
                    _previewWindow.Close();

                // Keep the modeless preview beside its owner whenever the
                // current work area has room. Centering a large preview over the
                // editor hides the very controls the user needs to keep operating.
                var workArea = SystemParameters.WorkArea;
                var previewWidth = Math.Min(720d, Math.Max(320d, workArea.Width * 0.42d));
                var previewHeight = Math.Min(680d, Math.Max(320d, workArea.Height - 24d));
                var previewLeft = workArea.Left + Math.Max(0d, (workArea.Width - previewWidth) / 2d);
                var previewTop = workArea.Top + Math.Max(0d, (workArea.Height - previewHeight) / 2d);
                var startupLocation = owner == null
                    ? WindowStartupLocation.CenterScreen
                    : WindowStartupLocation.Manual;

                if (owner != null)
                {
                    var ownerWidth = owner.ActualWidth > 0 ? owner.ActualWidth : owner.Width;
                    var ownerTop = double.IsNaN(owner.Top) ? workArea.Top : owner.Top;
                    var ownerLeft = double.IsNaN(owner.Left) ? workArea.Left : owner.Left;
                    var rightSpace = workArea.Right - (ownerLeft + ownerWidth + 12d);
                    var leftSpace = ownerLeft - workArea.Left - 12d;
                    var sideSpace = Math.Max(rightSpace, leftSpace);
                    if (sideSpace >= 320d)
                    {
                        previewWidth = Math.Min(720d, sideSpace);
                        previewHeight = Math.Min(680d, Math.Max(320d, workArea.Height - 24d));
                        previewLeft = rightSpace >= leftSpace
                            ? ownerLeft + ownerWidth + 12d
                            : ownerLeft - previewWidth - 12d;
                        previewTop = Math.Max(workArea.Top + 12d,
                            Math.Min(ownerTop + 12d, workArea.Bottom - previewHeight - 12d));
                    }
                    else
                    {
                        // Small screens may not have a full side panel available.
                        // Use a compact, draggable preview and keep the editor footer
                        // exposed so Save/Cancel remain reachable.
                        previewWidth = Math.Min(520d, Math.Max(320d, workArea.Width * 0.42d));
                        previewHeight = Math.Min(480d, Math.Max(320d, workArea.Height * 0.5d));
                        previewLeft = Math.Max(workArea.Left + 12d,
                            Math.Min(workArea.Right - previewWidth - 12d,
                                ownerLeft + ownerWidth - previewWidth));
                        previewTop = workArea.Top + 12d;
                    }
                }

                var preview = new Window
                {
                    Title = title,
                    Width = previewWidth,
                    Height = previewHeight,
                    MinWidth = 320,
                    MinHeight = 300,
                    ResizeMode = ResizeMode.CanResizeWithGrip,
                    WindowStartupLocation = startupLocation,
                    Left = previewLeft,
                    Top = previewTop,
                    Background = Brushes.White,
                    FontFamily = new FontFamily("Microsoft YaHei UI"),
                };
                preview.Content = BuildPreviewContent(source, preview);
                System.Windows.Automation.AutomationProperties.SetAutomationId(
                    preview, "KnowledgeV2.ImageKnowledge.PreviewWindow");
                if (owner != null) preview.Owner = owner;
                _previewWindow = preview;
                preview.Closed += delegate
                {
                    if (ReferenceEquals(_previewWindow, preview)) _previewWindow = null;
                };

                // Keep the preview modeless so the editor remains interactive.
                // The owner relationship still ties the preview lifetime to the editor.
                preview.Show();
                preview.Activate();
            }
            catch (Exception ex)
            {
                Log.Info("图片知识预览窗口初始化失败：file=" + Path.GetFileName(path) + "; exception=" + ex);
                SetPreviewStatus("图片预览加载失败：" + ex.GetType().Name + " - " + ex.Message);
            }
        }

        private static UIElement BuildPreviewContent(BitmapSource source, Window previewWindow)
        {
            var image = new Image
            {
                Source = source,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(
                image, "KnowledgeV2.ImageKnowledge.PreviewImage");
            System.Windows.Automation.AutomationProperties.SetName(image, "原图预览");

            // Provide an obvious in-content drag surface so users can move the
            // modeless preview without having to grab the native title bar.
            // Use a real WPF Button rather than a decorative Border so the
            // drag surface has a stable UI Automation peer and is discoverable
            // by accessibility tools and the Windows UI acceptance test.
            var dragHandle = new Button
            {
                Height = 36,
                Padding = new Thickness(12, 0, 12, 0),
                Background = new SolidColorBrush(Color.FromRgb(239, 243, 248)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(220, 227, 236)),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Cursor = Cursors.SizeAll,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
                Focusable = false,
                IsTabStop = false,
                FocusVisualStyle = null,
                Content = new TextBlock
                {
                    Text = "按住这里拖动，调整图片预览位置",
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = new SolidColorBrush(Color.FromRgb(73, 88, 108)),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold
                }
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(
                dragHandle, "KnowledgeV2.ImageKnowledge.Preview.DragHandle");
            System.Windows.Automation.AutomationProperties.SetName(
                dragHandle, "按住这里拖动，调整图片预览窗口位置");
            System.Windows.Automation.AutomationProperties.SetIsControlElement(dragHandle, true);
            System.Windows.Automation.AutomationProperties.SetIsContentElement(dragHandle, true);
            dragHandle.PreviewMouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs args)
            {
                if (previewWindow == null || args.ButtonState != MouseButtonState.Pressed)
                    return;
                args.Handled = true;
                try
                {
                    previewWindow.DragMove();
                }
                catch (InvalidOperationException)
                {
                    // The pointer may have been released before WPF starts its
                    // native move loop; the next drag gesture remains available.
                }
            };

            var layout = new DockPanel
            {
                LastChildFill = true,
                Background = Brushes.White
            };
            DockPanel.SetDock(dragHandle, Dock.Top);
            layout.Children.Add(dragHandle);
            layout.Children.Add(new Border
            {
                Padding = new Thickness(12),
                Background = Brushes.White,
                Child = new ScrollViewer
                {
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = image
                }
            });
            return layout;
        }

        private static BitmapSource LoadBitmap(string path)
        {
            // Decode from a stable in-memory copy so the source file can be
            // synchronized/replaced while WPF is rendering the preview window.
            var bytes = File.ReadAllBytes(path);
            if (bytes == null || bytes.Length == 0)
                throw new InvalidDataException("图片文件为空。");
            using (var stream = new MemoryStream(bytes, false))
            {
                var decoder = BitmapDecoder.Create(
                    stream,
                    BitmapCreateOptions.PreservePixelFormat
                        | BitmapCreateOptions.IgnoreColorProfile
                        | BitmapCreateOptions.IgnoreImageCache,
                    BitmapCacheOption.OnLoad);
                if (decoder.Frames == null || decoder.Frames.Count == 0)
                    throw new InvalidDataException("图片文件中没有可显示的图像帧。");
                var frame = decoder.Frames[0];
                if (frame.CanFreeze) frame.Freeze();
                return frame;
            }
        }

        private static Button CreateButton(string text)
        {
            return KnowledgeV2ControlStyle.Button(text, 92);
        }

        private static TextBlock Label(string text)
        {
            return new TextBlock
            {
                Text = text,
                Margin = new Thickness(0, 8, 0, 4),
                Foreground = new SolidColorBrush(Color.FromRgb(76, 91, 111)),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold
            };
        }

        private static TextBox Multi(double height)
        {
            var box = new TextBox
            {
                Height = height,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(7, 5, 7, 5),
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 6)
            };
            KnowledgeV2ControlStyle.ApplyTextBox(box);
            return box;
        }
    }
}
