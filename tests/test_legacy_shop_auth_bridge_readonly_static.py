from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def test_legacy_runtime_middleware_does_not_mutate_bindings_after_shop_authorization_registry_exists():
    source = (ROOT / "services/api-control-plane/bot_client_shop_binding.py").read_text(encoding="utf-8")
    start = source.index("async def enforce_runtime_shop_binding")
    end = source.index("\ndef init_db", start)
    middleware = source[start:end]

    registry_branch = middleware.index('if getattr(shop_authorization, "_cp", None) is not None:')
    legacy_branch = middleware.index("else:", registry_branch)
    sync_call = middleware.index("shop_authorization.sync_legacy_binding", registry_branch)
    legacy_resolve = middleware.index("resolve_runtime_client_id", legacy_branch)
    legacy_refresh = middleware.index('ensure_binding(int(client["id"]), shop_key, False, "")', legacy_branch)

    assert registry_branch < sync_call < legacy_branch < legacy_resolve < legacy_refresh
    assert "ensure_binding" not in middleware[registry_branch:legacy_branch]
    assert "read-only" in middleware[registry_branch:legacy_branch]
    assert "must never create a new one" in middleware


def test_legacy_runtime_middleware_resolves_canonical_shop_id_header_and_rejects_conflicts():
    source = (ROOT / "services/api-control-plane/bot_client_shop_binding.py").read_text(encoding="utf-8")
    start = source.index("async def enforce_runtime_shop_binding")
    end = source.index("\\ndef init_db", start)
    middleware = source[start:end]

    assert "bot_shop_authorization.request_shop_id(request)" in middleware
    assert "request.headers.get(\"x-shop-key\")" not in middleware
    assert "X-Shop-Id" not in middleware  # the shared parser owns header precedence and conflict handling
    assert "sync_legacy_binding(int(client[\"id\"]), shop_id)" in middleware
    assert "except HTTPException as exc" in middleware
