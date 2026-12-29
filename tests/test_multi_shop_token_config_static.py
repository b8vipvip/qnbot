from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_shop_auth_secret_is_dpapi_protected_and_stored_per_internal_shop_identity():
    source = read("src/Bot/ShopScope/ShopTokenStore.cs")
    assert "ProtectedData.Protect" in source
    assert "ProtectedData.Unprotect" in source
    assert "DataProtectionScope.CurrentUser" in source
    assert '"qianniu" + "-ai-bot|control-plane-token|" + _shop.ShopId' in source
    assert 'Schema = "qnbot.shop-token"' in source
    assert 'JsonProperty("protected_token")' in source
    assert 'GetConfigPath(_shop, "control-plane-token.json")' in source


def test_connection_store_never_falls_back_to_program_global_client_token():
    source = read("src/Bot/ShopScope/ShopControlPlaneConnectionStore.cs")
    block = source.split("public bool TryGetToken", 1)[1].split("public void SaveToken", 1)[0]
    assert "_tokens.TryLoad" in block
    assert "ProgramTokenStore" not in block
    assert "_shop.ShopId" not in block
    save = source.split("public void SaveToken", 1)[1].split("public void ClearToken", 1)[0]
    assert "_tokens.Save(token)" in save
    clear = source.split("public void ClearToken", 1)[1].split("public bool HasToken", 1)[0]
    assert "_tokens.Clear()" in clear
    assert "get { return _tokens.Exists; }" in source
    assert "return string.Empty;" in source


def test_shop_authorization_uses_server_issued_random_secret_and_keeps_legacy_identity_separate():
    server = read("services/api-control-plane/bot_shop_authorization.py")
    assert "shop_key_hash TEXT PRIMARY KEY" in server
    assert "shop_identity_key TEXT NOT NULL UNIQUE" in server
    assert "runtime_client_id INTEGER NOT NULL UNIQUE" in server
    assert 'shop_access_key = "qns_" + secrets.token_urlsafe(32)' in server
    assert 'shop_key = "qns_" + secrets.token_urlsafe(32)' not in server
    assert 'def _shop_access_key_hash(shop_access_key: str)' in server
    assert "hashlib.sha256" in server
    assert "resolve_shop_identity" in server
    assert "bot_shop_authorization_candidates" in server
    assert "bot_shop_authorization_migration_conflicts" in server
    assert "该店铺授权已停用或撤销" in server
    assert "服务端授权密钥只显示这一次" in server
    assert "legacy_client_token" in server
    assert "sync_legacy_binding" in server
    assert "旧版客户端令牌" not in server


def test_legacy_shop_ids_are_migrated_as_candidates_not_accepted_as_credentials():
    server = read("services/api-control-plane/bot_shop_authorization.py")
    migration = server.split("def init_db()", 1)[1].split("def resolve_shop_access_key", 1)[0]
    resolver = server.split("def resolve_shop_access_key", 1)[1].split("def resolve_shop_identity", 1)[0]
    assert "INSERT OR IGNORE INTO bot_shop_authorization_candidates" in migration
    assert "INSERT OR REPLACE INTO bot_shop_authorization_migration_conflicts" in migration
    assert "INSERT INTO bot_shop_authorizations" not in migration
    assert "shop_key_hash=?" in resolver
    assert "shop_identity_key" in resolver
    assert "shop_key" not in resolver or "shop_key_hash" in resolver
    assert "该 ShopKey 尚未在服务端授权" not in server


def test_public_registration_fails_closed_and_never_creates_shop_identity():
    server = read("services/api-control-plane/bot_shop_authorization.py")
    register = server.split('@router.post("/api/runtime/v1/shop-auth/register")', 1)[1].split(
        '@router.get("/api/runtime/v1/shop-auth/verify")', 1
    )[0]
    assert "status_code=403" in register
    assert "shop_enrollment_requires_admin_provisioning" in register
    assert "INSERT INTO bot_shop_authorization_candidates" not in register
    assert "INSERT INTO client_tokens" not in register
    assert "pending_admin_approval" not in register


def test_runtime_auth_uses_shopkey_bearer_and_checks_legacy_shop_identity():
    app = read("services/api-control-plane/app.py")
    auth = app.split("def require_client(request: Request)", 1)[1].split("def require_admin", 1)[0]
    assert auth.index("import bot_shop_authorization as shop_authorization") < auth.index(
        "shop_authorization.request_shop_id(request)"
    )
    assert "shop_authorization.request_shop_id(request)" in auth
    assert "credential = bearer_token(request)" in auth
    assert "resolve_shop_access_key(credential)" in auth
    assert 'client["shop_id"] != shop_identity' in auth
    assert "authenticate_client_token(credential)" in auth
    assert "sync_legacy_binding" in auth
    assert "缺少店铺授权凭据（ShopAccessKey）" in auth


