using Bot.ChromeNs;
using BotLib;
using Newtonsoft.Json;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Bot.ShopScope
{
    internal static class ProgramTokenStore
    {
        private const string Schema = "qnbot.program-token";
        private const string Algorithm = "DPAPI-CurrentUser";
        private static readonly object Sync = new object();
        private static readonly string PathName = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "QianniuAiBot", "control-plane-token.json");
        private static readonly string ClearedMarkerPath = PathName + ".cleared";

        public static bool Exists
        {
            get { return File.Exists(PathName) || File.Exists(PathName + ".bak"); }
        }

        public static string TokenPath { get { return PathName; } }
        public static bool IsExplicitlyCleared { get { return File.Exists(ClearedMarkerPath); } }

        public static void Save(string token)
        {
            token = (token ?? string.Empty).Trim();
            if (token.Length < 16) throw new ArgumentException("Bot 客户端令牌长度无效。", nameof(token));
            var plain = Encoding.UTF8.GetBytes(token);
            byte[] cipher = null;
            try
            {
                cipher = ProtectedData.Protect(plain, Entropy(), DataProtectionScope.CurrentUser);
                var document = new TokenDocument
                {
                    Schema = Schema,
                    SchemaVersion = 1,
                    Algorithm = Algorithm,
                    ProtectedToken = Convert.ToBase64String(cipher),
                    Fingerprint = ShopTokenStore.Fingerprint(token),
                    UpdatedAtUtc = DateTime.UtcNow
                };
                lock (Sync)
                {
                    var directory = System.IO.Path.GetDirectoryName(PathName);
                    if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
                    string error;
                    if (!CrossProcessAtomicStateFile.WriteAllTextAtomic(
                        PathName, JsonConvert.SerializeObject(document, Formatting.Indented),
                        3, 50, out error, PathName + ".bak"))
                        throw new IOException("全局令牌原子保存失败：" + error);
                    Delete(ClearedMarkerPath);
                }
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
                if (cipher != null) Array.Clear(cipher, 0, cipher.Length);
            }
        }

        public static bool TryLoad(out string token, out string error)
        {
            token = string.Empty;
            error = string.Empty;
            if (File.Exists(ClearedMarkerPath))
            {
                error = "全局客户端令牌已由用户主动清除";
                return false;
            }
            foreach (var path in new[] { PathName, PathName + ".bak" })
            {
                if (!File.Exists(path)) continue;
                byte[] cipher = null;
                byte[] plain = null;
                try
                {
                    TokenDocument document;
                    lock (Sync)
                    {
                        document = JsonConvert.DeserializeObject<TokenDocument>(File.ReadAllText(path, Encoding.UTF8));
                    }
                    if (document == null || document.Schema != Schema || document.SchemaVersion != 1
                        || document.Algorithm != Algorithm || string.IsNullOrWhiteSpace(document.ProtectedToken)
                        || string.IsNullOrWhiteSpace(document.Fingerprint))
                        throw new InvalidDataException("全局 Bot 令牌文件格式无效。");
                    cipher = Convert.FromBase64String(document.ProtectedToken);
                    plain = ProtectedData.Unprotect(cipher, Entropy(), DataProtectionScope.CurrentUser);
                    token = Encoding.UTF8.GetString(plain).Trim();
                    if (token.Length < 16 || document.Fingerprint != ShopTokenStore.Fingerprint(token))
                        throw new InvalidDataException("全局 Bot 令牌指纹校验失败。");
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    token = string.Empty;
                }
                finally
                {
                    if (cipher != null) Array.Clear(cipher, 0, cipher.Length);
                    if (plain != null) Array.Clear(plain, 0, plain.Length);
                }
            }
            return false;
        }

        public static string GetFingerprint()
        {
            string token, error;
            return TryLoad(out token, out error) ? ShopTokenStore.Fingerprint(token) : string.Empty;
        }

        public static void Clear()
        {
            lock (Sync)
            {
                Delete(PathName);
                Delete(PathName + ".bak");
                var directory = System.IO.Path.GetDirectoryName(PathName);
                if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
                File.WriteAllText(ClearedMarkerPath, DateTime.UtcNow.ToString("O"), Encoding.UTF8);
                if (Directory.Exists(directory))
                    foreach (var file in Directory.GetFiles(directory, "control-plane-token.json.tmp-*"))
                        Delete(file);
            }
        }

        private static byte[] Entropy()
        {
            return Encoding.UTF8.GetBytes("qnbot|program-control-plane-token|v1");
        }

        private static void Delete(string path)
        {
            if (File.Exists(path)) File.Delete(path);
        }

        private sealed class TokenDocument
        {
            [JsonProperty("schema")] public string Schema { get; set; }
            [JsonProperty("schema_version")] public int SchemaVersion { get; set; }
            [JsonProperty("algorithm")] public string Algorithm { get; set; }
            [JsonProperty("protected_token")] public string ProtectedToken { get; set; }
            [JsonProperty("fingerprint")] public string Fingerprint { get; set; }
            [JsonProperty("updated_at_utc")] public DateTime UpdatedAtUtc { get; set; }
        }
    }
}