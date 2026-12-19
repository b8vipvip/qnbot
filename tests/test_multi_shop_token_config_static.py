from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_shop_tokens_are_dpapi_current_user_protected_and_shop_bound():
    source = read("src/Bot/ShopScope/ShopTokenStore.cs")
    assert "ProtectedData.Protect" in source
    assert "ProtectedData.Unprotect" in source
    assert "DataProtectionScope.CurrentUser" in source
    # Preserve the pre-rename entropy so existing encrypted token files remain decryptable.
    assert '"qianniu" + "-ai-bot|control-plane-token|" + _shop.ShopKey' in source
    assert 'Schema = "qnbot.shop-token"' in source
    assert 'JsonProperty("protected_token")' in source
    assert 'JsonProperty("fingerprint")' in source
    assert "Array.Clear" in source
    assert 'GetConfigPath(_shop, "control-plane-token.json")' in source
    assert 'JsonProperty("token")' not in source


def test_clearing_shop_token_removes_current_backup_and_temp_copies():
    source = read("src/Bot/ShopScope/ShopTokenStore.cs")
    assert "DeleteIfExists(_path);" in source
    assert 'DeleteIfExists(_path + ".bak")' in source
    assert 'Path.GetFileName(_path) + ".tmp-*"' in source
    assert "Directory.GetFiles(directory, pattern, SearchOption.TopDirectoryOnly)" in source
    assert "if (File.Exists(path)) File.Delete(path);" in source


def test_legacy_shop_token_migrates_to_program_store_without_deleting_old_identifier():
    connection = read("src/Bot/ShopScope/ShopControlPlaneConnectionStore.cs")
    legacy = read("src/Bot/ShopScope/ShopTokenStore.cs")
    global_store = read("src/Bot/ShopScope/ProgramTokenStore.cs")
    ui = read("src/Bot/Options/ShopBindingOptionsControl.cs")
    assert "GetLegacyGlobalToken" in connection
    assert "legacyGlobalToken" in connection
    assert "ProgramTokenStore.TryLoad" in connection
    assert "_tokens.TryLoad" in connection
    assert "ProgramTokenStore.Save(legacyToken)" in connection
    assert "LegacySchema" in legacy
    assert "PathName" in global_store
    assert "ProtectedData.Protect" in global_store
    assert "DataProtectionScope.CurrentUser" in global_store
    assert "ClearedMarkerPath" in global_store
    assert "IsExplicitlyCleared" in connection
    assert "ProgramTokenStore.IsExplicitlyCleared" in connection
    assert "_importLegacy.Visibility = Visibility.Collapsed" in ui
    assert "_manageToken.Visibility = Visibility.Collapsed" in ui


def test_control_plane_url_is_program_level_with_built_in_default_and_legacy_migration():
    connection = read("src/Bot/ShopScope/ShopControlPlaneConnectionStore.cs")
    config = read("src/Bot/App.config")
    assert 'DefaultUrlSettingKey = "BotControlPlaneDefaultUrl"' in connection
    assert 'ServerUrlEnvironmentKey = "QIANNIU_BOT_SERVER_URL"' in connection
    assert 'UrlOverrideKey = "ControlPlaneUrlOverride"' in connection
    assert "GetProgramServerUrl" in connection
    assert "SaveProgramServerUrl" in connection
    assert "TryNormalizeServerUrl" in connection
    assert "PersistentParams.GetParam2Key(UrlOverrideKey, LegacyScope" in connection
    assert "PersistentParams.GetParam2Key(UrlKey, LegacyScope" in connection
    assert connection.index("PersistentParams.GetParam2Key(UrlOverrideKey") < connection.index("Environment.GetEnvironmentVariable")
    assert connection.index("Environment.GetEnvironmentVariable") < connection.index("PersistentParams.GetParam2Key(UrlKey")
    assert "_settings.TryGetString(UrlKey" in connection  # one-time migration from PR #89
    assert "_settings.SetString(UrlKey" not in connection
    assert 'key="BotControlPlaneDefaultUrl"' in config
    assert 'value="https://qn.numbot.cn"' in config
    assert 'BuiltInDefaultServerUrl = "https://qn.numbot.cn"' in connection
    assert 'ObsoleteBuiltInHost = "botserver.mv3.cn"' in connection
    assert 'LegacyBuiltInHost = "aboter.mv3.cn"' in connection
    assert 'CurrentBuiltInHost = "qn.numbot.cn"' in connection