def test_streaming_and_wecom_runtime_paths_share_the_shopkey_auth_boundary():
    streaming = read("services/api-control-plane/runtime_streaming_guard.py")
    wecom = read("services/api-control-plane/wecom_bridge.py")
    settings = read("services/api-control-plane/wecom_settings.py")
    assert "control_plane.require_client(request)" in streaming
    assert "bot_web_console._runtime_client(request)" in wecom
    assert "bot_web_console._runtime_client(request)" in settings
    assert "authenticate_client_token(token)" not in streaming


def test_admin_shop_authorization_api_lists_issues_and_revokes_one_key_per_shop():
    server = read("services/api-control-plane/bot_shop_authorization.py")
    assert '@router.get("/api/admin/shops")' in server
    assert '@router.post("/api/admin/shops")' in server
    assert '@router.post("/api/admin/shops/{runtime_client_id}/toggle")' in server
    assert '@router.post("/api/admin/shops/{runtime_client_id}/rotate")' in server
    assert "shop_identity_key: str" in server
    assert "runtime_client_id INTEGER NOT NULL UNIQUE" in server
    assert "data_preserved" in server
    app = read("services/api-control-plane/app.py")
    assert "独立客户端令牌已取消" in app


def test_bootstrap_initializes_shop_authorization_after_legacy_binding_schema():
    bootstrap = read("services/api-control-plane/bootstrap.py")
    assert "import bot_shop_authorization" in bootstrap
    assert "bot_client_shop_binding.init_db()" in bootstrap
    assert "bot_shop_authorization.init_db()" in bootstrap
    assert bootstrap.index("bot_client_shop_binding.init_db()") < bootstrap.index("bot_shop_authorization.init_db()")


def test_windows_shop_settings_uses_trusted_admin_enrollment_without_public_claim():
    ui = read("src/Bot/Options/ShopBindingOptionsControl.cs")
    binding = read("src/Bot/ShopScope/ShopTokenBindingService.cs")
    assert 'MakeButton("管理本店授权密钥"' in ui
    assert "ManageToken_Click" in ui
    assert "客户端不会向服务端提交可伪造的身份认领请求" in ui
    assert "需要管理员登记店铺" in ui
    assert "RegisterPendingShopAsync(_shop)" not in ui
    assert "RegisterPendingShopAsync(_shop)" not in ui
    assert "授权密钥验证成功并已保存" in ui
    assert "原有配置、知识库、规则、订单和历史数据全部保留" in ui
    assert "/api/runtime/v1/shop-auth/verify" in binding
    assert 'new AuthenticationHeaderValue("Bearer", token)' in binding
    assert '"X-Shop-Key", shopId' in binding


def test_shop_without_stable_seller_id_requires_explicit_nickname_binding_confirmation():
    ui = read("src/Bot/Options/ShopBindingOptionsControl.cs")
    assert "!_shop.HasStableSellerId" in ui
    assert "_allowNicknameFallback.IsChecked != true" in ui
    assert "临时按规范化昵称绑定" in ui
    assert "窗口已保留，请修正后重试" in ui


def test_tray_client_configuration_is_first_level_and_contains_server_and_shop_management():
    tray = read("src/Bot/AssistWindow/NotifyIcon/MenuCreator/HelpMenuCreator.cs")
    store = read("src/Bot/ShopScope/ShopControlPlaneConnectionStore.cs")
    assert 'CreateItem("客户端配置")' in tray
    assert 'CreateItem("服务端配置", OnServerConfigClicked)' in tray
    assert 'CreateItem("店铺管理", OnShopManagementClicked)' in tray
    assert 'notifyIcon.InsertItem(0, clientConfig)' in tray
    assert 'dialog.Text = "Bot 服务端配置"' in tray
    assert "店铺授权由各店铺专属授权密钥独立完成" in tray
    assert "GetProgramClientToken()" not in tray
    assert "SaveProgramClientToken(token.Text)" not in tray
    assert "GetProgramClientToken" in store
    assert "return string.Empty;" in store


