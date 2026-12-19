using Bot.Common;
using Bot.ChromeNs;
using Bot.Common.Db;
using Bot.Common.Windows;
using Bot.Options;
using Bot.ShopScope;
using BotLib;
using BotLib.Extensions;
using BotLib.Wpf.Extensions;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Bot.AssistWindow.NotifyIcon.MenuCreator
{
    public class HelpMenuCreator
    {
        public static void Create(CtlNotifyIcon notifyIcon)
        {
            var helpRootMenu = notifyIcon.GetRootMenu(0);
            helpRootMenu.DropDownItems.Add(notifyIcon.CreateItem("打开安装目录", OnOpenAppCatalogClicked));
            helpRootMenu.DropDownItems.Add(notifyIcon.CreateItem("打开data目录", OnOpenDataCatalogClicked));
            helpRootMenu.DropDownItems.Add(notifyIcon.CreateSeparator());
            helpRootMenu.DropDownItems.Add(notifyIcon.CreateItem("打开日志", OnShowLogClicked));
            helpRootMenu.DropDownItems.Add(notifyIcon.CreateItem("清空日志", OnClearLogClicked));
            helpRootMenu.DropDownItems.Add(notifyIcon.CreateSeparator());
            helpRootMenu.DropDownItems.Add(notifyIcon.CreateItem("客户端设置", OnServerConfigClicked));
            helpRootMenu.DropDownItems.Add(notifyIcon.CreateSeparator());
            helpRootMenu.DropDownItems.Add(notifyIcon.CreateItem("关于与版本更新", OnAboutClicked));
        }

        private static void OnComeNoodles(object sender, EventArgs e)
        {
            WndNoodles.MyShow();
        }

        private static void OnComeRedBull(object sender, EventArgs e)
        {
            WndRedBull.MyShow();
        }

        private static void OnClearLogClicked(object sender, EventArgs e)
        {
            Log.Clear();
        }

        private static void OnShowLogClicked(object sender, EventArgs e)
        {
            Log.Show();
        }

        private static void OnAboutClicked(object sender, EventArgs e)
        {
            BotAboutUpdateLauncher.Show();
        }

        private static void OnServerConfigClicked(object sender, EventArgs e)
        {
            try
            {
                using (var dialog = new Form())
                {
                    dialog.Text = "Bot 客户端设置";
                    dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                    dialog.StartPosition = FormStartPosition.CenterScreen;
                    dialog.ClientSize = new Size(500, 520);
                    dialog.MaximizeBox = false;
                    dialog.MinimizeBox = false;
                    dialog.ShowInTaskbar = false;

                    var label = new Label
                    {
                        Text = "统一服务端地址：",
                        AutoSize = true,
                        Location = new Point(18, 18)
                    };
                    var address = new TextBox
                    {
                        Location = new Point(18, 44),
                        Width = 464,
                        Text = ShopControlPlaneConnectionStore.GetLegacyGlobalServerUrl()
                    };
                    var tokenLabel = new Label
                    {
                        Text = "统一客户端令牌（所有店铺共用）：",
                        AutoSize = true,
                        Location = new Point(18, 82)
                    };
                    var token = new TextBox
                    {
                        Location = new Point(18, 108),
                        Width = 464,
                        UseSystemPasswordChar = true,
                        Text = ShopControlPlaneConnectionStore.GetProgramClientToken()
                    };
                    var hint = new Label
                    {
                        Text = "一个客户端令牌可授权多个店铺，默认上限 3 家，由服务端 Bot 客户端管理配置。ShopKey 仍然独立，不会合并。",
                        AutoSize = false,
                        Location = new Point(18, 140),
                        Size = new Size(464, 38)
                    };
                    var test = new Button
                    {
                        Text = "测试连接",
                        Location = new Point(18, 470),
                        Size = new Size(88, 30)
                    };
                    var reset = new Button
                    {
                        Text = "恢复默认",
                        Location = new Point(112, 470),
                        Size = new Size(88, 30)
                    };
                    var clearToken = new Button
                    {
                        Text = "清除令牌",
                        Location = new Point(206, 470),
                        Size = new Size(88, 30)
                    };
                    clearToken.Click += delegate
                    {
                        if (MessageBox.Show(dialog, "确定清除本机全局客户端令牌？现有店铺数据和 ShopKey 不会删除。",
                            "清除客户端令牌", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                            return;
                        ShopControlPlaneConnectionStore.ClearProgramClientToken();
                        token.Clear();
                        MessageBox.Show(dialog, "全局客户端令牌已清除。店铺数据和 ShopKey 保持不变。",
                            "令牌已清除", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    };

                    var cancel = new Button
                    {
                        Text = "取消",
                        Location = new Point(300, 470),
                        Size = new Size(80, 30),
                        DialogResult = DialogResult.Cancel
                    };
                    var save = new Button
                    {
                        Text = "保存",
                        Location = new Point(392, 470),
                        Size = new Size(90, 30)
                    };

                    test.Click += delegate
                    {
                        string normalized;
                        string error;
                        if (!ShopControlPlaneConnectionStore.TryNormalizeServerUrl(address.Text, out normalized, out error))
                        {
                            MessageBox.Show(dialog, error, "服务端地址无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }

                        address.Text = normalized;
                        var previousCursor = Cursor.Current;
                        test.Enabled = false;
                        try
                        {
                            Cursor.Current = Cursors.WaitCursor;
                            var request = (HttpWebRequest)WebRequest.Create(normalized.TrimEnd('/') + "/healthz");
                            request.Method = "GET";
                            request.Timeout = 8000;
                            request.ReadWriteTimeout = 8000;
                            request.AllowAutoRedirect = true;
                            request.UserAgent = "QianniuAiBot-ServerConfig";
                            using (var response = (HttpWebResponse)request.GetResponse())
                            {
                                if (response.StatusCode == HttpStatusCode.OK)
                                {
                                    MessageBox.Show(dialog, "服务端健康检查成功。\n" + normalized,
                                        "连接成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                                }
                                else
                                {
                                    MessageBox.Show(dialog, "服务端已响应，但健康检查返回 HTTP "
                                        + (int)response.StatusCode + " " + response.StatusDescription,
                                        "连接检查", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                                }
                            }
                        }
                        catch (WebException ex)
                        {
                            var response = ex.Response as HttpWebResponse;
                            var detail = response == null
                                ? ex.Message
                                : "HTTP " + (int)response.StatusCode + " " + response.StatusDescription;
                            MessageBox.Show(dialog, "无法通过 /healthz 检查服务端：\n" + detail,
                                "连接失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }
                        catch (Exception ex)
                        {
                            Log.Exception(ex);
                            MessageBox.Show(dialog, "连接检查失败：\n" + ex.Message,
                                "连接失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }
                        finally
                        {
                            Cursor.Current = previousCursor;
                            test.Enabled = true;
                        }
                    };

                    reset.Click += delegate
                    {
                        address.Text = ShopControlPlaneConnectionStore.GetBuiltInServerUrl();
                        address.Focus();
                        address.SelectAll();
                    };

                    save.Click += async delegate
                    {
                        string normalized;
                        string error;
                        if (!ShopControlPlaneConnectionStore.TryNormalizeServerUrl(address.Text, out normalized, out error))
                        {
                            MessageBox.Show(dialog, error, "服务端地址无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }

                        if (!string.IsNullOrWhiteSpace(token.Text) && token.Text.Trim().Length < 16)
                        {
                            MessageBox.Show(dialog, "客户端令牌长度无效，请检查后重试。", "令牌无效",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            token.Focus();
                            return;
                        }

                        try
                        {
                            ShopControlPlaneConnectionStore.SaveProgramServerUrl(normalized);
                            if (!string.IsNullOrWhiteSpace(token.Text))
                                ShopControlPlaneConnectionStore.SaveProgramClientToken(token.Text);
                            Log.Info("托盘客户端设置已更新: server=" + normalized
                                + ", tokenFingerprint=" + ShopTokenStore.Fingerprint(token.Text));
                            MessageBox.Show(dialog,
                                "服务端地址和客户端令牌已保存：\n" + normalized
                                + "\n\n所有店铺共用此令牌，ShopKey 和店铺数据仍独立。正在运行的旧连接可能需要重启客户端后完全切换。",
                                "保存成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                            dialog.DialogResult = DialogResult.OK;
                            try { await WndNotifyIcon.Inst.RefreshBoundSellerMenuAsync(); } catch (Exception refreshError) { Log.Exception(refreshError); }
                        }
                        catch (Exception ex)
                        {
                            Log.Exception(ex);
                            MessageBox.Show(dialog, "保存服务端地址失败：\n" + ex.Message,
                                "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }
                    };

                    dialog.Controls.Add(label);
                    dialog.Controls.Add(address);
                    dialog.Controls.Add(tokenLabel);
                    dialog.Controls.Add(token);
                    var shopTitle = new Label
                    {
                        Text = "本机已登记店铺（按 ShopKey 独立授权）：",
                        AutoSize = true,
                        Location = new Point(18, 184)
                    };
                    var shopPanel = new Panel
                    {
                        Location = new Point(18, 208),
                        Size = new Size(464, 248),
                        AutoScroll = true,
                        BorderStyle = BorderStyle.FixedSingle
                    };
                    var refreshShops = new Button
                    {
                        Text = "刷新列表",
                        Location = new Point(392, 180),
                        Size = new Size(90, 24)
                    };
                    refreshShops.Click += async delegate
                    {
                        refreshShops.Enabled = false;
                        try { await RefreshShopBindingRowsAsync(shopPanel, dialog, address, token.Text); }
                        finally { if (!refreshShops.IsDisposed) refreshShops.Enabled = true; }
                    };
                    dialog.Controls.Add(shopTitle);
                    dialog.Controls.Add(refreshShops);
                    dialog.Controls.Add(shopPanel);
                    dialog.Shown += async delegate
                    {
                        await RefreshShopBindingRowsAsync(shopPanel, dialog, address, token.Text);
                    };
                    dialog.Controls.Add(hint);
                    dialog.Controls.Add(test);
                    dialog.Controls.Add(reset);
                    dialog.Controls.Add(clearToken);
                    dialog.Controls.Add(cancel);
                    dialog.Controls.Add(save);
                    dialog.AcceptButton = save;
                    dialog.CancelButton = cancel;
                    dialog.ShowDialog();
                }
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
                MessageBox.Show("打开服务端配置失败：" + ex.Message,
                    "QnBot", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static async Task RefreshShopBindingRowsAsync(Panel panel, Form owner, TextBox address, string token)
        {
            if (panel == null || panel.IsDisposed) return;
            panel.Controls.Clear();
            var qns = new List<QN>();
            try
            {
                if (QN.QNSet != null) qns.AddRange(QN.QNSet.Where(x => x != null));
                if (QN.CurQN != null && !qns.Any(x => ReferenceEquals(x, QN.CurQN))) qns.Add(QN.CurQN);
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
            }

            // Show every locally registered shop, not only shops that happen to be
            // logged in right now. This lets the operator manage authorizations for
            // shops that are temporarily offline or logged out.
            var shops = new Dictionary<string, ShopContext>(StringComparer.Ordinal);
            try
            {
                var profiles = new ShopProfileStore(new ShopScopedPathProvider()).GetAll();
                foreach (var profile in profiles ?? new List<ShopProfile>())
                {
                    if (profile == null || string.IsNullOrWhiteSpace(profile.ShopKey)) continue;
                    var known = profile.ToContext();
                    if (!shops.ContainsKey(known.ShopKey)) shops.Add(known.ShopKey, known);
                }
            }
            catch (Exception ex)
            {
                Log.Info("客户端设置读取本机店铺注册表失败: " + ex.Message);
            }

            // Prefer the live runtime identity when a matching Qianniu session exists.
            foreach (var qn in qns)
            {
                if (qn.Seller == null) continue;
                try
                {
                    var live = ShopContextLocator.ResolveRuntimeBySeller(qn);
                    if (live != null && !string.IsNullOrWhiteSpace(live.ShopKey))
                        shops[live.ShopKey] = live;
                }
                catch (Exception ex)
                {
                    Log.Info("客户端设置跳过无法确认身份的千牛实例: " + ex.Message);
                }
            }

            HashSet<string> bound = new HashSet<string>(StringComparer.Ordinal);
            Exception queryError = null;
            if (shops.Count > 0)
            {
                try { bound = await ShopBindingManagementService.GetBoundShopKeysAsync(shops.Values.First(), token); }
                catch (Exception ex) { queryError = ex; }
            }

            if (panel.IsDisposed) return;
            if (shops.Count == 0)
            {
                panel.Controls.Add(new Label
                {
                    Text = "暂未发现已登录且身份可验证的千牛店铺。请保持千牛登录后重新打开此窗口。",
                    AutoSize = false,
                    Location = new Point(10, 10),
                    Size = new Size(430, 48)
                });
                return;
            }
            if (queryError != null)
            {
                panel.Controls.Add(new Label
                {
                    Text = "服务端绑定状态暂不可用（不会自动更改任何授权）：" + queryError.Message,
                    AutoSize = false,
                    Location = new Point(10, 4),
                    Size = new Size(430, 42)
                });
                var unknownY = 48;
                foreach (var shop in shops.Values.OrderBy(x => x.DisplayName, StringComparer.Ordinal))
                {
                    panel.Controls.Add(new Label
                    {
                        Text = (string.IsNullOrWhiteSpace(shop.DisplayName) ? shop.SellerNick : shop.DisplayName)
                            + "  （绑定状态未知）",
                        AutoEllipsis = true,
                        Location = new Point(8, unknownY + 4),
                        Size = new Size(430, 24)
                    });
                    unknownY += 32;
                }
                return;
            }

            var y = 8;
            foreach (var shop in shops.Values.OrderBy(x => x.DisplayName, StringComparer.Ordinal))
            {
                var isBound = bound.Contains(shop.ShopKey);
                var name = new Label
                {
                    Text = (string.IsNullOrWhiteSpace(shop.DisplayName) ? shop.SellerNick : shop.DisplayName)
                        + (isBound ? "  （已绑定）" : "  （未绑定）"),
                    AutoEllipsis = true,
                    Location = new Point(8, y + 6),
                    Size = new Size(330, 24)
                };
                var action = new Button
                {
                    Text = isBound ? "解除绑定" : "立即绑定",
                    Location = new Point(350, y + 2),
                    Size = new Size(100, 28),
                    Enabled = !string.IsNullOrWhiteSpace(token)
                };
                action.Click += async delegate
                {
                    action.Enabled = false;
                    try
                    {
                        if (!string.Equals(
                            ShopControlPlaneConnectionStore.GetProgramClientToken(),
                            (token ?? string.Empty).Trim(),
                            StringComparison.Ordinal))
                            throw new InvalidOperationException("请先点击「保存」保存统一客户端令牌，再执行店铺绑定操作。");
                        if (!string.Equals(
                            ShopControlPlaneConnectionStore.NormalizeUrl(address.Text),
                            ShopControlPlaneConnectionStore.GetLegacyGlobalServerUrl(),
                            StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("请先点击「保存」保存统一服务端地址，再执行店铺绑定操作。");
                        if (isBound)
                        {
                            if (MessageBox.Show(owner,
                                "确定解除店铺「" + shop.DisplayName + "」的客户端令牌授权？\n\n只撤销授权，不删除 ShopKey、本地数据、云端知识库或店铺配置。",
                                "解除店铺绑定", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                                return;
                            await ShopBindingManagementService.UnbindAsync(shop, token);
                        }
                        else
                        {
                            var result = await ShopTokenBindingService.ClaimAsync(shop, token.Trim(), false);
                            if (!result.Success) throw new InvalidOperationException(result.Error);
                        }
                        await WndNotifyIcon.Inst.RefreshBoundSellerMenuAsync();
                        await RefreshShopBindingRowsAsync(panel, owner, address, token);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(owner, ex.Message, "店铺绑定操作失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                    finally
                    {
                        if (!action.IsDisposed) action.Enabled = true;
                    }
                };
                panel.Controls.Add(name);
                panel.Controls.Add(action);
                y += 38;
            }
        }

        private static void OnOpenDataCatalogClicked(object sender, EventArgs e)
        {
            try
            {
                Process.Start(PathEx.DataDir);
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
            }
        }

        private static void OnOpenAppCatalogClicked(object sender, EventArgs e)
        {
            try
            {
                Process.Start(PathEx.StartUpPathOfExe);
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
            }
        }
    }
}
