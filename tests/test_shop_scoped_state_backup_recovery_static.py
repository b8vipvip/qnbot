from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_shop_settings_loads_only_a_validated_backup_and_preserves_corrupt_primary():
    source = read("src/Bot/ShopScope/ShopScopedSettingsStore.cs")
    load = source.split("private SettingsDocument Load()", 1)[1].split("private SettingsDocument NewDocument()", 1)[0]
    assert 'File.Exists(_path + ".bak")' in load
    assert "ReadAndValidate(backupPath)" in load
    assert "Validate(document)" in load
    assert "DecryptValues(document.ProtectedValues)" in load
    assert "PromoteVerifiedBackup(backupPath)" in load
    assert '.corrupt-' in load
    assert "File.Copy(backupPath, temporary, false)" in load
    assert "File.Move(temporary, _path)" in load
    assert "DataProtectionScope.CurrentUser" in source


def test_shop_registry_loads_only_a_validated_backup_and_preserves_corrupt_primary():
    source = read("src/Bot/ShopScope/ShopProfileStore.cs")
    load = source.split("private ShopRegistryDocument LoadRegistry()", 1)[1].split("private static void ValidateRegistry", 1)[0]
    assert 'File.Exists(_paths.RegistryPath + ".bak")' in load
    assert "ReadAndValidateRegistry(backupPath)" in load
    assert "ValidateRegistry(registry)" in load
    assert "PromoteVerifiedRegistryBackup(backupPath)" in load
    assert '.corrupt-' in load
    assert "File.Copy(backupPath, temporary, false)" in load
    assert "File.Move(temporary, path)" in load


def test_token_backup_fallback_keeps_shop_and_current_user_dpapi_guards():
    source = read("src/Bot/ShopScope/ShopTokenStore.cs")
    assert "TryLoadFromPath(backupPath, out token, out backupError)" in source
    assert "DataProtectionScope.CurrentUser" in source
    assert '"qianniu" + "-ai-bot|control-plane-token|" + _shop.ShopKey' in source
    assert "document.Fingerprint, Fingerprint(token)" in source
