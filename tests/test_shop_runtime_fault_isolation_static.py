from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_one_bad_qn_subscription_does_not_starve_other_shop_sessions():
    source = read("src/Bot/ShopScope/ShopScopedRuntimeBridge.cs")
    refresh = source.split("private static void RefreshForegroundSubscriptions()", 1)[1].split(
        "private static void Qn_EvBuyerSwitched", 1
    )[0]
    assert "sessions = QN.GetRuntimeSafetySnapshot();" in refresh
    assert "foreach (var qn in sessions ?? new List<QN>())" in refresh
    assert "跳过异常千牛会话的活动店铺事件订阅并继续" in refresh
    assert refresh.index("catch (Exception ex)") < refresh.index("RefreshProfileCacheIfNeeded();")
    assert "EnsureShopLogWriters();" in refresh


def test_single_shop_log_writer_failure_is_retried_without_blocking_other_shops():
    source = read("src/Bot/ShopScope/ShopScopedRuntimeBridge.cs")
    writers = source.split("private static void EnsureShopLogWriters()", 1)[1].split(
        "private static string ResolveShopFromSafeLog", 1
    )[0]
    assert "foreach (var shop in ShopByKey.Values" in writers
    assert "catch (Exception ex)" in writers
    assert "单店运行日志初始化失败，继续处理其他店铺" in writers
    assert "LogReadyMarkers.TryRemove(shop.ShopKey, out ignored);" in writers


def test_shopkey_validation_never_resets_or_rebinds_local_shop_data():
    ui = read("src/Bot/Options/ShopBindingOptionsControl.cs")
    service = read("src/Bot/ShopScope/ShopTokenBindingService.cs")
    auth = read("services/api-control-plane/bot_shop_authorization.py")
    assert "private bool ValidateTokenBinding(string candidate)" in ui
    assert "ShopTokenBindingService.ClaimAsync(_shop, candidate, false)" in ui
    assert "原有配置未修改" in ui
    assert "当前千牛身份没有稳定 TargetId" in ui
    assert "ClearDuplicateLocalTokenCopies" not in ui
    assert "ShopKey 只显示这一次" in auth


def test_shop_identity_cache_keeps_last_known_aliases_for_offline_but_registered_shops():
    bridge = read("src/Bot/ShopScope/ShopScopedRuntimeBridge.cs")
    refresh = bridge.split("private static void RefreshProfileCacheIfNeeded()", 1)[1].split(
        "private static string StableSellerRef", 1
    )[0]
    assert "AddSellerRefAlias(StableSellerRef(profile.SellerNick), shop);" in refresh
    assert "AddSellerRefAlias(StableSellerRef(profile.DisplayName), shop);" in refresh
    preserve = refresh.split("// Keep last-known seller aliases", 1)[1].split(
        "// Apply the completed snapshot", 1
    )[0]
    assert "foreach (var pair in ShopBySellerRef)" in preserve
    assert "nextByKey.ContainsKey(pair.Value.ShopKey)" in preserve
    assert "!ambiguousSellerRefs.Contains(pair.Key)" in preserve
    assert "runtimeSnapshotSucceeded" not in refresh
