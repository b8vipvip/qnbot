using Bot.Knowledge;
using Bot.ShopScope;
using BotLib;
using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Bot.Options
{
    internal sealed class ShopBindingOptionsControl : UserControl, IOptions
    {
        private readonly ShopScopedPathProvider _paths = new ShopScopedPathProvider();
        private ShopContext _shop;
        private ShopControlPlaneConnectionStore _connection;
        private string _lastCredentialAuthMode = string.Empty;
        private TextBlock _serverUrl;
        private TextBlock _identity;
        private TextBlock _fingerprint;
        private TextBlock _status;
        private CheckBox _allowNicknameFallback;
        private CheckBox _knowledgeCloudSync;
        private Button _manageToken;
        private Button _exportAll;
        private Button _cloudBackup;
        private Button _importAll;
        private Button _importLegacy;
        private Button _syncKnowledge;
        private Button _openFolder;
        private Button _testApi;
        private Button _testAnswerChain;
        private TextBlock _diagnosticStatus;
        private TextBox _diagnosticDetails;
        private bool _diagnosticsRunning;
        private string _seller;

        public ShopBindingOptionsControl(string seller)
        {
            BuildUi();
            InitUI(seller);
        }

        public OptionEnum OptionType
        {
            get { return OptionEnum.ShopBinding; }
        }

        public void InitUI(string seller)
        {
            _seller = (seller ?? string.Empty).Trim();
            try
            {
                var scoped = ShopSettingsScope.Current;
                // WndOption enters this control with the exact ShopContext already
                // resolved from the owning desk/ShopKey. That scope is authoritative;
                // comparing a legacy seller label to it can turn a valid ShopKey into
                // a nickname lookup and disable every token-editing control.
                if (scoped != null && !string.IsNullOrWhiteSpace(scoped.ShopKey))
                    _shop = scoped;
                else
                    _shop = ShopContextLocator.ResolveBySellerNick(_seller);
                _connection = new ShopControlPlaneConnectionStore(_shop, _paths);
                _serverUrl.Text = _connection.GetServerUrl();
                _identity.Text = BuildIdentityText(_shop);
                _allowNicknameFallback.Visibility = _shop.HasStableSellerId
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                _allowNicknameFallback.IsChecked = false;
                _knowledgeCloudSync.IsChecked = KnowledgeV2CloudSyncService.IsEnabledForShop(_shop);
                ResetDiagnostics();
                SetEnabled(true);
                RefreshTokenStatus();
            }
            catch (Exception ex)
            {
                _shop = null;
                _connection = null;
                _serverUrl.Text = ShopControlPlaneConnectionStore.GetLegacyGlobalServerUrl();
                _identity.Text = "店铺身份解析失败：" + ex.Message;
                _fingerprint.Text = "未绑定";
                _status.Text = "请保持目标千牛店铺在线后重新打开设置。";
                _status.Foreground = Brushes.IndianRed;
                _diagnosticStatus.Text = "店铺身份未就绪，无法执行诊断。";
                _diagnosticStatus.Foreground = Brushes.IndianRed;
                SetEnabled(false);
            }
        }

        public void Save(string seller)
        {
            SaveConnection(true);
        }

        private void SaveConnection(bool queueCloudSync)
        {
            if (_shop == null || _connection == null) return;
            try
            {
                // Token changes are committed immediately and only through the dedicated
                // management dialog. Saving the page must never silently replace a token.
                KnowledgeV2CloudSyncService.SetEnabledForShop(
                    _shop,
                    _knowledgeCloudSync.IsChecked == true,
                    queueCloudSync);

                RefreshTokenStatus(false);
                _status.Text = "本店配置已保存。当前 ShopKey 的知识库云同步、规则、消息状态和业务数据均独立隔离。";
                _status.Foreground = Brushes.SeaGreen;
                Log.Info("本店配置已保存: shopKey=" + _shop.ShopKey
                    + ", stable=" + _shop.HasStableSellerId
                    + ", knowledgeCloud=" + (_knowledgeCloudSync.IsChecked == true));
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
                throw;
            }
        }

        private bool ValidateTokenBinding(string candidate)
        {
            if (_shop == null) throw new InvalidOperationException("当前店铺身份无法确认。");
            if (!_shop.HasStableSellerId && _allowNicknameFallback.IsChecked != true)
                throw new InvalidOperationException("当前千牛身份没有稳定 TargetId。请先确认“临时按规范化昵称绑定”，窗口已保留，请修正后重试。");
            var result = ShopTokenBindingService.ClaimAsync(_shop, candidate, false)
                .GetAwaiter().GetResult();
            if (result != null && result.Success)
            {
                _lastCredentialAuthMode = result.AuthMode ?? string.Empty;
                if (string.Equals(result.AuthMode, "legacy_client_token", StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(
                        "当前输入的是旧版客户端令牌，服务端仅在迁移兼容期接受它；它不是新的一店一 ShopKey 授权凭证。请在服务端【店铺授权】中为本店生成 qns_ 开头的新 ShopKey，并替换此凭证。\n\n本次不会删除现有配置或数据。",
                        "检测到旧版凭证", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                return true;
            }
            throw new InvalidOperationException(
                "服务端尚未授权该店铺 ShopKey，未保存凭据：" +
                (result == null ? "验证无结果" : result.Error));
        }

        public void RestoreDefault()
        {
            if (_connection == null) return;
            _serverUrl.Text = _connection.GetServerUrl();
            _allowNicknameFallback.IsChecked = false;
            _knowledgeCloudSync.IsChecked = _shop != null && KnowledgeV2CloudSyncService.IsEnabledForShop(_shop);
            ResetDiagnostics();
            _status.Text = "已恢复本页界面内容；不会删除本店数据、知识库或云端知识。服务端地址由托盘【服务端连接设置】管理，本店 ShopKey 在本页独立管理。";
            _status.Foreground = Brushes.Gray;
        }

        public void NavHelp()
        {
            MessageBox.Show(
                "每个店铺使用服务端独立签发的高强度 ShopKey；一个店铺可以在多台 Windows 设备使用，但不同店铺不能共用授权密钥。服务端地址在托盘【服务端连接设置】中统一配置；本店 ShopKey 在本页的【配置本店 ShopKey】中绑定，并使用 Windows DPAPI CurrentUser 加密保存。没有有效 ShopKey 的店铺不能使用 AI、云知识同步和自动化业务。\n\n服务端后台【店铺授权】先登记并签发 ShopKey，再粘贴到对应店铺。更换或清除本机 ShopKey 不会删除服务端授权、店铺数据、知识库、规则、备份或订单历史。导出全店信息不会包含任何 ShopKey。\n\n“测试 API 连接”会验证当前店铺授权和 Control Plane；“测试 AI 回答链路”会走正式 text-default 路由，实际调用当前供应商/模型并验证发送结果。启用云同步后，Windows 与 Web 端只同步当前店铺的数据。",
                "本店配置帮助",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        private void BuildUi()
        {
            var root = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var panel = new StackPanel { Margin = new Thickness(18) };
            root.Content = panel;
            Content = root;

            panel.Children.Add(new TextBlock
            {
                Text = "本店基础配置",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 12)
            });
            panel.Children.Add(new TextBlock
            {
                Text = "这里仅管理当前店铺自己的配置、云端知识同步、诊断和数据迁移。服务端地址在 Windows 托盘【服务端连接设置】中管理；当前店铺的 ShopKey 在这里单独授权。",
                Foreground = Brushes.DimGray,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12)
            });

            _identity = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Background = new SolidColorBrush(Color.FromRgb(244, 247, 251)),
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 12)
            };
            panel.Children.Add(_identity);
            _manageToken = MakeButton("配置本店 ShopKey", 150);
            _manageToken.Click += ManageToken_Click;
            _allowNicknameFallback = new CheckBox { IsChecked = false, Content = "我确认当前千牛身份没有稳定 TargetId，临时按规范化昵称绑定（店铺改名后需要重新处理）", Margin = new Thickness(12, 6, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var authorizationButtons = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
            authorizationButtons.Children.Add(_manageToken);
            authorizationButtons.Children.Add(_allowNicknameFallback);
            panel.Children.Add(authorizationButtons);

            // Retain non-visual compatibility objects for legacy migration code.
            // Client-wide credentials and nickname-fallback controls are no longer
            // exposed from the per-shop settings surface.
            _serverUrl = new TextBlock();
            _fingerprint = new TextBlock();
            var diagnosticCard = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 0, 0, 12)
            };
            var diagnosticPanel = new StackPanel();
            diagnosticCard.Child = diagnosticPanel;
            diagnosticPanel.Children.Add(new TextBlock
            {
                Text = "连接与 AI 回答链路诊断",
                FontWeight = FontWeights.SemiBold,
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42))
            });
            diagnosticPanel.Children.Add(new TextBlock
            {
                Text = "使用客户端设置中的统一连接凭据，并严格以当前店铺 ShopKey 执行诊断。AI 链路测试会真实调用 text-default → Control Plane → 当前供应商/模型/协议，取得 AI 回复后继续通过正式千牛发送链路发送给当前会话买家，并验证发送结果。测试消息带“Bot链路测试”标记，可手动撤回。",
                Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 8)
            });
            var diagnosticButtons = new WrapPanel();
            _testApi = MakeButton("测试 API 连接", 126);
            _testApi.Click += async (s, e) => await RunDiagnosticAsync(false);
            diagnosticButtons.Children.Add(_testApi);
            _testAnswerChain = MakeButton("测试 AI 回答链路", 154);
            _testAnswerChain.Click += async (s, e) => await RunDiagnosticAsync(true);
            diagnosticButtons.Children.Add(_testAnswerChain);
            diagnosticPanel.Children.Add(diagnosticButtons);

            _diagnosticStatus = new TextBlock
            {
                Text = "尚未测试。请先配置服务端地址并绑定本店 ShopKey，再执行诊断。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.Gray,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 2, 0, 6)
            };
            diagnosticPanel.Children.Add(_diagnosticStatus);

            _diagnosticDetails = new TextBox
            {
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MinHeight = 90,
                MaxHeight = 220,
                Padding = new Thickness(8),
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                Text = "测试结果会显示在这里。"
            };
            diagnosticPanel.Children.Add(_diagnosticDetails);
            panel.Children.Add(diagnosticCard);

            var cloudCard = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(239, 246, 255)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(191, 219, 254)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 0, 0, 12)
            };
            var cloudPanel = new StackPanel();
            cloudCard.Child = cloudPanel;
            cloudPanel.Children.Add(new TextBlock
            {
                Text = "云端知识库",
                FontWeight = FontWeights.SemiBold,
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromRgb(30, 64, 175))
            });
            _knowledgeCloudSync = new CheckBox
            {
                Content = "启用本店知识库云同步",
                Margin = new Thickness(0, 8, 0, 5),
                ToolTip = "仅同步当前 ShopKey；云端版本应用前会自动备份本店本机知识。"
            };
            cloudPanel.Children.Add(_knowledgeCloudSync);
            cloudPanel.Children.Add(new TextBlock
            {
                Text = "完成本店 ShopKey 授权后，可点击“立即同步知识库”拉取当前店铺云端知识；后续继续按 revision 自动同步。",
                Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(cloudCard);

            var transferCard = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 0, 0, 12)
            };
            var transferPanel = new StackPanel();
            transferCard.Child = transferPanel;
            transferPanel.Children.Add(new TextBlock
            {
                Text = "全店信息导出 / 导入",
                FontWeight = FontWeights.SemiBold,
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42))
            });
            transferPanel.Children.Add(new TextBlock
            {
                Text = "导出本店配置、知识库、规则、策略和本店业务数据；自动排除 店铺授权 ShopKey及其他敏感凭据。导入只接受相同 ShopKey 的备份，导入前会生成本机加密回滚包，完成后自动重启。",
                Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 8)
            });
            var transferButtons = new WrapPanel();
            _exportAll = MakeButton("导出全店信息", 140);
            _exportAll.Click += ExportAll_Click;
            transferButtons.Children.Add(_exportAll);
            _importAll = MakeButton("导入全店信息", 140);
            _importAll.Click += ImportAll_Click;
            transferButtons.Children.Add(_importAll);
            _cloudBackup = MakeButton("本店云备份/换机", 150);
            _cloudBackup.Click += OpenCloudBackup_Click;
            transferButtons.Children.Add(_cloudBackup);
            transferPanel.Children.Add(transferButtons);
            panel.Children.Add(transferCard);

            var buttons = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
            _syncKnowledge = MakeButton("立即同步知识库", 150);
            _syncKnowledge.Click += async (s, e) => await SyncKnowledge_Click();
            buttons.Children.Add(_syncKnowledge);
            _importLegacy = MakeButton("导入旧全局令牌", 132);
            _importLegacy.Visibility = Visibility.Collapsed;
            _importLegacy.Click += ImportLegacy_Click;
            _openFolder = MakeButton("打开本店配置目录", 142);
            _openFolder.Click += OpenFolder_Click;
            buttons.Children.Add(_openFolder);
            panel.Children.Add(buttons);

            _status = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 0, 0, 6)
            };
            panel.Children.Add(_status);
        }

        private async Task RunDiagnosticAsync(bool includeAiAnswer)
        {
            if (_shop == null || _connection == null || _diagnosticsRunning) return;
            _diagnosticsRunning = true;
            RefreshDiagnosticButtons();
            _diagnosticStatus.Text = includeAiAnswer
                ? "正在测试 API、Token、AI 获取答案以及当前买家的千牛真实发送链路..."
                : "正在测试 API 网络、Token、ShopKey 和 Control Plane...";
            _diagnosticStatus.Foreground = Brushes.SteelBlue;
            _diagnosticDetails.Text = includeAiAnswer
                ? "正在执行完整链路。成功后会向当前千牛会话真实发送一条带“Bot链路测试”标记的消息。"
                : "正在执行，请稍候...";

            try
            {
                var token = GetSavedTokenForDiagnostics();
                var serverUrl = _connection.GetServerUrl();
                var result = includeAiAnswer
                    ? await ShopApiDiagnosticsService.TestAnswerChainAsync(_shop, _seller, serverUrl, token)
                    : await ShopApiDiagnosticsService.TestConnectionAsync(_shop, serverUrl, token);

                _diagnosticStatus.Text = result.Summary;
                _diagnosticStatus.Foreground = result.Success ? Brushes.SeaGreen : Brushes.IndianRed;
                _diagnosticDetails.Text = result.Details ?? string.Empty;
                Log.Info("店铺API诊断完成: shopKey=" + _shop.ShopKey
                    + ", kind=" + (includeAiAnswer ? "answer-chain-real-send" : "connection")
                    + ", success=" + result.Success);
            }
            catch (Exception ex)
            {
                _diagnosticStatus.Text = includeAiAnswer ? "AI回答/真实发送链路测试失败" : "API连接测试失败";
                _diagnosticStatus.Foreground = Brushes.IndianRed;
                _diagnosticDetails.Text = ex.Message;
                Log.Exception(ex);
            }
            finally
            {
                _diagnosticsRunning = false;
                RefreshDiagnosticButtons();
            }
        }

        private string GetSavedTokenForDiagnostics()
        {
            string token;
            string error;
            if (!_connection.TryGetToken(out token, out error) || string.IsNullOrWhiteSpace(token))
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(error)
                        ? "尚未配置本店 ShopKey，请点击【配置本店 ShopKey】登记店铺并粘贴服务端签发的密钥。"
                        : "读取本店 ShopKey 失败：" + error);
            }
            return token;
        }

        private void ResetDiagnostics()
        {
            if (_diagnosticStatus == null || _diagnosticDetails == null) return;
            _diagnosticStatus.Text = "尚未测试。请先配置服务端地址并绑定本店 ShopKey，再执行诊断。";
            _diagnosticStatus.Foreground = Brushes.Gray;
            _diagnosticDetails.Text = "测试结果会显示在这里。";
            RefreshDiagnosticButtons();
        }

        private void RefreshDiagnosticButtons()
        {
            if (_testApi == null || _testAnswerChain == null) return;
            var enabled = !_diagnosticsRunning
                && _shop != null
                && _connection != null
                && _connection.HasToken;
            _testApi.IsEnabled = enabled;
            _testAnswerChain.IsEnabled = enabled;
        }

        private async Task SyncKnowledge_Click()
        {
            if (_shop == null || _connection == null) return;
            _syncKnowledge.IsEnabled = false;
            try
            {
                if (string.IsNullOrWhiteSpace(_connection.GetServerUrl()))
                    throw new InvalidOperationException("程序没有配置 Bot 服务端地址。" );
                if (!_connection.HasToken)
                    throw new InvalidOperationException("请先在当前店铺设置中配置服务端签发的 ShopKey。");
                _knowledgeCloudSync.IsChecked = true;
                SaveConnection(false);

                _status.Text = "正在连接服务端并同步本店云端知识库...";
                _status.Foreground = Brushes.SteelBlue;
                var converged = await KnowledgeV2CloudSyncService.SyncNowAsync(_shop);
                _status.Text = converged
                    ? "本店云端知识库同步完成。可以进入“知识库”页面核对条目；写入前的本机版本会保留在本店 backup 目录。"
                    : "本次同步尚未收敛（可能存在并发修改或待上传的合并结果），后台将继续同步；请稍后核对。";
                _status.Foreground = converged ? Brushes.SeaGreen : Brushes.SteelBlue;
            }
            catch (Exception ex)
            {
                _status.Text = "云端知识库同步失败：" + ex.Message;
                _status.Foreground = Brushes.IndianRed;
                Log.Exception(ex);
            }
            finally
            {
                _syncKnowledge.IsEnabled = true;
                RefreshTokenStatus(false);
            }
        }

        private async void ManageToken_Click(object sender, RoutedEventArgs e)
        {
            if (_shop == null || _connection == null) return;
            if (!_shop.HasStableSellerId && _allowNicknameFallback.IsChecked != true)
            {
                MessageBox.Show(
                    "当前千牛身份没有稳定 TargetId。请先确认临时按规范化昵称绑定，再登记店铺授权。",
                    "需要确认店铺身份", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!_connection.HasToken)
            {
                try
                {
                    var status = await ShopTokenBindingService.RegisterPendingShopAsync(_shop);
                    if (string.Equals(status, "authorized", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(status, "already_registered", StringComparison.OrdinalIgnoreCase))
                    {
                        _status.Text = "本店身份已登记。请向管理员获取本店 ShopKey；如密钥丢失，请管理员重新签发。";
                    }
                    else
                    {
                        _status.Text = "本店身份已登记，等待服务端管理员签发 ShopKey。请在服务端后台【店铺授权】中生成密钥，再返回这里粘贴。";
                    }
                    _status.Foreground = Brushes.DarkOrange;
                    MessageBox.Show(
                        _status.Text + "\n\n内部身份 ID：" + _shop.ShopKey,
                        "店铺授权登记",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("登记本店身份失败：" + ex.Message,
                        "店铺授权登记失败", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
            }
            OpenTokenManagement(null);
        }

        private void OpenTokenManagement(string suggestedToken)
        {
            if (_shop == null || _connection == null) return;

            string savedKey;
            string readError;
            var hasReadableKey = _connection.TryGetToken(out savedKey, out readError);
            var hadKeyFile = _connection.HasToken;
            var dialog = new ShopTokenManagementWindow(
                _shop.DisplayName,
                hasReadableKey ? savedKey : string.Empty,
                suggestedToken,
                hasReadableKey ? string.Empty : readError)
            {
                Owner = Window.GetWindow(this)
            };
            ShopScopedUiBridge.Attach(dialog, _shop);
            if (dialog.ShowDialog() != true) return;

            if (dialog.ClearRequested)
            {
                if (!hadKeyFile) return;
                if (MessageBox.Show(
                    "确定清除当前店铺本机保存的 ShopKey 吗？服务端授权和本地业务数据不会被删除。",
                    "清除本店 ShopKey",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                try
                {
                    _connection.ClearToken();
                    ResetDiagnostics();
                    RefreshTokenStatus();
                    _status.Text = "本机 ShopKey 已清除；服务端授权记录、本地配置和知识库均保留。";
                    _status.Foreground = Brushes.DarkOrange;
                }
                catch (Exception ex)
                {
                    MessageBox.Show("清除 ShopKey 失败：" + ex.Message, "错误",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
                return;
            }

            var candidate = (dialog.Token ?? string.Empty).Trim();
            if (candidate.Length < 32)
            {
                MessageBox.Show("服务端 ShopKey 长度无效，请检查后重试。",
                    "ShopKey 无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (hasReadableKey && string.Equals(candidate, savedKey, StringComparison.Ordinal))
            {
                _status.Text = "ShopKey 未发生变化，本地配置和知识库均未修改。";
                _status.Foreground = Brushes.Gray;
                return;
            }

            try
            {
                // Verify the server-issued key against this exact internal shop identity
                // before saving it. This operation never resets or moves local shop data.
                ValidateTokenBinding(candidate);
                _connection.SaveToken(candidate);
                ResetDiagnostics();
                RefreshTokenStatus(false);
                var legacyCredential = string.Equals(_lastCredentialAuthMode, "legacy_client_token", StringComparison.OrdinalIgnoreCase);
                _status.Text = legacyCredential
                    ? "旧版客户端令牌仍在兼容使用，请尽快替换为服务端独立签发的本店 ShopKey。现有配置和数据全部保留。"
                    : "本店 ShopKey 已验证并安全保存。原有配置、知识库、规则、订单和历史数据全部保留。";
                _status.Foreground = legacyCredential ? Brushes.DarkOrange : Brushes.SeaGreen;
                MessageBox.Show(
                    legacyCredential
                        ? "旧版客户端令牌已保留用于迁移兼容。请在服务端【店铺授权】中为本店生成新的 qns_ ShopKey，再替换本机凭证。\n\n本地配置和数据均未修改。"
                        : "当前店铺 ShopKey 验证成功并已保存。\n\n本地配置、知识库及其他店铺数据均未修改。",
                    legacyCredential ? "旧版凭证兼容中" : "店铺授权完成",
                    MessageBoxButton.OK, legacyCredential ? MessageBoxImage.Warning : MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("ShopKey 验证或保存失败，原有配置未修改：\n" + ex.Message,
                    "店铺授权失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ExportAll_Click(object sender, RoutedEventArgs e)
        {
            if (_shop == null) return;
            var dialog = new SaveFileDialog
            {
                Title = "导出本店全店信息",
                Filter = "QnBot 全店信息 (*.qnbot)|*.qnbot",
                DefaultExt = ".qnbot",
                AddExtension = true,
                FileName = "本店全店信息-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".qnbot",
                OverwritePrompt = true
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

            try
            {
                PortableDataExportResult result;
                using (ShopSettingsScope.Enter(_shop))
                    result = ClientDataCloudBackupService.ExportPortable(_shop, dialog.FileName);
                _status.Text = "全店信息导出成功：" + dialog.FileName;
                _status.Foreground = Brushes.SeaGreen;
                MessageBox.Show(
                    "本店全店信息已导出。\n配置项：" + result.SettingCount
                        + "\n数据文件：" + result.FileCount
                        + "\n原始数据：" + ClientDataCloudBackupService.FormatBytes(result.DataBytes)
                        + "\n导出文件：" + ClientDataCloudBackupService.FormatBytes(result.ArchiveBytes)
                        + "\n未导出文件：" + result.SkippedCount
                        + "\n\n已排除店铺授权 ShopKey及其他敏感凭据。"
                        + (result.SkippedCount > 0
                            ? "\n部分文件因大小限制或读取失败未能导出，详细列表位于备份包 manifest.json。"
                            : string.Empty),
                    "导出完成", MessageBoxButton.OK,
                    result.SkippedCount > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                _status.Text = "导出全店信息失败：" + ex.Message;
                _status.Foreground = Brushes.IndianRed;
                MessageBox.Show(_status.Text, "导出失败",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ImportAll_Click(object sender, RoutedEventArgs e)
        {
            if (_shop == null) return;
            var dialog = new OpenFileDialog
            {
                Title = "导入本店全店信息",
                Filter = "QnBot 全店信息 (*.qnbot)|*.qnbot|ZIP 文件 (*.zip)|*.zip",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            if (MessageBox.Show(
                "将用备份文件完整覆盖当前店铺的本地配置、知识库、规则和本店业务数据。\n\n"
                    + "导入前会自动生成本机加密回滚包；当前 Bot 令牌、店铺身份、当前设备已有 API Key/密码等敏感凭据、其他店铺数据不会被覆盖。"
                    + "\n备份必须属于当前 ShopKey。导入成功后客户端自动重启。\n\n是否继续？",
                "导入全店信息",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;

            try
            {
                RestoreResult result;
                using (ShopSettingsScope.Enter(_shop))
                    result = ClientDataCloudBackupService.ImportPortable(_shop, dialog.FileName);
                MessageBox.Show(
                    "本店全店信息导入成功。\n来源电脑：" + (string.IsNullOrWhiteSpace(result.SourceDevice) ? "未知" : result.SourceDevice)
                        + "\n备份时间：" + (string.IsNullOrWhiteSpace(result.CreatedAt) ? "未知" : result.CreatedAt)
                        + "\n恢复配置项：" + result.ParamCount
                        + "\n恢复文件：" + result.FileCount
                        + "\n本机加密回滚包：" + result.RollbackPath
                        + "\n\nBot 令牌保持不变。客户端现在将自动重启。",
                    "导入完成", MessageBoxButton.OK, MessageBoxImage.Information);
                ClientDataCloudBackupService.RestartApplication();
            }
            catch (Exception ex)
            {
                _status.Text = "导入全店信息失败：" + ex.Message;
                _status.Foreground = Brushes.IndianRed;
                MessageBox.Show(_status.Text, "导入失败",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void OpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_shop == null) return;
            try
            {
                Process.Start("explorer.exe", _paths.GetConfigRoot(_shop));
            }
            catch (Exception ex)
            {
                _status.Text = "打开目录失败：" + ex.Message;
                _status.Foreground = Brushes.IndianRed;
            }
        }

        private void RefreshTokenStatus(bool updateMessage = true)
        {
            if (_connection == null)
            {
                _fingerprint.Text = "未绑定";
                RefreshDiagnosticButtons();
                return;
            }
            _serverUrl.Text = _connection.GetServerUrl();
            var fingerprint = _connection.TokenFingerprint;
            _fingerprint.Text = string.IsNullOrWhiteSpace(fingerprint)
                ? "状态：尚未配置全局店铺授权 ShopKey"
                : "状态：已配置本店 ShopKey｜指纹 " + fingerprint + "（不显示 ShopKey原文）";
            _manageToken.IsEnabled = true;
            RefreshDiagnosticButtons();
            if (!updateMessage) return;
            _status.Text = string.IsNullOrWhiteSpace(fingerprint)
                ? "请点击“配置本店 ShopKey”，粘贴服务端为当前店铺签发的授权 ShopKey。"
                : "本店 ShopKey 已配置；其他店铺使用各自独立的授权密钥。";
            _status.Foreground = string.IsNullOrWhiteSpace(fingerprint) ? Brushes.Gray : Brushes.SeaGreen;
        }

        private void OpenCloudBackup_Click(object sender, RoutedEventArgs e)
        {
            var shop = _shop;
            if (shop == null || !shop.HasStableSellerId) return;
            try
            {
                using (ShopSettingsScope.Enter(shop))
                {
                    var window = new ClientDataBackupWindow(shop);
                    var owner = Window.GetWindow(this);
                    if (owner != null) window.Owner = owner;
                    ShopScopedUiBridge.Attach(window, shop);
                    window.ShowDialog();
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("无法打开本店云备份：" + ex.Message, "云备份", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void SetEnabled(bool enabled)
        {
            _manageToken.IsEnabled = enabled;
            _exportAll.IsEnabled = enabled;
            _cloudBackup.IsEnabled = enabled && _shop != null && _shop.HasStableSellerId;
            _importAll.IsEnabled = enabled;
            _importLegacy.IsEnabled = enabled;
            _syncKnowledge.IsEnabled = enabled;
            _openFolder.IsEnabled = enabled;
            _allowNicknameFallback.IsEnabled = enabled;
            _knowledgeCloudSync.IsEnabled = enabled;
            if (!enabled)
            {
                _testApi.IsEnabled = false;
                _testAnswerChain.IsEnabled = false;
            }
            else
            {
                RefreshDiagnosticButtons();
            }
        }

        private string BuildIdentityText(ShopContext shop)
        {
            return "店铺：" + (string.IsNullOrWhiteSpace(shop.DisplayName) ? "（未提供显示名）" : shop.DisplayName)
                + "\nShopKey：" + shop.ShopKey
                + "\n平台：" + shop.Platform
                + "\n卖家身份：" + (shop.HasStableSellerId ? "TargetId（稳定凭据）" : "规范化昵称（兼容回退）")
                + "\n店铺目录：" + _paths.GetShopRoot(shop);
        }

        private static TextBlock Label(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 4, 0, 0)
            };
        }

        private static Button MakeButton(string text, double width)
        {
            return new Button
            {
                Content = text,
                MinWidth = width,
                Height = 34,
                Margin = new Thickness(0, 0, 8, 8),
                Padding = new Thickness(10, 0, 10, 0)
            };
        }


    internal sealed class ShopTokenManagementWindow : Window
    {
        private readonly PasswordBox _password;
        private readonly TextBox _visibleToken;
        private readonly CheckBox _showToken;

        public string Token { get; private set; }
        public bool ClearRequested { get; private set; }

        public ShopTokenManagementWindow(
            string shopName,
            string savedToken,
            string suggestedToken,
            string readError)
        {
            Title = "管理本店 ShopKey";
            Width = 560;
            Height = 300;
            MinWidth = 520;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;

            var initial = string.IsNullOrWhiteSpace(suggestedToken)
                ? (savedToken ?? string.Empty)
                : suggestedToken.Trim();
            var root = new StackPanel { Margin = new Thickness(20) };
            Content = root;
            root.Children.Add(new TextBlock
            {
                Text = "管理本店 ShopKey",
                FontSize = 20,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 6)
            });
            root.Children.Add(new TextBlock
            {
                Text = "店铺：" + (string.IsNullOrWhiteSpace(shopName) ? "当前店铺" : shopName)
                    + "\nShopKey 仅保存在当前店铺的 DPAPI 加密文件中，不会显示在设置主页面或导出文件中。",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.DimGray,
                Margin = new Thickness(0, 0, 0, 12)
            });

            _password = new PasswordBox
            {
                Password = initial,
                Height = 32,
                Padding = new Thickness(8),
                Margin = new Thickness(0, 0, 0, 6)
            };
            _visibleToken = new TextBox
            {
                Text = initial,
                Height = 32,
                Padding = new Thickness(8),
                Visibility = Visibility.Collapsed,
                Margin = new Thickness(0, 0, 0, 6)
            };
            root.Children.Add(_password);
            root.Children.Add(_visibleToken);

            _showToken = new CheckBox
            {
                Content = "显示 ShopKey",
                Margin = new Thickness(0, 0, 0, 8)
            };
            _showToken.Checked += (s, e) =>
            {
                _visibleToken.Text = _password.Password;
                _password.Visibility = Visibility.Collapsed;
                _visibleToken.Visibility = Visibility.Visible;
                _visibleToken.Focus();
                _visibleToken.CaretIndex = _visibleToken.Text.Length;
            };
            _showToken.Unchecked += (s, e) =>
            {
                _password.Password = _visibleToken.Text;
                _visibleToken.Visibility = Visibility.Collapsed;
                _password.Visibility = Visibility.Visible;
            };
            root.Children.Add(_showToken);

            if (!string.IsNullOrWhiteSpace(readError))
            {
                root.Children.Add(new TextBlock
                {
                    Text = "当前 ShopKey 读取失败：" + readError + "\n可以在下方粘贴新的有效 ShopKey进行替换。",
                    Foreground = Brushes.DarkOrange,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 10)
                });
            }

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 12, 0, 0)
            };
            var save = new Button
            {
                Content = "保存 ShopKey",
                Width = 100,
                Height = 32,
                Margin = new Thickness(0, 0, 8, 0),
                IsDefault = true
            };
            save.Click += (s, e) =>
            {
                var candidate = CurrentToken().Trim();
                if (candidate.Length < 32)
                {
                    MessageBox.Show("Bot ShopKey 长度无效，请检查后重试。",
                        "令牌无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                Token = candidate;
                DialogResult = true;
            };
            var clear = new Button
            {
                Content = "清除 ShopKey",
                Width = 92,
                Height = 32,
                Margin = new Thickness(0, 0, 8, 0)
            };
            clear.Click += (s, e) =>
            {
                ClearRequested = true;
                DialogResult = true;
            };
            var cancel = new Button
            {
                Content = "取消",
                Width = 82,
                Height = 32,
                IsCancel = true
            };
            buttons.Children.Add(save);
            buttons.Children.Add(clear);
            buttons.Children.Add(cancel);
            root.Children.Add(buttons);
        }

        private string CurrentToken()
        {
            return _showToken.IsChecked == true ? _visibleToken.Text : _password.Password;
        }
    }
    }
}
