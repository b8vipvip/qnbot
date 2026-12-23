import hashlib
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_shop_identity_prefers_target_id_and_marks_nickname_fallback_unstable():
    source = read("src/Bot/ShopScope/ShopIdentityResolver.cs")
    assert "seller.TargetId" in source
    assert 'sellerIdentity = "nick:"' in source
    assert "hasStableSellerId = true" in source
    assert "hasStableSellerId = false" in source
    assert "seller.Display" in source
    assert "seller.Nick" in source


def test_shop_key_is_deterministic_and_not_based_on_display_name():
    source = read("src/Bot/ShopScope/ShopKeyGenerator.cs")
    context = read("src/Bot/ShopScope/ShopContext.cs")
    expected = "qn_" + hashlib.sha256(b"qianniu:seller-123").hexdigest()[:12]
    assert expected == "qn_a0ae1c2e9052"
    assert 'var canonical = platform + ":" + sellerIdentity' in source
    assert "SHA256.Create" in source
    assert "DigestCharacters = 12" in source
    assert "DisplayName is informational only" in context


def test_profile_store_preserves_shop_id_when_display_name_changes():
    source = read("src/Bot/ShopScope/ShopProfileStore.cs")
    assert "SameIdentity(x, shop)" in source
    assert "existing.DisplayName = shop.DisplayName" in source
    assert "existing.ShopId, shop.ShopId" in source
    assert "ShopId collision detected" in source
    assert "duplicate seller identity" in source
    assert "AtomicWrite" in source
    assert 'RegistrySchema = "qnbot.shop-registry"' in source


def test_scoped_path_provider_creates_global_shop_and_compatibility_boundaries():
    source = read("src/Bot/ShopScope/ShopScopedPathProvider.cs")
    interface = read("src/Bot/ShopScope/IShopScopedPathProvider.cs")
    for value in (
        'Path.Combine(UserDataRoot, "global")',
        'Path.Combine(UserDataRoot, "shops")',
        'Path.Combine(GlobalRoot, "shops.json")',
        'Path.Combine(ShopsRoot, shopId)',
        'GetShopRoot(shop.ShopId)',
        'ValidateShopId(shopId)',
        'GetShopDirectory(shop, "config")',
        'GetShopDirectory(shop, "knowledge")',
        'GetShopDirectory(shop, "rules")',
        'GetShopDirectory(shop, "state")',
        'GetShopDirectory(shop, "cache")',
        'GetShopDirectory(shop, "logs")',
        'GetShopDirectory(shop, "backup")',
        'Path.Combine(GetStateRoot(shop), "data")',
    ):
        assert value in source
    assert "LegacyDataRoot" in source
    assert "LegacyDataRoot" in interface
    assert "GetCompatibilityDataRoot" in source
    assert "GetCompatibilityDataRoot" in interface
    assert "PathEx.GlobalDataDir" in source
    assert "Path.IsPathRooted" in source
    assert "Path.GetInvalidFileNameChars" in source


def test_foundation_is_compiled_for_bot_and_wpf_temporary_projects():
    props = read("src/Bot/Directory.Build.props")
    for filename in (
        "IShopScopedPathProvider.cs",
        "ShopContext.cs",
        "ShopIdentityResolver.cs",
        "ShopKeyGenerator.cs",
        "ShopProfile.cs",
        "ShopProfileStore.cs",
        "ShopScopedPathProvider.cs",
    ):
        assert "ShopScope\\" + filename in props


def test_foundation_remains_credential_free_while_runtime_bridge_owns_storage_switch():
    foundation = "\n".join(
        read(path)
        for path in (
            "src/Bot/ShopScope/IShopScopedPathProvider.cs",
            "src/Bot/ShopScope/ShopContext.cs",
            "src/Bot/ShopScope/ShopIdentityResolver.cs",
            "src/Bot/ShopScope/ShopKeyGenerator.cs",
            "src/Bot/ShopScope/ShopProfile.cs",
            "src/Bot/ShopScope/ShopProfileStore.cs",
            "src/Bot/ShopScope/ShopScopedPathProvider.cs",
        )
    )
    path_ex = read("src/BotLib/Extensions/PathEx.cs")
    bridge = read("src/Bot/ShopScope/ShopScopedRuntimeBridge.cs")
    assert "ControlPlaneClientToken" not in foundation
    assert "ProtectedData" not in foundation
    assert "TrySaveParam" not in foundation
    assert "PathEx.GlobalDataDir" in foundation
    assert "LegacyDataRoot" in foundation
    assert "ScopedDataPathRouter.TryResolve" in path_ex
    assert "GetCompatibilityDataRoot" in bridge


def test_shop_context_exposes_one_canonical_shop_id_and_legacy_name_is_same_value():
    source = read("src/Bot/ShopScope/ShopContext.cs")
    assert "public string ShopId { get; private set; }" in source
    assert "public string ShopKey { get { return ShopId; } }" in source
    assert "ShopId = Require(shopId, nameof(shopId));" in source
    assert "the exact same value" in source
    assert "must never be treated as an authentication secret" in source


def test_control_plane_returns_canonical_shop_id_separately_from_access_credential():
    server = read("services/api-control-plane/bot_shop_authorization.py")
    resolve_key = server.split("def resolve_shop_access_key(", 1)[1].split(
        "def resolve_shop_identity(", 1
    )[0]
    resolve_identity = server.split("def resolve_shop_identity(", 1)[1].split(
        "def sync_legacy_binding(", 1
    )[0]
    assert '"shop_id": str(row["shop_identity_key"])' in resolve_key
    assert '"shop_key": str(row["shop_identity_key"])' in resolve_key
    assert '"shop_id": identity' in resolve_identity
    assert '"shop_key": identity' in resolve_identity
    assert "shop_key_hash TEXT PRIMARY KEY" in server
    assert "shop_identity_key TEXT NOT NULL UNIQUE" in server
    assert "runtime_client_id INTEGER NOT NULL UNIQUE" in server


def test_canonical_shop_identity_migration_contract_forbids_nickname_based_auto_merge():
    doc = read("docs/CANONICAL_SHOP_IDENTITY_CONTRACT.md")
    assert "A shop has exactly one permanent business identity" in doc
    assert "runtime_client_id" in doc
    assert "must never be shown to users" in doc
    assert "never merge on display name/nickname alone" in doc
    assert "rollback journal" in doc


def test_shop_settings_document_dual_writes_canonical_shop_id_and_legacy_alias():
    source = read("src/Bot/ShopScope/ShopScopedSettingsStore.cs")
    assert 'JsonProperty("shop_id")' in source
    assert 'JsonProperty("shop_key")' in source
    assert "ShopId = _shop.ShopId" in source
    assert "LegacyShopKey = _shop.ShopId" in source
    assert '"qianniu" + "-ai-bot|shop-settings|" + _shop.ShopId' in source
    assert "document.ShopId, _shop.ShopId" in source


def test_shop_profile_registry_rejects_conflicting_legacy_shop_key_alias():
    profile = text(ROOT / "src" / "Bot" / "ShopScope" / "ShopProfile.cs")
    store = text(ROOT / "src" / "Bot" / "ShopScope" / "ShopProfileStore.cs")
    assert 'JsonProperty("shop_id")' in profile
    assert 'JsonProperty("shop_key")' in profile
    assert "LegacyShopKey" in profile
    assert "Shop registry shop_id conflicts with legacy shop_key." in store
