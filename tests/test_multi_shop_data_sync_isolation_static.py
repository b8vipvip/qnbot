from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_legacy_datadir_is_ambiently_redirected_but_global_source_is_explicit():
    path_ex = read("src/BotLib/Extensions/PathEx.cs")
    router = read("src/BotLib/Extensions/ScopedDataPathRouter.cs")
    bridge = read("src/Bot/ShopScope/ShopScopedRuntimeBridge.cs")
    assert "public static string GlobalDataDir" in path_ex
    assert "ScopedDataPathRouter.TryResolve" in path_ex
    assert "PathEx.GlobalDataDir" in read("src/Bot/ShopScope/ShopScopedPathProvider.cs")
    assert "GetCompatibilityDataRoot" in bridge
    assert "ShopSettingsScope.Current" in bridge
    assert "TryResolveHandler" in router


def test_feature_cloud_and_runtime_settings_are_shop_encrypted():
    bridge = read("src/Bot/ShopScope/ShopScopedParamBridge.cs")
    settings = read("src/Bot/ShopScope/ShopScopedSettingsStore.cs")
    for scope in ("ai", "feature", "shop-cloud", "shop-runtime"):
        assert f'"{scope}"' in bridge
    assert "ProtectedData.Protect" in settings
    assert "ProtectedData.Unprotect" in settings
    # Repository rename must not change DPAPI entropy or existing encrypted settings become unreadable.
    assert '"qianniu" + "-ai-bot|shop-settings|" + _shop.ShopId' in settings
    assert 'Schema = "qnbot.shop-settings"' in settings
    assert "ExportValues" in settings
    assert "ReplaceValues" in settings


def test_bot_and_auto_reply_switches_are_shop_runtime_state():
    source = read("src/Bot/StartUp/Params.cs")
    assert 'RuntimeScope = "shop-runtime"' in source
    assert "ShopSettingsScope.Current" in source
    assert 'TrySaveParam2Key("BotEnabled", RuntimeScope' in source
    assert 'TrySaveParam2Key("IsAutoReply", RuntimeScope' in source


def test_business_and_handoff_policies_use_shop_rule_paths_and_path_keyed_caches():
    business = read("src/Bot/ChromeNs/BusinessPolicyProfileService.cs")
    handoff = read("src/Bot/ChromeNs/HandoffRuleRemoteConfigService.cs")
    for source in (business, handoff):
        assert "Paths.GetRulesRoot(shop)" in source
        assert "ConcurrentDictionary<string" in source
        assert "ShopSettingsScope.Current" in source
        assert "CanAutoAdoptLegacy" in source
        assert "Profiles.GetAll().Count == 1" in source
    assert '"business-policy.json"' in business
    assert '"handoff-policy.json"' in handoff


def test_knowledge_cloud_sync_has_per_shop_state_token_revision_and_backup():
    source = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    assert "ConcurrentDictionary<string, State>" in source
    assert "States.GetOrAdd(shop.ShopKey" in source
    assert "ShopControlPlaneConnectionStore" in source
    assert 'request.Headers.TryAddWithoutValidation("X-Shop-Key",shop.ShopId)' in source
    assert "KnowledgeV2CloudRevision" in source
    assert "KnowledgeV2CloudFingerprint" in source
    assert "ShopSettingsScope.Enter(shop)" in source
    assert "Paths.GetBackupRoot(shop)" in source
    assert "ControlPlaneClientToken" not in source
    assert '"ai-control-plane"' not in source


def test_web_console_state_commands_and_qn_lookup_are_shop_bound():
    source = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    assert "ConcurrentDictionary<string, ShopWebState>" in source
    assert "ShopControlPlaneConnectionStore" in source
    assert 'request.Headers.TryAddWithoutValidation("X-Shop-Key", state.Shop.ShopId)' in source
    assert "FindQns(state.Shop)" in source
    assert "ShopIdentityResolver.Resolve(qn.Seller)" in source
    assert "current.ShopId" in source
    assert "QN.CurQN" not in source
    assert "ControlPlaneClientToken" not in source