def test_tray_shop_manager_lists_logged_in_shops_and_verifies_shopkey_before_dpapi_save():
    tray = read("src/Bot/AssistWindow/NotifyIcon/MenuCreator/HelpMenuCreator.cs")
    assert "QN.QNSet" in tray
    assert "ShopContextLocator.ResolveRuntimeBySeller(qn)" in tray
    assert "ShopTokenBindingService.ClaimAsync(row.Shop, shopAccessKey.Trim(), false)" in tray
    assert "SaveToken(shopAccessKey.Trim())" in tray
    assert "ShopBindingManagementService.UnbindAsync(row.Shop)" in tray
    assert "Clipboard.SetText(row.Shop.ShopId)" in tray
    assert "不会停用服务端授权，也不会删除店铺数据" in tray


def test_shop_binding_manager_verifies_each_local_shop_independently():
    service = read("src/Bot/ShopScope/ShopBindingManagementService.cs")
    assert "new ShopProfileStore(paths).GetAll()" in service
    assert "ShopTokenBindingService.ClaimAsync(shop, key, false)" in service
    assert "ClearToken()" in service
    assert "bot_client_shop_binding" not in service


def test_web_console_login_uses_shopkey_and_session_is_scoped_to_one_shop():
    service = read("services/api-control-plane/bot_web_console.py")
    login = service.split('@router.post("/api/bot-web/login")', 1)[1].split('@router.post("/api/bot-web/logout")', 1)[0]
    web_client = service.split("def _web_client(request: Request)", 1)[1].split("@router", 1)[0]
    assert "resolve_shop_access_key(shop_access_key)" in login
    assert 'request.session["bot_web_client_id"]' in login
    assert "resolve_shop_identity(shop_identity)" in web_client
    assert "当前店铺与 Web 登录授权不一致" in web_client
    script = read("services/api-control-plane/static/bot-web-v2.js")
    page = read("services/api-control-plane/static/bot-web.html")
    assert "qianniuBotWebShopCredential" in script
    assert "使用服务端分配给当前店铺的 ShopAccessKey 登录" in page
    assert "qns_..." in page


def test_global_ai_endpoint_export_never_contains_shopkey_credentials():
    portability = read("src/Bot/Options/CtlRobotOptions.ControlPlane.Portability.cs")
    config = read("src/Bot/Options/CtlRobotOptions.ControlPlane.cs")
    assert '["clientToken"]' not in portability
    assert 'obj["clientToken"]' not in portability
    assert "ShopAccessKey 不包含在导出文件中" in portability
    assert "ShopSettingsScope.Current" in config
    assert "endpoint.ApiKey = string.Empty;" in config
    assert "SaveControlPlaneValue(ControlPlaneTokenKey" not in config


def test_recharge_and_manual_recharge_use_current_shop_credentials():
    recharge = read("src/Bot/ChromeNs/RechargeStatusAutoQueryService.cs")
    manual = read("src/Bot/ChromeNs/ManualRechargeAssistantService.cs")
    assert "ReadConnection(shop, out serverUrl, out token)" in recharge
    assert 'request.Headers.TryAddWithoutValidation("X-Shop-Key", shop.ShopId)' in recharge
    assert "new ShopProfileStore(new ShopScopedPathProvider()).GetAll()" in recharge
    assert "ShopSettingsScope.Current" in manual
    assert 'request.Headers.TryAddWithoutValidation("X-Shop-Key", activeShop.ShopId)' in manual
    assert "ControlPlaneClientToken" not in recharge
    assert "ControlPlaneClientToken" not in manual


def test_shop_manager_surfaces_distinct_shopkey_authorization_failures_per_shop():
    service = read("src/Bot/ShopScope/ShopBindingManagementService.cs")
    tray = read("src/Bot/AssistWindow/NotifyIcon/MenuCreator/HelpMenuCreator.cs")

    assert "GetShopAuthorizationStatusesAsync" in service
    assert "旧令牌已退役，需更新" in service
    assert "服务端授权密钥无效或未登记" in service
    assert "授权密钥与店铺身份不匹配" in service
    assert "服务端授权已停用" in service
    assert "ApplyAuthorizationStatuses(rows, statuses)" in tray
    assert "row.AuthorizationDetail" in tray
    assert "服务端授权状态" in tray
    assert "该店铺专属的新授权密钥" in tray
    assert "服务端店铺授权中使用此 ShopId 登记" in tray


def test_shop_authorization_status_does_not_fallback_to_other_shop_credentials():
    service = read("src/Bot/ShopScope/ShopBindingManagementService.cs")
    assert "new ShopControlPlaneConnectionStore(shop, paths)" in service
    assert "connection.TryGetToken(out key, out error)" in service
    assert "ShopTokenBindingService.ClaimAsync(shop, key, false)" in service
    assert "GetAll()" in service
    assert "GetProgramClientToken" not in service
    assert "tokenOverride" in service  # compatibility signature only; never used as a credential


