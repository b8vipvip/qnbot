using Bot.Common;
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
            helpRootMenu.DropDownItems.Add(notifyIcon.CreateItem("令牌管理", OnServerConfigClicked));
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
                    dialog.Text = "Bot 令牌管理";
                    dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                    dialog.StartPosition = FormStartPosition.CenterScreen;
                    dialog.ClientSize = new Size(500, 270);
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
                        Location = new Point(18, 218),
                        Size = new Size(88, 30)
                    };
                    var reset = new Button
                    {
                        Text = "恢复默认",
                        Location = new Point(112, 218),
                        Size = new Size(88, 30)
                    };
                    var clearToken = new Button
                    {
                        Text = "清除令牌",
                        Location = new Point(206, 218),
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
                        Location = new Point(300, 218),
                        Size = new Size(80, 30),
                        DialogResult = DialogResult.Cancel
                    };
                    var save = new Button
                    {
                        Text = "保存",
                        Location = new Point(392, 218),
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

                    save.Click += delegate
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
                            Log.Info("托盘令牌管理配置已更新: server=" + normalized
                                + ", tokenFingerprint=" + ShopTokenStore.Fingerprint(token.Text));
                            MessageBox.Show(dialog,
                                "服务端地址和客户端令牌已保存：\n" + normalized
                                + "\n\n所有店铺共用此令牌，ShopKey 和店铺数据仍独立。正在运行的旧连接可能需要重启客户端后完全切换。",
                                "保存成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                            dialog.DialogResult = DialogResult.OK;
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
