from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def test_legacy_runtime_middleware_does_not_mutate_bindings_after_shop_authorization_registry_exists():
    source = (ROOT / "services/api-control-plane/bot_client_shop_binding.py").read_text(encoding="utf-8")
    start = source.index("async def enforce_runtime_shop_binding")
    end = source.index("def init_db", start)
    middleware = source[start:end]

    registry_branch = middleware.index('if getattr(bot_shop_authorization, "_cp", None) is not None:')
    legacy_branch = middleware.index("else:", registry_branch)
    sync_call = middleware.index("bot_shop_authorization.sync_legacy_binding", registry_branch)
    legacy_resolve = middleware.index("resolve_runtime_client_id", legacy_branch)
    legacy_refresh = middleware.index('ensure_binding(int(client["id"]), shop_id, False, "")', legacy_branch)

    assert registry_branch < sync_call < legacy_branch < legacy_resolve < legacy_refresh
    assert "ensure_binding" not in middleware[registry_branch:legacy_branch]
    assert "read-only" in middleware[registry_branch:legacy_branch]
    assert "must never create a new one" in middleware


def test_legacy_runtime_middleware_resolves_canonical_shop_id_header_and_rejects_conflicts():
    source = (ROOT / "services/api-control-plane/bot_client_shop_binding.py").read_text(encoding="utf-8")
    start = source.index("async def enforce_runtime_shop_binding")
    end = source.index("def init_db", start)
    middleware = source[start:end]

    assert "bot_shop_authorization.request_shop_id(request)" in middleware
    assert 'request.headers.get("x-shop-key")' not in middleware
    assert "sync_legacy_binding(int(client[\"id\"]), shop_id)" in middleware
    assert "except HTTPException as exc" in middleware


def test_runtime_shop_auth_verify_accepts_canonical_shop_id_header():
    source = (ROOT / "services/api-control-plane/bot_shop_authorization.py").read_text(encoding="utf-8")
    start = source.index('def runtime_verify_shop_key')
    end = source.index('@router.post("/api/admin/shops")', start)
    verify = source[start:end]

    assert "identity = request_shop_id(request)" in verify
    assert 'request.headers.get("x-shop-key")' not in verify
    assert 'identity != shop["shop_id"]' in verify


def test_conversation_knowledge_uses_canonical_shop_id_header_and_documents_legacy_body_alias():
    source = (ROOT / "services" / "api-control-plane" / "bot_web_conversation_knowledge.py").read_text(encoding="utf-8")
    assert "request_shop_id(request)" in source
    # Canonical request models normalize the legacy shop_key alias before route logic.
    assert "data.shop_id" in source
    assert "data.shop_key" not in source
    assert 'shop_key: str = Field(default="", max_length=64)' in source
    assert '"shop_id": data.shop_id, "shop_key": data.shop_id' in source


def test_admin_authorization_response_separates_shop_id_from_shop_access_key():
    source = (ROOT / "services" / "api-control-plane" / "bot_shop_authorization.py").read_text(encoding="utf-8")
    assert '"shop_id": str(row["shop_identity_key"])' in source
    assert '"shop_access_key": shop_access_key' in source
    assert '"shop_key": shop_access_key' in source
    assert "legacy response alias; same secret, one-time display only" in source
    assert '"shop_key": identity,  # compatibility alias; same canonical Shop ID' in source
