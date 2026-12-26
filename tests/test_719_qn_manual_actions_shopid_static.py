from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_persisted_draft_resume_resolves_exact_shop_id_before_rpa():
    source = read("src/Bot/ChromeNs/QN.cs")
    method = source.split("internal async Task SweepPersistedDraftAsync(", 1)[1].split(
        "private QN FindAuthoritativeShopSendOwner(", 1
    )[0]
    assert "ResolveRuntimeByShopId(row.ShopKey)" in method
    assert "using (ShopSettingsScope.Enter(shop))" in method
    assert "FindAuthoritativeShopSendOwner(row.ShopKey)" in method
    assert "ResumePersistedDraftAsync(row" in method


def test_qn_send_owner_uses_shop_id_lookup_and_authoritative_session_validation():
    source = read("src/Bot/ChromeNs/QN.cs")
    method = source.split("private QN FindAuthoritativeShopSendOwner(", 1)[1].split(
        "private bool IsCurrentShopScopeValidForSend", 1
    )[0]
    assert "FindConnectedQnByShopId(expectedShopKey)" in method
    assert "server.IsAuthoritativeShopSession(expectedShopKey, client.SessionId)" in method
    assert "client.IsShopIdentityRetired" in method


def test_manual_resend_and_edit_resolve_original_card_shop_id():
    source = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.xaml.cs")
    assert "ResolveRuntimeByShopId(e.ShopKey)" in source
    assert "FindConnectedQnByShopId(e.ShopKey)" in source
    assert "using (ShopSettingsScope.Enter(shop))" in source
    assert "ResolveRuntimeByShopKey(e.ShopKey)" not in source
