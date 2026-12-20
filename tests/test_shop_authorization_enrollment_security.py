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
