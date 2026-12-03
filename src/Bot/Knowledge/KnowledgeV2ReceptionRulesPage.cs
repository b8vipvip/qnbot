using Bot.ChromeNs;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Bot.Knowledge
{
    /// <summary>
    /// Human-friendly ShopKey-scoped reception policy editor.
    /// The validated V3 JSON remains the persistence contract; ordinary operators edit business
    /// labels and lists, while the raw document is available only in a collapsed advanced section.
    /// </summary>
    internal sealed class KnowledgeV2ReceptionRulesPage : UserControl, IKnowledgeV2Refreshable
    {
        private sealed class VisualRuleOption
        {
            public JObject Rule { get; set; }
            public string Label { get; set; }
            public override string ToString() { return Label; }
        }

        private readonly string _seller;
        private string _expectedFingerprint = string.Empty;
        // Retained as the canonical validated document buffer and for the advanced editor.
        private readonly TextBox _editor;
        private readonly TextBox _visualRules;
        private readonly ListBox _visualRuleList;
        private readonly TextBox _visualRuleId;
        private readonly TextBox _visualRuleAllGroups;
        private readonly TextBox _visualRulePositiveGroups;
        private readonly TextBox _visualRuleAny;
        private readonly TextBox _visualRuleNone;
        private readonly TextBox _visualRuleNonePositive;
        private readonly TextBox _visualRuleReply;
        private readonly TextBox _visualRuleReason;
        private readonly TextBox _visualRuleStage;
        private JArray _visualRuleCatalog = new JArray();
        private JObject _selectedVisualRule;
        private bool _visualRuleLoading;
        private readonly TextBlock _status;
        private readonly CheckBox _enabled;
        private readonly CheckBox _enableAutoGuidance;
        private readonly CheckBox _enablePhoneWait;
        private readonly TextBox _productIds;
        private readonly TextBox _quarantineKnowledgeIds;
        private readonly TextBox _guideUrl;
        private readonly TextBox _policyPrompt;
        private readonly TextBox _quarantineTextPatterns;
        private readonly TextBox _blockedOutgoingPatterns;
        private readonly TextBox _visualUncertainPatterns;
        private readonly TextBox _visualUncertainReply;
        private readonly TextBox _photoInstructionAllCues;
        private readonly TextBox _photoInstructionAnyCues;
        private readonly TextBox _photoInstructionExcludedCues;
        private readonly TextBox _phoneWaitReason;
        private readonly TextBox _screenshotQuestionCues;
        private readonly TextBox _screenshotReplyPattern;
        private readonly TextBox _notes;
        private JObject _document;

        public KnowledgeV2ReceptionRulesPage(string seller)
        {
            _seller = (seller ?? string.Empty).Trim();
            var root = new DockPanel { Margin = new Thickness(12), LastChildFill = true };

            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            header.Children.Add(new TextBlock
            {
                Text = "店铺接待规则",
                FontSize = 22,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(34, 47, 66))
            });
            header.Children.Add(new TextBlock
            {
                Text = "用表单配置当前店铺的接待范围和安全要求。规则按店铺隔离；默认关闭，未启用前专属接待保持关闭；请先核验私有商品ID、知识隔离范围和业务资料，保存前会自动校验并备份。",
                Foreground = new SolidColorBrush(Color.FromRgb(112, 124, 141)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 5, 0, 8)
            });

            var buttons = new WrapPanel();
            var refresh = ActionButton("刷新规则", 88);
            refresh.Click += (s, e) => RefreshView();
            buttons.Children.Add(refresh);
            var save = ActionButton("校验并保存", 104);
            save.Click += (s, e) => Save();
            buttons.Children.Add(save);
            var restore = ActionButton("恢复上个备份", 118);
            restore.Click += (s, e) => Restore();
            buttons.Children.Add(restore);
            header.Children.Add(buttons);

            _status = new TextBlock
            {
                Margin = new Thickness(0, 8, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(102, 116, 135)),
                TextWrapping = TextWrapping.Wrap
            };
            header.Children.Add(_status);
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var form = new StackPanel { Margin = new Thickness(2, 2, 8, 12) };
            scroll.Content = form;

            AddSection(form, "接待开关", "默认关闭。只有完成商品范围和人工审核资料核验后，才建议启用。");
            var switchCard = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(247, 249, 252)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 231, 238)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 2, 0, 8)
            };
            var switchPanel = new StackPanel();
            _enabled = new CheckBox
            {
                Content = "启用当前店铺的专属接待规则",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 2, 0, 8)
            };
            _enableAutoGuidance = new CheckBox
            {
                Content = "允许按已审核规则自动提供视觉指导",
                Margin = new Thickness(0, 3, 0, 6)
            };
            _enablePhoneWait = new CheckBox
            {
                Content = "启用需要证据支持的手机号等待流程",
                Margin = new Thickness(0, 3, 0, 2)
            };
            switchPanel.Children.Add(_enabled);
            switchPanel.Children.Add(_enableAutoGuidance);
            switchPanel.Children.Add(_enablePhoneWait);
            switchCard.Child = switchPanel;
            form.Children.Add(switchCard);

            AddSection(form, "适用范围", "限定哪些商品使用本店规则，以及哪些知识不应参与回答。每行填写一项。");
            _productIds = Field(form, "适用商品 ID", true, 62,
                "只有这里列出的商品才会使用本店专属接待策略。启用规则前至少需要一个商品 ID。");
            _quarantineKnowledgeIds = Field(form, "隔离知识 ID", true, 62,
                "填写需要从本店接待检索中隔离的知识记录 ID，不会删除知识本身。");

            AddSection(form, "业务说明与回复边界", "写清楚本店真实业务要求；不要填写未经核实的商品事实。");
            _guideUrl = Field(form, "经核验的教程链接（必须 HTTPS）", false, 34,
                "只能填写有效 HTTPS 地址，不要包含用户名或密码。");
            _policyPrompt = Field(form, "店铺业务说明与接待要求", true, 112,
                "描述当前店铺的业务范围、客服应遵循的事实和接待边界。启用专属规则前必须填写并人工核验。");
            _quarantineTextPatterns = Field(form, "需要隔离的买家消息关键词 / 正则（每行一条）", true, 64,
                "匹配后用于隔离或限制对应文本，不会自动修改知识。每条正则最多1000字符。");
            _blockedOutgoingPatterns = Field(form, "禁止发送的内容模式（每行一条）", true, 64,
                "命中这些模式的外发内容会被拦截。请使用明确、可验证的规则。");

            AddSection(form, "图片与证据处理", "这些设置适用于任意行业的图片和截图，不限定设备、充值或会员业务。");
            _visualUncertainPatterns = Field(form, "视觉识别不确定时的匹配模式（每行一条）", true, 58,
                "当图片识别结果命中这些模式时，使用下面的人工核实提示。");
            _visualUncertainReply = Field(form, "视觉信息不确定时给买家的提示", true, 70,
                "例如请买家补充清晰截图或文字说明。不要在证据不足时猜测图片内容。");
            _photoInstructionAllCues = Field(form, "图片指导：必须同时出现的线索（每行一条）", true, 58, null);
            _photoInstructionAnyCues = Field(form, "图片指导：至少出现一个的线索（每行一条）", true, 58, null);
            _photoInstructionExcludedCues = Field(form, "图片指导：排除线索（每行一条）", true, 58, null);
            _screenshotQuestionCues = Field(form, "截图问题识别线索（每行一条）", true, 58, null);
            _screenshotReplyPattern = Field(form, "截图问题回复模板 / 模式", true, 58, null);

            AddSection(form, "图片识别规则", "每条规则说明什么图片证据可以触发哪种回复。每行填写一组线索，同一行用 | 分隔同义词；先配置正向线索，再填写排除线索。");
            var visualRulePanel = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(248, 250, 253)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 231, 238)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10),
                Margin = new Thickness(0, 2, 0, 10)
            };
            var visualRuleBody = new StackPanel();
            var visualRuleToolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            var addVisualRule = ActionButton("新增图片规则", 108);
            addVisualRule.Click += (s, e) => AddVisualRule();
            var deleteVisualRule = ActionButton("删除当前规则", 108);
            deleteVisualRule.Click += (s, e) => DeleteVisualRule();
            visualRuleToolbar.Children.Add(addVisualRule);
            visualRuleToolbar.Children.Add(deleteVisualRule);
            visualRuleBody.Children.Add(visualRuleToolbar);
            _visualRuleList = new ListBox
            {
                Height = 92,
                Margin = new Thickness(0, 0, 0, 6),
                SelectionMode = SelectionMode.Single
            };
            _visualRuleList.SelectionChanged += (s, e) => OnVisualRuleSelectionChanged();
            visualRuleBody.Children.Add(_visualRuleList);
            _visualRuleId = Field(visualRuleBody, "规则编号（自动生成）", false, 32, null);
            _visualRuleId.IsReadOnly = true;
            _visualRuleStage = Field(visualRuleBody, "适用阶段 / 场景", false, 32, "例如：售前核实、订单核对、售后处理。");
            _visualRuleAllGroups = Field(visualRuleBody, "必须同时满足的线索（每行一组）", true, 54,
                "每行代表一组必须命中的线索；同一行用 | 分隔同义词。");
            _visualRulePositiveGroups = Field(visualRuleBody, "正向证据组合（每行一组）", true, 54,
                "用于需要多个线索共同证明的图片场景。");
            _visualRuleAny = Field(visualRuleBody, "至少命中一项的线索（每行一条）", true, 48, null);
            _visualRuleNone = Field(visualRuleBody, "禁止命中的线索（每行一条）", true, 48, null);
            _visualRuleNonePositive = Field(visualRuleBody, "正向证据排除线索（每行一条）", true, 48, null);
            _visualRuleReply = Field(visualRuleBody, "符合规则时的回复内容", true, 64,
                "只能描述已核验的下一步或请求补充资料，不要将图片描述当作付款、履约或授权证明。");
            _visualRuleReason = Field(visualRuleBody, "规则用途说明", false, 32, null);
            visualRulePanel.Child = visualRuleBody;
            form.Children.Add(visualRulePanel);

            AddSection(form, "等待与补充信息", "只有真实业务需要时才启用等待机制，并明确告诉买家为什么需要补充信息。");
            _phoneWaitReason = Field(form, "等待原因说明", true, 58,
                "启用手机号等待前必须填写，并配置相应的图片指令证据条件。");

            AddSection(form, "安全保护", "以下两项由系统强制锁定，不能通过界面或 JSON 关闭。");
            var safety = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(247, 249, 252)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 231, 238)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 2, 0, 10)
            };
            var safetyPanel = new StackPanel();
            safetyPanel.Children.Add(new CheckBox
            {
                Content = "业务知识必须经过人工审核",
                IsChecked = true,
                IsEnabled = false,
                Margin = new Thickness(0, 2, 0, 7)
            });
            safetyPanel.Children.Add(new CheckBox
            {
                Content = "自动充值授权（始终关闭）",
                IsChecked = false,
                IsEnabled = false
            });
            safety.Child = safetyPanel;
            form.Children.Add(safety);

            var advanced = new Expander
            {
                Header = "高级设置（复杂视觉规则 / 原始 JSON）",
                IsExpanded = false,
                Margin = new Thickness(0, 6, 0, 10)
            };
            var advancedPanel = new StackPanel { Margin = new Thickness(8, 8, 8, 4) };
            advancedPanel.Children.Add(new TextBlock
            {
                Text = "普通店铺运营通常不需要修改这里。visual_rules 用于复杂视觉规则；原始 JSON 仅作为高级维护入口。保存时仍会执行完整 schema 和安全校验。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(116, 128, 145)),
                FontSize = 11,
                Margin = new Thickness(0, 0, 0, 7)
            });
            _visualRules = Field(advancedPanel, "复杂视觉规则（JSON 数组）", true, 130,
                "必须是符合 V3 schema 的 JSON 数组。");
            var applyJson = ActionButton("从原始 JSON 同步表单", 150);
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
                Height = 210,
                Background = new SolidColorBrush(Color.FromRgb(248, 249, 252)),
                Margin = new Thickness(0, 8, 0, 0)
            };
            advancedPanel.Children.Add(new TextBlock
            {
                Text = "完整配置 JSON（高级入口）",
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 8, 0, 4)
            });
            advancedPanel.Children.Add(_editor);
            advanced.Content = advancedPanel;
            form.Children.Add(advanced);

            _notes = Field(form, "备注（可选）", true, 54, null);
            Grid.SetRow(scroll, 0);
            DockPanel.SetDock(scroll, Dock.Bottom);
            root.Children.Add(scroll);
            Content = root;
            KnowledgeV2PageLifecycle.LoadOnce(this, RefreshView);
        }

        public void RefreshView()
        {
            _status.Text = "正在读取当前店铺的接待规则...";
            Task.Run(() => ShopReceptionConfigService.GetJson(_seller))
                .ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (t.IsFaulted)
                    {
                        _status.Text = "读取失败：" + t.Exception.GetBaseException().Message;
                        return;
                    }
                    try
                    {
                        _editor.Text = t.Result ?? string.Empty;
                        _expectedFingerprint = ShopReceptionConfigService.ComputeFingerprint(_editor.Text);
                        ApplyJsonToForm(_editor.Text);
                        _status.Text = "已加载当前店铺规则。未启用的规则不会参与专属接待；所有业务仍受人工审核和发送安全门禁约束。";
                    }
                    catch (Exception ex)
                    {
                        _status.Text = "配置读取成功，但表单解析失败；原始配置保留在高级 JSON 中：" + ex.Message;
                    }
                })));
        }


        private void OnVisualRuleSelectionChanged()
        {
            if (_visualRuleLoading) return;
            CommitVisualRuleEditor();
            var option = _visualRuleList.SelectedItem as VisualRuleOption;
            LoadVisualRule(option == null ? null : option.Rule);
        }

        private void AddVisualRule()
        {
            CommitVisualRuleEditor();
            if (_visualRuleCatalog == null) _visualRuleCatalog = new JArray();
            var rule = new JObject
            {
                ["id"] = "visual-" + Guid.NewGuid().ToString("N").Substring(0, 10),
                ["all_cue_groups"] = new JArray(),
                ["positive_cue_groups"] = new JArray(),
                ["any_cues"] = new JArray(),
                ["none_cues"] = new JArray(),
                ["none_positive_cues"] = new JArray(),
                ["reply"] = string.Empty,
                ["reason"] = string.Empty,
                ["stage"] = string.Empty
            };
            _visualRuleCatalog.Add(rule);
            RefreshVisualRuleList(rule);
            _status.Text = "已新增图片规则。请至少填写一项正向线索，并补充回复、用途和适用阶段后再保存。";
        }

        private void DeleteVisualRule()
        {
            if (_selectedVisualRule == null || _visualRuleCatalog == null) return;
            if (MessageBox.Show("确定删除当前图片规则？保存后该规则将不再参与图片判断。",
                "删除图片规则", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            CommitVisualRuleEditor();
            _visualRuleCatalog.Remove(_selectedVisualRule);
            RefreshVisualRuleList(null);
            _status.Text = "图片规则已从编辑列表移除；点击“校验并保存”后才会生效。";
        }

        private void RefreshVisualRuleList(JObject selectRule)
        {
            _visualRuleLoading = true;
            _visualRuleList.Items.Clear();
            if (_visualRuleCatalog != null)
            {
                foreach (var rule in _visualRuleCatalog.OfType<JObject>())
                {
                    var id = Convert.ToString(rule["id"]);
                    var stage = Convert.ToString(rule["stage"]);
                    _visualRuleList.Items.Add(new VisualRuleOption
                    {
                        Rule = rule,
                        Label = (string.IsNullOrWhiteSpace(stage) ? "未设置场景" : stage)
                            + " · " + (string.IsNullOrWhiteSpace(id) ? "未编号" : id)
                    });
                }
            }
            VisualRuleOption selected = null;
            if (selectRule != null)
                selected = _visualRuleList.Items.OfType<VisualRuleOption>()
                    .FirstOrDefault(x => ReferenceEquals(x.Rule, selectRule));
            if (selected == null) selected = _visualRuleList.Items.OfType<VisualRuleOption>().FirstOrDefault();
            _visualRuleList.SelectedItem = selected;
            _visualRuleLoading = false;
            LoadVisualRule(selected == null ? null : selected.Rule);
        }

        private void LoadVisualRule(JObject rule)
        {
            _visualRuleLoading = true;
            _selectedVisualRule = rule;
            _visualRuleId.Text = rule == null ? string.Empty : Convert.ToString(rule["id"]) ?? string.Empty;
            _visualRuleStage.Text = rule == null ? string.Empty : Convert.ToString(rule["stage"]) ?? string.Empty;
            _visualRuleAllGroups.Text = rule == null ? string.Empty : CueGroupsText(rule["all_cue_groups"]);
            _visualRulePositiveGroups.Text = rule == null ? string.Empty : CueGroupsText(rule["positive_cue_groups"]);
            _visualRuleAny.Text = rule == null ? string.Empty : ArrayText(rule["any_cues"]);
            _visualRuleNone.Text = rule == null ? string.Empty : ArrayText(rule["none_cues"]);
            _visualRuleNonePositive.Text = rule == null ? string.Empty : ArrayText(rule["none_positive_cues"]);
            _visualRuleReply.Text = rule == null ? string.Empty : Convert.ToString(rule["reply"]) ?? string.Empty;
            _visualRuleReason.Text = rule == null ? string.Empty : Convert.ToString(rule["reason"]) ?? string.Empty;
            _visualRuleLoading = false;
        }

        private void CommitVisualRuleEditor()
        {
            if (_visualRuleLoading || _selectedVisualRule == null) return;
            _selectedVisualRule["stage"] = _visualRuleStage.Text.Trim();
            _selectedVisualRule["all_cue_groups"] = ToCueGroups(_visualRuleAllGroups.Text);
            _selectedVisualRule["positive_cue_groups"] = ToCueGroups(_visualRulePositiveGroups.Text);
            _selectedVisualRule["any_cues"] = ToArray(_visualRuleAny.Text);
            _selectedVisualRule["none_cues"] = ToArray(_visualRuleNone.Text);
            _selectedVisualRule["none_positive_cues"] = ToArray(_visualRuleNonePositive.Text);
            _selectedVisualRule["reply"] = _visualRuleReply.Text;
            _selectedVisualRule["reason"] = _visualRuleReason.Text.Trim();
            if (_visualRules != null)
                _visualRules.Text = (_visualRuleCatalog ?? new JArray()).ToString(Formatting.Indented);
        }

        private static string CueGroupsText(JToken token)
        {
            var groups = token as JArray;
            if (groups == null) return string.Empty;
            return string.Join(Environment.NewLine, groups.OfType<JArray>().Select(group =>
                string.Join(" | ", group.Where(x => x != null && x.Type == JTokenType.String)
                    .Select(x => Convert.ToString(x)))));
        }

        private static JArray ToCueGroups(string text)
        {
            var result = new JArray();
            foreach (var line in (text ?? string.Empty)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var terms = line.Split('|').Select(x => x.Trim())
                    .Where(x => x.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (terms.Count == 0) continue;
                var group = new JArray();
                foreach (var term in terms) group.Add(term);
                result.Add(group);
            }
            return result;
        }

        private void ApplyAdvancedJson()
        {
            try
            {
                ApplyJsonToForm(_editor.Text);
                _status.Text = "已从高级 JSON 同步表单。请检查字段后再保存。";
            }
            catch (Exception ex)
            {
                _status.Text = "JSON 无法解析，表单未更新：" + ex.Message;
            }
        }

        private void ApplyJsonToForm(string raw)
        {
            var document = JObject.Parse(raw ?? string.Empty);
            _document = document;
            _enabled.IsChecked = document.Value<bool?>("enabled") ?? false;
            _enableAutoGuidance.IsChecked = document.Value<bool?>("enable_auto_guidance") ?? false;
            _enablePhoneWait.IsChecked = document.Value<bool?>("enable_phone_wait") ?? false;
            _productIds.Text = ArrayText(document["product_ids"]);
            _quarantineKnowledgeIds.Text = ArrayText(document["quarantine_knowledge_ids"]);
            _guideUrl.Text = Convert.ToString(document["guide_url"]) ?? string.Empty;
            _policyPrompt.Text = Convert.ToString(document["policy_prompt"]) ?? string.Empty;
            _quarantineTextPatterns.Text = ArrayText(document["quarantine_text_patterns"]);
            _blockedOutgoingPatterns.Text = ArrayText(document["blocked_outgoing_patterns"]);
            _visualUncertainPatterns.Text = ArrayText(document["visual_uncertain_patterns"]);
            _visualUncertainReply.Text = Convert.ToString(document["visual_uncertain_reply"]) ?? string.Empty;
            _photoInstructionAllCues.Text = ArrayText(document["photo_instruction_all_cues"]);
            _photoInstructionAnyCues.Text = ArrayText(document["photo_instruction_any_cues"]);
            _photoInstructionExcludedCues.Text = ArrayText(document["photo_instruction_excluded_cues"]);
            _phoneWaitReason.Text = Convert.ToString(document["phone_wait_reason"]) ?? string.Empty;
            _screenshotQuestionCues.Text = ArrayText(document["screenshot_question_cues"]);
            _screenshotReplyPattern.Text = Convert.ToString(document["screenshot_reply_pattern"]) ?? string.Empty;
            _visualRuleCatalog = document["visual_rules"] as JArray == null
                ? new JArray()
                : (JArray)((JArray)document["visual_rules"]).DeepClone();
            _visualRules.Text = _visualRuleCatalog.ToString(Formatting.Indented);
            RefreshVisualRuleList(null);
            _notes.Text = Convert.ToString(document["notes"]) ?? string.Empty;
        }

        private void Save()
        {
            if (MessageBox.Show(
                "确定保存当前店铺接待规则？系统会先校验商品范围、字段格式和安全门禁，并自动创建备份；保存不会立即触发买家回复或充值。",
                "确认保存", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            try
            {
                var document = _document == null
                    ? JObject.Parse(_editor.Text)
                    : (JObject)_document.DeepClone();
                document["enabled"] = _enabled.IsChecked == true;
                document["enable_auto_guidance"] = _enableAutoGuidance.IsChecked == true;
                document["enable_phone_wait"] = _enablePhoneWait.IsChecked == true;
                document["product_ids"] = ToArray(_productIds.Text);
                document["quarantine_knowledge_ids"] = ToArray(_quarantineKnowledgeIds.Text);
                document["guide_url"] = _guideUrl.Text.Trim();
                document["policy_prompt"] = _policyPrompt.Text;
                document["quarantine_text_patterns"] = ToArray(_quarantineTextPatterns.Text);
                document["blocked_outgoing_patterns"] = ToArray(_blockedOutgoingPatterns.Text);
                document["visual_uncertain_patterns"] = ToArray(_visualUncertainPatterns.Text);
                document["visual_uncertain_reply"] = _visualUncertainReply.Text;
                document["photo_instruction_all_cues"] = ToArray(_photoInstructionAllCues.Text);
                document["photo_instruction_any_cues"] = ToArray(_photoInstructionAnyCues.Text);
                document["photo_instruction_excluded_cues"] = ToArray(_photoInstructionExcludedCues.Text);
                document["phone_wait_reason"] = _phoneWaitReason.Text;
                document["screenshot_question_cues"] = ToArray(_screenshotQuestionCues.Text);
                document["screenshot_reply_pattern"] = _screenshotReplyPattern.Text;
                CommitVisualRuleEditor();
                document["visual_rules"] = _visualRuleCatalog == null
                    ? new JArray()
                    : (JArray)_visualRuleCatalog.DeepClone();
                _visualRules.Text = document["visual_rules"].ToString(Formatting.Indented);
                document["manual_review_required"] = true;
                document["automatic_recharge_enabled"] = false;
                document["notes"] = _notes.Text;

                if (string.IsNullOrWhiteSpace(_expectedFingerprint))
                    throw new InvalidOperationException("规则版本尚未加载，请先刷新后再保存。");
                _editor.Text = document.ToString(Formatting.Indented);
                _status.Text = ShopReceptionConfigService.SaveJson(_seller, _editor.Text, _expectedFingerprint);
                _document = document;
                _expectedFingerprint = ShopReceptionConfigService.ComputeFingerprint(_editor.Text);
            }
            catch (Exception ex)
            {
                _status.Text = "校验或保存失败，原规则未变更：" + ex.Message;
            }
        }

        private void Restore()
        {
            if (MessageBox.Show(
                "确定恢复上一份规则备份？当前版本也会被单独备份。",
                "恢复历史版本", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            try
            {
                if (string.IsNullOrWhiteSpace(_expectedFingerprint))
                    throw new InvalidOperationException("规则版本尚未加载，请先刷新后再恢复。");
                _status.Text = ShopReceptionConfigService.RestoreLatestBackup(_seller, _expectedFingerprint);
                RefreshView();
            }
            catch (Exception ex)
            {
                _status.Text = "恢复失败：" + ex.Message;
            }
        }

        private static void AddSection(Panel panel, string title, string description)
        {
            panel.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                Margin = new Thickness(0, 13, 0, 2)
            });
            panel.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(119, 131, 148)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6)
            });
        }

        private static TextBox Field(Panel panel, string label, bool multiline, double height, string tooltip)
        {
            panel.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(83, 97, 117)),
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
                Margin = new Thickness(0, 0, 0, 5)
            };
            if (!string.IsNullOrWhiteSpace(tooltip)) box.ToolTip = tooltip;
            panel.Children.Add(box);
            return box;
        }

        private static Button ActionButton(string text, double width)
        {
            return new Button
            {
                Content = text,
                Width = width,
                Height = 32,
                Margin = new Thickness(0, 0, 8, 0)
            };
        }

        private static string ArrayText(JToken token)
        {
            var array = token as JArray;
            if (array == null) return string.Empty;
            var values = new List<string>();
            foreach (var item in array)
                if (item != null && item.Type == JTokenType.String)
                    values.Add(Convert.ToString(item));
            return string.Join(Environment.NewLine, values);
        }

        private static JArray ToArray(string text)
        {
            var values = (text ?? string.Empty)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var result = new JArray();
            foreach (var value in values) result.Add(value);
            return result;
        }
    }
}