def test_shop_binding_page_moves_token_management_to_tray_and_keeps_shopkey_data_scope():
    ui = read("src/Bot/Options/ShopBindingOptionsControl.cs")
    sync = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    connection = read("src/Bot/ShopScope/ShopControlPlaneConnectionStore.cs")
    tray = read("src/Bot/AssistWindow/NotifyIcon/MenuCreator/HelpMenuCreator.cs")
    assert "托盘右键菜单【客户端设置】" in ui
    assert "本店 Bot 客户端令牌" not in ui
    assert "_manageToken.Visibility = Visibility.Collapsed" in ui
    assert "ProgramTokenStore.Save(token)" in connection
    assert "ProgramTokenStore.TryLoad" in connection
    assert "ShopKey 和店铺数据仍独立" in tray
    assert "一个客户端令牌可授权多个店铺" in tray
    assert "KnowledgeV2CloudSyncService.SyncNowAsync(_shop)" in ui
    assert "KnowledgeV2CloudSyncService.SetEnabledForShop" in ui
    assert "IsEnabledForShop" in sync

def test_portable_shop_export_excludes_tokens_and_imports_with_shopkey_rollback():
    source = read("src/Bot/Knowledge/ClientDataCloudBackupService.cs")
    assert 'PortableExportSchema = "qnbot.shop-data-export"' in source
    assert "ExportPortable(ShopContext shop, string destinationPath)" in source
    assert "ImportPortable(ShopContext shop, string sourcePath)" in source
    assert "ShouldExcludePortable(relative)" in source
    assert "IsSensitiveSettingName" in source
    assert "RemoveSensitiveJsonProperties" in source
    assert "control-plane-token.json" in source
    assert 'lower == "params.db"' in source
    assert "ProtectedData.Protect" in source
    assert "ProtectedData.Unprotect" in source
    assert "ReadPortableArchive(shop, archive)" in source
    assert "备份 ShopKey 与当前店铺不匹配" in source
    assert "ClearPortableFiles(shop)" in source
    assert "ReplaceValues(plan.Settings)" in source
    assert "RestoreProtectedPortableRollback" in source


def test_multi_shop_server_binding_keeps_shopkey_and_uses_separate_runtime_principals():
    server = read("services/api-control-plane/bot_client_shop_binding.py")
    assert "PRIMARY KEY(client_id, shop_key)" in server
    assert "runtime_client_id" in server
    assert "resolve_runtime_client_id" in server
    assert "client_shop_limit_reached" in server
    assert "max_shop_count" in server
    assert "_create_shop_runtime_principal" in server
    assert "INSERT OR IGNORE INTO bot_client_shop_binding" in server

def test_shop_ai_settings_payload_is_dpapi_protected_and_shop_key_bound():
    source = read("src/Bot/ShopScope/ShopScopedSettingsStore.cs")
    assert 'Schema = "qnbot.shop-settings"' in source
    assert 'GetConfigPath(_shop, "settings.json")' in source
    assert "ProtectedData.Protect" in source
    assert "ProtectedData.Unprotect" in source
    assert "DataProtectionScope.CurrentUser" in source
    # New metadata/schema is qnbot, but cryptographic entropy is a compatibility identity.
    assert '"qianniu" + "-ai-bot|shop-settings|" + _shop.ShopKey' in source
    assert 'JsonProperty("protected_values")' in source
    assert 'JsonProperty("values")' not in source
    assert "[JsonIgnore]" in source
    assert "document.ShopKey, _shop.ShopKey" in source
    assert "Array.Clear" in source
    assert "CrossProcessAtomicStateFile.WriteAllTextAtomic" in source
    assert 'path + ".bak"' in source
    assert "File.Copy(temp, path, true)" not in source
    assert "ConcurrentDictionary<string, Entry>" in source
    assert "Interlocked.Increment(ref entry.RefCount)" in source
    assert "ReleaseReference(shopKey, entry)" in source