def test_cloud_backup_is_shop_portable_and_rejects_cross_shop_restore():
    source = read("src/Bot/Knowledge/ClientDataCloudBackupService.cs")
    assert 'Magic = "QABK2"' in source
    assert '"qnbot.shop-data-backup"' in source
    assert '["shopKey"] = shop.ShopId' in source
    assert "ShopScopedSettingsStore(shop, Paths).ExportValues" in source
    assert "ReplaceValues(current)" in source
    assert "云备份 ShopId 与当前店铺不匹配" in source
    assert "ShouldExclude" in source
    assert "settings.json" in source
    assert "control-plane-token.json" in source
    assert "PathEx.DataDir" not in source
    assert 'lower == "params.db"' in source
    assert "portableExport ? ShouldExcludePortable(relative) : localRollback ? ShouldExcludeLocalRollback(relative) : ShouldExclude(relative)" in source
    assert "ExportPortable" in source
    assert "ImportPortable" in source


def test_wecom_notifications_and_reply_claims_are_shop_bound():
    source = read("src/Bot/ChromeNs/WeComAppBridgeClient.cs")
    notification = read("src/Bot/ChromeNs/HandoffNotificationService.cs")
    assert "SnapshotOnlineShops" in source
    assert "ShopControlPlaneConnectionStore" in source
    assert 'request.Headers.TryAddWithoutValidation("X-Shop-Key", shop.ShopId)' in source
    assert "FindQn(shop, seller)" in source
    assert "QN.CurQN" not in source
    assert "shopId + \"#\"" in notification
    assert "ShopSettingsScope.Enter(shop)" in notification


def test_conversation_alias_learning_dedup_progress_and_watchdogs_include_shop_key():
    files = {
        "conversation": read("src/Bot/ChromeNs/ConversationContextStore.cs"),
        "alias": read("src/Bot/ChromeNs/BuyerIdentityAliasService.cs"),
        "learning": read("src/Bot/ChromeNs/KnowledgeLearningService.cs"),
        "dedup": read("src/Bot/ChromeNs/ReplyDeduplicationService.cs"),
        "progress": read("src/Bot/ChromeNs/ResponseProgressTracker.cs"),
        "watchdog": read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs"),
    }
    for source in files.values():
        assert "ShopSettingsScope.Current" in source
        assert "ShopKey" in source
    assert "QN.CurQN" not in files["conversation"]
    assert "FindQn(pending.Shop, pending.Seller)" in files["watchdog"]
    assert "return ScopeKey() + " in files["learning"]
    assert "BotFeatureStore.SaveKnowledgeBase" not in files["learning"]


def test_scoped_logs_mirror_to_shop_log_root():
    router = read("src/BotLib/ScopedLogRouter.cs")
    log = read("src/BotLib/Log.cs")
    bridge = read("src/Bot/ShopScope/ShopScopedRuntimeBridge.cs")
    assert "ScopedLogRouter.TryWrite" in log
    assert "WriteHandler" in router
    assert "Paths.GetLogRoot(shop)" in bridge
    assert '"runtime.txt"' in bridge


def test_legacy_migration_is_single_shop_auto_or_explicit_multi_shop():
    migration = read("src/Bot/ShopScope/ShopLegacyDataMigrationService.cs")
    server = read("src/Bot/ChromeNs/HandoffPolicyLegacyMigrationService.cs")
    props = read("src/Bot/Directory.Build.props")
    assert "profiles.Count != 1" in migration
    assert "ShopBindingOptionsControl" in migration
    assert "将旧全局数据迁移到本店" in migration
    assert "IsSecretOrTransient" in migration
    assert "ControlPlane" in migration
    assert "legacy-data-migration.json" in migration
    assert "ShopControlPlaneConnectionStore" in server
    assert "X-Shop-Key" in server
    assert "ShopLegacyDataMigrationService.cs" in props


