using Bot.Automation.ChatDeskNs.Automators;
using Bot.ChromeNs;
using Bot.ShopScope;
using BotLib;
using System;
using System.Collections.Concurrent;
using System.Linq;

namespace Bot.Automation.ChatDeskNs
{
    /// <summary>
    /// Maps each authenticated ShopId to its native Qianniu Desk. Several ShopIds may share
    /// one AliWorkbench HWND (seller tabs), and different ShopIds may also use different HWNDs.
    /// Seller nickname is display data only and is never sufficient to choose a Desk when it
    /// resolves to more than one ShopId.
    /// </summary>
    internal static class DeskSellerBindingRegistry
    {
        private static readonly object Sync = new object();
        private static readonly ConcurrentDictionary<string, int> ShopIdToHwnd =
            new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<int, string> ActiveSellerByHwnd =
            new ConcurrentDictionary<int, string>();
        private static readonly ConcurrentDictionary<int, string> ActiveShopIdByHwnd =
            new ConcurrentDictionary<int, string>();

        internal static Desk FindSellerDesk(string seller)
        {
            return FindSellerDeskByShopId(seller, ResolveUniqueShopId(seller));
        }

        // Historical overload retained for source compatibility; the value is ShopId.
        internal static Desk FindSellerDesk(string seller, string shopKey)
        {
            return FindSellerDeskByShopId(seller, shopKey);
        }

        internal static Desk FindSellerDeskByShopId(string seller, string shopId)
        {
            seller = NormalizeSeller(seller);
            shopId = NormalizeSeller(shopId);
            if (seller.Length == 0 || shopId.Length == 0 || !IsAuthenticatedShop(seller, shopId))
                return null;

            int hwnd;
            if (!ShopIdToHwnd.TryGetValue(shopId, out hwnd)) return null;
            var mapped = Desk.FindExistingByHwnd(hwnd);
            if (mapped != null && mapped.IsAlive) return mapped;
            lock (Sync)
            {
                if (ShopIdToHwnd.TryGetValue(shopId, out hwnd))
                {
                    mapped = Desk.FindExistingByHwnd(hwnd);
                    if (mapped != null && mapped.IsAlive) return mapped;
                    ForgetShop(shopId, hwnd);
                }
            }
            return null;
        }

        // Historical one-argument entry point remains unchanged.
        internal static string GetSeller(Desk desk)
        {
            if (desk == null || !desk.IsAlive || desk.Hwnd == null) return string.Empty;

            // The focused-WebView coordinator is the authority for the active seller.
            // Desk registration can happen before that probe completes; in that race the
            // HWND->active-seller cache is intentionally still empty. Resolve the active
            // ShopId against its exact authoritative CDP session on demand instead of
            // treating an empty cache as an unidentified seller.
            var activeShopId = NormalizeSeller(ActiveShopSessionRegistry.GetActiveShopId());
            if (activeShopId.Length > 0)
            {
                string activeSeller;
                string resolvedShopId;
                return TryGetActiveSessionForDeskByShopId(desk, out activeSeller, out resolvedShopId)
                    ? activeSeller
                    : string.Empty;
            }

            string cachedSeller;
            if (ActiveSellerByHwnd.TryGetValue(desk.Hwnd.Handle, out cachedSeller))
            {
                cachedSeller = NormalizeSeller(cachedSeller);
                if (cachedSeller.Length > 0 && IsAuthenticatedSeller(cachedSeller)) return cachedSeller;
                string ignored;
                ActiveSellerByHwnd.TryRemove(desk.Hwnd.Handle, out ignored);
            }

            var title = NormalizeSeller(desk.WndTitle);
            return title.Length > 0
                && !QnAccountFinder.IsGenericReceptionTitle(title)
                && IsAuthenticatedSeller(title)
                ? title
                : string.Empty;
        }

        internal static string GetShopId(Desk desk)
        {
            if (desk == null || !desk.IsAlive || desk.Hwnd == null) return string.Empty;
            var activeShopId = NormalizeSeller(ActiveShopSessionRegistry.GetActiveShopId());
            if (activeShopId.Length > 0)
            {
                string seller;
                string resolvedShopId;
                return TryGetActiveSessionForDeskByShopId(desk, out seller, out resolvedShopId)
                    ? resolvedShopId
                    : string.Empty;
            }

            string shopId;
            return ActiveShopIdByHwnd.TryGetValue(desk.Hwnd.Handle, out shopId)
                ? NormalizeSeller(shopId)
                : string.Empty;
        }

