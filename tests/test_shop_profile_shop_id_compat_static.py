from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def test_shop_profile_persists_canonical_shop_id_and_legacy_alias():
    source = (ROOT / "src/Bot/ShopScope/ShopProfile.cs").read_text(encoding="utf-8")
    assert '[JsonProperty("shop_id")]' in source
    assert '[JsonProperty("shop_key")]' in source
    assert "public string ShopId" in source
    assert "public string ShopKey" in source
    assert "get { return ShopId; }" in source
    assert "if (string.IsNullOrWhiteSpace(ShopId))" in source
    assert "ShopId,\n                Platform," in source


def test_shop_profile_registry_uses_shop_id_as_its_canonical_key():
    source = (ROOT / "src/Bot/ShopScope/ShopProfileStore.cs").read_text(encoding="utf-8")
    assert "x.ShopId, shop.ShopId" in source
    assert "ShopId = shop.ShopId" in source
    assert "OrderBy(x => x.ShopId, StringComparer.Ordinal)" in source
    assert "string.IsNullOrWhiteSpace(profile.ShopId)" in source
    assert "shopKeys.Add(profile.ShopId)" in source
    assert "ShopId = source.ShopId" in source



def test_server_admin_contract_names_the_issued_secret_shop_access_key():
    source = (ROOT / "services/api-control-plane/bot_shop_authorization.py").read_text(encoding="utf-8")
    assert '"shop_access_key": shop_key' in source
    assert '"shop_key": shop_key' in source
    assert "legacy response alias" in source


def test_runtime_auth_diagnostics_name_the_untrusted_header_shop_id():
    source = (ROOT / "services/api-control-plane/runtime_auth_failures.py").read_text(encoding="utf-8")
    assert '"claimed_shop_id": shop_key' in source
    assert '"claimed_shop_key": shop_key' in source
    assert "legacy claimed_shop_key" in source