def test_ui_events_enter_owner_shop_scope_without_process_global_current_shop():
    source = read("src/Bot/ShopScope/ShopScopedUiBridge.cs")
    assert "ConditionalWeakTable<Window, ContextHolder>" in source
    assert "ShopSettingsScope.Enter(shop)" in source
    assert "GetFromOwner" in source
    assert "ResolveFromWindow" in source
    assert "static ShopContext CurrentShop" not in source


def test_botlib_build_includes_new_scope_routers():
    props = read("src/BotLib/Directory.Build.props")
    assert "ScopedDataPathRouter.cs" in props
    assert "ScopedLogRouter.cs" in props

def test_raw_qn_message_pipeline_enters_exact_source_shop_scope():
    qn = read("src/Bot/ChromeNs/QN.cs")
    recovery = read("src/Bot/ChromeNs/QN.MessageRecovery.cs")
    assert "ShopContextLocator.ResolveRuntimeBySeller(this)" in qn
    assert "using (ShopSettingsScope.Enter(shop))" in qn
    assert "ShopSettingsScope.Enter(ShopContextLocator.ResolveRuntimeBySeller(this))" in recovery



def test_reply_dedup_and_buyer_alias_never_share_unresolved_nickname_scope_across_shops():
    alias = read("src/Bot/ChromeNs/BuyerIdentityAliasService.cs")
    dedup = read("src/Bot/ChromeNs/ReplyDeduplicationService.cs")

    alias_scope = alias[
        alias.index("private static string ScopeKey"):
        alias.index("private static bool Same", alias.index("private static string ScopeKey"))
    ]
    dedup_scope = dedup[
        dedup.index("private static string ScopeKey"):
        dedup.index("private static void Cleanup", dedup.index("private static string ScopeKey"))
    ]
    assert "ShopContextLocator.ResolveRuntimeBySellerNick(seller)" in alias_scope
    assert "catch (AmbiguousShopIdentityException) { return string.Empty; }" in alias_scope
    assert "catch { return string.Empty; }" in alias_scope
    assert 'return "legacy-" + seller.ToLowerInvariant();' not in alias_scope
    assert "ShopContextLocator.ResolveCurrentOrBySellerNick(seller)" in dedup_scope
    assert "catch { return string.Empty; }" in dedup_scope
    assert "var key = Key(seller, buyer);" in dedup
    assert "if (key.Length == 0) return;" in dedup
    assert "if (key.Length == 0) return false;" in dedup
    assert 'return shopKey + "|" +' in dedup


def test_buyer_identity_alias_cache_is_bounded_under_sustained_traffic():
    alias = read("src/Bot/ChromeNs/BuyerIdentityAliasService.cs")
    observe = alias[
        alias.index("public static void Observe(string seller"):
        alias.index("public static string ResolveConversationKey")
    ]
    cleanup = alias[
        alias.index("private static void Cleanup()"):
        alias.index("private static void RemoveExact")
    ]

    # Expiration alone is not a capacity limit when every alias remains active.
    assert "AliasCleanupThreshold = 5000" in alias
    assert "AliasCleanupTarget = 4000" in alias
    assert "Interlocked.CompareExchange(ref _cleanupRunning, 1, 0)" in cleanup
    assert "Aliases.ToArray()" in cleanup
    assert "candidates.Sort((left, right) => left.UpdatedAt.CompareTo(right.UpdatedAt))" in cleanup
    assert "if (Aliases.Count <= AliasCleanupTarget) break;" in cleanup
    assert "record.UpdatedAt != candidate.UpdatedAt" in cleanup
    assert "((ICollection<KeyValuePair<string, AliasRecord>>)Aliases).Remove(pair)" in alias
    assert "lock (record)" in observe
    assert "Cleanup();" in observe
    assert "Interlocked.Exchange(ref _cleanupRunning, 0);" in cleanup


