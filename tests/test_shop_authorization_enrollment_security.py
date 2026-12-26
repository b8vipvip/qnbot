from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "services" / "api-control-plane" / "bot_shop_authorization.py"


def test_public_enrollment_cannot_claim_or_create_shop_identity():
    source = SOURCE.read_text(encoding="utf-8")
    route = source.split('@router.post("/api/runtime/v1/shop-auth/register")', 1)[1].split(
        '@router.get("/api/runtime/v1/shop-auth/verify")', 1
    )[0]
    assert 'status_code=403' in route
    assert '"shop_enrollment_requires_admin_provisioning"' in route
    assert "INSERT INTO bot_shop_authorization_candidates" not in route
    assert "INSERT INTO client_tokens" not in route


def test_first_shop_principal_is_created_only_inside_admin_authorized_provisioning():
    source = SOURCE.read_text(encoding="utf-8")
    route = source.split('@router.post("/api/admin/shops")', 1)[1].split(
        '@router.get("/api/admin/shops")', 1
    )[0]
    assert "Depends(_admin)" in route
    assert "BEGIN IMMEDIATE" in route
    assert "INSERT INTO client_tokens" in route
    assert "INSERT INTO bot_shop_authorization_candidates" in route
    assert "INSERT INTO bot_shop_authorizations" in route


def test_shop_enrollment_identity_is_not_treated_as_ownership_proof():
    source = SOURCE.read_text(encoding="utf-8")
    route = source.split('@router.post("/api/runtime/v1/shop-auth/register")', 1)[1].split(
        '@router.get("/api/runtime/v1/shop-auth/verify")', 1
    )[0]
    assert "shop_enrollment_requires_admin_provisioning" in route
    assert "X-Shop-Key" not in route
    assert "shop_identity_key" not in route


def test_web_session_is_bound_to_shopkey_auth_version_and_rejected_after_rotation():
    console = (ROOT / "services" / "api-control-plane" / "bot_web_console.py").read_text(encoding="utf-8")
    login = console.split('@router.post("/api/bot-web/login")', 1)[1].split(
        '@router.post("/api/bot-web/logout")', 1
    )[0]
    guard = console.split("def _web_client(request: Request)", 1)[1].split(
        "def _settings_for", 1
    )[0]
    assert 'request.session["bot_web_auth_version"]' in login
    assert 'request.session.pop("bot_web_auth_version", None)' in console
    assert 'request.session.get("bot_web_auth_version")' in guard
    assert 'client.get("auth_version")' in guard
    assert "本店 ShopAccessKey 已更新，请使用新 ShopAccessKey 重新登录" in guard


def test_shopkey_rotation_and_toggle_increment_auth_version():
    source = SOURCE.read_text(encoding="utf-8")
    rotate = source.split('@router.post("/api/admin/shops/{runtime_client_id}/rotate")', 1)[1].split(
        '@router.post("/api/admin/shops/{runtime_client_id}/toggle")', 1
    )[0]
    toggle = source.split('@router.post("/api/admin/shops/{runtime_client_id}/toggle")', 1)[1]
    assert "auth_version=auth_version+1" in rotate
    assert "auth_version=auth_version+1" in toggle

def test_shop_identity_audit_is_scoped_read_only_and_survives_missing_candidate():
    source = SOURCE.read_text(encoding="utf-8")
    route = source.split('@router.get("/api/admin/shops/identity-audit")', 1)[1].split(
        '@router.post("/api/admin/shops', 1
    )[0]
    assert 'canonical = (shop_id or "").strip()' in route
    assert 'legacy = (shop_identity_key or "").strip()' in route
    assert 'requested = canonical or legacy' in route
    assert 'shop_id 与旧 shop_identity_key 店铺身份不一致' in route
    assert "status_code=422" in route
    assert "status_code=404" in route
    assert "FROM bot_shop_authorizations a" in route
    assert "WHERE a.shop_identity_key=?" in route
    assert '"read_only": True' in route
    assert '"mutated": False' in route
    assert "INSERT " not in route
    assert "UPDATE " not in route
    assert "DELETE " not in route
