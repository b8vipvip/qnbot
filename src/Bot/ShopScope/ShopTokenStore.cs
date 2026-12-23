using Bot.ChromeNs;
using BotLib;
using Newtonsoft.Json;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Bot.ShopScope
{
    internal sealed class ShopTokenStore
    {
        private const string Schema = "qnbot.shop-token";
        private static readonly string LegacySchema = "qianniu" + "-ai-bot.shop-token";
        private const int SchemaVersion = 1;
        private const string Algorithm = "DPAPI-CurrentUser";
        private static readonly object Sync = new object();

        private readonly ShopContext _shop;
        private readonly IShopScopedPathProvider _paths;
        private readonly string _path;

        public ShopTokenStore(ShopContext shop, IShopScopedPathProvider paths)
        {
            if (shop == null) throw new ArgumentNullException(nameof(shop));
            if (paths == null) throw new ArgumentNullException(nameof(paths));
            _shop = shop;
            _paths = paths;
            _path = _paths.GetConfigPath(_shop, "control-plane-token.json");
        }

        public bool Exists
        {
            get { return File.Exists(_path) || File.Exists(_path + ".bak"); }
        }

        public string TokenPath
        {
            get { return _path; }
        }

        public void Save(string token)
        {
            token = (token ?? string.Empty).Trim();
            if (token.Length < 16) throw new ArgumentException("服务端授权密钥长度无效。", nameof(token));

            var plain = Encoding.UTF8.GetBytes(token);
            byte[] protectedBytes = null;
            try
            {
                protectedBytes = ProtectedData.Protect(
                    plain,
                    Entropy(),
                    DataProtectionScope.CurrentUser);
                var document = new TokenDocument
                {
                    Schema = Schema,
                    SchemaVersion = SchemaVersion,
                    ShopId = _shop.ShopId,
                    LegacyShopKey = _shop.ShopId,
                    Algorithm = Algorithm,
                    ProtectedToken = Convert.ToBase64String(protectedBytes),
                    Fingerprint = Fingerprint(token),
                    UpdatedAtUtc = DateTime.UtcNow
                };

                lock (Sync)
                {
                    AtomicWrite(_path, JsonConvert.SerializeObject(document, Formatting.Indented));
                }
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
                if (protectedBytes != null) Array.Clear(protectedBytes, 0, protectedBytes.Length);
            }
        }

        public bool TryLoad(out string token, out string error)
        {
            token = string.Empty;
            error = string.Empty;
            var primaryError = string.Empty;
            if (TryLoadFromPath(_path, out token, out primaryError))
                return true;

            var backupPath = _path + ".bak";
            string backupError;
            if (TryLoadFromPath(backupPath, out token, out backupError))
            {
                error = "主令牌文件不可读取，已从原子写入备份恢复读取；请在确认服务端绑定后重新保存本店令牌。"
                    + " primary=" + SafeError(primaryError)
                    + ", backup=" + SafeError(backupError);
                Log.ErrorWithMaxCount(
                    "本店令牌主文件读取失败，已安全回退到 .bak: shopId=" + _shop.ShopId
                    + ", primary=" + SafeError(primaryError),
                    5);
                return true;
            }

            token = string.Empty;
            if (File.Exists(_path) || File.Exists(backupPath))
                error = "无法读取本店令牌。primary=" + SafeError(primaryError)
                    + "; backup=" + SafeError(backupError);
            return false;
        }

        private bool TryLoadFromPath(string path, out string token, out string error)
        {
            token = string.Empty;
            error = string.Empty;
            if (!File.Exists(path))
            {
                error = "文件不存在";
                return false;
            }

            byte[] protectedBytes = null;
            byte[] plain = null;
            try
            {
                TokenDocument document;
                lock (Sync)
                {
                    document = JsonConvert.DeserializeObject<TokenDocument>(
                        File.ReadAllText(path, Encoding.UTF8));
                }
                Validate(document);

                protectedBytes = Convert.FromBase64String(document.ProtectedToken);
                plain = ProtectedData.Unprotect(
                    protectedBytes,
                    Entropy(),
                    DataProtectionScope.CurrentUser);
                token = Encoding.UTF8.GetString(plain).Trim();
                if (token.Length < 16)
                    throw new InvalidDataException("解密后的服务端授权密钥无效。");
                if (!string.Equals(document.Fingerprint, Fingerprint(token), StringComparison.Ordinal))
                    throw new InvalidDataException("服务端授权密钥指纹校验失败。");
                return true;
            }
            catch (Exception ex)
            {
                token = string.Empty;
                error = ex.Message;
                return false;
            }
            finally
            {
                if (protectedBytes != null) Array.Clear(protectedBytes, 0, protectedBytes.Length);
                if (plain != null) Array.Clear(plain, 0, plain.Length);
            }
        }

        private static string SafeError(string value)
        {
            value = (value ?? string.Empty).Replace("\\r", " ").Replace("\\n", " ").Trim();
            return value.Length > 240 ? value.Substring(0, 240) : value;
        }

        public string GetFingerprint()
        {
            foreach (var path in new[] { _path, _path + ".bak" })
            {
                if (!File.Exists(path)) continue;
                try
                {
                    TokenDocument document;
                    lock (Sync)
                    {
                        document = JsonConvert.DeserializeObject<TokenDocument>(
                            File.ReadAllText(path, Encoding.UTF8));
                    }
                    Validate(document);
                    return document.Fingerprint ?? string.Empty;
                }
                catch { }
            }
            return string.Empty;
        }

        public void Clear()
        {
            lock (Sync)
            {
                DeleteIfExists(_path);
                DeleteIfExists(_path + ".bak");

                var directory = Path.GetDirectoryName(_path);
                if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
                var pattern = Path.GetFileName(_path) + ".tmp-*";
                foreach (var temp in Directory.GetFiles(directory, pattern, SearchOption.TopDirectoryOnly))
                {
                    DeleteIfExists(temp);
                }
            }
        }

        public static string Fingerprint(string token)
        {
            token = (token ?? string.Empty).Trim();
            if (token.Length == 0) return string.Empty;
            using (var sha = SHA256.Create())
            {
                var digest = sha.ComputeHash(Encoding.UTF8.GetBytes(token));
                return BitConverter.ToString(digest)
                    .Replace("-", string.Empty)
                    .ToLowerInvariant()
                    .Substring(0, 12);
            }
        }

        private byte[] Entropy()
        {
            return Encoding.UTF8.GetBytes(
                "qianniu" + "-ai-bot|control-plane-token|" + _shop.ShopId);
        }

        private void Validate(TokenDocument document)
        {
            if (document == null
                || (!string.Equals(document.Schema, Schema, StringComparison.Ordinal)
                    && !string.Equals(document.Schema, LegacySchema, StringComparison.Ordinal))
                || document.SchemaVersion != SchemaVersion
                || !NormalizeDocumentShopId(document)
                || !string.Equals(document.ShopId, _shop.ShopId, StringComparison.Ordinal)
                || !string.Equals(document.Algorithm, Algorithm, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(document.ProtectedToken)
                || string.IsNullOrWhiteSpace(document.Fingerprint))
            {
                throw new InvalidDataException("店铺授权文件格式无效或 ShopId 不匹配。");
            }
        }

        private static bool NormalizeDocumentShopId(TokenDocument document)
        {
            var legacyShopId = (document.LegacyShopKey ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(document.ShopId))
                document.ShopId = legacyShopId;
            else if (!string.IsNullOrWhiteSpace(legacyShopId)
                && !string.Equals(document.ShopId, legacyShopId, StringComparison.Ordinal))
                return false;
            document.LegacyShopKey = document.ShopId;
            return !string.IsNullOrWhiteSpace(document.ShopId);
        }

        private static void AtomicWrite(string path, string content)
        {
            string error;
            if (!CrossProcessAtomicStateFile.WriteAllTextAtomic(
                path, content, 3, 50, out error, path + ".bak"))
                throw new IOException("店铺配置原子保存失败：" + error);
        }

        private static void DeleteIfExists(string path)
        {
            if (File.Exists(path)) File.Delete(path);
        }

        private sealed class TokenDocument
        {
            [JsonProperty("schema")]
            public string Schema { get; set; }

            [JsonProperty("schema_version")]
            public int SchemaVersion { get; set; }

            // shop_id is the canonical business identity used to scope this
            // DPAPI blob. shop_key remains a dual-written alias for older clients.
            private string _shopId = string.Empty;

            [JsonProperty("shop_id")]
            public string ShopId
            {
                get { return _shopId; }
                set { _shopId = (value ?? string.Empty).Trim(); }
            }

            [JsonProperty("shop_key")]
            public string LegacyShopKey { get; set; }

            [JsonIgnore]
            public string ShopKey
            {
                get { return ShopId; }
                set { if (string.IsNullOrWhiteSpace(ShopId)) ShopId = value; }
            }

            [JsonProperty("algorithm")]
            public string Algorithm { get; set; }

            [JsonProperty("protected_token")]
            public string ProtectedToken { get; set; }

            [JsonProperty("fingerprint")]
            public string Fingerprint { get; set; }

            [JsonProperty("updated_at_utc")]
            public DateTime UpdatedAtUtc { get; set; }
        }
    }
}
