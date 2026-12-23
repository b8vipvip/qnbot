using Bot.ChromeNs;
using BotLib;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Bot.ShopScope
{
    internal sealed class ShopProfileStore
    {
        private const string RegistrySchema = "qnbot.shop-registry";
        private static readonly string LegacyRegistrySchema = "qianniu" + "-ai-bot.shop-registry";
        private const int CurrentSchemaVersion = 1;
        // LastSeenAtUtc is presence metadata, not a per-second heartbeat.
        // Coalesce unchanged profiles: the old GetOrCreate path wrote *both*
        // profile.json and shops.json on every sync timer tick.
        private static readonly TimeSpan LastSeenWriteInterval = TimeSpan.FromMinutes(1);
        private static readonly object RegistrySync = new object();
        private static long _registryWriteCount;

        internal static long RegistryWriteCount
        {
            get { return Interlocked.Read(ref _registryWriteCount); }
        }
        private readonly IShopScopedPathProvider _paths;

        public ShopProfileStore(IShopScopedPathProvider paths)
        {
            if (paths == null) throw new ArgumentNullException(nameof(paths));
            _paths = paths;
        }

        public ShopProfile GetOrCreate(ShopContext shop)
        {
            if (shop == null) throw new ArgumentNullException(nameof(shop));

            lock (RegistrySync)
            {
                var registry = LoadRegistry();
                var existing = registry.Shops.FirstOrDefault(x => SameIdentity(x, shop));
                var now = DateTime.UtcNow;
                var changed = false;

                if (existing == null)
                {
                    var collision = registry.Shops.FirstOrDefault(x =>
                        string.Equals(x.ShopId, shop.ShopId, StringComparison.Ordinal));
                    if (collision != null)
                    {
                        throw new InvalidDataException(
                            "ShopId collision detected for different seller identities: " + shop.ShopId);
                    }

                    existing = new ShopProfile
                    {
                        SchemaVersion = CurrentSchemaVersion,
                        ShopId = shop.ShopId,
                        Platform = shop.Platform,
                        SellerId = shop.SellerId,
                        DisplayName = shop.DisplayName,
                        SellerNick = shop.SellerNick,
                        HasStableSellerId = shop.HasStableSellerId,
                        CreatedAtUtc = now,
                        LastSeenAtUtc = now
                    };
                    registry.Shops.Add(existing);
                    changed = true;
                }
                else
                {
                    if (!string.Equals(existing.ShopId, shop.ShopId, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(
                            "The same seller identity is already registered with another ShopId.");
                    }
                    if (!string.Equals(existing.DisplayName, shop.DisplayName, StringComparison.Ordinal)
                        || (!string.IsNullOrWhiteSpace(shop.SellerNick)
                            && !string.Equals(existing.SellerNick, shop.SellerNick, StringComparison.Ordinal))
                        || (shop.HasStableSellerId && !existing.HasStableSellerId)
                        || existing.LastSeenAtUtc == DateTime.MinValue
                        || now < existing.LastSeenAtUtc
                        || now - existing.LastSeenAtUtc >= LastSeenWriteInterval)
                    {
                        changed = true;
                    }
                    existing.DisplayName = shop.DisplayName;
                    if (!string.IsNullOrWhiteSpace(shop.SellerNick))
                        existing.SellerNick = shop.SellerNick;
                    existing.HasStableSellerId = existing.HasStableSellerId || shop.HasStableSellerId;
                    if (changed) existing.LastSeenAtUtc = now;
                }

                if (changed)
                {
                    registry.Shops = registry.Shops
                        .OrderBy(x => x.ShopId, StringComparer.Ordinal)
                        .ToList();
                    WriteProfile(existing);
                    SaveRegistry(registry);
                    Interlocked.Increment(ref _registryWriteCount);
                }
                return Clone(existing);
            }
        }

        public ShopProfile Find(string platform, string sellerId)
        {
            platform = (platform ?? string.Empty).Trim().ToLowerInvariant();
            sellerId = (sellerId ?? string.Empty).Trim();
            lock (RegistrySync)
            {
                var profile = LoadRegistry().Shops.FirstOrDefault(x =>
                    string.Equals(x.Platform, platform, StringComparison.Ordinal)
                    && string.Equals(x.SellerId, sellerId, StringComparison.Ordinal));
                return profile == null ? null : Clone(profile);
            }
        }

        public IList<ShopProfile> GetAll()
        {
            lock (RegistrySync)
            {
                return LoadRegistry().Shops.Select(Clone).ToList();
            }
        }

        private ShopRegistryDocument LoadRegistry()
        {
            if (!File.Exists(_paths.RegistryPath) && !File.Exists(_paths.RegistryPath + ".bak"))
                return NewRegistry();

            Exception primaryFailure = null;
            if (File.Exists(_paths.RegistryPath))
            {
                try { return ReadAndValidateRegistry(_paths.RegistryPath); }
                catch (Exception ex) { primaryFailure = ex; }
            }

            var backupPath = _paths.RegistryPath + ".bak";
            if (File.Exists(backupPath))
            {
                try
                {
                    var recovered = ReadAndValidateRegistry(backupPath);
                    PromoteVerifiedRegistryBackup(backupPath);
                    Log.ErrorWithMaxCount(
                        "店铺注册表主文件不可读取，已从经过 ShopId/身份校验的原子备份恢复: "
                        + SafeError(primaryFailure == null ? string.Empty : primaryFailure.Message),
                        5);
                    return recovered;
                }
                catch (Exception backupFailure)
                {
                    throw new InvalidDataException(
                        "Cannot read shop registry. primary="
                        + SafeError(primaryFailure == null ? string.Empty : primaryFailure.Message)
                        + "; backup=" + SafeError(backupFailure.Message),
                        backupFailure);
                }
            }

            throw new InvalidDataException(
                "Cannot read shop registry: "
                + SafeError(primaryFailure == null ? "registry file is missing" : primaryFailure.Message),
                primaryFailure);
        }

        private ShopRegistryDocument ReadAndValidateRegistry(string path)
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var registry = JsonConvert.DeserializeObject<ShopRegistryDocument>(json);
            ValidateRegistry(registry);
            return registry;
        }

        private void PromoteVerifiedRegistryBackup(string backupPath)
        {
            var path = _paths.RegistryPath;
            var corruptPath = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
            var temporary = path + ".restore-" + Guid.NewGuid().ToString("N") + ".tmp";
            var movedPrimary = false;
            try
            {
                if (File.Exists(path))
                {
                    File.Move(path, corruptPath);
                    movedPrimary = true;
                }
                File.Copy(backupPath, temporary, false);
                File.Move(temporary, path);
            }
            catch
            {
                if (movedPrimary && !File.Exists(path) && File.Exists(corruptPath))
                {
                    try { File.Move(corruptPath, path); } catch { }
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

        private static void ValidateRegistry(ShopRegistryDocument registry)
        {
            if (registry == null || registry.Shops == null)
                throw new InvalidDataException("Shop registry is empty or invalid.");
            if (!string.Equals(registry.Schema, RegistrySchema, StringComparison.Ordinal)
                && !string.Equals(registry.Schema, LegacyRegistrySchema, StringComparison.Ordinal))
                throw new InvalidDataException("Unsupported shop registry schema.");
            if (registry.SchemaVersion != CurrentSchemaVersion)
                throw new InvalidDataException("Unsupported shop registry schema version.");

            var shopKeys = new HashSet<string>(StringComparer.Ordinal);
            var identities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var profile in registry.Shops)
            {
                if (profile == null)
                    throw new InvalidDataException("Shop registry contains an incomplete profile.");
                var legacyShopId = (profile.LegacyShopKey ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(profile.ShopId))
                    profile.ShopId = legacyShopId;
                else if (!string.IsNullOrWhiteSpace(legacyShopId)
                    && !string.Equals(profile.ShopId, legacyShopId, StringComparison.Ordinal))
                    throw new InvalidDataException("Shop registry shop_id conflicts with legacy shop_key.");
                profile.LegacyShopKey = profile.ShopId;
                if (string.IsNullOrWhiteSpace(profile.ShopId)
                    || string.IsNullOrWhiteSpace(profile.Platform)
                    || string.IsNullOrWhiteSpace(profile.SellerId))
                {
                    throw new InvalidDataException("Shop registry contains an incomplete profile.");
                }
                if (!shopKeys.Add(profile.ShopId))
                    throw new InvalidDataException("Shop registry contains a duplicate ShopId.");
                if (!identities.Add(profile.Platform + "\n" + profile.SellerId))
                    throw new InvalidDataException("Shop registry contains a duplicate seller identity.");
            }
        }

        private void SaveRegistry(ShopRegistryDocument registry)
        {
            registry.Schema = RegistrySchema;
            foreach (var profile in registry.Shops ?? new List<ShopProfile>())
                if (profile != null) profile.LegacyShopKey = profile.ShopId;
            AtomicWrite(
                _paths.RegistryPath,
                JsonConvert.SerializeObject(registry, Formatting.Indented));
        }

        private void WriteProfile(ShopProfile profile)
        {
            if (profile != null) profile.LegacyShopKey = profile.ShopId;
            AtomicWrite(
                _paths.GetProfilePath(profile.ToContext()),
                JsonConvert.SerializeObject(profile, Formatting.Indented));
        }

        private static void AtomicWrite(string path, string content)
        {
            string error;
            if (!CrossProcessAtomicStateFile.WriteAllTextAtomic(
                path, content, 3, 50, out error, path + ".bak"))
                throw new IOException("店铺配置原子保存失败：" + error);
        }

        private static bool SameIdentity(ShopProfile profile, ShopContext shop)
        {
            return profile != null
                && string.Equals(profile.Platform, shop.Platform, StringComparison.Ordinal)
                && string.Equals(profile.SellerId, shop.SellerId, StringComparison.Ordinal);
        }

        private static ShopRegistryDocument NewRegistry()
        {
            return new ShopRegistryDocument
            {
                Schema = RegistrySchema,
                SchemaVersion = CurrentSchemaVersion,
                Shops = new List<ShopProfile>()
            };
        }

        private static ShopProfile Clone(ShopProfile source)
        {
            return new ShopProfile
            {
                SchemaVersion = source.SchemaVersion,
                ShopId = source.ShopId,
                LegacyShopKey = source.ShopId,
                Platform = source.Platform,
                SellerId = source.SellerId,
                DisplayName = source.DisplayName,
                SellerNick = source.SellerNick,
                HasStableSellerId = source.HasStableSellerId,
                CreatedAtUtc = source.CreatedAtUtc,
                LastSeenAtUtc = source.LastSeenAtUtc
            };
        }

        private sealed class ShopRegistryDocument
        {
            [JsonProperty("schema")]
            public string Schema { get; set; }

            [JsonProperty("schema_version")]
            public int SchemaVersion { get; set; }

            [JsonProperty("shops")]
            public List<ShopProfile> Shops { get; set; }
        }
    }
}
