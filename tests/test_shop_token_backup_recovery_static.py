from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
TOKEN_STORE = ROOT / "src" / "Bot" / "ShopScope" / "ShopTokenStore.cs"


def test_token_store_falls_back_to_atomic_backup_without_changing_dpapi_identity():
    source = TOKEN_STORE.read_text(encoding="utf-8-sig")
    assert 'File.Exists(_path) || File.Exists(_path + ".bak")' in source
    assert 'TryLoadFromPath(_path, out token, out primaryError)' in source
    assert 'TryLoadFromPath(backupPath, out token, out backupError)' in source
    assert 'ProtectedData.Unprotect' in source
    assert 'DataProtectionScope.CurrentUser' in source
    assert '"qianniu" + "-ai-bot|control-plane-token|" + _shop.ShopKey' in source
    assert 'Log.ErrorWithMaxCount(' in source
    assert '已安全回退到 .bak' in source


def test_token_fingerprint_can_identify_a_recoverable_backup():
    source = TOKEN_STORE.read_text(encoding="utf-8-sig")
    method = source.split("public string GetFingerprint()", 1)[1].split("public void Clear()", 1)[0]
    assert 'new[] { _path, _path + ".bak" }' in method
    assert "Validate(document)" in method
    assert "document.Fingerprint" in method


def test_token_clear_removes_primary_and_backup_together():
    source = TOKEN_STORE.read_text(encoding="utf-8-sig")
    clear = source.split("public void Clear()", 1)[1].split("public static string Fingerprint", 1)[0]
    assert "DeleteIfExists(_path);" in clear
    assert 'DeleteIfExists(_path + ".bak")' in clear
