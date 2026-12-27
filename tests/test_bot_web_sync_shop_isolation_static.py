from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_shop_authorization_backoff_is_owned_by_each_shop_state():
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    state = sync.split("private sealed class ShopWebState", 1)[1].split("private static readonly Lazy", 1)[0]
    queue = sync.split("private static void QueueDueSyncs()", 1)[1].split("private static IList<ShopContext>", 1)[0]
    assert "AuthorizationRetryAfterUtc" in state
    assert "AuthorizationFailureCount" in state
    assert "AuthorizationSyncError" in state
    assert "if (DateTime.UtcNow < state.AuthorizationRetryAfterUtc) continue;" in queue
    assert "foreach (var shop in SnapshotActiveShops())" in queue
    assert "var state = GetState(shop);" in queue
    assert "States.GetOrAdd(shop.ShopId" in sync


def test_shop_403_is_localized_and_does_not_pause_other_shop_runtime():
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    marker = 'var syncError = Safe(ex.Message, 300);'
    assert marker in sync
    failure = sync.split(marker, 1)[1].split('Log.ErrorWithMaxCount("本店 Bot Web消息镜像同步失败；图片知识同步仍将独立执行：" + syncError, 20);', 1)[0]
    assert "IsShopAuthorizationFailure(syncError)" in failure
    assert "state.AuthorizationFailureCount" in failure
    assert "state.AuthorizationRetryAfterUtc" in failure
    assert "state.AuthorizationSyncError" in failure
    assert "其他已授权店铺继续独立运行" in failure
    assert "return;" in failure
    assert "Params.Robot.SetIsAutoReply" not in failure
    assert "Params.Robot.CanUseRobot" not in failure


def test_successful_shop_sync_clears_only_its_own_authorization_backoff():
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    success = sync.split("if (!response.IsSuccessStatusCode)", 1)[1].split("var root = JObject.Parse(body);", 1)[0]
    assert "state.AuthorizationFailureCount = 0;" in success
    assert "state.AuthorizationRetryAfterUtc = DateTime.MinValue;" in success
    assert "state.AuthorizationSyncError = string.Empty;" in success


def test_authorization_backoff_is_visible_in_shop_scoped_diagnostics():
    sync = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    diagnostics = sync.split("private static JObject BuildSafeDiagnostics", 1)[1].split("private static async Task<JObject> ExecuteUpdateCheckAsync", 1)[0]
    assert '["authorization_retry_after_utc"]' in diagnostics
    assert '["authorization_sync_error"]' in diagnostics
    assert "Safe(state.AuthorizationSyncError, 240)" in diagnostics
