using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BotLib;

namespace Bot.ShopScope
{
    internal sealed class ShopAuthorizationStatus
    {
        public string ShopId { get; set; }
        // Legacy field name: this value is the local ShopId, never the secret ShopAccessKey.
        public string ShopKey
        {
            get { return ShopId; }
            set { if (string.IsNullOrWhiteSpace(ShopId)) ShopId = value; }
        }
        public bool Bound { get; set; }
        public string Status { get; set; }
        public string Detail { get; set; }
    }

    // V2: each local ShopId validates its own server-issued ShopAccessKey; no parent client token.
    internal static class ShopBindingManagementService
    {
        internal static async Task<IList<ShopAuthorizationStatus>> GetShopAuthorizationStatusesAsync()
        {
            var result = new List<ShopAuthorizationStatus>();
            var paths = new ShopScopedPathProvider();
            var profiles = new ShopProfileStore(paths).GetAll();
            foreach (var profile in profiles)
            {
                if (profile == null || string.IsNullOrWhiteSpace(profile.ShopId)) continue;
                var status = new ShopAuthorizationStatus
                {
                    ShopId = profile.ShopId,
                    Bound = false,
                    Status = "检查失败",
                    Detail = string.Empty
                };
                try
                {
                    var shop = profile.ToContext();
                    var connection = new ShopControlPlaneConnectionStore(shop, paths);
                    string key, error;
                    if (!connection.TryGetToken(out key, out error) || string.IsNullOrWhiteSpace(key))
                    {
                        status.Status = connection.HasToken ? "本机令牌不可读" : "未绑定本店授权密钥";
                        status.Detail = string.IsNullOrWhiteSpace(error)
                            ? "请在服务端店铺授权中为该店铺签发 ShopAccessKey，再在本机绑定。"
                            : error;
                        result.Add(status);
                        continue;
                    }

                    var verified = await ShopTokenBindingService.ClaimAsync(shop, key, false).ConfigureAwait(false);
                    if (verified != null && verified.Success)
                    {
                        status.Bound = true;
                        status.Status = "已授权";
                        status.Detail = "本店服务端授权密钥验证成功。";
                    }
                    else
                    {
                        status.Detail = verified == null ? "服务端未返回验证结果。" : (verified.Error ?? string.Empty);
                        status.Status = ClassifyAuthorizationFailure(status.Detail);
                    }
                }
                catch (Exception ex)
                {
                    status.Status = "检查异常";
                    status.Detail = ex.Message;
                    Log.Info("本地店铺 ShopAccessKey 验证失败: shopId=" + profile.ShopId + ", error=" + ex.Message);
                }
                result.Add(status);
            }
            return result;
        }

        internal static async Task<HashSet<string>> GetBoundShopIdsAsync(ShopContext ignored, string tokenOverride = null)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            var statuses = await GetShopAuthorizationStatusesAsync().ConfigureAwait(false);
            foreach (var status in statuses)
                if (status != null && status.Bound && !string.IsNullOrWhiteSpace(status.ShopId))
                    result.Add(status.ShopId);
            return result;
        }

        internal static Task<HashSet<string>> GetBoundShopKeysAsync(ShopContext ignored, string tokenOverride = null)
        {
            // Compatibility alias; returned values are ShopIds, never authorization secrets.
            return GetBoundShopIdsAsync(ignored, tokenOverride);
        }

        private static string ClassifyAuthorizationFailure(string detail)
        {
            if (detail.IndexOf("旧客户端令牌不能回退访问", StringComparison.OrdinalIgnoreCase) >= 0)
                return "旧令牌已退役，需更新";
            if (detail.IndexOf("ShopAccessKey 不存在或未授权", StringComparison.OrdinalIgnoreCase) >= 0
                || detail.IndexOf("ShopKey 不存在或未授权", StringComparison.OrdinalIgnoreCase) >= 0)
                return "服务端授权密钥无效或未登记";
            if (detail.IndexOf("ShopId 与当前店铺身份不匹配", StringComparison.OrdinalIgnoreCase) >= 0
                || detail.IndexOf("ShopKey 与当前店铺身份不匹配", StringComparison.OrdinalIgnoreCase) >= 0)
                return "授权密钥与店铺身份不匹配";
            if (detail.IndexOf("授权已停用或撤销", StringComparison.OrdinalIgnoreCase) >= 0)
                return "服务端授权已停用";
            if (detail.IndexOf("HTTP 401", StringComparison.OrdinalIgnoreCase) >= 0)
                return "本店授权密钥无效";
            if (detail.IndexOf("HTTP 403", StringComparison.OrdinalIgnoreCase) >= 0)
                return "服务端拒绝授权";
            return "连接验证失败";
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
