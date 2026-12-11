"""Legacy automatic delivery recovery must dispatch only the durably rebound snapshot."""
from pathlib import Path
ROOT = Path(__file__).resolve().parents[1]

def test_legacy_delivery_migration_uses_reloaded_scoped_snapshot():
    s = (ROOT / "src/Bot/ChromeNs/VirtualGoodsAutoDelivery.cs").read_text(encoding="utf-8-sig")
    method = s.split("private static async Task ProcessRecordAsync(", 1)[1].split("private static bool IsSilentPreflightReason", 1)[0]
    assert "var snapshot = record.Snapshot;" in method
    assert "!string.IsNullOrWhiteSpace(live.Snapshot.ShopKey)" in method
    assert "string.Equals(live.Snapshot.Seller, snapshot.Seller, StringComparison.Ordinal)" in method
    assert "string.Equals(live.Snapshot.OrderId, snapshot.OrderId, StringComparison.Ordinal)" in method
    reload_at = method.index("ReloadStateForMutationLocked(false)")
    rebound_at = method.index("live.Snapshot.ShopKey = shop.ShopKey;")
    save_at = method.index("if (!SaveStateLocked())", rebound_at)
    snapshot_at = method.index("snapshot = record.Snapshot;", save_at)
    lookup_at = method.index("FindConnectedQnByShopKey(snapshot.ShopKey)")
    ledger_at = method.index("AutoDeliveryConfirmationLedger.HasIntent(snapshot.ShopKey")
    execute_at = method.index("TryExecuteVirtualGoodsAutoDeliveryAsync(")
    assert reload_at < rebound_at < save_at < snapshot_at < lookup_at < ledger_at < execute_at
    assert "snapshot, verificationOnly, record.WorkerClaimId" in method