def test_stable_shopkey_403_is_backed_off_per_shop_and_visible_in_status():
    source = read("src/Bot/ShopScope/ShopTokenBindingService.cs")
    assert "private static bool IsAuthorizationFailure(string error)" in source
    assert 'IndexOf("HTTP 401"' in source
    assert 'IndexOf("HTTP 403"' in source
    assert "if (IsAuthorizationFailure(error))" in source
    assert "UnauthorizedBackoffUntil[shop.ShopId]" in source
    assert 'return "店铺授权未通过";' in source
    assert "ResetFailure(_shop)" in read("src/Bot/ShopScope/ShopControlPlaneConnectionStore.cs")


def test_tray_shop_manager_can_open_detailed_per_shop_authorization_error():
    tray = read("src/Bot/AssistWindow/NotifyIcon/MenuCreator/HelpMenuCreator.cs")
    assert "grid.CellDoubleClick" in tray
    assert "本店授权密钥诊断" in tray
    assert "row.AuthorizationDetail" in tray
    assert "原有本机凭据未修改" in tray


def test_shop_identity_and_access_key_are_visibly_distinguished():
    ui = read("src/Bot/Options/ShopBindingOptionsControl.cs")
    tray = read("src/Bot/AssistWindow/NotifyIcon/MenuCreator/HelpMenuCreator.cs")
    context = read("src/Bot/ShopScope/ShopContext.cs")
    assert "\\nShopId：" in ui
    assert "管理本店授权密钥" in ui
    assert 'Content = "显示授权密钥"' in ui
    assert 'Content = "保存授权密钥"' in ui
    assert 'Content = "清除授权密钥"' in ui
    assert "ShopAccessKey" in ui
    assert "复制身份 ID" in tray
    assert "qns_ 开头" in tray
    assert "public string ShopId" in context
    assert "public string ShopKey { get { return ShopId; } }" in context


def test_shop_token_authority_uses_canonical_shop_id_for_state_and_keeps_wire_header_compatible():
    source = read("src/Bot/ShopScope/ShopTokenBindingService.cs")
    assert "States.GetOrAdd(shop.ShopId" in source
    assert "UnauthorizedBackoffUntil[shop.ShopId]" in source
    assert "PromptedAt.TryGetValue(shop.ShopId" in source
    assert "string.Equals(ambient.ShopId, expectedShop.ShopId" in source
    assert 'request.Headers.TryAddWithoutValidation("X-Shop-Key", shopId)' in source
    assert "the non-secret ShopId" in source
    assert "Bearer remains the sole authorization secret" in source
    assert 'detail.Value<string>("bound_shop_id")' in source
    assert 'detail.Value<string>("bound_shop_key")' in source
    assert "public string BoundShopId" in source
    assert "public string BoundShopKey" in source


def test_runtime_auth_compares_bearer_resolved_canonical_shop_id():
    source = read("services/api-control-plane/app.py")
    assert 'client["shop_id"] != shop_identity' in source
    assert 'client["shop_key"] != shop_identity' not in source


def test_runtime_auth_prefers_versioned_shop_id_header_with_legacy_fallback():
    auth = read("services/api-control-plane/app.py")
    assert "shop_authorization.request_shop_id(request)" in auth
    helper = read("services/api-control-plane/bot_shop_authorization.py")
    assert 'request.headers.get("x-shop-id")' in helper
    assert 'request.headers.get("x-shop-key")' in helper
    assert "canonical != legacy" in helper


def test_shop_binding_settings_labels_canonical_identity_and_secret_separately():
    source = read("src/Bot/Options/ShopBindingOptionsControl.cs")
    assert '"\\nShopId：" + shop.ShopId' in source
    assert 'Title = "管理本店 ShopAccessKey"' in source
    assert 'ShopAccessKey 仅保存在当前店铺的 DPAPI 加密文件中' in source
    assert '内部身份 ID' not in source
    assert '生成 qns_ 开头的新 ShopKey' not in source


def test_shop_authorization_status_uses_shop_id_and_classifies_current_server_errors():
    source = read("src/Bot/ShopScope/ShopBindingManagementService.cs")
    assert "public string ShopId { get; set; }" in source
    assert "public string ShopKey" in source
    assert "GetBoundShopIdsAsync" in source
    assert "return GetBoundShopIdsAsync(ignored, tokenOverride)" in source
    assert 'detail.IndexOf("ShopAccessKey 不存在或未授权"' in source
    assert 'detail.IndexOf("ShopId 与当前店铺身份不匹配"' in source
    assert 'detail.IndexOf("ShopKey 不存在或未授权"' in source