def test_persistent_params_routes_scoped_reads_and_writes_before_global_db():
    source = read("src/BotLib/Db/Sqlite/PersistentParams.cs")
    router = read("src/BotLib/Db/Sqlite/ScopedParamRouter.cs")
    assert "ScopedParamRouter.TryWrite(masterKey, subKey" in source
    assert "ScopedParamRouter.TryRead(masterKey, subKey" in source
    assert "if (ScopedParamRouter.TryWrite(masterKey, subKey, value)) return;" in source
    assert "public delegate bool TryReadHandler" in router
    assert "public delegate bool TryWriteHandler" in router


def test_only_explicit_supported_legacy_scopes_are_shop_routed():
    source = read("src/Bot/ShopScope/ShopScopedParamBridge.cs")
    for scope in ("ai", "feature", "shop-cloud", "shop-runtime"):
        assert f'"{scope}"' in source
    assert '"ai-control-plane"' not in source
    assert "ShopSettingsScope.Current" in source
    assert "ShopScopedSettingsStore" in source


def test_settings_window_scopes_shop_load_and_save_without_process_global_shop_state():
    source = read("src/Bot/Options/WndOption.xaml.cs")
    scope = read("src/Bot/ShopScope/ShopSettingsScope.cs")
    assert "shopBinding = new ShopBindingOptionsControl(Seller);" in source
    assert "aiSettings = new CtlRobotOptions" not in source
    assert "RunInShopScope(delegate" in source
    assert "foreach (var options in _visitedOptions.ToList())" in source
    assert "using (ShopSettingsScope.Enter(_shop))" in source
    assert "AsyncLocal<ShopContext>" in scope
    assert "static ShopContext CurrentShop" not in scope


def test_buyer_reply_runtime_enters_shop_scope_at_the_single_handler_call():
    source = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    locator = read("src/Bot/ShopScope/ShopContextLocator.cs")
    assert "DispatchScopedAsync(burst, lease)" in source
    assert "ShopContextLocator.ResolveRuntimeByShopKey(burst.ShopKey)" in source
    assert "using (ShopSettingsScope.Enter(shop))" in source
    assert "shop_scope_unresolved" in source
    assert "LegacyAiConfigurationGate.WaitAsync" not in source
    assert "LegacyAiConfigurationGate.Release" not in source
    assert "await _handler(lease)" in source
    assert "ResolveRuntimeBySellerNick" in locator


def test_vision_model_selection_uses_exact_shopkey_and_never_global_fallback():
    source = read("src/Bot/ChromeNs/VisionMessageDecision.cs")
    assert "ResolveShopVisionEndpoints(shopKey)" in source
    assert "CanUseServerOcr(shopKey)" in source
    assert "ShopContextLocator.ResolveRuntimeByShopKey(shopKey)" in source
    assert "using (ShopSettingsScope.Enter(shop))" in source
    assert "AiEndpointStore.GetVisionEnabledEndpoints" in source
    assert "new AiEndpointConfig[0]" in source
    assert "fail-closed且不回退全局配置" in source
    assert "ResolveRuntimeBySellerNick" not in source
    assert "已跳过：无法确认图片所属店铺身份" in source


def test_recovered_buyer_messages_reenter_authoritative_shop_scope():
    source = read("src/Bot/ChromeNs/QN.MessageRecovery.cs")
    method = source[
        source.index("private Task ProcessRecoveredBuyerMessageAfterMissAsync"):
        source.index("\n        }\n\n", source.index("private Task ProcessRecoveredBuyerMessageAfterMissAsync")) + 11
    ]
    assert "shop = ShopContextLocator.ResolveRuntimeBySeller(this);" in method
    assert "shopKey = shop == null ? string.Empty : (shop.ShopKey ?? string.Empty).Trim();" in method
    assert "VisionMessageDecision.Decide(" in method
    assert "decision,\n                        shopKey" in method
    assert "ResponseProgressTracker.ObserveQuestion(sellerNick, buyerNick, displayQuestion, detectedAt, shopKey)" in method
    assert "ShopKey = shopKey" in method
    assert "if (shop == null || shopKey.Length == 0)" in method


def test_runtime_scope_does_not_add_a_second_reflection_handler_wrapper():
    props = read("src/Bot/Directory.Build.props")
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    assert "ShopScopedBuyerRuntimeService.cs" not in props
    assert "BindingFlags" not in coordinator
    assert "ShopScopedBuyerRuntimeService" not in coordinator