        // Historical getter retained for source compatibility; returns the non-secret ShopId.
        internal static string GetShopKey(Desk desk)
        {
            return GetShopId(desk);
        }

        private static bool TryGetActiveSessionForDeskByShopId(
            Desk desk, out string seller, out string shopId)
        {
            seller = string.Empty;
            shopId = string.Empty;
            if (desk == null || !desk.IsAlive || desk.Hwnd == null) return false;

            var activeSeller = NormalizeSeller(ActiveShopSessionRegistry.GetActiveSellerNick());
            var activeShopId = NormalizeSeller(ActiveShopSessionRegistry.GetActiveShopId());
            var sessionId = NormalizeSeller(ActiveShopSessionRegistry.GetActiveSessionId());
            if (activeSeller.Length == 0 || activeShopId.Length == 0 || sessionId.Length == 0)
                return false;

            int mappedHwnd;
            if (!ShopIdToHwnd.TryGetValue(activeShopId, out mappedHwnd)
                || mappedHwnd != desk.Hwnd.Handle)
                return false;

            // A seller nickname alone is never enough. Require the exact currently
            // authoritative CDP session and persisted ShopId->seller relationship.
            var qn = ShopContextLocator.FindConnectedQnByShopId(activeShopId, sessionId);
            if (qn == null || qn.Seller == null
                || !ActiveShopSessionRegistry.IsActive(qn)
                || !string.Equals(
                    NormalizeSeller(qn.Seller.Nick), activeSeller, StringComparison.Ordinal)
                || !IsAuthenticatedShop(activeSeller, activeShopId))
                return false;

            seller = activeSeller;
            shopId = activeShopId;
            return true;
        }

        // The elected ActiveShopSessionRegistry key is already the canonical shop identity.
        // During WebView focus hand-off, GetSeller/GetShopId may intentionally return empty
        // until the CDP session probe catches up. The attached panel can still safely resolve
        // its shop when that exact active ShopId is mapped to this same native Desk.
        /// <summary>
        /// Resolve the exact ShopId already mapped to this native Desk for opening read-only
        /// settings. Unlike send authorization, this lookup does not require the currently
        /// focused CDP session probe to have completed; it still requires an authenticated
        /// ShopId-to-HWND mapping and never falls back to seller nickname.
        /// </summary>
        internal static string ResolveMappedShopIdForReadOnlyUi(Desk desk)
        {
            if (desk == null || !desk.IsAlive || desk.Hwnd == null) return string.Empty;

            var activeShopId = NormalizeSeller(ActiveShopSessionRegistry.GetActiveShopId());
            if (activeShopId.Length > 0)
            {
                int activeHwnd;
                if (ShopIdToHwnd.TryGetValue(activeShopId, out activeHwnd)
                    && activeHwnd == desk.Hwnd.Handle
                    && IsAuthenticatedShopForReadOnlyDesk(activeShopId))
                    return activeShopId;
            }

            string cachedShopId;
            if (ActiveShopIdByHwnd.TryGetValue(desk.Hwnd.Handle, out cachedShopId))
            {
                cachedShopId = NormalizeSeller(cachedShopId);
                int mappedHwnd;
                if (cachedShopId.Length > 0
                    && ShopIdToHwnd.TryGetValue(cachedShopId, out mappedHwnd)
                    && mappedHwnd == desk.Hwnd.Handle
                    && IsAuthenticatedShopForReadOnlyDesk(cachedShopId))
                    return cachedShopId;
            }

            return string.Empty;
        }

        // Historical helper retained for source compatibility; returns the non-secret ShopId.
        internal static string ResolveMappedShopKeyForReadOnlyUi(Desk desk)
        {
            return ResolveMappedShopIdForReadOnlyUi(desk);
        }