def test_tray_authorization_status_uses_canonical_shop_ids():
    tray = read("src/Bot/AssistWindow/NotifyIcon/WndNotifyIcon.xaml.cs")
    menu = read("src/Bot/AssistWindow/NotifyIcon/MenuCreator/HelpMenuCreator.cs")
    assert "GetBoundShopIdsAsync" in tray
    assert "x.ShopId, x => x" in tray
    assert "contexts.Any(x => string.Equals(x.ShopId, shop.ShopId" in tray
    assert "x.ShopId" in menu
    assert "row.Shop.ShopId" in menu


def test_shop_token_document_rejects_conflicting_shop_id_and_legacy_shop_key():
    source = read("src/Bot/ShopScope/ShopTokenStore.cs")
    assert 'JsonProperty("shop_id")' in source
    assert 'JsonProperty("shop_key")' in source
    assert "LegacyShopKey" in source
    assert "NormalizeDocumentShopId(document)" in source
    assert "return false;" in source


def test_control_plane_status_distinguishes_local_shop_access_key_presence_from_server_authorization():
    source = read("src/Bot/ShopScope/ShopTokenBindingService.cs")
    assert 'return "未配置本店 ShopAccessKey";' in source
    assert '"\\n店铺身份 ID（ShopId）：" + shop.ShopId' in source
    assert '"\\n本机 ShopAccessKey：" + (connection.HasToken ? "已配置（尚需服务端验证）" : "未配置")' in source
    assert '"\\n服务端授权状态：" + serverStatus' in source
    assert '"\\nToken：" + (connection.HasToken ? "已绑定" : "未绑定")' not in source


def test_legacy_token_fallback_matches_only_the_unknown_shop_access_key_error():
    for path in (
        "services/api-control-plane/app.py",
        "services/api-control-plane/bot_web_console.py",
    ):
        source = read(path)
        assert 'if auth_error.detail != "ShopAccessKey 不存在或未授权":' in source
        assert 'if auth_error.detail != "店铺授权 ShopAccessKey 不存在或未授权":' not in source


def test_windows_shop_auth_verification_prefers_canonical_auth_scheme_with_legacy_mode_fallback():
    binding = read("src/Bot/ShopScope/ShopTokenBindingService.cs")
    ui = read("src/Bot/Options/ShopBindingOptionsControl.cs")
    assert "public string AuthScheme { get; set; }" in binding
    assert 'shopPayload.Value<string>("auth_scheme")' in binding
    assert 'shopPayload.Value<string>("auth_mode")' in binding
    assert 'string.Equals(authMode, "shop_key"' in binding
    assert 'authScheme = "shop_access_key"' in binding
    assert 'authScheme = "shop_web_session"' in binding
    assert 'AuthScheme = authScheme' in binding
    assert "_lastCredentialAuthScheme" in ui
    assert 'string.Equals(_lastCredentialAuthScheme, "legacy_client_token"' in ui
    assert "_lastCredentialAuthMode" not in ui


def test_windows_shop_settings_separates_local_credential_presence_from_server_authorization_status():
    ui = read("src/Bot/Options/ShopBindingOptionsControl.cs")
    assert '"本机凭据：未配置本店 ShopAccessKey"' in ui
    assert '"本机凭据：已保存 ShopAccessKey｜指纹 "' in ui
    assert 'ShopTokenBindingService.GetStatusText(_shop)' in ui
    assert '"服务端授权状态：" + serverStatus' in ui
    assert '"。本机已保存凭据不代表服务端已授权；以服务端验证结果为准。"' in ui


def test_shop_auth_verify_requires_response_identity_to_match_local_shop_id():
    binding = read("src/Bot/ShopScope/ShopTokenBindingService.cs")
    claim = binding.split("public static async Task<ShopTokenBindingClaimResult> ClaimAsync", 1)[1].split(
        "public static void QueueConflictPrompt", 1
    )[0]
    assert 'shopPayload.Value<string>("shop_id")' in claim
    assert 'shopPayload.Value<string>("shop_key")' in claim
    assert "verifiedShopId, shopId, StringComparison.Ordinal" in claim
    assert "服务端验证响应中的 ShopId 缺失或与当前店铺不匹配" in claim
    assert claim.index("verifiedShopId, shopId") < claim.index("ReportSuccess(shop)")
    assert "ReportFailure(shop, identityError)" in claim
    assert "Success = false" in claim