def test_unstable_nickname_binding_requires_explicit_confirmation_and_keeps_window():
    ui = read("src/Bot/Options/ShopBindingOptionsControl.cs")
    window = read("src/Bot/Options/WndOption.xaml.cs")
    assert "!_shop.HasStableSellerId" in ui
    assert "_allowNicknameFallback.IsChecked != true" in ui
    assert "当前千牛身份没有 TargetId" in ui
    assert "临时按规范化昵称绑定" in ui
    assert "窗口已保留，请修正后重试" in window



def test_web_console_selects_shopkey_and_scopes_settings_requests():
    server = read("services/api-control-plane/bot_web_console.py")
    html = read("services/api-control-plane/static/bot-web.html")
    js = read("services/api-control-plane/static/bot-web-v2.js")
    assert "def _web_shops" in server
    assert 'request.headers.get("x-shop-key")' in server
    assert "resolve_runtime_client_id" in server
    assert 'id="shopSelector"' in html
    assert '"X-Shop-Key":state.shopKey' in js
    assert "qianniuBotWebShopKey" in js

def test_ui_explains_global_client_token_and_independent_shopkey():
    ui = read("src/Bot/Options/ShopBindingOptionsControl.cs")
    assert "客户端服务端地址、客户端令牌、授权店铺列表及版本更新等通用设置" in ui
    assert "独立 ShopKey" in ui
    assert "知识库云同步、规则、消息状态和业务数据均独立隔离" in ui

def test_build_includes_shop_scope_and_botlib_router_sources():
    bot_props = read("src/Bot/Directory.Build.props")
    botlib_props = read("src/BotLib/Directory.Build.props")
    for filename in (
        "ShopContextLocator.cs",
        "ShopControlPlaneConnectionStore.cs",
        "ShopLegacyDataMigrationService.cs",
        "ShopScopedParamBridge.cs",
        "ShopScopedRuntimeBridge.cs",
        "ShopScopedSettingsStore.cs",
        "ShopScopedUiBridge.cs",
        "ShopSettingsScope.cs",
        "ShopTokenStore.cs",
        "ProgramTokenStore.cs",
        "ShopTokenBindingService.cs",
        "ShopBindingOptionsControl.cs",
    ):
        assert filename in bot_props
    for filename in ("ScopedParamRouter.cs", "ScopedDataPathRouter.cs", "ScopedLogRouter.cs"):
        assert filename in botlib_props


def test_web_cloud_and_backup_use_per_shop_connection_store_without_global_token():
    web = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    knowledge = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    backup = read("src/Bot/Knowledge/ClientDataCloudBackupService.cs")
    for source in (web, knowledge, backup):
        assert "ShopControlPlaneConnectionStore" in source
        assert "ControlPlaneClientToken" not in source
        assert '"ai-control-plane"' not in source
        assert "X-Shop-Key" in source


def test_rejected_shop_token_cannot_replace_previous_saved_credentials():
    source = read("src/Bot/Options/ShopBindingOptionsControl.cs")
    # Save must validate before touching DPAPI storage; an explicit HTTP response is
    # authoritative even if network-unreachable settings may still be staged offline.
    assert source.index("ValidateTokenBinding(candidate);") < source.index("_connection.SaveToken(candidate);")
    start = source.index("private bool ValidateTokenBinding(string candidate)")
    end = source.index("public void RestoreDefault()", start)
    validation = source[start:end]
    assert "if (result.Success) return true;" in validation
    assert "return ShopTokenBindingService.ClearDuplicateLocalTokenCopies(_shop, candidate);" in validation
    assert "return true; // Preserve the existing offline-staging behavior" in validation
    assert "if (result.Conflict)" in validation
    assert 'throw new InvalidOperationException(\n                    "服务端拒绝本店令牌，未保存新令牌：" + result.Error)' in validation
    assert "catch (InvalidOperationException)" in validation
    assert '令牌会先保存在本机，联网后自动再次校验' in validation
    assert '暂时无法验证令牌绑定：' not in validation