        private static bool IsAuthenticatedShopForReadOnlyDesk(string shopId)
        {
            try
            {
                var context = ShopContextLocator.ResolveRuntimeByShopId(shopId);
                return context != null
                    && !string.IsNullOrWhiteSpace(context.ShopId)
                    && string.Equals(NormalizeSeller(context.ShopId), shopId, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(context.SellerNick)
                    && IsAuthenticatedShop(context.SellerNick, shopId);
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsMappedToDeskForReadOnlyUi(Desk desk, ShopContext shop)
        {
            if (desk == null || !desk.IsAlive || desk.Hwnd == null || shop == null
                || string.IsNullOrWhiteSpace(shop.ShopId)
                || string.IsNullOrWhiteSpace(shop.SellerNick)) return false;
            if (!IsAuthenticatedShop(shop.SellerNick, shop.ShopId)) return false;
            int mappedHwnd;
            return ShopIdToHwnd.TryGetValue(shop.ShopId, out mappedHwnd)
                && mappedHwnd == desk.Hwnd.Handle;
        }

        internal static bool IsSellerForDesk(Desk desk, string seller)
        {
            return IsSellerForDeskByShopId(desk, seller, ResolveUniqueShopId(seller));
        }

        internal static bool IsSellerForDeskByShopId(Desk desk, string seller, string shopId)
        {
            seller = NormalizeSeller(seller);
            shopId = NormalizeSeller(shopId);
            if (desk == null || !desk.IsAlive || !desk.IsForeground || desk.Hwnd == null || seller.Length == 0
                || shopId.Length == 0 || !IsAuthenticatedShop(seller, shopId))
                return false;

            string activeShopId;
            return ActiveShopIdByHwnd.TryGetValue(desk.Hwnd.Handle, out activeShopId)
                && string.Equals(activeShopId, shopId, StringComparison.Ordinal)
                && string.Equals(GetSeller(desk), seller, StringComparison.Ordinal);
        }

        // Historical overload retained for source compatibility; the value is ShopId.
        internal static bool IsSellerForDesk(Desk desk, string seller, string shopKey)
        {
            return IsSellerForDeskByShopId(desk, seller, shopKey);
        }

        /// <summary>
        /// Validates the stable ShopId-to-Desk binding for read-only UI.
        /// The assistant window can own keyboard focus while this panel is being used;
        /// that must not make the already-bound Qianniu conversation disappear.
        /// Native automation continues to use IsSellerForDesk, which requires foreground.
        /// </summary>
        internal static bool IsBoundToDeskForReadOnlyUi(Desk desk, string seller, string shopId)
        {
            seller = NormalizeSeller(seller);
            shopId = NormalizeSeller(shopId);
            if (desk == null || !desk.IsAlive || desk.Hwnd == null || seller.Length == 0
                || shopId.Length == 0 || !IsAuthenticatedShop(seller, shopId))
                return false;

            string activeSeller;
            string activeShopId;
            if (TryGetActiveSessionForDeskByShopId(desk, out activeSeller, out activeShopId))
                return string.Equals(activeSeller, seller, StringComparison.Ordinal)
                    && string.Equals(activeShopId, shopId, StringComparison.Ordinal);

            // If another ShopId is currently active, never fall back to a stale HWND
            // cache belonging to the previously selected seller.
            if (!string.IsNullOrWhiteSpace(ActiveShopSessionRegistry.GetActiveShopId()))
                return false;

            var hwnd = desk.Hwnd.Handle;
            lock (Sync)
            {
                int mappedHwnd;
                if (!ShopIdToHwnd.TryGetValue(shopId, out mappedHwnd) || mappedHwnd != hwnd)
                    return false;

                string cachedShopId;
                if (!ActiveShopIdByHwnd.TryGetValue(hwnd, out cachedShopId)
                    || !string.Equals(NormalizeSeller(cachedShopId), shopId, StringComparison.Ordinal))
                    return false;

                string cachedSeller;
                return ActiveSellerByHwnd.TryGetValue(hwnd, out cachedSeller)
                    && string.Equals(NormalizeSeller(cachedSeller), seller, StringComparison.Ordinal);
            }
        }

        internal static Desk BindResolvedSeller(Desk desk, string seller, string evidence)
        {
            return BindResolvedSellerByShopId(desk, seller, evidence, ResolveUniqueShopId(seller));
        }

        internal static Desk BindResolvedSellerByShopId(
            Desk desk, string seller, string evidence, string shopId, bool allowRebind = false)
        {
            seller = NormalizeSeller(seller);
            shopId = NormalizeSeller(shopId);
            if (desk == null || !desk.IsAlive || desk.Hwnd == null || seller.Length == 0 || shopId.Length == 0
                || QnAccountFinder.IsGenericReceptionTitle(seller)
                || !IsAuthenticatedShop(seller, shopId)) return null;

            lock (Sync)
            {
                CleanupStaleBindings();
                var hwnd = desk.Hwnd.Handle;
                int existingHwnd;
                if (ShopIdToHwnd.TryGetValue(shopId, out existingHwnd) && existingHwnd != hwnd)
                {
                    var existingDesk = Desk.FindExistingByHwnd(existingHwnd);
                    if (existingDesk != null && existingDesk.IsAlive)
                    {
                        if (!allowRebind || !desk.IsForeground)
                        {
                            Log.ErrorWithMaxCount("店铺窗口绑定被拒绝：同一ShopId不能绑定两个Desk: shopRef="
                                + MyWebSocketServer.DiagnosticRef("shop", shopId)
                                + ", existingHwnd=" + existingHwnd + ", requestedHwnd=" + hwnd, 20);
                            return null;
                        }
                        Log.Info("依据唯一聚焦WebView证据迁移ShopId窗口绑定: shopRef="
                            + MyWebSocketServer.DiagnosticRef("shop", shopId)
                            + ", previousHwnd=" + existingHwnd + ", currentHwnd=" + hwnd);
                    }
                    ForgetShop(shopId, existingHwnd);
                }

                RememberKnown(desk, seller, shopId);
                var activeShopId = ActiveShopSessionRegistry.GetActiveShopId();
                if (desk.IsForeground
                    && (RuntimeShopCount() <= 1
                        || string.Equals(activeShopId, shopId, StringComparison.Ordinal)))
                    MarkActiveSeller(desk, seller, evidence, shopId);

                Log.Info("已登记ShopId与千牛窗口: shopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", shopId)
                    + ", seller=" + seller + ", pid=" + desk.ProcessId
                    + ", hwnd=" + hwnd + ", activeShopRef="
                    + MyWebSocketServer.DiagnosticRef("shop", GetShopId(desk))
                    + ", evidence=" + (evidence ?? string.Empty));
                return desk;
            }
        }

        // Historical overload retained for source compatibility; the value is ShopId.
        internal static Desk BindResolvedSeller(
            Desk desk, string seller, string evidence, string shopKey, bool allowRebind = false)
        {
            return BindResolvedSellerByShopId(desk, seller, evidence, shopKey, allowRebind);
        }

        internal static Desk BindForegroundSeller(QN qn, string evidence)
        {
            var seller = qn == null || qn.Seller == null
                ? string.Empty
                : NormalizeSeller(qn.Seller.Nick);
            string shopId;
            try { shopId = ShopContextLocator.ResolveRuntimeBySeller(qn).ShopId; }
            catch { return null; }
            if (seller.Length == 0 || string.IsNullOrWhiteSpace(shopId)
                || !IsAuthenticatedShop(seller, shopId)) return null;

            if (!ActiveShopSessionRegistry.IsActive(qn)) return null;

            var existing = FindSellerDeskByShopId(seller, shopId);
            if (existing != null && existing.IsForeground)
            {
                return MarkActiveSeller(existing, seller, evidence, shopId) ? existing : null;
            }

            var foreground = Desk.Snapshot()
                .Where(x => x != null && x.IsAlive && x.IsForeground)
                .ToList();
            if (foreground.Count != 1) return null;

            return BindResolvedSellerByShopId(
                foreground[0], seller, evidence, shopId, allowRebind: existing != null);
        }

        private static bool MarkActiveSeller(Desk desk, string seller, string evidence, string shopId)
        {
            lock (Sync)
            {
                if (!desk.IsAlive || !desk.IsForeground) return false;
                if (!IsSingleShopRuntime
                    && !string.Equals(ActiveShopSessionRegistry.GetActiveShopId(), shopId, StringComparison.Ordinal))
                    return false;

                var hwnd = desk.Hwnd.Handle;
                int mappedHwnd;
                if (!ShopIdToHwnd.TryGetValue(shopId, out mappedHwnd) || mappedHwnd != hwnd)
                    return false;

                string previousSeller;
                string previousShopId;
                ActiveSellerByHwnd.TryGetValue(hwnd, out previousSeller);
                ActiveShopIdByHwnd.TryGetValue(hwnd, out previousShopId);
                ActiveSellerByHwnd[hwnd] = seller;
                ActiveShopIdByHwnd[hwnd] = shopId;
                if (!string.Equals(previousShopId, shopId, StringComparison.Ordinal))
                {
                    Log.Info("共享千牛窗口活动ShopId已切换: hwnd=" + hwnd
                        + ", previousShopRef=" + MyWebSocketServer.DiagnosticRef("shop", previousShopId)
                        + ", currentShopRef=" + MyWebSocketServer.DiagnosticRef("shop", shopId)
                        + ", seller=" + seller + ", previousSeller=" + NormalizeSeller(previousSeller)
                        + ", evidence=" + (evidence ?? string.Empty));
                }
                return true;
            }
        }

        private static void RememberKnown(Desk desk, string seller, string shopId)
        {
            if (desk == null || !desk.IsAlive || desk.Hwnd == null) return;
            seller = NormalizeSeller(seller);
            shopId = NormalizeSeller(shopId);
            if (seller.Length == 0 || shopId.Length == 0
                || QnAccountFinder.IsGenericReceptionTitle(seller)
                || !IsAuthenticatedShop(seller, shopId)) return;
            ShopIdToHwnd[shopId] = desk.Hwnd.Handle;
        }

        private static bool IsAuthenticatedShop(string seller, string shopId)
        {
            try
            {
                var shop = ShopContextLocator.ResolveRuntimeByShopId(shopId);
                return shop != null
                    && string.Equals((shop.SellerNick ?? string.Empty).Trim(), NormalizeSeller(seller), StringComparison.Ordinal);
            }
            catch { return false; }
        }

        private static string ResolveUniqueShopId(string seller)
        {
            seller = NormalizeSeller(seller);
            if (seller.Length == 0) return string.Empty;
            try
            {
                var keys = QN.GetRuntimeSafetySnapshot()
                    .Where(qn => qn != null && qn.Seller != null
                        && string.Equals((qn.Seller.Nick ?? string.Empty).Trim(), seller, StringComparison.Ordinal))
                    .Select(qn =>
                    {
                        try { return ShopContextLocator.ResolveRuntimeBySeller(qn).ShopId; }
                        catch { return string.Empty; }
                    })
                    .Select(NormalizeSeller)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                return keys.Count == 1 && keys[0].Length > 0 ? keys[0] : string.Empty;
            }
            catch { return string.Empty; }
        }

        private static bool IsAuthenticatedSeller(string seller)
        {
            seller = NormalizeSeller(seller);
            if (seller.Length == 0) return false;
            try
            {
                return QN.GetRuntimeSafetySnapshot().Any(qn => qn != null && qn.Seller != null
                    && string.Equals((qn.Seller.Nick ?? string.Empty).Trim(), seller, StringComparison.Ordinal));
            }
            catch
            {
                try
                {
                    return QN.QNSet != null && QN.QNSet.Any(qn => qn != null && qn.Seller != null
                        && string.Equals((qn.Seller.Nick ?? string.Empty).Trim(), seller, StringComparison.Ordinal));
                }
                catch { return false; }
            }
        }

        internal static bool IsSingleShopRuntime
        {
            get { return RuntimeShopCount() <= 1; }
        }

        private static int RuntimeShopCount()
        {
            try
            {
                var qns = QN.GetRuntimeSafetySnapshot()
                    .Where(qn => qn != null && qn.Seller != null)
                    .ToList();
                var shopIds = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
                foreach (var qn in qns)
                {
                    string shopId;
                    try { shopId = ShopContextLocator.ResolveRuntimeBySeller(qn).ShopId; }
                    catch { return 2; }
                    if (string.IsNullOrWhiteSpace(shopId)) return 2;
                    shopIds.Add(shopId.Trim());
                }
                return shopIds.Count;
            }
            catch { return 2; }
        }

        private static void CleanupStaleBindings()
        {
            foreach (var pair in ShopIdToHwnd.ToArray())
            {
                var desk = Desk.FindExistingByHwnd(pair.Value);
                if (desk != null && desk.IsAlive) continue;
                ForgetShop(pair.Key, pair.Value);
            }

            foreach (var pair in ActiveSellerByHwnd.ToArray())
            {
                var desk = Desk.FindExistingByHwnd(pair.Key);
                if (desk != null && desk.IsAlive) continue;
                string ignored;
                ActiveSellerByHwnd.TryRemove(pair.Key, out ignored);
            }

            foreach (var pair in ActiveShopIdByHwnd.ToArray())
            {
                var desk = Desk.FindExistingByHwnd(pair.Key);
                if (desk != null && desk.IsAlive) continue;
                string ignored;
                ActiveShopIdByHwnd.TryRemove(pair.Key, out ignored);
            }
        }

        private static void ForgetShop(string shopId, int hwnd)
        {
            int mapped;
            if (ShopIdToHwnd.TryGetValue(shopId, out mapped) && mapped == hwnd)
            {
                int ignored;
                ShopIdToHwnd.TryRemove(shopId, out ignored);
            }

            string activeShopId;
            if (ActiveShopIdByHwnd.TryGetValue(hwnd, out activeShopId)
                && string.Equals(activeShopId, shopId, StringComparison.Ordinal))
            {
                string ignored;
                ActiveShopIdByHwnd.TryRemove(hwnd, out ignored);
                string ignoredSeller;
                ActiveSellerByHwnd.TryRemove(hwnd, out ignoredSeller);
            }
        }

        private static string NormalizeSeller(string value)
        {
            return (value ?? string.Empty).Trim();
        }
    }
}