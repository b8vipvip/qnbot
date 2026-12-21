using Bot.Automation.ChatDeskNs;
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
            if (string.IsNullOrWhiteSpace(shopKey))
            {
                // Resolve the native HWND to a canonical ShopKey, not just a seller nickname.
                // Two accounts may legitimately share the same visible nickname; a stable
                // TargetId in this window's own title can still identify exactly one account.
                shopKey = QnAccountFinder.ResolveShopKeyForWindow(
                    desk.ProcessId,
                    desk.Hwnd.Handle,
                    desk.WndTitle);
                if (!string.IsNullOrWhiteSpace(shopKey))
                {
                    try
                    {
                        var shop = ShopContextLocator.ResolveRuntimeByShopKey(shopKey);
                        seller = (shop.SellerNick ?? string.Empty).Trim();
                        var bound = DeskSellerBindingRegistry.BindResolvedSeller(
                            desk, seller, "settings-window-shopkey-identity", shopKey);
                        if (bound == null) shopKey = string.Empty;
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
                MessageBox.Show(
                    "当前千牛接待窗口已经检测到，但尚未能唯一确认对应的店铺身份。\n\n"
                    + "请确保该窗口标题或当前活动会话能够提供对应的店铺身份信息，再重新打开设置。若多个店铺使用相同昵称，系统必须依靠稳定 TargetId/ShopKey 区分，不能仅凭昵称猜测。\n"
                    + "在身份确认前，Bot 不会打开可能属于其他店铺的设置，也不会放宽跨店安全校验。",
                    "正在识别当前客服身份",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            // 只允许当前活动客服使用当前可见输入框。
            // Clicking Settings from the Bot panel is explicit user interaction with this visible
            // Desk. Make that seller the authoritative settings scope before WndOption opens, so a
            // stale ActiveShopSessionRegistry value from another customer-service tab can never
            // replace the seller selected by the visible native composer.
            var qn = ShopContextLocator.FindConnectedQnByShopKey(shopKey);
            if (qn != null && qn.Seller != null)
            {
                ActiveShopSessionRegistry.ActivateFromFocusedWebView(
                    qn,
                    qn.CDP == null ? string.Empty : qn.CDP.SessionId,
                    qn.Seller.TargetId,
                    string.Empty,
                    "settings-visible-desk");
                ActiveShopSessionRegistry.ReassertCurrent("settings-visible-desk");
            }

            WndOption.MyShow(seller, Wnd);
        }
    }
}