def test_qn_ingress_rejects_conflicting_stable_seller_identity_even_when_nick_matches():
    qn = read("src/Bot/ChromeNs/QN.cs")
    buyer = qn[
        qn.index("private bool IsBuyerMessage"):
        qn.index("public void SetActiveConversationByNick")
    ]
    assert "IsCurrentSellerEndpoint(m, false)" in buyer
    assert "IsCurrentSellerEndpoint(m, true)" in buyer
    assert "message.loginid.targetId" in buyer
    assert "message.fromid.targetId" in buyer
    assert "message.toid.targetId" in buyer
    assert "expectedTargetId" in buyer
    assert "StringComparison.Ordinal" in buyer


def test_conversation_timeline_rejects_ambient_shop_scope_mismatch():
    context = read("src/Bot/ChromeNs/ConversationContextStore.cs")
    refresh = context[
        context.index("public static void RefreshAndRecord"):
        context.index("internal static bool RecordObservedSellerMessage")
    ]
    assert "var currentScope = ShopSettingsScope.Current;" in refresh
    assert "catch (AmbiguousShopIdentityException ex)" in refresh
    assert "currentScope != null" in refresh
    assert "shop == null" in refresh
    assert "currentScope.ShopId, shop.ShopId" in refresh
    assert "会话时间线拒绝与当前ShopKey作用域不匹配的消息" in refresh
    assert "if (shop != null && currentScope == null)" in refresh


def test_raw_agent_and_seller_echo_mirror_validate_stable_shop_target_id():
    context = read("src/Bot/ChromeNs/ConversationContextStore.cs")
    seller_echo = context[
        context.index("internal static bool RecordObservedSellerMessage"):
        context.index("public static bool IsPlatformSystemTip")
    ]
    bridge = read("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")
    observe = bridge[
        bridge.index("private static void ObserveMessage"):
        bridge.index("private static BuyerSessionEventKind ClassifyBuyerEvent")
    ]
    identity = bridge[
        bridge.index("private static bool IsCurrentSellerIdentity"):
        bridge.index("private static BuyerSessionEventKind ClassifyBuyerEvent")
    ]

    assert "shop.HasStableSellerId" in seller_echo
    assert "shop.SellerId" in seller_echo
    assert "message.fromid.targetId" in seller_echo
    assert "message.loginid.targetId" in seller_echo
    assert "message.loginid.nick" in seller_echo
    assert "IsCurrentSellerIdentity(qn, message, sellerMessage)" in observe
    assert observe.index("IsCurrentSellerIdentity") < observe.index("NonBuyerConversationGuard.ShouldBlockMessage")
    assert "message.fromid.targetId" in identity
    assert "message.toid.targetId" in identity
    assert "message.loginid.targetId" in identity
    assert "qn.Seller.TargetId" in identity


def test_inbound_timeline_and_product_presets_use_exact_shopkey():
    safety = read("src/Bot/ChromeNs/IncomingMessageSafety.cs")
    context = read("src/Bot/ChromeNs/ConversationContextStore.cs")

    assert "RefreshAndRecord(message, messageText, shopKey)" in safety
    assert "RegisterProductLinkReply(message, messageText, shopKey)" in safety
    refresh = context[
        context.index("public static void RefreshAndRecord"):
        context.index("internal static bool RecordObservedSellerMessage")
    ]
    assert "RefreshAndRecord(QNChatMessage message, string messageText, string shopKey = null)" in refresh
    assert "GetSellerNick(message, shopKey)" in refresh
    assert "ResolveShop(seller, shopKey)" in refresh

    preset = context[
        context.index("public static void RegisterProductLinkReply"):
        context.index("public static bool TryTakeProductLinkReply")
    ]
    assert "RegisterProductLinkReply(QNChatMessage message, string messageText, string shopKey = null)" in preset
    assert "ResolveShop(seller, shopKey)" in preset
    assert "using (ShopSettingsScope.Enter(shop))" in preset
    assert "GetPresetsForProductLink(seller, itemId)" in preset

    take = context[
        context.index("public static bool TryTakeProductLinkReply"):
        context.index("public static List<ConversationContextTurn> GetRecentTurns")
    ]
    assert "string shopKey = null" in take
    assert "ResolveShop(seller, shopKey)" in take
    assert "using (ShopSettingsScope.Enter(shop))" in take

    preset_service = read("src/Bot/ChromeNs/BotReplyPresetService.cs")
    create_store = preset_service[
        preset_service.index("private static ShopScopedSettingsStore CreateStore"):
        preset_service.index("private static List<BotReplyPreset> Normalize")
    ]
    assert "ShopSettingsScope.Current" in create_store
    assert "current.SellerNick" in create_store
    assert "ResolveRuntimeBySellerNick(seller)" in create_store
    assert "ResolveSourceLabel(string seller, string answer, string shopKey = null)" in preset_service
    assert "ResolveSourceLabel(item.SellerNick, productLinkReply, item.ShopKey)" in read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")