def test_runtime_connection_status_surfaces_explicit_unauthorized():
    source = read("src/Bot/ShopScope/ShopTokenBindingService.cs")
    segment = source[source.index("public static string GetStatusText"):source.index("public static string GetStatusToolTip")]
    assert "state.LastFailureUtc > state.LastSuccessUtc" in segment
    assert 'state.LastError.IndexOf("HTTP 401", StringComparison.OrdinalIgnoreCase)' in segment
    assert 'return "令牌已失效";' in segment
    assert segment.index('return "令牌已失效";') < segment.index('return "已连接";')



def test_tray_menu_exposes_global_server_and_token_management():
    menu = read("src/Bot/AssistWindow/NotifyIcon/MenuCreator/HelpMenuCreator.cs")
    store = read("src/Bot/ShopScope/ShopControlPlaneConnectionStore.cs")
    assert 'CreateItem("客户端设置", OnServerConfigClicked)' in menu
    assert "GetLegacyGlobalServerUrl()" in menu
    assert "GetProgramClientToken()" in menu
    assert "SaveProgramClientToken(token.Text)" in menu
    assert "TryNormalizeServerUrl" in menu
    assert "SaveProgramServerUrl" in menu
    assert '"/healthz"' in menu
    assert "ProgramTokenStore" in store

def test_shop_binding_reuses_the_exact_current_scope_when_available():
    ui = read("src/Bot/Options/ShopBindingOptionsControl.cs")
    init = ui[ui.index("public void InitUI(string seller)"):ui.index("public void Save(string seller)")]
    assert "ShopSettingsScope.Current" in init
    assert "scoped.ShopKey" in init
    assert "_shop = scoped;" in init
    assert init.index("_shop = scoped;") < init.index("ShopContextLocator.ResolveBySellerNick(_seller)")
    assert "authoritative" in init


def test_shopkey_is_used_for_settings_window_identity_without_overwriting_seller_nick():
    window = read("src/Bot/Options/WndOption.xaml.cs")
    show = window[window.index("internal static void MyShow(ShopContext shop"):window.index("public static void MyShow(string seller")]
    assert "Application.Current.Windows.OfType<WndOption>()" in show
    assert "x._shop.ShopKey" in show
    assert "FirstShow(wndOp.Seller" in show
    assert "ShowSameNickOneInstance<WndOption>" not in show
    ctor = window[window.index("private WndOption(ShopContext shop)"):window.index("private WndOption(string seller)")]
    assert "FindConnectedQnByShopKey(shop.ShopKey)" in ctor
    assert "liveSellerNick" in ctor


def test_shop_scoped_catalog_and_reply_preferences_do_not_re_resolve_shopkey_as_nickname():
    catalog = read("src/Bot/ChromeNs/ShopProductCatalogService.cs")
    resolver = catalog[catalog.index("private static ShopContext ResolveShopForSeller"):catalog.index("private static string CachePath")]
    assert "if (current != null && !string.IsNullOrWhiteSpace(current.ShopKey))" in resolver
    assert "return current;" in resolver
    reply = read("src/Bot/ChromeNs/ReplyModeService.cs")
    assert "ResolveCurrentOrBySellerNick(seller)" in reply
    assert "ShopSettingsScope.Current == null" in reply

def test_portable_import_preserves_local_sensitive_settings_and_nested_api_keys():
    source = read("src/Bot/Knowledge/ClientDataCloudBackupService.cs")
    assert "PreserveLocalSensitiveSettings(shop, plan)" in source
    assert "MergeSensitiveJsonProperties(imported, pair.Value)" in source
    assert "FindSensitiveMergeMatch(incomingItem, currentArray)" in source
    assert "!IsBotClientTokenSettingName(currentProperty.Name)" in source
    assert "IsBotClientTokenSettingName(pair.Key)" in source
    assert "当前设备已有 API Key/密码等敏感凭据" in read("src/Bot/Options/ShopBindingOptionsControl.cs")


def test_local_token_reset_uses_a_secret_preserving_dpapi_rollback():
    source = read("src/Bot/Knowledge/ClientDataCloudBackupService.cs")
    assert "localRollback: true" in source
    assert "ExportLocalRollbackSettings(shop)" in source
    assert "ClearLocalConfigurationFiles(shop)" in source
    assert "RestoreZip(shop, plain)" in source
    assert "ShouldExcludeLocalRollback(relative)" in source
    assert "DataProtectionScope.CurrentUser" in source
    assert "ClearPortableFiles(shop);" in source  # portable imports still preserve local credentials


