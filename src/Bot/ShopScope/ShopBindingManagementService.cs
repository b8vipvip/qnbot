using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BotLib;

namespace Bot.ShopScope
{
    // V2: each local shop validates its own server-issued ShopKey; no parent client token.
    /// <summary>
    /// Local view of per-shop authorization. The server no longer exposes a parent
    /// client token with a list of child shops; each profile validates its own ShopKey.
    /// </summary>
    internal static class ShopBindingManagementService
    {
        internal static async Task<HashSet<string>> GetBoundShopKeysAsync(ShopContext ignored, string tokenOverride = null)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            var paths = new ShopScopedPathProvider();
            var profiles = new ShopProfileStore(paths).GetAll();
            foreach (var profile in profiles)
            {
                if (profile == null || string.IsNullOrWhiteSpace(profile.ShopKey)) continue;
                try
                {
                    var shop = profile.ToContext();
                    var connection = new ShopControlPlaneConnectionStore(shop, paths);
                    string key, error;
                    if (!connection.TryGetToken(out key, out error) || string.IsNullOrWhiteSpace(key)) continue;
                    var verified = await ShopTokenBindingService.ClaimAsync(shop, key, false).ConfigureAwait(false);
                    if (verified != null && verified.Success) result.Add(shop.ShopKey);
                }
                catch (Exception ex)
                {
                    Log.Info("本地店铺 ShopKey 验证失败: shopKey=" + profile.ShopKey + ", error=" + ex.Message);
                }
            }
            return result;
        }

        internal static Task UnbindAsync(ShopContext shop, string tokenOverride = null)
        {
            if (shop == null) throw new ArgumentNullException(nameof(shop));
            // Local unbind removes only this device's DPAPI copy. Server revocation is
            // an explicit administrator action so other devices for the same shop remain valid.
            new ShopControlPlaneConnectionStore(shop, new ShopScopedPathProvider()).ClearToken();
            return Task.CompletedTask;
        }
    }
}