def test_reception_agent_normalizes_seller_transport_nick_before_classifying_shop_events():
    bridge = read("src/Bot/ChromeNs/BuyerSessionAgentRuntimeBridge.cs")
    observe = bridge[
        bridge.index("private static void ObserveMessage"):
        bridge.index("private static bool IsCurrentSellerIdentity")
    ]
    identity = bridge[
        bridge.index("private static bool IsCurrentSellerIdentity"):
        bridge.index("private static BuyerSessionEventKind ClassifyBuyerEvent")
    ]

    assert "DirectOrderIdentityResolver.IdentityEquals(from, seller)" in observe
    assert "ResolveRuntimeByShopId(shopKey)" in observe
    assert "using (ShopSettingsScope.Enter(shop))" in observe
    assert "BuyerIdentityAliasService.ObserveMessage(seller, message)" in observe
    assert "BuyerIdentityAliasService.ResolveInternalNick(seller, buyer)" in observe
    assert "DirectOrderIdentityResolver.IdentityEquals(endpointNick, expectedNick)" in identity
    assert "DirectOrderIdentityResolver.IdentityEquals(loginNick, expectedNick)" in identity
    assert "message.fromid.targetId" in identity
    assert "message.toid.targetId" in identity



def test_conversation_timeline_never_uses_a_shared_seller_only_fallback_when_shop_resolution_is_ambiguous():
    source = read("src/Bot/ChromeNs/ConversationContextStore.cs")
    scope = source[
        source.index("private static string ScopeKey(string seller, string shopKey = null)"):
        source.index("private static ShopContext ResolveShop", source.index("private static string ScopeKey(string seller, string shopKey = null)"))
    ]
    assert "ShopSettingsScope.Current" in scope
    assert "ResolveShop(seller)" in scope
    assert '"unresolved:" + Guid.NewGuid().ToString("N")' in scope
    assert '"legacy-" + StableHash((seller ?? string.Empty).Trim())' not in scope


def test_reply_preset_source_label_resolves_shop_scope_by_canonical_shop_id():
    preset = read("src/Bot/ChromeNs/BotReplyPresetService.cs")
    assert "ResolveRuntimeByShopId(shopKey)" in preset
    assert "ResolveRuntimeByShopKey(" not in preset


def test_web_console_sync_uses_canonical_shop_id_for_all_internal_state_keys():
    source = read("src/Bot/ChromeNs/BotWebConsoleSyncService.cs")
    assert "public string ShopId;" in source
    assert "States.GetOrAdd(shop.ShopId" in source
    assert "States.TryGetValue(entry.ShopId" in source
    assert "state.Shop.ShopId" in source
    # Wire compatibility names remain explicit ShopId aliases, not credential fields.
    assert '["shop_id"] = state.Shop.ShopId' in source
    assert '["shop_key"] = state.Shop.ShopId' in source
    assert "state.Shop.ShopKey" not in source
    assert "shop.ShopKey" not in source
    assert "current.ShopKey" not in source
