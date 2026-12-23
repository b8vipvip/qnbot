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
            public string AuthorizationStatus { get; set; }
            public string AuthorizationDetail { get; set; }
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
                        if (shop == null || string.IsNullOrWhiteSpace(shop.ShopId)
                            || rows.Any(x => string.Equals(x.Shop.ShopId, shop.ShopId, StringComparison.Ordinal)))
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
                var statuses = await ShopBindingManagementService.GetShopAuthorizationStatusesAsync().ConfigureAwait(true);
                ApplyAuthorizationStatuses(rows, statuses);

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
                    dialog.ClientSize = new Size(980, 430);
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
                    grid.Columns.Add("status", "服务端授权状态");
                    grid.Columns["shop"].FillWeight = 22;
                    grid.Columns["identity"].FillWeight = 36;
                    grid.Columns["status"].FillWeight = 42;
                    var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
                    bind.Text = "绑定 / 更新授权密钥";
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
                            var index = grid.Rows.Add(
                                row.DisplayName,
                                row.Shop.ShopId,
                                string.IsNullOrWhiteSpace(row.AuthorizationStatus)
                                    ? (row.Bound ? "已授权" : "尚未验证")
                                    : row.AuthorizationStatus);
                            grid.Rows[index].Tag = row;
                            grid.Rows[index].Cells["status"].ToolTipText = row.AuthorizationDetail ?? string.Empty;
                        }
                        if (grid.Rows.Count > 0) grid.Rows[0].Selected = true;
                    };
                    Func<LocalShopManagementRow> selected = () =>
                        grid.CurrentRow == null ? null : grid.CurrentRow.Tag as LocalShopManagementRow;

                    grid.CellDoubleClick += (s, args) =>
                    {
                        if (args.RowIndex < 0) return;
                        var row = grid.Rows[args.RowIndex].Tag as LocalShopManagementRow;
                        if (row == null || string.IsNullOrWhiteSpace(row.AuthorizationDetail)) return;
                        MessageBox.Show(dialog,
                            "店铺：" + row.DisplayName + "\\n授权状态：" + row.AuthorizationStatus
                            + "\\n\\n详细原因：" + row.AuthorizationDetail,
                            "本店授权密钥诊断", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    };

                    bind.Click += async (s, args) =>
                    {
                        var row = selected();
                        if (row == null) return;
                        var shopAccessKey = PromptShopAccessKey(dialog, row.DisplayName);
                        if (string.IsNullOrWhiteSpace(shopAccessKey)) return;
                        try
                        {
                            var result = await ShopTokenBindingService.ClaimAsync(row.Shop, shopAccessKey.Trim(), false);
                            if (result == null || !result.Success)
                            {
                                MessageBox.Show(dialog, "授权密钥验证失败，未保存：\\n" + (result == null ? "无验证结果" : result.Error)
                                    + "\\n\\n请确认该店铺已在服务端“店铺授权”中登记，并使用该店铺专属的新授权密钥。原有本机凭据未修改。",
                                    "绑定失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                                return;
                            }
                            new ShopControlPlaneConnectionStore(row.Shop, paths).SaveToken(shopAccessKey.Trim());
                            row.Bound = true;
                            row.AuthorizationStatus = "已授权";
                            row.AuthorizationDetail = "本店服务端授权密钥验证成功。";
                            render();
                            MessageBox.Show(dialog, "当前ShopAccessKey验证成功并已使用 DPAPI 安全保存。其他店铺及其数据不受影响。",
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
                        if (MessageBox.Show(dialog, "解除本机该店铺绑定？只清除本机 DPAPI 授权密钥，不会停用服务端授权，也不会删除店铺数据。",
                            "解除绑定", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                        try
                        {
                            await ShopBindingManagementService.UnbindAsync(row.Shop);
                            row.Bound = false;
                            row.AuthorizationStatus = "未绑定本店授权密钥";
                            row.AuthorizationDetail = "本机凭据已清除；服务端授权和店铺数据保持不变。";
                            render();
                            try { await WndNotifyIcon.Inst.RefreshBoundSellerMenuAsync(); } catch { }
                        }
                        catch (Exception ex) { MessageBox.Show(dialog, "解除绑定失败：" + ex.Message, "店铺管理", MessageBoxButtons.OK, MessageBoxIcon.Error); }
                    };
                    refresh.Click += async (s, args) =>
                    {
                        var latest = await ShopBindingManagementService.GetShopAuthorizationStatusesAsync();
                        ApplyAuthorizationStatuses(rows, latest);
                        render();
                    };
                    copyIdentity.Click += (s, args) =>
                    {
                        var row = selected();
                        if (row == null || string.IsNullOrWhiteSpace(row.Shop.ShopId)) return;
                        try
                        {
                            Clipboard.SetText(row.Shop.ShopId);
                            MessageBox.Show(dialog,
                                "店铺身份 ID（ShopId） 已复制。若状态为“服务端尚未登记该店铺身份 ID 或当前授权密钥无效”，请在服务端店铺授权中使用此 ShopId 登记并签发该店铺专属授权密钥。",
                                "复制成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        }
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

        private static void ApplyAuthorizationStatuses(
            IList<LocalShopManagementRow> rows,
            IList<ShopAuthorizationStatus> statuses)
        {
            if (rows == null) return;
            var byShop = (statuses ?? new List<ShopAuthorizationStatus>())
                .Where(x => x != null && !string.IsNullOrWhiteSpace(x.ShopId))
                .GroupBy(x => x.ShopId, StringComparer.Ordinal)
                .ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
            foreach (var row in rows)
            {
                ShopAuthorizationStatus status;
                if (row == null || row.Shop == null) continue;
                if (byShop.TryGetValue(row.Shop.ShopId, out status))
                {
                    row.Bound = status.Bound;
                    row.AuthorizationStatus = status.Status;
                    row.AuthorizationDetail = status.Detail;
                }
                else
                {
                    row.Bound = false;
                    row.AuthorizationStatus = "尚无授权状态";
                    row.AuthorizationDetail = "本机店铺注册表中没有对应的服务端验证结果。";
                }
            }
        }

        private static string PromptShopAccessKey(IWin32Window owner, string shopName)
        {
            using (var dialog = new Form())
            using (var input = new TextBox())
            using (var label = new Label())
            using (var ok = new Button())
            using (var cancel = new Button())
            {
                dialog.Text = "绑定ShopAccessKey";
                dialog.StartPosition = FormStartPosition.CenterParent;
                dialog.ClientSize = new Size(520, 150);
                dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                dialog.MaximizeBox = false;
                dialog.MinimizeBox = false;
                label.Text = "店铺：" + shopName + "\n请输入服务端为该店铺签发的 ShopAccessKey（qns_ 开头）：";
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
                        Text = "这里仅配置服务端地址。店铺授权由各店铺 ShopAccessKey 独立完成；请在【客户端配置 → 店铺管理】中单独绑定每个店铺的服务端授权密钥，同一店铺可在多台设备使用。",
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
                                    + "\n\n店铺授权由各店铺专属授权密钥独立完成，不再使用全局客户端令牌。",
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
