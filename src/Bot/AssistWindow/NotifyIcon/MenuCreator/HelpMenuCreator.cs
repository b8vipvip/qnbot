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
            helpRootMenu.DropDownItems.Add(notifyIcon.CreateItem("关于与版本更新", OnAboutClicked));

            // Client-wide configuration is a first-level tray menu, not hidden under Help.
            var clientConfig = notifyIcon.CreateItem("客户端配置");
            clientConfig.DropDownItems.Add(notifyIcon.CreateItem("服务端配置", OnServerConfigClicked));
            clientConfig.DropDownItems.Add(notifyIcon.CreateItem("店铺管理", OnShopManagementClicked));
            notifyIcon.InsertItem(0, clientConfig);
        }


        private sealed class LocalShopManagementRow
        {
            public ShopContext Shop { get; set; }
            public string DisplayName { get; set; }
            public bool Bound { get; set; }
        }

        private static async void OnShopManagementClicked(object sender, EventArgs e)
        {
            try
            {
                var qns = new List<QN>();
                if (QN.QNSet != null) qns.AddRange(QN.QNSet.Where(x => x != null));
                if (QN.CurQN != null && !qns.Any(x => ReferenceEquals(x, QN.CurQN))) qns.Add(QN.CurQN);

                var rows = new List<LocalShopManagementRow>();
                foreach (var qn in qns)
                {
                    if (qn.Seller == null) continue;
                    try
                    {
                        var shop = ShopContextLocator.ResolveRuntimeBySeller(qn);
                        if (shop == null || string.IsNullOrWhiteSpace(shop.ShopKey)
                            || rows.Any(x => string.Equals(x.Shop.ShopKey, shop.ShopKey, StringComparison.Ordinal)))
                            continue;
                        rows.Add(new LocalShopManagementRow
                        {
                            Shop = shop,
                            DisplayName = string.IsNullOrWhiteSpace(shop.DisplayName) ? qn.Seller.Nick : shop.DisplayName
                        });
                    }
                    catch (Exception ex) { Log.Info("解析当前千牛店铺失败: " + ex.Message); }
                }

                if (rows.Count == 0)
                {
                    MessageBox.Show("当前没有检测到已登录的千牛店铺。请先登录千牛并保持店铺会话在线，再打开客户端配置。",
                        "店铺管理", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                var paths = new ShopScopedPathProvider();
                var bound = await ShopBindingManagementService.GetBoundShopKeysAsync(rows[0].Shop).ConfigureAwait(true);
                foreach (var row in rows) row.Bound = bound.Contains(row.Shop.ShopKey);

                using (var dialog = new Form())
                using (var grid = new DataGridView())
                using (var bind = new Button())
                using (var unbind = new Button())
                using (var refresh = new Button())
                using (var copyIdentity = new Button())
                using (var close = new Button())
                {
                    dialog.Text = "客户端配置 - 店铺管理";
                    dialog.StartPosition = FormStartPosition.CenterScreen;
                    dialog.ClientSize = new Size(720, 390);
                    dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                    dialog.MaximizeBox = false;
                    dialog.MinimizeBox = false;
                    grid.Dock = DockStyle.Top;
                    grid.Height = 300;
                    grid.ReadOnly = true;
                    grid.AllowUserToAddRows = false;
                    grid.AllowUserToDeleteRows = false;
                    grid.MultiSelect = false;
                    grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
                    grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
                    grid.Columns.Add("shop", "当前千牛店铺");
                    grid.Columns.Add("identity", "店铺内部身份");
                    grid.Columns.Add("status", "本机授权状态");
                    var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
                    bind.Text = "绑定 / 更新 ShopKey";
                    unbind.Text = "解除本机绑定";
                    refresh.Text = "刷新";
                    copyIdentity.Text = "复制身份 ID";
                    close.Text = "关闭";
                    buttons.Controls.Add(close);
                    buttons.Controls.Add(refresh);
                    buttons.Controls.Add(copyIdentity);
                    buttons.Controls.Add(unbind);
                    buttons.Controls.Add(bind);
                    dialog.Controls.Add(grid);
                    dialog.Controls.Add(buttons);

                    Action render = () =>
                    {
                        grid.Rows.Clear();
                        foreach (var row in rows)
                        {
                            var index = grid.Rows.Add(row.DisplayName, row.Shop.ShopKey, row.Bound ? "已绑定" : "未绑定");
                            grid.Rows[index].Tag = row;
                        }
                        if (grid.Rows.Count > 0) grid.Rows[0].Selected = true;
                    };
                    Func<LocalShopManagementRow> selected = () =>
                        grid.CurrentRow == null ? null : grid.CurrentRow.Tag as LocalShopManagementRow;

                    bind.Click += async (s, args) =>
                    {
                        var row = selected();
                        if (row == null) return;
                        var key = PromptShopKey(dialog, row.DisplayName);
                        if (string.IsNullOrWhiteSpace(key)) return;
                        try
                        {
                            var result = await ShopTokenBindingService.ClaimAsync(row.Shop, key.Trim(), false);
                            if (result == null || !result.Success)
                            {
                                MessageBox.Show(dialog, "ShopKey 验证失败，未保存：\n" + (result == null ? "无验证结果" : result.Error),
                                    "绑定失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                                return;
                            }
                            new ShopControlPlaneConnectionStore(row.Shop, paths).SaveToken(key.Trim());
                            row.Bound = true;
                            render();
                            MessageBox.Show(dialog, "当前店铺 ShopKey 验证成功并已使用 DPAPI 安全保存。其他店铺及其数据不受影响。",
                                "绑定成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                            try { await WndNotifyIcon.Inst.RefreshBoundSellerMenuAsync(); } catch { }
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show(dialog, "绑定失败，原有凭据未修改：\n" + ex.Message,
                                "店铺授权", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }
                    };
                    unbind.Click += async (s, args) =>
                    {
                        var row = selected();
                        if (row == null || !row.Bound) return;
                        if (MessageBox.Show(dialog, "解除本机该店铺绑定？只清除本机 DPAPI ShopKey，不会停用服务端授权，也不会删除店铺数据。",
                            "解除绑定", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                        try
                        {
                            await ShopBindingManagementService.UnbindAsync(row.Shop);
                            row.Bound = false;
                            render();
                            try { await WndNotifyIcon.Inst.RefreshBoundSellerMenuAsync(); } catch { }
                        }
                        catch (Exception ex) { MessageBox.Show(dialog, "解除绑定失败：" + ex.Message, "店铺管理", MessageBoxButtons.OK, MessageBoxIcon.Error); }
                    };
                    refresh.Click += async (s, args) =>
                    {
                        var latest = await ShopBindingManagementService.GetBoundShopKeysAsync(rows[0].Shop);
                        foreach (var row in rows) row.Bound = latest.Contains(row.Shop.ShopKey);
                        render();
                    };
                    copyIdentity.Click += (s, args) =>
                    {
                        var row = selected();
                        if (row == null || string.IsNullOrWhiteSpace(row.Shop.ShopKey)) return;
                        try { Clipboard.SetText(row.Shop.ShopKey); MessageBox.Show(dialog, "店铺内部身份 ID 已复制，可用于服务端新增店铺。", "复制成功", MessageBoxButtons.OK, MessageBoxIcon.Information); }
                        catch (Exception ex) { MessageBox.Show(dialog, "复制身份 ID 失败：" + ex.Message, "店铺管理", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                    };
                    close.Click += (s, args) => dialog.Close();
                    render();
                    dialog.ShowDialog();
                }
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
                MessageBox.Show("打开店铺管理失败：" + ex.Message, "客户端配置", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static string PromptShopKey(IWin32Window owner, string shopName)
        {
            using (var dialog = new Form())
            using (var input = new TextBox())
            using (var label = new Label())
            using (var ok = new Button())
            using (var cancel = new Button())
            {
                dialog.Text = "绑定店铺 ShopKey";
                dialog.StartPosition = FormStartPosition.CenterParent;
                dialog.ClientSize = new Size(520, 150);
                dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                dialog.MaximizeBox = false;
                dialog.MinimizeBox = false;
                label.Text = "店铺：" + shopName + "\n请输入服务端为该店铺签发的 ShopKey：";
                label.SetBounds(16, 14, 488, 38);
                input.SetBounds(16, 58, 488, 24);
                input.UseSystemPasswordChar = true;
                ok.Text = "验证并绑定";
                ok.SetBounds(322, 100, 88, 30);
                cancel.Text = "取消";
                cancel.SetBounds(416, 100, 88, 30);
                ok.DialogResult = DialogResult.OK;
                cancel.DialogResult = DialogResult.Cancel;
                dialog.Controls.AddRange(new Control[] { label, input, ok, cancel });
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;
                return dialog.ShowDialog(owner) == DialogResult.OK ? input.Text : null;
            }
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
                    dialog.Text = "Bot 服务端配置";
                    dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                    dialog.StartPosition = FormStartPosition.CenterScreen;
                    dialog.ClientSize = new Size(500, 210);
                    dialog.MaximizeBox = false;
                    dialog.MinimizeBox = false;
                    dialog.ShowInTaskbar = false;

                    var label = new Label
                    {
                        Text = "服务端地址：",
                        AutoSize = true,
                        Location = new Point(18, 18)
                    };
                    var address = new TextBox
                    {
                        Location = new Point(18, 44),
                        Width = 464,
                        Text = ShopControlPlaneConnectionStore.GetLegacyGlobalServerUrl()
                    };
                    var hint = new Label
                    {
                        Text = "这里仅配置服务端地址。每个店铺的 ShopKey 在【客户端配置 → 店铺管理】中单独绑定；同一店铺可在多台设备使用。",
                        AutoSize = false,
                        Location = new Point(18, 82),
                        Size = new Size(464, 48)
                    };
                    var test = new Button { Text = "测试连接", Location = new Point(18, 160), Size = new Size(88, 30) };
                    var reset = new Button { Text = "恢复默认", Location = new Point(112, 160), Size = new Size(88, 30) };
                    var cancel = new Button { Text = "取消", Location = new Point(300, 160), Size = new Size(80, 30), DialogResult = DialogResult.Cancel };
                    var save = new Button { Text = "保存", Location = new Point(392, 160), Size = new Size(90, 30) };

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
                        try
                        {
                            var request = (HttpWebRequest)WebRequest.Create(normalized.TrimEnd('/') + "/healthz");
                            request.Method = "GET";
                            request.Timeout = 8000;
                            request.ReadWriteTimeout = 8000;
                            request.AllowAutoRedirect = true;
                            request.UserAgent = "QianniuAiBot-ServerConfig";
                            using (var response = (HttpWebResponse)request.GetResponse())
                            {
                                MessageBox.Show(dialog, "服务端健康检查成功。\n" + normalized,
                                    "连接成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                            }
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show(dialog, "无法通过 /healthz 检查服务端：\n" + ex.Message,
                                "连接失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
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
                        try
                        {
                            ShopControlPlaneConnectionStore.SaveProgramServerUrl(normalized);
                            Log.Info("托盘服务端地址已更新: server=" + normalized);
                            MessageBox.Show(dialog,
                                "服务端地址已保存：\n" + normalized
                                    + "\n\n店铺授权由各店铺 ShopKey 独立完成，不再使用全局客户端令牌。",
                                "保存成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                            dialog.DialogResult = DialogResult.OK;
                            try { await WndNotifyIcon.Inst.RefreshBoundSellerMenuAsync(); }
                            catch (Exception refreshError) { Log.Exception(refreshError); }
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
                    dialog.Controls.Add(hint);
                    dialog.Controls.Add(test);
                    dialog.Controls.Add(reset);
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
                    "设置", MessageBoxButtons.OK, MessageBoxIcon.Error);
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
