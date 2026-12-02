using Bot.ChromeNs;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace Bot.Knowledge
{
    internal sealed class KnowledgeV2ReceptionAuditPage : UserControl, IKnowledgeV2Refreshable
    {
        private sealed class ReceptionAuditViewRow
        {
            public string Time { get; set; }
            public string Event { get; set; }
            public string Stage { get; set; }
            public string Evidence { get; set; }
            public string Rule { get; set; }
            public string BuyerReference { get; set; }
            public string Details { get; set; }
        }

        private readonly string _seller;
        private bool _showEvidence;
        private readonly ObservableCollection<ReceptionAuditViewRow> _items =
            new ObservableCollection<ReceptionAuditViewRow>();
        private readonly DataGrid _grid;
        private readonly TextBox _details;
        private readonly TextBlock _status;

        public KnowledgeV2ReceptionAuditPage(string seller)
        {
            _seller = (seller ?? string.Empty).Trim();
            var root = new Grid { Margin = new Thickness(12) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(142) });

            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            header.Children.Add(new TextBlock
            {
                Text = "接待决策记录",
                FontSize = 21,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(34, 47, 66))
            });
            header.Children.Add(new TextBlock
            {
                Text = "查看规则为什么等待、答复或拦截，以及图片证据经历了什么状态。记录仅保留匿名引用和摘要，不包含原始买家聊天、OCR、图片或订单号。",
                Foreground = new SolidColorBrush(Color.FromRgb(112, 124, 141)),
                Margin = new Thickness(0, 5, 0, 8),
                TextWrapping = TextWrapping.Wrap
            });
            var bar = new WrapPanel();
            var refresh = new Button
            {
                Content = "刷新记录", Width = 100, Height = 30,
                Margin = new Thickness(0, 0, 8, 0)
            };
            refresh.Click += (s, e) => RefreshView();
            bar.Children.Add(refresh);
            var evidence = new Button
            {
                Content = "切换证据链", Width = 118, Height = 30,
                Margin = new Thickness(0, 0, 8, 0)
            };
            evidence.Click += (s, e) =>
            {
                _showEvidence = !_showEvidence;
                RefreshView();
            };
            bar.Children.Add(evidence);
            var export = new Button
            {
                Content = "导出脱敏JSON", Width = 130, Height = 30,
                Margin = new Thickness(0, 0, 8, 0)
            };
            export.Click += (s, e) => ExportAudit();
            bar.Children.Add(export);
            header.Children.Add(bar);
            _status = new TextBlock
            {
                Margin = new Thickness(0, 8, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(105, 118, 136)),
                FontSize = 11
            };
            header.Children.Add(_status);
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            _grid = new DataGrid
            {
                AutoGenerateColumns = false,
                IsReadOnly = true,
                CanUserAddRows = false,
                SelectionMode = DataGridSelectionMode.Single,
                ItemsSource = _items,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                Margin = new Thickness(0, 0, 0, 8)
            };
            _grid.Columns.Add(new DataGridTextColumn { Header = "时间", Binding = new Binding("Time"), Width = 145 });
            _grid.Columns.Add(new DataGridTextColumn { Header = "决策 / 观察", Binding = new Binding("Event"), Width = 130 });
            _grid.Columns.Add(new DataGridTextColumn { Header = "阶段 / 结果", Binding = new Binding("Stage"), Width = 150 });
            _grid.Columns.Add(new DataGridTextColumn { Header = "原因 / 证据类型", Binding = new Binding("Evidence"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            _grid.Columns.Add(new DataGridTextColumn { Header = "规则编号", Binding = new Binding("Rule"), Width = 150 });
            _grid.Columns.Add(new DataGridTextColumn { Header = "匿名买家引用", Binding = new Binding("BuyerReference"), Width = 112 });
            _grid.SelectionChanged += (s, e) =>
            {
                var row = _grid.SelectedItem as ReceptionAuditViewRow;
                _details.Text = row == null ? "选择一条记录查看详情。" : row.Details;
            };
            Grid.SetRow(_grid, 1);
            root.Children.Add(_grid);

            _details = new TextBox
            {
                IsReadOnly = true,
                AcceptsReturn = true,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11,
                Padding = new Thickness(8),
                Background = new SolidColorBrush(Color.FromRgb(248, 249, 252)),
                Text = "选择一条记录查看详情。"
            };
            Grid.SetRow(_details, 2);
            root.Children.Add(_details);
            Content = root;
            Loaded += (s, e) => RefreshView();
        }

        public void RefreshView()
        {
            _status.Text = "正在读取当前店铺的脱敏接待记录...";
            var evidenceMode = _showEvidence;
            Task.Run(() => evidenceMode
                    ? ReceptionEvidenceLedger.GetAuditJson(_seller)
                    : ShopReceptionPolicy.GetAuditJson(_seller))
                .ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (t.IsFaulted)
                    {
                        _status.Text = "读取失败";
                        _items.Clear();
                        _details.Text = t.Exception.GetBaseException().Message;
                        return;
                    }
                    LoadRows(t.Result ?? string.Empty, evidenceMode);
                })));
        }

        private void LoadRows(string raw, bool evidenceMode)
        {
            _items.Clear();
            _details.Text = "选择一条记录查看详情。";
            if (_grid.Columns.Count > 4)
                _grid.Columns[4].Header = evidenceMode ? "识别可信度" : "规则编号";
            if (string.IsNullOrWhiteSpace(raw))
            {
                _status.Text = "当前没有可显示的记录。";
                return;
            }
            if (!raw.TrimStart().StartsWith("[", StringComparison.Ordinal))
            {
                _status.Text = raw;
                _details.Text = raw;
                return;
            }

            JArray rows;
            try { rows = JArray.Parse(raw); }
            catch (Exception ex)
            {
                _status.Text = "记录格式无法解析，原始文件未被修改：" + ex.Message;
                _details.Text = "请导出脱敏 JSON 供进一步排查。";
                return;
            }

            foreach (var token in rows.OfType<JObject>())
                _items.Add(evidenceMode ? ParseEvidenceRow(token) : ParseDecisionRow(token));

            _status.Text = evidenceMode
                ? "图片证据链 · " + _items.Count + " 条观察记录。哈希引用只用于关联，不构成付款、履约或账号授权证明。"
                : "接待决策 · " + _items.Count + " 条记录。WAIT=等待；REPLY=规则答复；SUPPRESS=拦截不安全回复。";
            if (_items.Count > 0) _grid.SelectedIndex = 0;
            else _details.Text = "当前店铺还没有这类记录。";
        }

        private static ReceptionAuditViewRow ParseDecisionRow(JObject row)
        {
            var decision = Convert.ToString(row["Decision"]) ?? string.Empty;
            var stage = Convert.ToString(row["Stage"]) ?? string.Empty;
            var evidence = Convert.ToString(row["Evidence"]) ?? string.Empty;
            var rule = Convert.ToString(row["RuleId"]) ?? string.Empty;
            var buyer = ShortHash(Convert.ToString(row["BuyerHash"]));
            var time = ParseDate(row["AtUtc"]);
            return new ReceptionAuditViewRow
            {
                Time = time,
                Event = FriendlyDecision(decision),
                Stage = FriendlyStage(stage),
                Evidence = evidence,
                Rule = rule,
                BuyerReference = buyer,
                Details = "发生时间：" + time + Environment.NewLine
                    + "决策结果：" + FriendlyDecision(decision) + "（" + decision + "）" + Environment.NewLine
                    + "接待阶段：" + FriendlyStage(stage) + "（" + stage + "）" + Environment.NewLine
                    + "判断原因：" + evidence + Environment.NewLine
                    + "规则编号：" + (rule.Length == 0 ? "未记录" : rule) + Environment.NewLine
                    + "匿名买家引用：" + (buyer.Length == 0 ? "未记录" : buyer)
            };
        }

        private static ReceptionAuditViewRow ParseEvidenceRow(JObject row)
        {
            var kind = Convert.ToString(row["Kind"]) ?? string.Empty;
            var observation = Convert.ToString(row["Observation"]) ?? string.Empty;
            var stage = Convert.ToString(row["Stage"]) ?? string.Empty;
            var authority = Convert.ToString(row["Authority"]) ?? string.Empty;
            var confidence = row.Value<double?>("Confidence") ?? 0;
            var buyer = ShortHash(Convert.ToString(row["BuyerKey"]));
            var time = ParseTicks(row["ObservedUtcTicks"]);
            var source = ShortHash(Convert.ToString(row["SourceMessageKey"]));
            var digest = ShortHash(Convert.ToString(row["EvidenceDigest"]));
            var product = ShortHash(Convert.ToString(row["ProductKey"]));
            var sku = ShortHash(Convert.ToString(row["SkuKey"]));
            var session = ShortHash(Convert.ToString(row["SessionKey"]));
            return new ReceptionAuditViewRow
            {
                Time = time,
                Event = FriendlyEvidenceKind(kind),
                Stage = FriendlyObservation(observation),
                Evidence = FriendlyAuthority(authority),
                Rule = confidence.ToString("P0", CultureInfo.InvariantCulture),
                BuyerReference = buyer,
                Details = "观察时间：" + time + Environment.NewLine
                    + "观察类型：" + FriendlyEvidenceKind(kind) + "（" + kind + "）" + Environment.NewLine
                    + "观察结果：" + FriendlyObservation(observation) + "（" + observation + "）" + Environment.NewLine
                    + "处理阶段：" + FriendlyStage(stage) + "（" + stage + "）" + Environment.NewLine
                    + "证据权限：" + FriendlyAuthority(authority) + Environment.NewLine
                    + "识别可信度：" + confidence.ToString("P1", CultureInfo.InvariantCulture) + Environment.NewLine
                    + "匿名买家引用：" + buyer + Environment.NewLine
                    + "商品引用哈希：" + product + Environment.NewLine
                    + "SKU 引用哈希：" + sku + Environment.NewLine
                    + "会话引用哈希：" + session + Environment.NewLine
                    + "来源消息哈希：" + source + Environment.NewLine
                    + "证据摘要哈希：" + digest + Environment.NewLine
                    + "记录版本：" + Convert.ToString(row["SchemaVersion"])
            };
        }

        private static string ParseDate(JToken token)
        {
            DateTime value;
            return DateTime.TryParse(Convert.ToString(token), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value)
                ? value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
                : "时间未记录";
        }

        private static string ParseTicks(JToken token)
        {
            long ticks;
            if (!long.TryParse(Convert.ToString(token), NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks)
                || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
                return "时间未记录";
            try { return new DateTime(ticks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"); }
            catch { return "时间未记录"; }
        }

        private static string ShortHash(string value)
        {
            value = (value ?? string.Empty).Trim();
            if (value.Length == 0) return string.Empty;
            return value.Length <= 12 ? value : value.Substring(0, 12);
        }

        private static string FriendlyDecision(string value)
        {
            switch ((value ?? string.Empty).Trim().ToUpperInvariant())
            {
                case "WAIT": return "等待补充证据";
                case "REPLY": return "规则答复";
                case "SUPPRESS": return "拦截不安全回复";
                case "ASK_EVIDENCE": return "请求补充证据";
                default: return value;
            }
        }

        private static string FriendlyStage(string value)
        {
            switch ((value ?? string.Empty).Trim())
            {
                case "awaiting_account_screenshot": return "等待账户截图";
                case "awaiting_binding_proof": return "等待绑定证明";
                case "device_rejected": return "设备核验未通过";
                case "awaiting_order_review": return "等待订单复核";
                case "human_handoff": return "已转人工";
                case "completed": return "已完成";
                case "reply_validation": return "回复安全校验";
                case "need_resource_confirmation": return "需要补充资料";
                case "pending_evidence_review": return "待人工核实";
                case "awaiting_evidence": return "等待买家补充证据";
                case "linked_to_prior_image": return "关联此前图片";
                default: return value;
            }
        }

        private static string FriendlyEvidenceKind(string value)
        {
            switch ((value ?? string.Empty).Trim())
            {
                case "outbound_instruction": return "已发送的证据请求";
                case "image": return "图片观察";
                case "image_followup": return "图片追问";
                default: return value;
            }
        }

        private static string FriendlyObservation(string value)
        {
            switch ((value ?? string.Empty).Trim())
            {
                case "awaiting_image": return "等待图片";
                case "image_analyzed": return "图片已识别";
                case "withdrawn_image_seen": return "图片已撤回";
                case "linked_to_prior_image": return "关联此前图片";
                default: return value;
            }
        }

        private static string FriendlyAuthority(string value)
        {
            switch ((value ?? string.Empty).Trim())
            {
                case "delivered_seller_message": return "已确认送达的客服指令";
                case "vision_observation_only": return "仅视觉观察，不是履约证明";
                case "buyer_referential_text_only": return "买家指代文字，不构成证据";
                default: return value;
            }
        }

        private void ExportAudit()
        {
            var dialog = new SaveFileDialog
            {
                Filter = "JSON文件|*.json|所有文件|*.*",
                FileName = (_showEvidence ? "reception-evidence-" : "reception-decisions-")
                    + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json"
            };
            if (dialog.ShowDialog() != true) return;
            try
            {
                var json = _showEvidence
                    ? ReceptionEvidenceLedger.GetAuditJson(_seller)
                    : ShopReceptionPolicy.GetAuditJson(_seller);
                if (!json.TrimStart().StartsWith("[", StringComparison.Ordinal))
                {
                    MessageBox.Show("当前没有可导出的有效审计JSON。", "接待审计");
                    return;
                }
                File.WriteAllText(dialog.FileName, json, new UTF8Encoding(false));
                _status.Text = "脱敏审计导出成功。";
            }
            catch (Exception ex)
            {
                _status.Text = "导出失败：" + ex.Message;
            }
        }
    }
}