from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def test_store_rule_cloud_apply_compares_client_normalized_payload_before_backup():
    source = (ROOT / "src" / "Bot" / "Knowledge" / "StoreRuleCloudSyncService.cs").read_text(
        encoding="utf-8-sig"
    )
    assert "cloudProfile.ToObject<StorePromptProfile>()" in source
    assert "StorePromptProfileService.BuildCloudPayload(" in source
    assert "JToken.DeepEquals(localProfile, normalizedCloudProfile)" in source
    assert "StorePromptProfileService.ApplyCloudPayload(normalizedCloudProfile)" in source
    assert "StorePromptProfileService.ApplyCloudPayload(cloudProfile)" not in source
    assert "eight-second poll" in source


def test_store_rule_server_canonicalizes_the_same_scope_aliases_as_windows_client():
    source = (ROOT / "services" / "api-control-plane" / "store_rule_sync.py").read_text(
        encoding="utf-8"
    )
    assert 'if scope in ("vision", "image", "visual")' in source
    assert 'if scope in ("text", "chat")' in source
    assert 'return "both"' in source
    assert "def _normalize_merge_profile" in source
    assert "canonical = _normalize_merge_profile(profile)" in source
    assert "hashlib.sha256(_json(canonical).encode(\"utf-8\")).hexdigest()" in source
