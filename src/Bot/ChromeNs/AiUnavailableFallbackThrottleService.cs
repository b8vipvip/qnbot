using BotLib;
using Bot.ShopScope;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Bot.ChromeNs
{
    /// <summary>
    /// Durable, cross-process cooldown for the configured AI-unavailable customer reply.
    /// State is isolated by ShopKey and a one-way hash of seller/buyer identity; it does
    /// not throttle normal AI answers, approved V2 offline answers, or other buyers.
    /// </summary>
    internal static class AiUnavailableFallbackThrottleService
    {
        private const int SchemaVersion = 1;
        private const int MaxEntries = 8192;
        private static readonly TimeSpan Retention = TimeSpan.FromDays(2);
        private static readonly ShopScopedPathProvider Paths = new ShopScopedPathProvider();

        internal sealed class Reservation
        {
            internal string Path;
            internal string BuyerKey;
            internal string ReservationId;
            internal string ShopKey;
            internal int CooldownMinutes;
        }

        private sealed class StateDocument
        {
            public int Schema { get; set; }
            public string ShopKey { get; set; }
            public long UpdatedAtUtcTicks { get; set; }
            public Dictionary<string, StateEntry> Entries { get; set; }
        }

        private sealed class StateEntry
        {
            public long LastSentUtcTicks { get; set; }
            public string ReservationId { get; set; }
            public long ReservationExpiresUtcTicks { get; set; }
        }

        internal static bool TryReserveForShopKey(
            string shopKey,
            string seller,
            string buyer,
            out Reservation reservation,
            out TimeSpan remaining,
            out string reason)
        {
            reservation = null;
            remaining = TimeSpan.Zero;
            reason = string.Empty;
            ShopContext shop = null;
            try { shop = ShopContextLocator.ResolveRuntimeByShopKey(shopKey); }
            catch { shop = null; }
            if (shop == null || !string.Equals(shop.ShopKey, (shopKey ?? string.Empty).Trim(), StringComparison.Ordinal))
            {
                reason = "shop_scope_unavailable";
                return false;
            }

            var cooldownMinutes = AutoReplyRuleConfig.DefaultAiUnavailableFallbackCooldownMinutes;
            try
            {
                using (ShopSettingsScope.Enter(shop, false))
                {
                    var cfg = BotFeatureStore.GetAutoReplyRules();
                    if (cfg != null) cooldownMinutes = cfg.AiUnavailableFallbackCooldownMinutes;
                }
            }
            catch
            {
                reason = "shop_settings_unavailable";
                return false;
            }

            return TryReserve(
                shop, seller, buyer, cooldownMinutes,
                out reservation, out remaining, out reason);
        }

        internal static bool TryReserve(
            ShopContext shop,
            string seller,
            string buyer,
            int cooldownMinutes,
            out Reservation reservation,
            out TimeSpan remaining,
            out string reason)
        {
            reservation = null;
            remaining = TimeSpan.Zero;
            reason = string.Empty;
            cooldownMinutes = Math.Max(0, Math.Min(1440, cooldownMinutes));
            seller = (seller ?? string.Empty).Trim();
            buyer = (buyer ?? string.Empty).Trim();

            if (shop == null || !shop.HasStableSellerId
                || string.IsNullOrWhiteSpace(shop.ShopKey)
                || !string.Equals(shop.SellerNick, seller, StringComparison.Ordinal)
                || buyer.Length == 0)
            {
                reason = "identity_unavailable";
                return false;
            }

            var buyerKey = Hash(NormalizeIdentity(seller) + "\n" + NormalizeIdentity(buyer));
            if (buyerKey.Length == 0)
            {
                reason = "identity_hash_failed";
                return false;
            }

            var path = Path.Combine(Paths.GetStateRoot(shop), "ai-unavailable-fallback-cooldowns.json");
            try
            {
                using (var lease = CrossProcessAtomicStateFile.Acquire(
                    path, "AiUnavailableFallbackCooldown", 5000))
                {
                    if (lease == null || !lease.Acquired)
                    {
                        reason = "state_lock_unavailable";
                        return false;
                    }

                    StateDocument state;
                    if (!TryLoad(path, shop.ShopKey, out state))
                    {
                        reason = "state_unavailable";
                        return false;
                    }

                    var now = DateTime.UtcNow.Ticks;
                    Prune(state, now);
                    StateEntry entry;
                    var hasEntry = state.Entries.TryGetValue(buyerKey, out entry);
                    if (hasEntry)
                    {
                        var hasReservation = !string.IsNullOrWhiteSpace(entry.ReservationId);
                        if (hasReservation)
                        {
                            if (entry.ReservationExpiresUtcTicks <= 0)
                            {
                                reason = "reservation_state_invalid";
                                return false;
                            }
                            if (entry.ReservationExpiresUtcTicks > now)
                            {
                                remaining = TimeSpan.FromTicks(entry.ReservationExpiresUtcTicks - now);
                                reason = "pending_send";
                                return false;
                            }

                            // An expired reservation has an unknown physical outcome: the
                            // process may have stopped after the UI accepted the message but
                            // before Complete() persisted delivery. Treat the end of the last
                            // send lease as a conservative delivery timestamp before allowing
                            // another fallback. This prevents a restart from bypassing cooldown.
                            entry.LastSentUtcTicks = Math.Max(
                                entry.LastSentUtcTicks, entry.ReservationExpiresUtcTicks);
                        }
                        else if (entry.ReservationExpiresUtcTicks > 0)
                        {
                            // A half-written/corrupt reservation must never be interpreted as
                            // a clean slot that is safe to send through.
                            reason = "reservation_state_invalid";
                            return false;
                        }

                        entry.ReservationId = string.Empty;
                        entry.ReservationExpiresUtcTicks = 0;
                        if (cooldownMinutes > 0 && entry.LastSentUtcTicks > 0)
                        {
                            var allowedAt = entry.LastSentUtcTicks
                                + TimeSpan.FromMinutes(cooldownMinutes).Ticks;
                            if (now < allowedAt)
                            {
                                remaining = TimeSpan.FromTicks(allowedAt - now);
                                reason = "cooldown";
                                return false;
                            }
                        }
                    }
                    else
                    {
                        // Prune already removes expired entries. Never evict a recent
                        // delivered stamp just to make capacity for a new buyer.
                        if (state.Entries.Count >= MaxEntries)
                        {
                            reason = "state_capacity";
                            return false;
                        }
                        entry = new StateEntry();
                        state.Entries[buyerKey] = entry;
                    }

                    var reservationId = Guid.NewGuid().ToString("N");
                    entry.ReservationId = reservationId;
                    // If the process exits after the physical send but before commit, keep
                    // the pending lease slightly longer than the configured cooldown.
                    entry.ReservationExpiresUtcTicks = now
                        + TimeSpan.FromMinutes(Math.Max(2, cooldownMinutes + 2)).Ticks;

                    string saveError;
                    if (!TrySave(path, shop.ShopKey, state, out saveError))
                    {
                        reason = "state_write_failed";
                        Log.ErrorWithMaxCount("AI不可用兜底冷却状态保存失败，已阻止发送: " + saveError, 10);
                        return false;
                    }

                    reservation = new Reservation
                    {
                        Path = path,
                        BuyerKey = buyerKey,
                        ReservationId = reservationId,
                        ShopKey = shop.ShopKey,
                        CooldownMinutes = cooldownMinutes
                    };
                    return true;
                }
            }
            catch (Exception ex)
            {
                reason = "state_exception";
                Log.ErrorWithMaxCount("AI不可用兜底冷却状态异常，已阻止发送: " + ex.GetType().Name, 10);
                return false;
            }
        }

        internal static bool Renew(Reservation reservation)
        {
            if (reservation == null) return false;
            try
            {
                using (var lease = CrossProcessAtomicStateFile.Acquire(
                    reservation.Path, "AiUnavailableFallbackCooldown", 5000))
                {
                    StateDocument state;
                    StateEntry entry;
                    var now = DateTime.UtcNow.Ticks;
                    if (lease == null || !lease.Acquired || !TryLoad(reservation.Path, reservation.ShopKey, out state)
                        || !state.Entries.TryGetValue(reservation.BuyerKey, out entry)
                        || !string.Equals(entry.ReservationId, reservation.ReservationId, StringComparison.Ordinal)
                        || entry.ReservationExpiresUtcTicks <= now)
                        return false;
                    entry.ReservationExpiresUtcTicks = now
                        + TimeSpan.FromMinutes(Math.Max(2, reservation.CooldownMinutes + 2)).Ticks;
                    string error;
                    return TrySave(reservation.Path, reservation.ShopKey, state, out error);
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("AI不可用兜底发送前租约复核失败: " + ex.GetType().Name, 10);
                return false;
            }
        }

        internal static void Complete(Reservation reservation, bool delivered, bool indeterminate)
        {
            if (reservation == null || string.IsNullOrWhiteSpace(reservation.Path)
                || string.IsNullOrWhiteSpace(reservation.BuyerKey)
                || string.IsNullOrWhiteSpace(reservation.ReservationId))
                return;

            try
            {
                using (var lease = CrossProcessAtomicStateFile.Acquire(
                    reservation.Path, "AiUnavailableFallbackCooldown", 5000))
                {
                    if (lease == null || !lease.Acquired)
                    {
                        Log.ErrorWithMaxCount("AI不可用兜底冷却提交锁不可用；保留发送租约直到自动过期。", 10);
                        return;
                    }

                    StateDocument state;
                    if (!TryLoad(reservation.Path, reservation.ShopKey, out state))
                    {
                        Log.ErrorWithMaxCount("AI不可用兜底冷却提交读取失败；保留发送租约直到自动过期。", 10);
                        return;
                    }

                    StateEntry entry;
                    if (!state.Entries.TryGetValue(reservation.BuyerKey, out entry)
                        || !string.Equals(entry.ReservationId, reservation.ReservationId, StringComparison.Ordinal))
                        return;

                    entry.ReservationId = string.Empty;
                    entry.ReservationExpiresUtcTicks = 0;
                    if (delivered || indeterminate)
                        entry.LastSentUtcTicks = DateTime.UtcNow.Ticks;
                    else if (entry.LastSentUtcTicks <= 0)
                        state.Entries.Remove(reservation.BuyerKey);

                    string saveError;
                    if (!TrySave(reservation.Path, reservation.ShopKey, state, out saveError))
                        Log.ErrorWithMaxCount("AI不可用兜底冷却提交失败；保留原子状态文件中的发送租约: " + saveError, 10);
                }
            }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("AI不可用兜底冷却提交异常: " + ex.GetType().Name, 10);
            }
        }

        private static bool TryLoad(string path, string expectedShopKey, out StateDocument state)
        {
            state = NewDocument(expectedShopKey);
            bool stateExists, markerExists, backupExists;
            if (!TryGetFilePresence(path, out stateExists)
                || !TryGetFilePresence(path + ".initialized", out markerExists)
                || !TryGetFilePresence(path + ".bak", out backupExists))
                return false;
            if (!stateExists)
            {
                // A missing file is only a first-run state when neither the durable marker
                // nor an atomic-write backup exists. Losing the main file must never reset
                // a buyer's cooldown after a previously committed fallback.
                if (markerExists || backupExists) return false;
                return true;
            }

            string readError;
            var json = CrossProcessAtomicStateFile.ReadAllTextShared(path, 2, 25, out readError);
            if (!string.IsNullOrWhiteSpace(readError) || string.IsNullOrWhiteSpace(json))
                return false;

            try
            {
                var loaded = JsonConvert.DeserializeObject<StateDocument>(json);
                if (loaded == null || loaded.Schema != SchemaVersion
                    || loaded.Entries == null
                    || (!string.IsNullOrWhiteSpace(expectedShopKey)
                        && !string.Equals(loaded.ShopKey, expectedShopKey, StringComparison.Ordinal)))
                    return false;
                // Never silently discard corrupt buyer state: doing so could reset a
                // previously committed cooldown or an uncertain physical send.
                if (loaded.Entries.Any(x => string.IsNullOrWhiteSpace(x.Key)
                    || x.Value == null
                    || x.Value.LastSentUtcTicks < 0
                    || x.Value.LastSentUtcTicks > DateTime.MaxValue.Ticks
                    || x.Value.ReservationExpiresUtcTicks < 0
                    || x.Value.ReservationExpiresUtcTicks > DateTime.MaxValue.Ticks))
                    return false;
                loaded.Entries = new Dictionary<string, StateEntry>(
                    loaded.Entries, StringComparer.Ordinal);
                string markerError;
                if (!EnsureStateMarker(path, out markerError)) return false;
                state = loaded;
                return true;
            }
            catch
            {
                return false;
            }
        }

        // File.Exists can report access/I/O errors as absence on some runtimes.
        // Distinguish explicit not-found from an unreadable cooldown state file.
        private static bool TryGetFilePresence(string path, out bool exists)
        {
            exists = false;
            try
            {
                File.GetAttributes(path);
                exists = true;
                return true;
            }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception ex)
            {
                Log.ErrorWithMaxCount("检查AI不可用兜底冷却状态文件失败，按状态不可用处理：" + ex.GetType().Name, 10);
                return false;
            }
        }

        private static bool TrySave(
            string path,
            string shopKey,
            StateDocument state,
            out string error)
        {
            if (state == null)
            {
                error = "state_missing";
                return false;
            }
            state.Schema = SchemaVersion;
            if (!string.IsNullOrWhiteSpace(shopKey)) state.ShopKey = shopKey;
            state.UpdatedAtUtcTicks = DateTime.UtcNow.Ticks;
            state.Entries = state.Entries ?? new Dictionary<string, StateEntry>(StringComparer.Ordinal);
            if (!CrossProcessAtomicStateFile.WriteAllTextAtomic(
                path, JsonConvert.SerializeObject(state, Formatting.None), 3, 50, out error, path + ".bak"))
                return false;
            return EnsureStateMarker(path, out error);
        }

        private static bool EnsureStateMarker(string path, out string error)
        {
            var marker = path + ".initialized";
            if (File.Exists(marker))
            {
                error = string.Empty;
                return true;
            }
            return CrossProcessAtomicStateFile.WriteAllTextAtomic(
                marker, "schema=" + SchemaVersion, 3, 50, out error);
        }

        private static StateDocument NewDocument(string shopKey)
        {
            return new StateDocument
            {
                Schema = SchemaVersion,
                ShopKey = shopKey ?? string.Empty,
                UpdatedAtUtcTicks = DateTime.UtcNow.Ticks,
                Entries = new Dictionary<string, StateEntry>(StringComparer.Ordinal)
            };
        }

        private static void Prune(StateDocument state, long nowUtcTicks)
        {
            if (state == null || state.Entries == null) return;
            var retentionTicks = Retention.Ticks;
            foreach (var pair in state.Entries.ToArray())
            {
                var entry = pair.Value;
                if (entry == null)
                {
                    state.Entries.Remove(pair.Key);
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(entry.ReservationId))
                {
                    if (entry.ReservationExpiresUtcTicks <= 0)
                    {
                        // Preserve malformed reservations so TryReserve can fail closed.
                        continue;
                    }
                    if (entry.ReservationExpiresUtcTicks <= nowUtcTicks)
                    {
                        // Pruning runs before admission. An expired reservation may represent
                        // a UI send whose process crashed before Complete() committed its result.
                        // Convert it to a conservative cooldown stamp before clearing the lease.
                        entry.LastSentUtcTicks = Math.Max(
                            entry.LastSentUtcTicks, entry.ReservationExpiresUtcTicks);
                        entry.ReservationId = string.Empty;
                        entry.ReservationExpiresUtcTicks = 0;
                    }
                }
                else if (entry.ReservationExpiresUtcTicks > 0)
                {
                    // An expiry without its reservation token is an inconsistent state.
                    // Keep it so TryReserve rejects it instead of treating it as a fresh buyer.
                    continue;
                }
                if (string.IsNullOrWhiteSpace(entry.ReservationId)
                    && (entry.LastSentUtcTicks <= 0
                        || nowUtcTicks - entry.LastSentUtcTicks > retentionTicks))
                    state.Entries.Remove(pair.Key);
            }
        }

        private static string NormalizeIdentity(string value)
        {
            return new string((value ?? string.Empty).Trim().ToUpperInvariant()
                .Where(ch => !char.IsWhiteSpace(ch)).ToArray());
        }

        private static string Hash(string value)
        {
            try
            {
                using (var sha = SHA256.Create())
                {
                    return BitConverter.ToString(
                        sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? string.Empty)))
                        .Replace("-", string.Empty).ToLowerInvariant();
                }
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