def test_portable_import_honors_the_documented_128mb_single_file_limit():
    source = read("src/Bot/Knowledge/ClientDataCloudBackupService.cs")
    reader = source[source.index("private static byte[] ReadPortableEntry"):source.index("private static byte[] SanitizePortableJsonFile")]
    assert "total > MaxPortableSingleFileBytes" in reader
    assert "total > MaxSingleFileBytes" not in reader
    assert "超过128MB的文件" in reader


def test_portable_export_excludes_sensitive_directory_components_and_credential_formats():
    source = read("src/Bot/Knowledge/ClientDataCloudBackupService.cs")
    predicate = source[source.index("private static bool IsSensitiveSettingName"):source.index("private static bool ShouldExcludePortable")]
    filter_source = source[source.index("private static bool ShouldExcludePortable"):source.index("private static bool IsSafePortableRelativePath")]
    assert 'compact.Contains("cookie")' in predicate
    assert 'compact.Contains("bearer")' in predicate
    assert 'compact.Contains("jwt")' in predicate
    assert "parts.Any(IsSensitiveSettingName)" in filter_source
    assert 'string.Equals(extension, ".pem"' in filter_source
    assert 'string.Equals(extension, ".pfx"' in filter_source


def test_admin_shop_count_excludes_internal_runtime_alias_bindings():
    app = read("services/api-control-plane/app.py")
    admin = read("services/api-control-plane/bot_web_admin.py")
    assert "WHERE b.client_id=c.id AND b.is_runtime_alias=0) AS bound_shop_count" in app
    assert "WHERE b.client_id=c.id AND b.is_runtime_alias=0) AS bound_shop_count" in admin

def test_tray_token_dialog_lists_logged_in_shops_and_supports_safe_bind_unbind():
    ui = read("src/Bot/AssistWindow/NotifyIcon/MenuCreator/HelpMenuCreator.cs")
    tray = read("src/Bot/AssistWindow/NotifyIcon/WndNotifyIcon.xaml.cs")
    service = read("src/Bot/ShopScope/ShopBindingManagementService.cs")
    assert "本机已登记店铺（按 ShopKey 独立授权）" in ui
    assert "立即绑定" in ui
    assert "解除绑定" in ui
    assert "ShopTokenBindingService.ClaimAsync(shop, token.Trim(), false)" in ui
    assert "ShopBindingManagementService.UnbindAsync(shop, token)" in ui
    assert "ShopKey、本地数据、云端知识库或店铺配置" in ui
    assert "RefreshBoundSellerMenuAsync" in tray
    assert '"bound-shop:" + key' in tray
    assert "GetBoundShopKeysAsync" in service
    assert '"/api/runtime/v1/shop-binding/"' in service

def test_binding_management_routes_do_not_implicitly_bind_or_rebind_shop():
    server = read("services/api-control-plane/bot_client_shop_binding.py")
    middleware = server[
        server.index("async def enforce_runtime_shop_binding"):
        server.index("\n\ndef init_db")
    ]
    assert "path not in (CLAIM_PATH, LIST_PATH)" in middleware
    assert "not path.startswith(UNBIND_PREFIX)" in middleware
    assert 'LIST_PATH = "/api/runtime/v1/shop-binding"' in server
    assert 'UNBIND_PREFIX = "/api/runtime/v1/shop-binding/"' in server

def test_tray_binding_manager_lists_all_registered_shops_even_when_qianniu_is_logged_out():
    ui = read("src/Bot/AssistWindow/NotifyIcon/MenuCreator/HelpMenuCreator.cs")
    assert "本机已登记店铺（按 ShopKey 独立授权）" in ui
    assert "new ShopProfileStore(new ShopScopedPathProvider()).GetAll()" in ui
    assert "profile.ToContext()" in ui
    assert "Prefer the live runtime identity" in ui
    assert "shops[live.ShopKey] = live" in ui

def test_revoked_shop_history_blocks_silent_cross_token_takeover():
    server = read("services/api-control-plane/bot_client_shop_binding.py")
    assert "shop_rebound_after_unbind" in server
    assert "if prior and history:" in server
    assert "Never silently transfer the new" in server
