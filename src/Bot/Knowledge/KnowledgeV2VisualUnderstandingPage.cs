using Bot.ChromeNs;
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Bot.Knowledge
{
    /// <summary>
    /// Operator-managed image knowledge. A reference image is uploaded, server OCR is
    /// editable, and the operator supplies a concise semantic description for later
    /// OCR-similarity matching and conversation-aware answer generation.
    /// </summary>
    internal sealed class KnowledgeV2VisualUnderstandingPage : UserControl, IKnowledgeV2Refreshable
    {
        private readonly string _seller;
        private readonly string _shopKey;
        private readonly ObservableCollection<VisualImageKnowledgeEntry> _items =
            new ObservableCollection<VisualImageKnowledgeEntry>();
        private DataGrid _grid;
        private TextBox _search;
        private Image _preview;
        private TextBox _ocrText;
        private TextBox _hitInfo;
        private TextBox _description;
        private TextBox _imageName;
        private TextBlock _status;
        private Button _uploadButton;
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
        private bool _ocrRecognized;
        private bool _suppressSelection;
        private bool _operationInProgress;
        private int _ocrGeneration;

        public KnowledgeV2VisualUnderstandingPage(string seller, string shopKey, Action<string> openKnowledgeSearch = null)
        {
            _seller = (seller ?? string.Empty).Trim();
            _shopKey = (shopKey ?? string.Empty).Trim();
            _openKnowledgeSearch = openKnowledgeSearch;
            Build();
            AttachDirtyTracking();
            KnowledgeV2PageLifecycle.LoadOnce(this, RefreshView);
        }

        public void RefreshView()
        {
            if (_status == null) return;
            if (_operationInProgress)
            {
                _status.Text = "图片识别、保存或删除正在进行，完成后再刷新。";
                return;
            }
            if (_dirty && MessageBox.Show(Window.GetWindow(this),
                "当前图片知识有未保存修改。刷新将放弃这些修改，是否继续？",
                "放弃未保存修改", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            ++_ocrGeneration;
            // Keep pending edits marked dirty until the replacement list is loaded.
            // A failed refresh must not leave stale editor contents looking saved.
            var generation = ++_loadGeneration;
            _status.Text = "正在读取当前店铺的图片知识…";
            var selectedId = _selected == null ? string.Empty : _selected.EntityId;
            SetEditorEnabled(false);
            Task.Run(() => VisualImageKnowledgeService.Load(_shopKey, _seller))
                .ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (generation != _loadGeneration) return;
                    SetEditorEnabled(true);
                    if (t.IsFaulted)
                    {
                        _status.Text = "读取图片知识失败：" + t.Exception.GetBaseException().Message;
                        return;
                    }

                    _suppressSelection = true;
                    _items.Clear();
                    foreach (var item in t.Result ?? new System.Collections.Generic.List<VisualImageKnowledgeEntry>())
                        _items.Add(item);
                    _suppressSelection = false;
                    ApplySearch();

                    var selected = _grid.Items.OfType<VisualImageKnowledgeEntry>().FirstOrDefault(x =>
                        string.Equals(x.EntityId, selectedId, StringComparison.Ordinal));
                    if (selected == null) selected = _grid.Items.OfType<VisualImageKnowledgeEntry>().FirstOrDefault();
                    _grid.SelectedItem = selected;
                    Select(selected);
                    _status.Text = "共 " + _items.Count + " 条图片知识；仅当前店铺可用。";
                })));
        }

        private void ApplySearch()
        {
            if (_grid == null) return;
            var query = (_search == null ? string.Empty : _search.Text ?? string.Empty).Trim();
            var view = System.Windows.Data.CollectionViewSource.GetDefaultView(_items);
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
                return haystack.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            };
            view.Refresh();
        }

        private void SetEditorEnabled(bool enabled)
        {
            if (_grid != null) _grid.IsEnabled = enabled;
            if (_search != null) _search.IsEnabled = enabled;
            if (_uploadButton != null) _uploadButton.IsEnabled = enabled;
            if (_imageName != null) _imageName.IsEnabled = enabled;
            if (_ocrText != null) _ocrText.IsEnabled = enabled;
            if (_hitInfo != null) _hitInfo.IsEnabled = enabled;
            if (_description != null) _description.IsEnabled = enabled;
            if (_deleteButton != null) _deleteButton.IsEnabled = enabled && _selected != null;
            if (_relatedKnowledgeButton != null)
                _relatedKnowledgeButton.IsEnabled = enabled && _selected != null && _openKnowledgeSearch != null;
            if (enabled) UpdateEditorActions();
            else
            {
                if (_saveButton != null) _saveButton.IsEnabled = false;
                if (_cancelButton != null) _cancelButton.IsEnabled = false;
            }
        }

        private void AttachDirtyTracking()
        {
            foreach (var field in new[] { _imageName, _ocrText, _hitInfo, _description })
                if (field != null) field.TextChanged += delegate
                {
                    if (!_loading) { _dirty = true; UpdateEditorActions(); }
                };
        }

        private void UpdateEditorActions()
        {
            if (_cancelButton != null) _cancelButton.IsEnabled = _dirty;
            if (_saveButton != null)
                _saveButton.IsEnabled = !string.IsNullOrWhiteSpace(_currentImagePath) && _ocrRecognized;
        }

        private bool ConfirmDiscardChanges(string action)
        {
            if (!_dirty) return true;
            if (MessageBox.Show(Window.GetWindow(this),
                "当前图片知识有未保存修改。继续" + action + "将放弃这些修改，是否继续？",
                "放弃未保存修改", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return false;
            // The caller clears dirty state only after it has actually discarded,
            // replaced or deleted the edited image.
            return true;
        }

        private void CancelEdit()
        {
            if (!ConfirmDiscardChanges("放弃修改")) return;
            Select(_selected);
            _status.Text = "已放弃未保存修改，恢复到当前已保存图片知识。";
        }

        private void Build()
        {
            var root = new Grid { Background = Brushes.White };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Image knowledge uses one focused editor: upload above the preview,
            // automatic OCR after upload, and save directly below the description.
            // No separate recognize toolbar or five-button command strip is shown.

            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40, GridUnitType.Star) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60, GridUnitType.Star) });
            Grid.SetRow(body, 1);
            root.Children.Add(body);

            var listPanel = new DockPanel { Margin = new Thickness(0, 0, 8, 0) };
            _search = new TextBox
            {
                Height = 32,
                Margin = new Thickness(0, 0, 0, 8),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "搜索图片名称、说明、命中信息、OCR 内容或图片 ID"
            };
            _search.TextChanged += delegate { ApplySearch(); };
            DockPanel.SetDock(_search, Dock.Top);
            listPanel.Children.Add(_search);

            _grid = new DataGrid
            {
                AutoGenerateColumns = false,
                IsReadOnly = true,
                CanUserAddRows = false,
                ItemsSource = _items,
                SelectionMode = DataGridSelectionMode.Single,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal
            };
            _grid.Columns.Add(new DataGridTextColumn
            {
                Header = "图片名称 / 说明",
                Binding = new System.Windows.Data.Binding("ImageName"),
                Width = new DataGridLength(1, DataGridLengthUnitType.Star)
            });
            _grid.Columns.Add(new DataGridTextColumn
            {
                Header = "图片说明",
                Binding = new System.Windows.Data.Binding("Description"),
                Width = new DataGridLength(1, DataGridLengthUnitType.Star)
            });
            _grid.Columns.Add(new DataGridTextColumn
            {
                Header = "命中信息",
                Binding = new System.Windows.Data.Binding("HitInfo"),
                Width = new DataGridLength(1, DataGridLengthUnitType.Star)
            });
            _grid.Columns.Add(new DataGridTextColumn
            {
                Header = "OCR 内容预览",
                Binding = new System.Windows.Data.Binding("OcrText"),
                Width = new DataGridLength(1, DataGridLengthUnitType.Star)
            });
            _grid.SelectionChanged += delegate
            {
                if (_suppressSelection) return;
                var next = _grid.SelectedItem as VisualImageKnowledgeEntry;
                if (_dirty && !ConfirmDiscardChanges("切换图片知识"))
                {
                    _suppressSelection = true;
                    _grid.SelectedItem = _selected;
                    _suppressSelection = false;
                    return;
                }
                Select(next);
            };
            listPanel.Children.Add(_grid);
            Grid.SetColumn(listPanel, 0);
            body.Children.Add(listPanel);

            var editor = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
            var uploadRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 6) };
            _uploadButton = Button("上传图片");
            _uploadButton.Click += delegate { UploadImage(); };
            DockPanel.SetDock(_uploadButton, Dock.Left);
            uploadRow.Children.Add(_uploadButton);
            _imageName = new TextBox
            {
                Height = 28,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "图片名称；留空时自动使用上传文件名"
            };
            uploadRow.Children.Add(_imageName);
            editor.Children.Add(uploadRow);
            editor.Children.Add(Label("图片预览"));
            var previewBorder = new Border
            {
                Height = 190,
                BorderBrush = new SolidColorBrush(Color.FromRgb(220, 226, 232)),
                BorderThickness = new Thickness(1),
                Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                Padding = new Thickness(6)
            };
            _preview = new Image { Stretch = Stretch.Uniform, MaxHeight = 176, MaxWidth = 720 };
            previewBorder.Child = _preview;
            editor.Children.Add(previewBorder);

            editor.Children.Add(Label("OCR 识别结果（可编辑、可删除文字）"));
            _ocrText = Multi(220);
            editor.Children.Add(_ocrText);

            editor.Children.Add(Label("命中信息（每行一条规则；必须包含 / 任一 / 排除）"));
            _hitInfo = Multi(112);
            _hitInfo.ToolTip = "必须包含：每一组都要命中；任一：至少命中一组；排除：命中任一组即拒绝。可用 | 分隔同义词。";
            editor.Children.Add(_hitInfo);

            editor.Children.Add(Label("图片说明（用于后续图片匹配和上下文理解）"));
            _description = Multi(88);
            editor.Children.Add(_description);

            var saveRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            _saveButton = Button("保存");
            _saveButton.Click += async delegate { await SaveAsync(); };
            _deleteButton = Button("删除图片知识");
            _deleteButton.Click += async delegate { await DeleteAsync(); };
            _deleteButton.IsEnabled = false;
            _relatedKnowledgeButton = Button("查看关联知识");
            _relatedKnowledgeButton.IsEnabled = false;
            _relatedKnowledgeButton.ToolTip = "按当前图片知识 ID 查找引用它的 Knowledge V2 记录";
            _relatedKnowledgeButton.Click += delegate
            {
                if (_selected == null || _openKnowledgeSearch == null) return;
                try { _openKnowledgeSearch(_selected.EntityId); }
                catch (Exception ex) { _status.Text = "打开关联知识失败：" + ex.Message; }
            };
            _cancelButton = Button("放弃修改");
            _cancelButton.IsEnabled = false;
            _cancelButton.Click += delegate { CancelEdit(); };
            saveRow.Children.Add(_saveButton);
            saveRow.Children.Add(_cancelButton);
            saveRow.Children.Add(_deleteButton);
            saveRow.Children.Add(_relatedKnowledgeButton);
            editor.Children.Add(saveRow);

            var editorScroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = editor
            };
            Grid.SetColumn(editorScroll, 1);
            body.Children.Add(editorScroll);

            _status = new TextBlock
            {
                Margin = new Thickness(0, 8, 0, 0),
                Foreground = Brushes.DimGray,
                Text = "上传图片后自动调用服务端 OCR；核对识别结果、填写图片说明，然后保存。"
            };
            Grid.SetRow(_status, 2);
            root.Children.Add(_status);
            Content = root;
        }

        private async void UploadImage()
        {
            if (_operationInProgress) return;
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择要建立图片知识的图片",
                Filter = "图片文件 (*.jpg;*.jpeg;*.png;*.webp;*.gif)|*.jpg;*.jpeg;*.png;*.webp;*.gif"
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

            try
            {
                var info = new FileInfo(dialog.FileName);
                if (info.Length <= 0 || info.Length > VisualImageKnowledgeService.MaxImageBytes)
                    throw new InvalidOperationException("图片大小必须在 1 字节至 8 MB 之间。");

                var extension = (Path.GetExtension(dialog.FileName) ?? string.Empty).ToLowerInvariant();
                if (extension != ".jpg" && extension != ".jpeg" && extension != ".png"
                    && extension != ".webp" && extension != ".gif")
                    throw new InvalidOperationException("仅支持 JPG、PNG、WEBP、GIF 图片。");
                if (!ConfirmDiscardChanges("上传另一张图片")) return;

                _suppressSelection = true;
                _grid.SelectedItem = null;
                _suppressSelection = false;
                _selected = null;
                _loading = true;
                _currentImagePath = dialog.FileName;
                _imageName.Text = Path.GetFileName(dialog.FileName);
                _currentImageSha256 = string.Empty;
                _ocrRecognized = false;
                _ocrText.Clear();
                _hitInfo.Clear();
                _description.Clear();
                _loading = false;
                _dirty = true;
                UpdateEditorActions();
                LoadPreview(_currentImagePath);
                _status.Text = "图片已上传，正在自动调用服务端 OCR…";
                await RecognizeImageAsync();
            }
            catch (Exception ex)
            {
                _status.Text = "选择图片失败：" + ex.Message;
            }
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
                _status.Text = "OCR 识别成功：共 " + _ocrText.Text.Length + " 个字符，置信度 "
                    + result.Confidence.ToString("0.000")
                    + "，引擎 " + (result.Engine ?? "服务端 OCR")
                    + (result.CacheHit ? "（缓存命中）" : string.Empty)
                    + "。可修改识别文字后填写图片说明并保存。";
            }
            catch (Exception ex)
            {
                _ocrRecognized = false;
                _status.Text = "服务端 OCR 调用异常：" + ex.Message;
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
            if (string.IsNullOrWhiteSpace(_description.Text))
            {
                _status.Text = "请填写图片说明，例如：这是手机端的账户界面截图。";
                _description.Focus();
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
            _status.Text = "正在保存图片、OCR 结果和图片说明…";
            var saveCommitted = false;
            try
            {
                // The image row and managed file commit atomically. Evidence revocation
                // is a separate idempotent step; its failure must not misreport a
                // committed save as failed (which could make a new image unretryable).
                var saved = await Task.Run(() =>
                    VisualImageKnowledgeService.Save(_shopKey, _seller, item, imagePath));
                saveCommitted = true;
                _selected = saved;
                _currentImagePath = saved.ImagePath;
                _currentImageSha256 = saved.ImageSha256;
                _ocrRecognized = true;
                _dirty = false;

                var existing = _items.FirstOrDefault(x =>
                    x != null && string.Equals(x.EntityId, saved.EntityId, StringComparison.Ordinal));
                if (existing == null) _items.Insert(0, saved);
                else _items[_items.IndexOf(existing)] = saved;

                var query = (_search == null ? string.Empty : _search.Text ?? string.Empty).Trim();
                var haystack = string.Join(" ", new[]
                {
                    saved.EntityId, saved.ImageName, saved.Description, saved.HitInfo, saved.OcrText
                });
                if (query.Length > 0 && haystack.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                    _search.Text = string.Empty;
                ApplySearch();
                var visible = _grid.Items.OfType<VisualImageKnowledgeEntry>().FirstOrDefault(x =>
                    string.Equals(x.EntityId, saved.EntityId, StringComparison.Ordinal));
                _grid.SelectedItem = visible;
                Select(visible ?? saved);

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
                    ? "图片知识已保存，后续买家图片会先按命中信息匹配，再结合当前对话和知识库判断。"
                    : "图片知识已保存；关联知识证据撤销尚未完成，系统会在后续同步中重试：" + revocationError;
            }
            catch (Exception ex)
            {
                _status.Text = saveCommitted
                    ? "图片知识已保存，但界面或后续处理未完成；请刷新核对记录：" + ex.Message
                    : "保存图片知识失败：" + ex.Message;
            }
            finally
            {
                _operationInProgress = false;
                SetEditorEnabled(true);
            }
        }

        private async Task DeleteAsync()
        {
            if (_operationInProgress || _selected == null) return;
            if (MessageBox.Show(
                Window.GetWindow(this),
                "确定删除选中的图片知识及其本地图片文件吗？",
                "删除图片知识",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            if (!ConfirmDiscardChanges("删除图片知识")) return;

            var id = _selected.EntityId;
            _operationInProgress = true;
            SetEditorEnabled(false);
            var refreshStarted = false;
            try
            {
                var deleted = await Task.Run(() =>
                    VisualImageKnowledgeService.Delete(_shopKey, _seller, id));
                _dirty = false;
                _status.Text = deleted ? "图片知识已删除。" : "图片知识不存在或已被删除。";
                Select(null);
                _grid.SelectedItem = null;
                _operationInProgress = false;
                RefreshView();
                refreshStarted = true;
            }
            catch (Exception ex)
            {
                _status.Text = "删除图片知识失败：" + ex.Message;
            }
            finally
            {
                if (!refreshStarted)
                {
                    _operationInProgress = false;
                    SetEditorEnabled(true);
                }
            }
        }

        internal void ImportImageFile(string path)
        {
            if (_operationInProgress || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            try
            {
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > VisualImageKnowledgeService.MaxImageBytes)
                    throw new InvalidOperationException("图片大小必须在 1 字节至 8 MB 之间。");
                var extension = (Path.GetExtension(path) ?? string.Empty).ToLowerInvariant();
                if (extension != ".jpg" && extension != ".jpeg" && extension != ".png"
                    && extension != ".webp" && extension != ".gif")
                    throw new InvalidOperationException("仅支持 JPG、PNG、WEBP、GIF 图片。");
                if (!ConfirmDiscardChanges("导入买家图片")) return;
                _loading = true;
                _suppressSelection = true;
                _grid.SelectedItem = null;
                _suppressSelection = false;
                _selected = null;
                _currentImagePath = path;
                _currentImageSha256 = string.Empty;
                _ocrRecognized = false;
                _imageName.Text = Path.GetFileName(path);
                _ocrText.Clear();
                _hitInfo.Clear();
                _description.Clear();
                _loading = false;
                _dirty = true;
                UpdateEditorActions();
                LoadPreview(path);
                _status.Text = "已从买家消息导入图片，正在自动执行服务端 OCR…";
                _ = RecognizeImageAsync();
            }
            catch (Exception ex)
            {
                _status.Text = "导入买家图片失败：" + ex.Message;
            }
        }

        private void Select(VisualImageKnowledgeEntry item)
        {
            _loading = true;
            _selected = item;
            _currentImagePath = item == null ? string.Empty : item.ImagePath ?? string.Empty;
            _currentImageSha256 = item == null ? string.Empty : item.ImageSha256 ?? string.Empty;
            _ocrRecognized = item != null;
            _ocrText.Text = item == null ? string.Empty : item.OcrText ?? string.Empty;
            _hitInfo.Text = item == null ? string.Empty : item.HitInfo ?? string.Empty;
            _description.Text = item == null ? string.Empty : item.Description ?? string.Empty;
            _imageName.Text = item == null ? string.Empty
                : (!string.IsNullOrWhiteSpace(item.ImageName) ? item.ImageName : Path.GetFileName(item.ImagePath ?? string.Empty));
            LoadPreview(_currentImagePath);
            _deleteButton.IsEnabled = item != null;
            if (_relatedKnowledgeButton != null)
                _relatedKnowledgeButton.IsEnabled = item != null && _openKnowledgeSearch != null;
            _status.Text = item == null
                ? "上传图片后自动执行服务端 OCR，编辑识别结果、配置命中信息并填写图片说明。"
                : "已载入图片知识。可修改 OCR 文字、命中信息或图片说明后保存。";
            _loading = false;
            _dirty = false;
            UpdateEditorActions();
        }

        private void LoadPreview(string path)
        {
            _preview.Source = null;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            try
            {
                using (var stream = File.OpenRead(path))
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                    bitmap.StreamSource = stream;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    _preview.Source = bitmap;
                }
            }
            catch (Exception ex)
            {
                _status.Text = "图片预览加载失败：" + ex.Message;
            }
        }

        private static Button Button(string text)
        {
            return KnowledgeV2ControlStyle.Button(text, 92);
        }

        private static TextBlock Label(string text)
        {
            return new TextBlock
            {
                Text = text,
                Margin = new Thickness(0, 8, 0, 4),
                Foreground = Brushes.DimGray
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
