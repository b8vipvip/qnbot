using Bot.ChromeNs;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Bot.ShopScope
{
    internal static class ShopBindingManagementService
    {
        internal static async Task<HashSet<string>> GetBoundShopKeysAsync(ShopContext shop, string tokenOverride = null)
        {
            var token = GetToken(shop, out var server, tokenOverride);
            using (var http = CreateClient())
            using (var request = new HttpRequestMessage(HttpMethod.Get,
                server.TrimEnd('/') + "/api/runtime/v1/shop-binding"))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.TryAddWithoutValidation("X-Shop-Key", shop.ShopKey);
                using (var response = await http.SendAsync(request).ConfigureAwait(false))
                {
                    var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        throw new InvalidOperationException("读取店铺绑定列表失败：HTTP " + (int)response.StatusCode + " " + Safe(body));
                    var root = JObject.Parse(body);
                    var result = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var item in root["shops"] as JArray ?? new JArray())
                    {
                        var key = ((string)item["shop_key"] ?? string.Empty).Trim();
                        if (key.Length > 0) result.Add(key);
                    }
                    return result;
                }
            }
        }

        internal static async Task UnbindAsync(ShopContext shop, string tokenOverride = null)
        {
            var token = GetToken(shop, out var server, tokenOverride);
            using (var http = CreateClient())
            using (var request = new HttpRequestMessage(HttpMethod.Delete,
                server.TrimEnd('/') + "/api/runtime/v1/shop-binding/" + Uri.EscapeDataString(shop.ShopKey)))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.TryAddWithoutValidation("X-Shop-Key", shop.ShopKey);
                using (var response = await http.SendAsync(request).ConfigureAwait(false))
                {
                    var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        throw new InvalidOperationException("解除店铺绑定失败：HTTP " + (int)response.StatusCode + " " + Safe(body));
                }
            }
        }

        private static string GetToken(ShopContext shop, out string server, string tokenOverride = null)
        {
            if (shop == null) throw new ArgumentNullException(nameof(shop));
            var store = new ShopControlPlaneConnectionStore(shop, new ShopScopedPathProvider());
            server = store.GetServerUrl();
            if (!string.IsNullOrWhiteSpace(tokenOverride)) return tokenOverride.Trim();
            string token, error;
            if (!store.TryGetToken(out token, out error) || string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("尚未配置统一客户端令牌：" + (error ?? string.Empty));
            return token.Trim();
        }

        private static HttpClient CreateClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var handler = new HttpClientHandler { UseProxy = true, Proxy = WebRequest.DefaultWebProxy };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        }

        private static string Safe(string body)
        {
            var value = (body ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return value.Length <= 240 ? value : value.Substring(0, 240) + "...";
        }
    }
}
