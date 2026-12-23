using Bot.Automation.ChatDeskNs;
using BotLib;
using Bot.Automation.ChatDeskNs.Automators;
using Bot.ChromeNs;
using Bot.Options;
using Bot.ShopScope;
using System.Windows;

namespace Bot.AssistWindow.Widget
{
    public partial class RightPanel
    {
        private void btnOpenSettings_Click(object sender, RoutedEventArgs e)
        {
            var desk = Wnd == null ? null : Wnd.Desk;
            if (desk == null || desk.Hwnd == null) return;

            var seller = DeskSellerBindingRegistry.GetSeller(desk);
            var shopKey = DeskSellerBindingRegistry.GetShopKey(desk);
            // Settings are read-only: when the exact authenticated ShopId->HWND mapping
            // already exists, do not block on a transient CDP focus-probe gap.
            // Native send authorization continues to require the focused WebView proof.
            if (string.IsNullOrWhiteSpace(shopKey))
                shopKey = DeskSellerBindingRegistry.ResolveMappedShopKeyForReadOnlyUi(desk);
            if (string.IsNullOrWhiteSpace(shopKey))
            {
                shopKey = QnAccountFinder.ResolveShopKeyForWindow(
                    desk.ProcessId, desk.Hwnd.Handle, desk.WndTitle);
                if (!string.IsNullOrWhiteSpace(shopKey))
                {
                    try
                    {
                        var context = ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
                        seller = (context.SellerNick ?? string.Empty).Trim();
                        if (DeskSellerBindingRegistry.BindResolvedSeller(
                            desk, seller, "settings-window-shopkey-identity", shopKey) == null)
                        {
                            seller = string.Empty;
                            shopKey = string.Empty;
                        }
                    }
                    catch
                    {
                        seller = string.Empty;
                        shopKey = string.Empty;
                    }
                }
            }
            else if (string.IsNullOrWhiteSpace(seller))
            {
                try { seller = (ShopContextLocator.ResolveRuntimeByShopKey(shopKey).SellerNick ?? string.Empty).Trim(); }
                catch { seller = string.Empty; }
            }

            if (string.IsNullOrWhiteSpace(seller) || string.IsNullOrWhiteSpace(shopKey)
                || QnAccountFinder.IsGenericReceptionTitle(seller))
            {
                var identityReason = string.IsNullOrWhiteSpace(shopKey)
                    ? "shop_id_unresolved"
                    : (string.IsNullOrWhiteSpace(seller) || QnAccountFinder.IsGenericReceptionTitle(seller)
                        ? "seller_display_unresolved"
                        : "identity_incomplete");
                Log.Info("店铺设置入口拒绝：无法唯一解析当前Desk身份: status=settings_identity_unresolved"
                    + ", reason=" + identityReason
                    + ", processId=" + desk.ProcessId
                    + ", hwnd=" + desk.Hwnd.Handle
                    + ", titleClass=" + (QnAccountFinder.IsGenericReceptionTitle(desk.WndTitle) ? "generic" : "specific")
                    + ", shopRef=none");
                var guidance = identityReason == "shop_id_unresolved"
                    ? "当前窗口没有提供可唯一映射的 ShopKey。请在该千牛接待窗口切换到对应店铺会话，或确认系统能通过稳定 TargetId/ShopKey 身份证据解析出对应店铺。"
                    : "当前窗口的卖家显示身份不完整。请确认千牛账号已登录，并在对应接待窗口切换一次店铺会话。";
                MessageBox.Show(
                    "当前千牛接待窗口已经检测到，但尚未能唯一确认对应的店铺身份。\\n\\n"
                    + guidance + "\\n"
                    + "若多个店铺使用相同昵称，系统必须依靠稳定 TargetId/ShopKey 身份映射区分，不能仅凭昵称猜测。"
                    + "在身份确认前，Bot 不会打开可能属于其他店铺的设置，也不会放宽跨店安全校验。",
                    "店铺身份尚未唯一确认",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            // Settings are scoped by the exact ShopContext and Desk mapping. Opening a
            // settings dialog is not evidence that the embedded WebView is focused and must
            // not manufacture a fresh runtime focus proof or steal the active seller from
            // another ShopKey.
            ShopContext shopContext;
            try
            {
                shopContext = ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
            }
            catch
            {
                MessageBox.Show(
                    "已识别到店铺身份，但无法恢复对应的店铺配置身份。为避免打开错误店铺的设置，本次操作已停止。",
                    "店铺配置身份无法恢复",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (!DeskSellerBindingRegistry.IsMappedToDeskForReadOnlyUi(desk, shopContext))
            {
                Log.Info("店铺设置入口拒绝：当前Desk未绑定到所选ShopKey: status=settings_scope_desk_mapping_missing"
                    + ", shopRef=" + MyWebSocketServer.DiagnosticRef("shop", shopKey)
                    + ", processId=" + desk.ProcessId
                    + ", hwnd=" + desk.Hwnd.Handle);
                MessageBox.Show(
                    "已识别到店铺身份，但当前千牛接待窗口尚未建立与该店铺的精确绑定。请先在对应店铺的千牛窗口中切换一次客服/买家会话，再重新打开店铺设置。系统不会仅凭昵称猜测店铺，也不会伪造活动 WebView 焦点。",
                    "店铺窗口尚未完成身份绑定",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            // The exact ShopContext is passed directly. This opens the selected store's
            // settings without mutating the global active-session arbitration state.
            WndOption.MyShow(shopContext, Wnd);
        }
    }
}
