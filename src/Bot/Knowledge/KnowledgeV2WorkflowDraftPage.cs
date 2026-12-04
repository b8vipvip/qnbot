using Bot.ChromeNs;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Bot.Knowledge
{
    /// <summary>
    /// Shop-scoped visual editor for Reception Agent workflow catalogs.
    /// The canonical JSON remains available in Advanced mode; publication is still validated,
    /// revision-CAS protected and immediately versioned by ReceptionWorkflowCatalogService.
    /// </summary>
    internal sealed class KnowledgeV2WorkflowDraftPage : UserControl, IKnowledgeV2Refreshable
    {
        private sealed class StepOption
        {
            public JObject Step { get; set; }
            public string Label { get; set; }
            public override string ToString() { return Label; }
        }

        private readonly string _seller;
        private readonly string _shopKey;
        private readonly TextBlock _status;
        private readonly TextBox _editor;
        private readonly ComboBox _flowSelector;
        private readonly TextBox _flowSearch;
        private readonly ListBox _steps;
        private readonly TextBox _stepSearch;
        private readonly TextBox _flowName;
        private readonly TextBlock _flowId;
        private readonly TextBox _flowProducts;
        private readonly TextBox _flowSkus;
        private readonly TextBox _flowKeywords;
        private readonly TextBox _initialState;
        private readonly TextBox _confidence;
        private readonly TextBox _stepState;
        private readonly TextBox _stepKeywords;
        private readonly TextBox _requiredEvidence;
        private readonly ComboBox _action;
        private readonly TextBox _replyTemplate;
        private readonly CheckBox _terminal;
        private readonly TextBox _nextState;
        private readonly TextBox _timeout;
        private JObject _catalog;
        private JObject _currentFlow;
        private JObject _currentStep;
        private bool _loading;
        private bool _dirty;
        private int _loadGeneration;
        private WrapPanel _editActions;
        private Button _publishButton;
        private Button _discardButton;

        public KnowledgeV2WorkflowDraftPage(string seller, string shopKey)
        {
            _seller = (seller ?? string.Empty).Trim();
            _shopKey = (shopKey ?? string.Empty).Trim();

            var root = new DockPanel { Margin = new Thickness(12), LastChildFill = true };
            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            header.Children.Add(new TextBlock
            {
                Text = "高级流程覆盖",
                FontSize = 22,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(34, 47, 66))
            });
            header.Children.Add(new TextBlock
            {
                Text = "Reception Agent 接待流程",
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(145, 155, 168)),
                Margin = new Thickness(0, 2, 0, 2)
            });
            header.Children.Add(new TextBlock
            {
                Text = "正常情况下由 Knowledge V2 Agent 从真实会话证据自动学习和更新流程。只有需要人工修正 Agent 已生成策略时才进入此高级编辑器；发布会覆盖当前流程目录，务必确认保留其他有效流程。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 5, 0, 8),
                Foreground = new SolidColorBrush(Color.FromRgb(112, 124, 141))
            });

            _editActions = new WrapPanel { Visibility = Visibility.Collapsed };
            _publishButton = ActionButton("发布人工覆盖", 104);
            _publishButton.Click += (s, e) => Publish();
            _editActions.Children.Add(_publishButton);
            _discardButton = ActionButton("放弃修改", 88);
            _discardButton.Click += (s, e) => DiscardChanges();
            _editActions.Children.Add(_discardButton);
            header.Children.Add(_editActions);

            _status = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromRgb(102, 116, 135)),
                Margin = new Thickness(0, 8, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };
            header.Children.Add(_status);
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            var flowBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10), LastChildFill = true };
            var flowLabel = new TextBlock
            {
                Text = "当前流程",
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            DockPanel.SetDock(flowLabel, Dock.Left);
            flowBar.Children.Add(flowLabel);
            _flowSearch = new TextBox
            {
                Width = 190,
                Height = 32,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "搜索流程名称或流程 ID"
            };
            _flowSearch.TextChanged += delegate { ApplyFlowSearch(); };
            DockPanel.SetDock(_flowSearch, Dock.Left);
            flowBar.Children.Add(_flowSearch);
            _flowSelector = new ComboBox
            {
                Height = 34,
                MinWidth = 280,
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "选择当前接待流程；右键可新增或删除流程"
            };
            _flowSelector.SelectionChanged += (s, e) => OnFlowSelectionChanged();
            var flowMenu = new ContextMenu();
            var addFlow = new MenuItem { Header = "新增流程" };
            addFlow.Click += delegate { AddFlow(); };
            var deleteFlow = new MenuItem { Header = "删除当前流程…" };
            deleteFlow.Click += delegate { DeleteFlow(); };
            flowMenu.Items.Add(addFlow);
            flowMenu.Items.Add(deleteFlow);
            flowMenu.Opened += delegate { deleteFlow.IsEnabled = _currentFlow != null; };
            _flowSelector.ContextMenu = flowMenu;
            flowBar.Children.Add(_flowSelector);
            DockPanel.SetDock(flowBar, Dock.Top);
            root.Children.Add(flowBar);

            var main = new Grid();
            main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34, GridUnitType.Star) });
            main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66, GridUnitType.Star) });

            var stepPanel = new DockPanel
            {
                Margin = new Thickness(0, 0, 10, 0),
                Background = Brushes.White
            };
            var stepHeading = new StackPanel { Margin = new Thickness(8, 6, 8, 8) };
            stepHeading.Children.Add(new TextBlock
            {
                Text = "流程步骤",
                FontSize = 15,
                FontWeight = FontWeights.SemiBold
            });
            stepHeading.Children.Add(new TextBlock
            {
                Text = "选择步骤后，在右侧编辑动作和证据要求；右键列表可新增或删除步骤。",
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(122, 134, 151)),
                Margin = new Thickness(0, 3, 0, 0)
            });
            DockPanel.SetDock(stepHeading, Dock.Top);
            stepPanel.Children.Add(stepHeading);
            _stepSearch = new TextBox
            {
                Height = 30,
                Margin = new Thickness(4, 0, 4, 6),
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "搜索步骤名称、状态 ID、触发关键词或动作"
            };
            _stepSearch.TextChanged += delegate { ApplyStepSearch(); };
            DockPanel.SetDock(_stepSearch, Dock.Top);
            stepPanel.Children.Add(_stepSearch);
            _steps = new ListBox
            {
                Margin = new Thickness(4),
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                ToolTip = "右键步骤列表可新增或删除步骤"
            };
            _steps.SelectionChanged += (s, e) => OnStepSelectionChanged();
            var stepMenu = new ContextMenu();
            var addStep = new MenuItem { Header = "新增步骤" };
            addStep.Click += delegate { AddStep(); };
            var deleteStep = new MenuItem { Header = "删除当前步骤…" };
            deleteStep.Click += delegate { DeleteStep(); };
            stepMenu.Items.Add(addStep);
            stepMenu.Items.Add(deleteStep);
            stepMenu.Opened += delegate
            {
                addStep.IsEnabled = _currentFlow != null;
                var steps = _currentFlow == null ? null : _currentFlow["steps"] as JArray;
                deleteStep.IsEnabled = _currentStep != null && steps != null && steps.Count > 1;
            };
            _steps.ContextMenu = stepMenu;
            _steps.PreviewMouseRightButtonDown += (s, e) =>
            {
                var source = e.OriginalSource as DependencyObject;
                var container = ItemsControl.ContainerFromElement(_steps, source) as ListBoxItem;
                _steps.SelectedItem = container == null ? null : container.Content;
            };
            stepPanel.Children.Add(_steps);
            Grid.SetColumn(stepPanel, 0);
            main.Children.Add(stepPanel);

            var detailBorder = new Border
            {
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 231, 238)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12)
            };
            var detailScroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var detail = new StackPanel { Margin = new Thickness(2, 0, 6, 10) };
            detailScroll.Content = detail;

            AddSection(detail, "流程基本信息");
            _flowName = Field(detail, "流程名称", false, 34);
            _flowId = new TextBlock
            {
                Text = "流程 ID：加载后显示",
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(133, 145, 160)),
                Margin = new Thickness(0, 2, 0, 8)
            };
            detail.Children.Add(_flowId);
            _flowProducts = Field(detail, "适用商品 ID（每行一项）", true, 52);
            _flowSkus = Field(detail, "适用 SKU ID（每行一项，可选）", true, 52);
            _flowKeywords = Field(detail, "买家触发关键词（每行一项，最多 8 项）", true, 52);
            _initialState = Field(detail, "流程起始状态", false, 32);
            _confidence = Field(detail, "流程置信度（0 到 1）", false, 32);

            AddSection(detail, "当前步骤");
            _stepState = Field(detail, "步骤名称 / 状态 ID", false, 32);
            _stepKeywords = Field(detail, "此步骤触发关键词（每行一项）", true, 48);
            _requiredEvidence = Field(detail, "必须具备的证据（每行一项）", true, 72);
            _requiredEvidence.ToolTip = "可填写：买家消息、图片消息、订单快照、视觉识别结果、人工纠正记录、已核验账户快照。每个步骤至少需要一种证据。";
            _action = ActionCombo(detail);
            _replyTemplate = Field(detail, "发给买家的回复 / 补充资料提示", true, 78);
            _replyTemplate.ToolTip = "ASK_EVIDENCE、REPLY 和 REPLY_REVIEWED 必须填写。REPLY / REPLY_REVIEWED 还必须具备人工纠正证据。";
            _terminal = new CheckBox
            {
                Content = "这是流程的结束步骤",
                Margin = new Thickness(0, 8, 0, 6)
            };
            detail.Children.Add(_terminal);
            _nextState = Field(detail, "下一步状态 ID（结束步骤可填写自身状态）", false, 32);
            _timeout = Field(detail, "等待超时分钟（0 到 10080）", false, 32);

            var flowHint = new TextBlock
            {
                Text = "安全限制：流程只能等待、索取证据、转人工或在证据满足时提出回复意图；不能授权付款、充值、退款、账号修改或实际履约。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(125, 136, 151)),
                Margin = new Thickness(0, 12, 0, 8)
            };
            detail.Children.Add(flowHint);

            var advanced = new Expander
            {
                Header = "高级模式：查看 / 编辑完整流程 JSON",
                IsExpanded = false,
                Margin = new Thickness(0, 8, 0, 8)
            };
            var advancedPanel = new StackPanel { Margin = new Thickness(8) };
            var rollback = ActionButton("回滚上一发布版本", 124);
            rollback.Click += (s, e) => Rollback();
            advancedPanel.Children.Add(rollback);
            advancedPanel.Children.Add(new TextBlock
            {
                Text = "普通维护建议使用上方表单。若直接修改 JSON，请点击“从 JSON 同步表单”后再发布；发布仍会执行完整 schema、证据、状态跳转和 ShopKey 修订校验。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(125, 136, 151)),
                Margin = new Thickness(0, 0, 0, 6)
            });
            var applyJson = ActionButton("从 JSON 同步表单", 126);
            applyJson.Click += (s, e) => ApplyAdvancedJson();
            advancedPanel.Children.Add(applyJson);
            _editor = new TextBox
            {
                AcceptsReturn = true,
                AcceptsTab = true,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                Height = 190,
                Margin = new Thickness(0, 8, 0, 0),
                Background = new SolidColorBrush(Color.FromRgb(248, 249, 252))
            };
            advancedPanel.Children.Add(_editor);
            advanced.Content = advancedPanel;
            detail.Children.Add(advanced);

            detailBorder.Child = detailScroll;
            Grid.SetColumn(detailBorder, 1);
            main.Children.Add(detailBorder);
            root.Children.Add(main);
            Content = root;
            AttachDirtyTracking();
            KnowledgeV2PageLifecycle.LoadOnce(this, RefreshView);
        }

        public void RefreshView()
        {
            RefreshView(false);
        }

        private void RefreshView(bool discardConfirmed)
        {
            if (_dirty && !discardConfirmed && MessageBox.Show(Window.GetWindow(this),
                "当前有尚未发布的人工修改。刷新将放弃这些修改，是否继续？",
                "放弃未发布修改", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            // Keep dirty state until the authoritative published catalog is read and parsed.
            var generation = ++_loadGeneration;
            _status.Text = "正在读取当前店铺已发布流程...";
            Task.Run(() => ReceptionWorkflowCatalogService.GetActiveJson(_seller, _shopKey))
                .ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (generation != _loadGeneration) return;
                    if (t.IsFaulted)
                    {
                        _loading = false;
                        _status.Text = "读取失败：" + t.Exception.GetBaseException().Message;
                        return;
                    }
                    try
                    {
                        _loading = true;
                        _editor.Text = t.Result ?? string.Empty;
                        LoadCatalog(_editor.Text);
                        SetClean();
                        _status.Text = "已读取当前发布版本。目录修订号会在发布时自动递增；其他设备已发布新版本时，本次发布会被拒绝并要求刷新。";
                    }
                    catch (Exception ex)
                    {
                        _loading = false;
                        _status.Text = "流程目录解析失败，原始 JSON 保留在高级模式中：" + ex.Message;
                    }
                })));
        }

        private void AttachDirtyTracking()
        {
            var fields = new[]
            {
                _editor, _flowName, _flowProducts, _flowSkus, _flowKeywords,
                _initialState, _confidence, _stepState, _stepKeywords,
                _requiredEvidence, _replyTemplate, _nextState, _timeout
            };
            foreach (var field in fields)
                if (field != null) field.TextChanged += delegate { if (!_loading) MarkDirty(); };
            if (_action != null) _action.SelectionChanged += delegate { if (!_loading) MarkDirty(); };
            if (_terminal != null)
            {
                _terminal.Checked += delegate { if (!_loading) MarkDirty(); };
                _terminal.Unchecked += delegate { if (!_loading) MarkDirty(); };
            }
        }

        private void MarkDirty()
        {
            _dirty = true;
            UpdateEditActions();
        }

        private void SetClean()
        {
            _dirty = false;
            UpdateEditActions();
        }

        private void UpdateEditActions()
        {
            var visible = _dirty ? Visibility.Visible : Visibility.Collapsed;
            if (_editActions != null) _editActions.Visibility = visible;
            if (_publishButton != null) _publishButton.IsEnabled = _dirty;
            if (_discardButton != null) _discardButton.IsEnabled = _dirty;
        }

        private void DiscardChanges()
        {
            if (!_dirty)
            {
                _status.Text = "当前没有未发布的人工修改。";
                return;
            }
            if (MessageBox.Show(Window.GetWindow(this),
                "放弃当前所有未发布修改，并重新读取 Agent 当前生效的流程目录？",
                "放弃修改", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            RefreshView(true);
        }

        private void LoadCatalog(string json)
        {
            var catalog = JObject.Parse(json ?? string.Empty);
            if (!(catalog["flows"] is JArray))
                throw new InvalidOperationException("流程目录缺少 flows 列表。");
            _catalog = catalog;
            LoadFlowSelector(null);
            SetClean();
        }

        private void LoadFlowSelector(JObject selectFlow)
        {
            _loading = true;
            _flowSelector.Items.Clear();
            var flows = _catalog == null ? null : _catalog["flows"] as JArray;
            if (flows != null)
            {
                foreach (var flow in flows.OfType<JObject>())
                {
                    var name = Convert.ToString(flow["flow_name"]);
                    var id = Convert.ToString(flow["flow_id"]);
                    var query = (_flowSearch == null ? string.Empty : _flowSearch.Text ?? string.Empty).Trim();
                    if (query.Length > 0 && ((name ?? string.Empty) + " " + (id ?? string.Empty))
                        .IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    _flowSelector.Items.Add(new ComboBoxItem
                    {
                        Content = (string.IsNullOrWhiteSpace(name) ? "未命名流程" : name) + "  ·  " + id,
                        Tag = flow
                    });
                }
            }
            ComboBoxItem selected = null;
            if (selectFlow != null)
                selected = _flowSelector.Items.OfType<ComboBoxItem>().FirstOrDefault(x => ReferenceEquals(x.Tag, selectFlow));
            if (selected == null) selected = _flowSelector.Items.OfType<ComboBoxItem>().FirstOrDefault();
            _flowSelector.SelectedItem = selected;
            _loading = false;
            LoadFlow(selected == null ? null : selected.Tag as JObject);
        }

        private void ApplyFlowSearch()
        {
            if (_loading || _flowSelector == null || _catalog == null) return;
            try
            {
                CommitStepEditor();
                CommitFlowEditor();
            }
            catch (Exception ex)
            {
                _status.Text = "当前流程有未完成或无效的编辑，无法切换搜索结果：" + ex.Message;
                return;
            }
            LoadFlowSelector(_currentFlow);
        }

        private void OnFlowSelectionChanged()
        {
            if (_loading) return;
            try
            {
                CommitStepEditor();
                CommitFlowEditor();
                var selected = _flowSelector.SelectedItem as ComboBoxItem;
                LoadFlow(selected == null ? null : selected.Tag as JObject);
            }
            catch (Exception ex)
            {
                _status.Text = "当前流程有未完成或无效的编辑，已保留原选择：" + ex.Message;
                _loading = true;
                var current = _flowSelector.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(x => ReferenceEquals(x.Tag, _currentFlow));
                _flowSelector.SelectedItem = current;
                _loading = false;
            }
        }

        private void LoadFlow(JObject flow)
        {
            _loading = true;
            _currentFlow = flow;
            _currentStep = null;
            _flowName.Text = flow == null ? string.Empty : Convert.ToString(flow["flow_name"]) ?? string.Empty;
            _flowId.Text = flow == null
                ? "尚无流程。点击“新增流程”创建第一条。"
                : "流程 ID：" + Convert.ToString(flow["flow_id"]) + "  ·  版本 " + Convert.ToString(flow["flow_version"]);
            _flowProducts.Text = flow == null ? string.Empty : ArrayText(flow["product_ids"]);
            _flowSkus.Text = flow == null ? string.Empty : ArrayText(flow["sku_ids"]);
            _flowKeywords.Text = flow == null ? string.Empty : ArrayText(flow["trigger_keywords"]);
            _initialState.Text = flow == null ? string.Empty : Convert.ToString(flow["initial_state"]) ?? string.Empty;
            _confidence.Text = flow == null
                ? "0"
                : (flow.Value<double?>("confidence") ?? 0).ToString("0.00", CultureInfo.InvariantCulture);

            _steps.Items.Clear();
            var steps = flow == null ? null : flow["steps"] as JArray;
            var query = (_stepSearch == null ? string.Empty : _stepSearch.Text ?? string.Empty).Trim();
            if (steps != null)
            {
                foreach (var step in steps.OfType<JObject>())
                {
                    var label = StepLabel(step);
                    var haystack = label + " " + Convert.ToString(step["state"]) + " "
                        + ArrayText(step["trigger_keywords"]) + " " + Convert.ToString(step["action"]);
                    if (query.Length > 0 && haystack.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    _steps.Items.Add(new StepOption { Step = step, Label = label });
                }
            }
            if (_steps.Items.Count > 0) _steps.SelectedIndex = 0;
            _loading = false;
            var option = _steps.SelectedItem as StepOption;
            LoadStep(option == null ? null : option.Step);
        }

        private void ApplyStepSearch()
        {
            if (_loading || _steps == null || _currentFlow == null) return;
            try { CommitStepEditor(); }
            catch (Exception ex)
            {
                _status.Text = "当前步骤有未完成或无效的编辑，无法筛选步骤：" + ex.Message;
                return;
            }
            var current = _currentStep;
            var query = (_stepSearch == null ? string.Empty : _stepSearch.Text ?? string.Empty).Trim();
            _loading = true;
            _steps.Items.Clear();
            var steps = _currentFlow["steps"] as JArray;
            if (steps != null)
            {
                foreach (var step in steps.OfType<JObject>())
                {
                    var label = StepLabel(step);
                    var haystack = label + " " + Convert.ToString(step["state"]) + " "
                        + ArrayText(step["trigger_keywords"]) + " " + Convert.ToString(step["action"]);
                    if (query.Length > 0 && haystack.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    _steps.Items.Add(new StepOption { Step = step, Label = label });
                }
            }
            var selected = _steps.Items.OfType<StepOption>()
                .FirstOrDefault(x => ReferenceEquals(x.Step, current))
                ?? _steps.Items.OfType<StepOption>().FirstOrDefault();
            _steps.SelectedItem = selected;
            _loading = false;
            LoadStep(selected == null ? null : selected.Step);
        }

        private void OnStepSelectionChanged()
        {
            if (_loading) return;
            try
            {
                CommitStepEditor();
                var option = _steps.SelectedItem as StepOption;
                LoadStep(option == null ? null : option.Step);
            }
            catch (Exception ex)
            {
                _status.Text = "当前步骤有未完成或无效的编辑，已保留原步骤：" + ex.Message;
                _loading = true;
                var current = _steps.Items.OfType<StepOption>()
                    .FirstOrDefault(x => ReferenceEquals(x.Step, _currentStep));
                _steps.SelectedItem = current;
                _loading = false;
            }
        }

        private void LoadStep(JObject step)
        {
            _loading = true;
            _currentStep = step;
            _stepState.Text = step == null ? string.Empty : Convert.ToString(step["state"]) ?? string.Empty;
            _stepKeywords.Text = step == null ? string.Empty : ArrayText(step["trigger_keywords"]);
            _requiredEvidence.Text = step == null ? string.Empty : EvidenceArrayText(step["required_evidence"]);
            SetAction(_action, step == null ? "WAIT" : Convert.ToString(step["action"]));
            _replyTemplate.Text = step == null ? string.Empty : Convert.ToString(step["reply_template"]) ?? string.Empty;
            _terminal.IsChecked = step != null && (step.Value<bool?>("terminal") ?? false);
            _nextState.Text = step == null ? string.Empty : Convert.ToString(step["next_state"]) ?? string.Empty;
            _timeout.Text = step == null ? "60" : Convert.ToString(step["timeout_minutes"]) ?? "60";
            _loading = false;
        }

        private void CommitFlowEditor()
        {
            if (_currentFlow == null) return;
            _currentFlow["flow_name"] = _flowName.Text.Trim();
            _currentFlow["product_ids"] = ToJArray(ToArray(_flowProducts.Text));
            _currentFlow["sku_ids"] = ToJArray(ToArray(_flowSkus.Text));
            _currentFlow["trigger_keywords"] = ToJArray(ToArray(_flowKeywords.Text));
            _currentFlow["initial_state"] = _initialState.Text.Trim();
            double confidence;
            if (!double.TryParse(_confidence.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out confidence)
                || double.IsNaN(confidence) || double.IsInfinity(confidence) || confidence < 0 || confidence > 1)
                throw new InvalidOperationException("流程置信度必须是 0 到 1 之间的数字。");
            _currentFlow["confidence"] = confidence;
            _currentFlow["updated_at_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        }

        private void CommitStepEditor()
        {
            if (_currentStep == null) return;
            var action = GetAction();
            if (action == "READ_ONLY_TOOL"
                || (action != "WAIT" && action != "ASK_EVIDENCE" && action != "HANDOFF"
                    && action != "REPLY" && action != "REPLY_REVIEWED"))
                throw new InvalidOperationException("当前步骤包含旧版不支持的动作，无法发布；请改为等待、补充证据、转人工或安全回复。");
            var evidence = ToArray(_requiredEvidence.Text).Select(EvidenceValue).ToList();
            if (evidence.Count == 0) evidence.Add("buyer_message");
            if ((action == "REPLY" || action == "REPLY_REVIEWED")
                && !evidence.Contains("manual_correction", StringComparer.Ordinal))
                evidence.Add("manual_correction");
            int timeout;
            if (!int.TryParse(_timeout.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out timeout)
                || timeout < 0 || timeout > 10080)
                throw new InvalidOperationException("等待超时必须是 0 到 10080 之间的整数分钟。");
            _currentStep["state"] = _stepState.Text.Trim();
            _currentStep["trigger_keywords"] = ToJArray(ToArray(_stepKeywords.Text));
            _currentStep["required_evidence"] = ToJArray(evidence);
            _currentStep["action"] = action;
            _currentStep["reply_template"] = _replyTemplate.Text;
            _currentStep["terminal"] = _terminal.IsChecked == true;
            _currentStep["next_state"] = _nextState.Text.Trim();
            _currentStep["timeout_minutes"] = timeout;
            if (_currentFlow != null)
                _currentFlow["updated_at_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        }

        private void AddFlow()
        {
            try
            {
                CommitStepEditor();
                CommitFlowEditor();
                if (_catalog == null) throw new InvalidOperationException("请先刷新当前流程目录。");
                var flows = _catalog["flows"] as JArray;
                if (flows == null) { flows = new JArray(); _catalog["flows"] = flows; }
                var id = "flow-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var step = new JObject
                {
                    ["state"] = "start",
                    ["trigger_keywords"] = new JArray(),
                    ["required_evidence"] = ToJArray(new List<string> { "buyer_message" }),
                    ["action"] = "WAIT",
                    ["reply_template"] = string.Empty,
                    ["terminal"] = false,
                    ["next_state"] = "start",
                    ["timeout_minutes"] = 60
                };
                var flow = new JObject
                {
                    ["flow_id"] = id,
                    ["flow_version"] = 1,
                    ["status"] = "active",
                    ["flow_name"] = "新接待流程",
                    ["trigger_keywords"] = new JArray(),
                    ["initial_state"] = "start",
                    ["product_ids"] = new JArray(),
                    ["sku_ids"] = new JArray(),
                    ["confidence"] = 0,
                    ["source_evidence"] = new JArray(),
                    ["updated_at_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                    ["steps"] = new JArray(step)
                };
                flows.Add(flow);
                _editor.Text = _catalog.ToString(Formatting.Indented);
                LoadFlowSelector(flow);
                MarkDirty();
                _status.Text = "已新增人工流程草稿。填写商品范围、触发条件和步骤后，确认保留其他 Agent 流程再发布。";
            }
            catch (Exception ex) { _status.Text = "新增流程失败：" + ex.Message; }
        }

        private void DeleteFlow()
        {
            if (_currentFlow == null || _catalog == null) return;
            if (MessageBox.Show("确定删除当前流程？删除只会在下一次成功发布时生效。",
                "删除接待流程", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            try
            {
                CommitStepEditor();
                CommitFlowEditor();
                var flows = _catalog["flows"] as JArray;
                if (flows != null) flows.Remove(_currentFlow);
                _currentFlow = null;
                _currentStep = null;
                _editor.Text = _catalog.ToString(Formatting.Indented);
                LoadFlowSelector(null);
                MarkDirty();
                _status.Text = "当前流程已从本地编辑目录移除；尚未发布，线上版本未改变。";
            }
            catch (Exception ex) { _status.Text = "删除失败，当前流程未移除：" + ex.Message; }
        }

        private void AddStep()
        {
            try
            {
                if (_currentFlow == null) throw new InvalidOperationException("请先选择或新增一个流程。");
                CommitStepEditor();
                CommitFlowEditor();
                var steps = _currentFlow["steps"] as JArray;
                if (steps == null) { steps = new JArray(); _currentFlow["steps"] = steps; }
                var index = steps.Count + 1;
                var state = "step-" + index.ToString(CultureInfo.InvariantCulture);
                while (steps.OfType<JObject>().Any(x => string.Equals(Convert.ToString(x["state"]), state, StringComparison.Ordinal)))
                {
                    index++;
                    state = "step-" + index.ToString(CultureInfo.InvariantCulture);
                }
                var step = new JObject
                {
                    ["state"] = state,
                    ["trigger_keywords"] = new JArray(),
                    ["required_evidence"] = ToJArray(new List<string> { "buyer_message" }),
                    ["action"] = "WAIT",
                    ["reply_template"] = string.Empty,
                    ["terminal"] = false,
                    ["next_state"] = state,
                    ["timeout_minutes"] = 60
                };
                steps.Add(step);
                _editor.Text = _catalog.ToString(Formatting.Indented);
                RefreshStepList(step);
                MarkDirty();
                _status.Text = "已新增步骤。请配置证据要求、动作和下一状态。";
            }
            catch (Exception ex) { _status.Text = "新增步骤失败：" + ex.Message; }
        }

        private void DeleteStep()
        {
            if (_currentFlow == null || _currentStep == null) return;
            var steps = _currentFlow["steps"] as JArray;
            if (steps == null || steps.Count <= 1)
            {
                _status.Text = "每条流程至少需要保留一个步骤。";
                return;
            }
            if (MessageBox.Show("确定删除当前步骤？指向该步骤的下一状态会调整到第一条保留步骤。",
                "删除流程步骤", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            try
            {
                CommitStepEditor();
                CommitFlowEditor();
                var removedState = Convert.ToString(_currentStep["state"]);
                steps.Remove(_currentStep);
                var firstState = Convert.ToString(((JObject)steps[0])["state"]);
                foreach (var step in steps.OfType<JObject>())
                    if (string.Equals(Convert.ToString(step["next_state"]), removedState, StringComparison.Ordinal))
                        step["next_state"] = firstState;
                if (string.Equals(Convert.ToString(_currentFlow["initial_state"]), removedState, StringComparison.Ordinal))
                    _currentFlow["initial_state"] = firstState;
                _editor.Text = _catalog.ToString(Formatting.Indented);
                RefreshStepList(null);
                MarkDirty();
                _status.Text = "步骤已移除；请检查剩余步骤的跳转关系后再发布。";
            }
            catch (Exception ex) { _status.Text = "删除步骤失败，当前步骤未移除：" + ex.Message; }
        }

        private void RefreshStepList(JObject selectStep)
        {
            _loading = true;
            _steps.Items.Clear();
            var steps = _currentFlow == null ? null : _currentFlow["steps"] as JArray;
            if (steps != null)
            {
                foreach (var step in steps.OfType<JObject>())
                    _steps.Items.Add(new StepOption { Step = step, Label = StepLabel(step) });
            }
            StepOption selected = null;
            if (selectStep != null)
                selected = _steps.Items.OfType<StepOption>().FirstOrDefault(x => ReferenceEquals(x.Step, selectStep));
            if (selected == null) selected = _steps.Items.OfType<StepOption>().FirstOrDefault();
            _steps.SelectedItem = selected;
            _loading = false;
            LoadStep(selected == null ? null : selected.Step);
        }

        private void ApplyAdvancedJson()
        {
            try
            {
                var catalog = JObject.Parse(_editor.Text ?? string.Empty);
                if (!(catalog["flows"] is JArray))
                    throw new InvalidOperationException("JSON 中必须包含 flows 数组。");
                _catalog = catalog;
                LoadFlowSelector(null);
                MarkDirty();
                _status.Text = "已从高级 JSON 同步表单。请检查流程和步骤后再发布。";
            }
            catch (Exception ex) { _status.Text = "JSON 无法解析，表单未更新：" + ex.Message; }
        }

        private void Publish()
        {
            try
            {
                CommitStepEditor();
                CommitFlowEditor();
                if (_catalog == null) throw new InvalidOperationException("请先读取当前流程目录。");
                _editor.Text = _catalog.ToString(Formatting.Indented);
                if (MessageBox.Show(Window.GetWindow(this),
                    "这会发布当前流程目录，并覆盖 Agent 已学习的同店铺流程版本。确认已保留所有仍需使用的流程后再继续。",
                    "确认发布人工覆盖", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
                _status.Text = ReceptionWorkflowCatalogService.Publish(_seller, _editor.Text, _shopKey);
                SetClean();
                RefreshView();
            }
            catch (Exception ex)
            {
                _status.Text = "发布失败；当前生效版本未被覆盖：" + ex.Message
                    + "。如果提示目录已被其他设备更新，请先刷新再重新编辑。";
            }
        }

        private void Rollback()
        {
            if (_dirty && MessageBox.Show(Window.GetWindow(this),
                "回滚会放弃当前未发布的人工修改，是否继续？",
                "放弃未发布修改", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            if (MessageBox.Show("立即回滚到上一有效发布版本？回滚会生成新的修订版本。",
                "回滚接待流程", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            try
            {
                _status.Text = ReceptionWorkflowCatalogService.RollbackToPreviousPublished(_seller, _shopKey);
                SetClean();
                RefreshView();
            }
            catch (Exception ex)
            {
                _status.Text = "回滚失败；当前生效版本未被覆盖：" + ex.Message;
            }
        }

        private static string StepLabel(JObject step)
        {
            var state = Convert.ToString(step["state"]);
            var action = Convert.ToString(step["action"]);
            return (string.IsNullOrWhiteSpace(state) ? "未命名步骤" : state) + "  ·  " + ActionLabel(action);
        }

        private static string ActionLabel(string action)
        {
            switch (action)
            {
                case "WAIT": return "等待";
                case "ASK_EVIDENCE": return "请求补充证据";
                case "HANDOFF": return "转人工";
                case "REPLY": return "有证据后回复";
                case "REPLY_REVIEWED": return "人工回复证据确认";
                case "READ_ONLY_TOOL": return "旧配置动作（不可发布）";
                default: return string.IsNullOrWhiteSpace(action) ? "未设置动作" : action;
            }
        }

        private static void AddSection(Panel panel, string title)
        {
            panel.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(52, 66, 86)),
                Margin = new Thickness(0, 12, 0, 5)
            });
        }

        private static TextBox Field(Panel panel, string label, bool multiline, double height)
        {
            panel.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(88, 101, 120)),
                Margin = new Thickness(0, 7, 0, 3)
            });
            var box = new TextBox
            {
                Height = height,
                AcceptsReturn = multiline,
                AcceptsTab = multiline,
                TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
                VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center,
                Padding = new Thickness(7, 5, 7, 5),
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 6)
            };
            KnowledgeV2ControlStyle.ApplyTextBox(box);
            panel.Children.Add(box);
            return box;
        }

        private static ComboBox ActionCombo(Panel panel)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "机器人执行动作",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(88, 101, 120)),
                Margin = new Thickness(0, 7, 0, 3)
            });
            var combo = new ComboBox
            {
                Height = 32,
                Margin = new Thickness(0, 0, 0, 6),
                VerticalContentAlignment = VerticalAlignment.Center,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 12
            };
            combo.Items.Add(new ComboBoxItem { Content = "等待后续消息", Tag = "WAIT" });
            combo.Items.Add(new ComboBoxItem { Content = "请求买家补充证据", Tag = "ASK_EVIDENCE" });
            combo.Items.Add(new ComboBoxItem { Content = "转人工客服", Tag = "HANDOFF" });
            combo.Items.Add(new ComboBoxItem { Content = "有证据后回复", Tag = "REPLY" });
            combo.Items.Add(new ComboBoxItem { Content = "人工回复证据确认后回复", Tag = "REPLY_REVIEWED" });
            panel.Children.Add(combo);
            return combo;
        }

        private static void SetAction(ComboBox combo, string action)
        {
            var selected = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(x =>
                string.Equals(Convert.ToString(x.Tag), action, StringComparison.Ordinal));
            if (selected == null && !string.IsNullOrWhiteSpace(action))
            {
                selected = new ComboBoxItem
                {
                    Content = "旧配置动作（不可发布）： " + action,
                    Tag = action,
                    IsEnabled = false
                };
                combo.Items.Add(selected);
            }
            combo.SelectedItem = selected ?? combo.Items.OfType<ComboBoxItem>().FirstOrDefault();
        }

        private string GetAction()
        {
            var selected = _action.SelectedItem as ComboBoxItem;
            return selected == null ? "WAIT" : Convert.ToString(selected.Tag);
        }

        private static string EvidenceArrayText(JToken token)
        {
            var values = ArrayTextValues(token).Select(EvidenceLabel);
            return string.Join(Environment.NewLine, values);
        }

        private static string EvidenceLabel(string value)
        {
            switch (value)
            {
                case "order_snapshot": return "订单快照";
                case "buyer_message": return "买家消息";
                case "image_message": return "图片消息";
                case "vision_observation": return "视觉识别结果";
                case "manual_correction": return "人工纠正记录";
                case "verified_account_snapshot": return "已核验账户快照";
                default: return value;
            }
        }

        private static string EvidenceValue(string value)
        {
            switch ((value ?? string.Empty).Trim())
            {
                case "订单快照": return "order_snapshot";
                case "买家消息": return "buyer_message";
                case "图片消息": return "image_message";
                case "视觉识别结果": return "vision_observation";
                case "人工纠正记录": return "manual_correction";
                case "已核验账户快照": return "verified_account_snapshot";
                default: return (value ?? string.Empty).Trim();
            }
        }

        private static List<string> ArrayTextValues(JToken token)
        {
            var array = token as JArray;
            if (array == null) return new List<string>();
            return array.Where(x => x != null && x.Type == JTokenType.String)
                .Select(x => Convert.ToString(x)).ToList();
        }

        private static string ArrayText(JToken token)
        {
            return string.Join(Environment.NewLine, ArrayTextValues(token));
        }

        private static List<string> ToArray(string text)
        {
            return (text ?? string.Empty)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        private static JArray ToJArray(IEnumerable<string> values)
        {
            var array = new JArray();
            foreach (var value in values ?? Enumerable.Empty<string>()) array.Add(value);
            return array;
        }

        private static Button ActionButton(string text, double width)
        {
            return KnowledgeV2ControlStyle.Button(text, width);
        }
    }
}