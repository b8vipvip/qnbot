from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def test_shop_legacy_migration_writes_canonical_id_and_legacy_alias():
    source = (ROOT / "src/Bot/ShopScope/ShopLegacyDataMigrationService.cs").read_text(encoding="utf-8")
    assert source.count('["shopId"] = shop.ShopId') == 2
    assert source.count('["shopKey"] = shop.ShopId') == 2
    assert 'ToolTip = "多店铺环境不会自动猜测旧数据归属；点击后只迁移到当前店铺身份 ID（ShopId）。"' in source
    assert '店铺身份 ID（ShopId）' in source


def test_handoff_policy_migration_writes_canonical_id_and_legacy_alias():
    source = (ROOT / "src/Bot/ChromeNs/HandoffPolicyLegacyMigrationService.cs").read_text(encoding="utf-8")
    assert '["shopId"] = shop.ShopId' in source
    assert '["shopKey"] = shop.ShopId' in source
    assert 'GetStateRoot(shop)' in source
