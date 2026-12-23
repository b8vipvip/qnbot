using Bot.ChromeNs;
using BotLib;
using Newtonsoft.Json;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Bot.ShopScope
{
    internal sealed class ShopScopedSettingsStore
    {
        private const string Schema = "qnbot.shop-settings";
        private static readonly string LegacySchema = "qianniu" + "-ai-bot.shop-settings";
        private const int SchemaVersion = 1;
        private const string Algorithm = "DPAPI-CurrentUser";
        private static readonly ShopKeyLockRegistry Locks = new ShopKeyLockRegistry();

        private readonly ShopContext _shop;
        private readonly IShopScopedPathProvider _paths;
        private readonly string _path;

        public ShopScopedSettingsStore(ShopContext shop, IShopScopedPathProvider paths)
        {
            if (shop == null) throw new ArgumentNullException(nameof(shop));
            if (paths == null) throw new ArgumentNullException(nameof(paths));
            _shop = shop;
            _paths = paths;
            _path = _paths.GetConfigPath(_shop, "settings.json");
        }

        public bool TryGetString(string key, out string value)
        {
            key = RequireKey(key);
            using (Locks.Enter(_shop.ShopId))
            {
                var document = Load();
                return document.Values.TryGetValue(key, out value);
            }
        }

        public void SetString(string key, string value)
        {
            key = RequireKey(key);
            using (Locks.Enter(_shop.ShopId))
            {
                var document = Load();
                document.Values[key] = value ?? string.Empty;
                document.UpdatedAtUtc = DateTime.UtcNow;
                Save(document);
            }
        }

        public bool Remove(string key)
        {
            key = RequireKey(key);
            using (Locks.Enter(_shop.ShopId))
            {
                var document = Load();
                if (!document.Values.Remove(key)) return false;
                document.UpdatedAtUtc = DateTime.UtcNow;
                Save(document);
                return true;
            }
        }

        public IDictionary<string, string> ExportValues()
        {
            using (Locks.Enter(_shop.ShopId))
            {
                return new Dictionary<string, string>(Load().Values, StringComparer.Ordinal);
            }
        }

        public void ReplaceValues(IDictionary<string, string> values)
        {
            using (Locks.Enter(_shop.ShopId))
            {
                var document = NewDocument();
                document.Values = NormalizeValues(values);
                document.UpdatedAtUtc = DateTime.UtcNow;
                Save(document);
            }
        }

        public void MergeValues(IDictionary<string, string> values, bool overwrite)
        {
            if (values == null) return;
            using (Locks.Enter(_shop.ShopId))
            {
                var document = Load();
                foreach (var pair in NormalizeValues(values))
                {
                    if (overwrite || !document.Values.ContainsKey(pair.Key))
                        document.Values[pair.Key] = pair.Value;
                }
                document.UpdatedAtUtc = DateTime.UtcNow;
                Save(document);
            }
        }

        public string SettingsPath
        {
            get { return _path; }
        }

        private SettingsDocument Load()
        {
            if (!File.Exists(_path) && !File.Exists(_path + ".bak")) return NewDocument();

            Exception primaryFailure = null;
            if (File.Exists(_path))
            {
                try { return ReadAndValidate(_path); }
                catch (Exception ex) { primaryFailure = ex; }
            }

            var backupPath = _path + ".bak";
            if (File.Exists(backupPath))
            {
                try
                {
                    var recovered = ReadAndValidate(backupPath);
                    PromoteVerifiedBackup(backupPath);
                    Log.ErrorWithMaxCount(
                        "本店设置主文件不可读取，已从经过 DPAPI/ShopId 校验的原子备份恢复: shopId="
                        + _shop.ShopId + ", primary=" + SafeError(primaryFailure == null ? string.Empty : primaryFailure.Message),
                        5);
                    return recovered;
                }
                catch (Exception backupFailure)
                {
                    throw new InvalidDataException(
                        "Cannot read protected shop settings. primary="
                        + SafeError(primaryFailure == null ? string.Empty : primaryFailure.Message)
                        + "; backup=" + SafeError(backupFailure.Message),
                        backupFailure);
                }
            }

            throw new InvalidDataException(
                "Cannot read protected shop settings: "
                + SafeError(primaryFailure == null ? "settings file is missing" : primaryFailure.Message),
                primaryFailure);
        }

        private SettingsDocument ReadAndValidate(string path)
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var document = JsonConvert.DeserializeObject<SettingsDocument>(json);
            Validate(document);
            document.Values = DecryptValues(document.ProtectedValues);
            if (document.ValueCount != document.Values.Count)
                throw new InvalidDataException("Shop settings value count does not match protected payload.");
            return document;
        }

        private void PromoteVerifiedBackup(string backupPath)
        {
            var corruptPath = _path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
            var temporary = _path + ".restore-" + Guid.NewGuid().ToString("N") + ".tmp";
            var movedPrimary = false;
            try
            {
                if (File.Exists(_path))
                {
                    File.Move(_path, corruptPath);
                    movedPrimary = true;
                }
                File.Copy(backupPath, temporary, false);
                File.Move(temporary, _path);
            }
            catch
            {
                if (movedPrimary && !File.Exists(_path) && File.Exists(corruptPath))
                {
                    try { File.Move(corruptPath, _path); } catch { }
                }
                throw;
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            }
        }

        private static string SafeError(string value)
        {
            value = (value ?? string.Empty).Replace("\\r", " ").Replace("\\n", " ").Trim();
            return value.Length > 240 ? value.Substring(0, 240) : value;
        }

        private SettingsDocument NewDocument()
        {
            return new SettingsDocument
            {
                Schema = Schema,
                SchemaVersion = SchemaVersion,
                ShopId = _shop.ShopId,
                LegacyShopKey = _shop.ShopId,
                Algorithm = Algorithm,
                UpdatedAtUtc = DateTime.UtcNow,
                ProtectedValues = string.Empty,
                ValueCount = 0,
                Values = new Dictionary<string, string>(StringComparer.Ordinal)
            };
        }

        private void Save(SettingsDocument document)
        {
            document.Schema = Schema;
            document.SchemaVersion = SchemaVersion;
            document.ShopId = _shop.ShopId;
            document.LegacyShopKey = _shop.ShopId;
            document.Algorithm = Algorithm;
            document.Values = document.Values ?? new Dictionary<string, string>(StringComparer.Ordinal);
            document.ValueCount = document.Values.Count;
            document.ProtectedValues = EncryptValues(document.Values);
            AtomicWrite(_path, JsonConvert.SerializeObject(document, Formatting.Indented));
        }

        private string EncryptValues(Dictionary<string, string> values)
        {
            var json = JsonConvert.SerializeObject(
                values ?? new Dictionary<string, string>(StringComparer.Ordinal),
                Formatting.None);
            var plain = Encoding.UTF8.GetBytes(json);
            byte[] protectedBytes = null;
            try
            {
                protectedBytes = ProtectedData.Protect(
                    plain,
                    Entropy(),
                    DataProtectionScope.CurrentUser);
                return Convert.ToBase64String(protectedBytes);
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
                if (protectedBytes != null) Array.Clear(protectedBytes, 0, protectedBytes.Length);
            }
        }

        private Dictionary<string, string> DecryptValues(string protectedValues)
        {
            if (string.IsNullOrWhiteSpace(protectedValues))
                return new Dictionary<string, string>(StringComparer.Ordinal);

            byte[] protectedBytes = null;
            byte[] plain = null;
            try
            {
                protectedBytes = Convert.FromBase64String(protectedValues);
                plain = ProtectedData.Unprotect(
                    protectedBytes,
                    Entropy(),
                    DataProtectionScope.CurrentUser);
                var json = Encoding.UTF8.GetString(plain);
                var values = JsonConvert.DeserializeObject<Dictionary<string, string>>(json)
                    ?? new Dictionary<string, string>(StringComparer.Ordinal);
                return NormalizeValues(values);
            }
            finally
            {
                if (protectedBytes != null) Array.Clear(protectedBytes, 0, protectedBytes.Length);
                if (plain != null) Array.Clear(plain, 0, plain.Length);
            }
        }

        private byte[] Entropy()
        {
            return Encoding.UTF8.GetBytes("qianniu" + "-ai-bot|shop-settings|" + _shop.ShopId);
        }

        private void Validate(SettingsDocument document)
        {
            if (document == null
                || (!string.Equals(document.Schema, Schema, StringComparison.Ordinal)
                    && !string.Equals(document.Schema, LegacySchema, StringComparison.Ordinal))
                || document.SchemaVersion != SchemaVersion
                || !NormalizeDocumentShopId(document)
                || !string.Equals(document.ShopId, _shop.ShopId, StringComparison.Ordinal)
                || !string.Equals(document.Algorithm, Algorithm, StringComparison.Ordinal)
                || document.ValueCount < 0)
            {
                throw new InvalidDataException("Shop settings file has an invalid schema or ShopId.");
            }
        }

        private static bool NormalizeDocumentShopId(SettingsDocument document)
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

        private static Dictionary<string, string> NormalizeValues(IDictionary<string, string> values)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (values == null) return result;
            foreach (var pair in values)
            {
                var key = RequireKey(pair.Key);
                result[key] = pair.Value ?? string.Empty;
            }
            return result;
        }

        private static void AtomicWrite(string path, string content)
        {
            string error;
            if (!CrossProcessAtomicStateFile.WriteAllTextAtomic(
                path, content, 3, 50, out error, path + ".bak"))
                throw new IOException("店铺配置原子保存失败：" + error);
        }

        private static string RequireKey(string key)
        {
            key = (key ?? string.Empty).Trim();
            if (key.Length == 0 || key.Length > 160)
                throw new ArgumentException("A valid settings key is required.", nameof(key));
            return key;
        }

        private sealed class SettingsDocument
        {
            [JsonProperty("schema")]
            public string Schema { get; set; }

            [JsonProperty("schema_version")]
            public int SchemaVersion { get; set; }

            [JsonProperty("shop_id")]
            public string ShopId { get; set; }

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

            [JsonProperty("protected_values")]
            public string ProtectedValues { get; set; }

            [JsonProperty("value_count")]
            public int ValueCount { get; set; }

            [JsonProperty("updated_at_utc")]
            public DateTime UpdatedAtUtc { get; set; }

            [JsonIgnore]
            public Dictionary<string, string> Values { get; set; }
        }
    }
    /// <summary>
    /// Per-ShopId operation locks whose entries are removed when the last holder
    /// exits. This preserves same-shop serialization without retaining one monitor
    /// forever for every shop that has ever been opened.
    /// </summary>
    internal sealed class ShopKeyLockRegistry
    {
        private sealed class Entry
        {
            public readonly object SyncRoot = new object();
            public int RefCount;
        }

        private sealed class Lease : IDisposable
        {
            private readonly ShopKeyLockRegistry _owner;
            private readonly string _shopId;
            private Entry _entry;

            public Lease(ShopKeyLockRegistry owner, string shopId, Entry entry)
            {
                _owner = owner;
                _shopId = shopId;
                _entry = entry;
            }

            public void Dispose()
            {
                var entry = Interlocked.Exchange(ref _entry, null);
                if (entry != null) _owner.Exit(_shopId, entry);
            }
        }

        private readonly ConcurrentDictionary<string, Entry> _entries =
            new ConcurrentDictionary<string, Entry>(StringComparer.Ordinal);

        internal int Count { get { return _entries.Count; } }

        internal IDisposable Enter(string shopId)
        {
            shopId = (shopId ?? string.Empty).Trim();
            if (shopId.Length == 0) throw new ArgumentException("A ShopId is required.", nameof(shopId));
            while (true)
            {
                var entry = _entries.GetOrAdd(shopId, _ => new Entry());
                Interlocked.Increment(ref entry.RefCount);
                Entry current;
                if (!_entries.TryGetValue(shopId, out current) || !ReferenceEquals(current, entry))
                {
                    ReleaseReference(shopId, entry);
                    continue;
                }

                var entered = false;
                try
                {
                    Monitor.Enter(entry.SyncRoot, ref entered);
                    return new Lease(this, shopId, entry);
                }
                catch
                {
                    if (entered) Monitor.Exit(entry.SyncRoot);
                    ReleaseReference(shopId, entry);
                    throw;
                }
            }
        }

        private void Exit(string shopId, Entry entry)
        {
            Monitor.Exit(entry.SyncRoot);
            ReleaseReference(shopId, entry);
        }

        private void ReleaseReference(string shopId, Entry entry)
        {
            if (Interlocked.Decrement(ref entry.RefCount) != 0) return;
            ((ICollection<KeyValuePair<string, Entry>>)_entries).Remove(
                new KeyValuePair<string, Entry>(shopId, entry));
        }
    }

}
