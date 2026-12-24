from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SERVICE = ROOT / "services" / "api-control-plane" / "bot_web_console.py"
CONSOLE = SERVICE
ADMIN = ROOT / "services" / "api-control-plane" / "bot_web_admin.py"
BOOTSTRAP = ROOT / "services" / "api-control-plane" / "bootstrap.py"
DOCKERFILE = ROOT / "services" / "api-control-plane" / "Dockerfile"
INDEX = ROOT / "services" / "api-control-plane" / "static" / "index.html"
PAGE = ROOT / "services" / "api-control-plane" / "static" / "bot-web.html"
SCRIPT = ROOT / "services" / "api-control-plane" / "static" / "bot-web-v2.js"
ADMIN_SCRIPT = ROOT / "services" / "api-control-plane" / "static" / "client-token-copy.js"
WINDOWS = ROOT / "src" / "Bot" / "ChromeNs" / "BotWebConsoleSyncService.cs"
PROPS = ROOT / "src" / "Directory.Build.props"


def read(path: Path) -> str:
    return path.read_text(encoding="utf-8-sig")


def test_server_packages_and_registers_mobile_console():
    bootstrap = read(BOOTSTRAP)
    dockerfile = read(DOCKERFILE)
    assert "import bot_web_console" in bootstrap
    assert "import bot_web_admin" in bootstrap
    assert "bot_web_console.install(control_plane)" in bootstrap
    assert "bot_web_admin.install(control_plane)" in bootstrap
    assert "bot_web_console.init_bot_web_db()" in bootstrap
    assert "bot_web_console.py" in dockerfile
    assert "bot_web_admin.py" in dockerfile


def test_web_login_is_bound_to_server_issued_shopkey_and_session():
    source = read(SERVICE)
    assert '@router.post("/api/bot-web/login")' in source
    assert "resolve_shop_access_key(shop_access_key)" in source
    assert "resolve_shop_identity(shop_identity)" in source
    assert 'request.session["bot_web_client_id"]' in source
    assert '@router.get("/api/bot-web/snapshot")' in source
    assert "Depends(_web_client)" in source
    assert '@router.post("/api/runtime/v1/bot-web/sync")' in source
    assert "Depends(_runtime_client)" in source


def test_client_token_admin_endpoints_are_retired_in_favor_of_shop_authorization():
    admin = read(ADMIN)
    shop_auth = read(ROOT / "services" / "api-control-plane" / "bot_shop_authorization.py")
    assert "独立客户端令牌已取消" in admin
    assert "不再提供客户端令牌" in admin
    assert "不再轮换客户端令牌" in admin
    assert '@router.post("/api/admin/shops")' in shop_auth
    assert '@router.get("/api/admin/shops")' in shop_auth
    assert "服务端授权密钥只显示这一次" in shop_auth



def test_mobile_page_has_status_messages_settings_and_manual_reply():
    page = read(PAGE)
    script = read(SCRIPT)
    assert "实时运行状态" in page
    assert 'id="messageList"' in page
    assert 'id="autoReplyEnabled"' in page
    assert 'id="replyForm"' in page
    assert "/api/bot-web/snapshot" in script
    assert "/api/bot-web/settings" in script
    assert "/api/bot-web/messages/send" in script
    assert "setInterval" in script


def test_windows_client_syncs_per_shop_state_and_recent_conversation_without_logging_token():
    source = read(WINDOWS)
    props = read(PROPS)
    assert "BotWebConsoleSyncService.cs" in props
    assert "InitializeForApp" in source
    assert '"/api/runtime/v1/bot-web/sync"' in source
    assert "ConversationContextStore.GetMirrorTurns" in source
    assert "ConversationContextStore.EnumerateMirrorConversationSnapshots" in source
    assert "CapturedMessageSignatures" in source
    assert "effective_auto_reply_enabled" in source
    assert "ApplyDesiredSettings" in source
    assert "ExecuteSendTextAsync" in source
    assert "SendTextWithRetryAsync" in source
    assert "ShopControlPlaneConnectionStore" in source
    assert "ConcurrentDictionary<string, ShopWebState>" in source
    assert '"X-Shop-Key"' in source
    assert "ControlPlaneClientToken" not in source
    assert "token=" not in source.lower()


def test_sensitive_command_state_is_per_shop_idempotent_and_not_persisted_in_server_logs():
    source = read(WINDOWS)
    server = read(SERVICE)
    assert "ProcessedCommandsKey" in source
    assert "WasProcessed(state, id)" in source
    assert "MarkProcessed(state, id)" in source
    assert "state.ProcessedCommands" in source
    assert "ShopSettingsScope.Enter(state.Shop)" in source
    assert "UNIQUE(client_id, message_key)" in server
    assert "ON CONFLICT(client_id,message_key) DO UPDATE SET" in server
    assert "payload_json" in server
    assert "print(" not in server


def test_bot_web_inbox_uses_the_desktop_message_mirror():
    page = read(PAGE)
    script = read(SCRIPT)
    sync = read(WINDOWS)
    context = read(ROOT / "src" / "Bot" / "ChromeNs" / "ConversationContextStore.cs")
    api = read(ROOT / "services" / "api-control-plane" / "bot_web_bot_qa.py")
    server = read(SERVICE)

    assert "is_bot INTEGER NOT NULL DEFAULT 0" in server
    assert "withdrawn INTEGER NOT NULL DEFAULT 0" in server
    assert "ALTER TABLE bot_messages ADD COLUMN is_bot" in server
    assert "ALTER TABLE bot_messages ADD COLUMN withdrawn" in server
    assert '<button data-page="messages"><span>▤</span>消息</button>' in page
    assert "仅显示买家问题与 Bot 自动回答" not in page
    assert "同步 Windows Bot 已采集的买家与客服消息" in page
    assert "ConversationContextStore.GetMirrorTurns" in sync
    assert "ConversationContextStore.EnumerateMirrorConversationSnapshots" in sync
    assert "GetMirrorConversationSnapshots" in context
    assert '["is_bot"]' in sync
    assert '["withdrawn"]' in sync
    assert "project_conversation_message(row)" in api
    assert "build_bot_qa_messages" not in api
    assert 'record_scope": "conversation"' in api
    assert "已撤回一条消息" in script


def test_admin_console_links_mobile_page_and_copy_extension():
    index = read(INDEX)
    assert "Bot Web端" not in index
    assert 'href="/bot/"' not in index
    assert "手机 Web 端" in index
    assert "/bot/" in index
    assert "店铺授权" in index
    assert "服务端签发的 ShopAccessKey" in index
    assert "管理员可复制对应令牌" not in index


def test_bot_web_mirror_exports_all_buyers_and_matches_desktop_100_turn_window():
    context = read(ROOT / "src" / "Bot" / "ChromeNs" / "ConversationContextStore.cs")
    sync = read(WINDOWS)

    assert "var conversationLimit = maxConversations <= 0 ? int.MaxValue : maxConversations;" in context
    assert "var turnLimit = maxTurns <= 0 ? int.MaxValue : Math.Max(10, Math.Min(100, maxTurns));" in context
    assert "var take = Math.Max(10, Math.Min(100, maxTurns));" in context
    assert "GetMirrorTurns(seller, buyer, 100)" in sync
    assert "EnumerateMirrorConversationSnapshots(" in sync
    assert "EnumerateMirrorConversationSnapshots(" in sync
    assert "state.Shop.ShopKey, fullMirrorScan ? 0 : 100" in sync
    assert "Math.Min(256, maxConversations)" not in context


    assert "|| t.HasImage" in context
    assert "maxTurns <= 0 ? int.MaxValue" in context

def test_bot_web_sync_queue_uses_backpressure_instead_of_silently_evicting_unsent_messages():
    sync = read(WINDOWS)
    enqueue = sync[sync.index("private static bool EnqueueMessage"):sync.index("private static void QueueDueSyncs")]

    assert "MaxPendingMessagesPerShop = 20000" in sync
    assert "PendingMessagesSync" in enqueue
    assert "nextCount > MaxPendingMessagesPerShop" in enqueue
    assert "return false;" in enqueue
    assert "等待后续同步" in enqueue
    assert "PendingMessages.TryRemove(old.MessageKey" not in enqueue

    capture = sync[sync.index("private static string CaptureTurn"):sync.index("private static bool EnqueueMessage")]
    assert "if (EnqueueMessage(" in capture
    assert "RecordCapturedMessageSignature(state, state.Shop.ShopKey, messageKey, signature);" in capture


def test_bot_web_sync_queue_enforces_per_shop_payload_byte_budget_and_exact_accounting():
    sync = read(WINDOWS)
    enqueue = sync[sync.index("private static bool EnqueueMessage"):sync.index("private static void QueueDueSyncs")]
    flush = sync[sync.index("private static async Task SyncOnceAsync"):sync.index("private static JObject BuildStatus")]
    settings = sync[sync.index("private static void ApplyDesiredSettings"):sync.index("private static async Task ApplyCommandsAsync")]

    assert "MaxPendingMessageBytesPerShop = 64L * 1024 * 1024" in sync
    assert "public long PendingMessageBytes;" in sync
    assert "PendingMessageSizeBytes(item)" in enqueue
    assert "nextBytes > MaxPendingMessageBytesPerShop" in enqueue
    global_enqueue = sync[sync.index("private static bool TryEnqueueWithinGlobalBudget"):sync.index("private static void RemoveAcknowledgedMessages")]
    remove_ack = sync[sync.index("private static void RemoveAcknowledgedMessages"):sync.index("private static void ClearPendingMessages")]
    clear_pending = sync[sync.index("private static void ClearPendingMessages"):sync.index("private static int GetPendingMessageCountAcrossShops")]
    assert "state.PendingMessageBytes = nextBytes;" in global_enqueue
    assert "state.PendingMessageBytes - itemBytes" in remove_ack
    assert "state.PendingMessageBytes = 0;" in clear_pending
    assert "ClearPendingMessages(state);" in settings
    assert "pending_message_bytes" in sync
    assert "PendingMessages.TryRemove(old.MessageKey" not in enqueue


def test_bot_web_message_sync_disable_preserves_retry_for_unacknowledged_messages():
    sync = read(WINDOWS)
    capture = sync[sync.index("private static string CaptureTurn"):sync.index("private static long PendingMessageSizeBytes")]
    enqueue = sync[sync.index("private static bool EnqueueMessage"):sync.index("private static void QueueDueSyncs")]
    flush = sync[sync.index("private static async Task SyncOnceAsync"):sync.index("private static JObject BuildStatus")]
    settings = sync[sync.index("private static void ApplyDesiredSettings"):sync.index("private static async Task ApplyCommandsAsync")]

    assert "lock (state.PendingMessagesSync)" in capture
    assert "if (!state.MessageSyncEnabled) return string.Empty;" in capture
    assert "if (!state.MessageSyncEnabled) return false;" in enqueue
    assert "RemoveCapturedMessageSignature(state, key);" in settings
    clear_pending = sync[sync.index("private static void ClearPendingMessages"):sync.index("private static int GetPendingMessageCountAcrossShops")]
    assert "ClearPendingMessages(state);" in settings
    assert "state.PendingMessages.Clear();" in clear_pending
    assert "state.PendingMessageBytes = 0;" in clear_pending
    assert flush.index("RemoveAcknowledgedMessages(state, messageSnapshot)") < flush.index("ApplyDesiredSettings(state,")
    assert "pending_message_bytes" in sync


def test_bot_web_server_retention_covers_the_complete_visible_buyer_window():
    service = read(SERVICE)
    script = read(SCRIPT)

    # The inbox renders up to 600 buyers; each desktop mirror contributes 100 turns.
    # A 20,000-row server cap silently reduced the effective inbox to about 200 buyers.
    assert "MAX_MESSAGES_PER_CLIENT = 600 * 100" in service
    assert "if count > MAX_MESSAGES_PER_CLIENT:" in service
    assert "ORDER BY id DESC LIMIT ?" in service
    assert "(client_id, client_id, MAX_MESSAGES_PER_CLIENT)" in service
    assert 'limit=600&query=' in script
    assert "limit:\"120\"" in script


def test_bot_web_message_history_survives_polling_and_buyer_switches():
    script = read(SCRIPT)
    assert "historyLoaded:false,messageLoadToken:0" in script
    assert "function mergeMessageHistory(existing,incoming)" in script
    assert "state.messages=mergeMessageHistory(state.messages,incoming)" in script
    assert "state.historyLoaded=true" in script
    assert "state.historyLoaded=false;state.messageLoadToken++" in script
    assert "requestToken!==state.messageLoadToken" in script
    assert "conversationKey(state.active)!==activeKey" in script
    assert "list.scrollTop=previousTop+list.scrollHeight-previousHeight" in script
    assert "renderConversations();renderMessages(false);await loadActiveMessages(true)" in script
    assert "await loadActiveMessages(true);await markRead()" not in script

def test_rejected_runtime_tokens_are_diagnosed_without_logging_the_secret():
    source = read(SERVICE)
    assert "reason=unknown_token" in source
    assert "reason=disabled_token" in source
    assert "digest[:12]" in source
    assert "request_path=request.url.path" in source
    rejected = source[source.index("def _client_by_token"):source.index("def _runtime_client")]
    assert "logger.warning" in rejected
    assert "token_hash_prefix" in rejected
    assert "logger.warning(.*token)" not in rejected
    assert "logger.warning(.*Authorization)" not in rejected



def test_bot_web_sync_acknowledges_only_the_exact_command_result_snapshot():
    sync = read(WINDOWS)
    state = sync[sync.index("private sealed class ShopWebState"):sync.index("// The sync timer runs every second")]
    flush = sync[
        sync.index("private static async Task SyncOnceAsync"):
        sync.index("private static JObject BuildStatus")
    ]
    commands = sync[
        sync.index("private static async Task ApplyCommandsAsync"):
        sync.index("private static JObject Result")
    ]
    ack = sync[
        sync.index("private static void AcknowledgeCommandResults"):
        sync.index("private static bool WasProcessed")
    ]

    assert "PendingCommandResultsSync" in state
    assert "lock (state.PendingCommandResultsSync)" in flush
    assert "AcknowledgeCommandResults(state, resultSnapshot, knowledgeReceipts);" in flush
    assert "SetPendingCommandResult(state, id," in commands
    assert "state.PendingCommandResults[id] = Result(" not in commands
    assert "ReferenceEquals(current, pair.Value)" in ack
    assert "state.PendingCommandResults.TryRemove(pair.Key, out ignored);" in ack


def test_bot_web_sync_outbox_has_a_process_wide_multi_shop_memory_budget():
    sync = read(WINDOWS)
    enqueue = sync[sync.index("private static bool EnqueueMessage"):sync.index("private static void QueueDueSyncs")]
    global_enqueue = sync[
        sync.index("private static bool TryEnqueueWithinGlobalBudget"):
        sync.index("private static void RemoveAcknowledgedMessages")
    ]
    remove_ack = sync[
        sync.index("private static void RemoveAcknowledgedMessages"):
        sync.index("private static void ClearPendingMessages")
    ]
    clear_pending = sync[
        sync.index("private static void ClearPendingMessages"):
        sync.index("private static int GetPendingMessageCountAcrossShops")
    ]
    assert "MaxPendingMessagesAcrossShops = 80000" in sync
    assert "MaxPendingMessageBytesAcrossShops = 256L * 1024 * 1024" in sync
    assert "PendingMessageBudgetSync" in global_enqueue
    assert "nextTotalCount > MaxPendingMessagesAcrossShops" in global_enqueue
    assert "nextTotalBytes > MaxPendingMessageBytesAcrossShops" in global_enqueue
    assert "state.PendingMessages[item.MessageKey] = item" in global_enqueue
    assert "_pendingMessageCountAcrossShops = nextTotalCount" in global_enqueue
    assert "_pendingMessageBytesAcrossShops = nextTotalBytes" in global_enqueue
    assert "RemoveAcknowledgedMessages(state, messageSnapshot)" in sync
    assert "_pendingMessageCountAcrossShops = Math.Max" in remove_ack
    assert "_pendingMessageBytesAcrossShops = Math.Max" in remove_ack
    assert "ClearPendingMessages(state)" in sync
    assert "_pendingMessageCountAcrossShops = Math.Max" in clear_pending
    assert "_pendingMessageBytesAcrossShops = Math.Max" in clear_pending
    assert "pending_message_total_count" in sync
    assert "pending_message_total_bytes" in sync
    assert "if (EnqueueMessage(" in sync


def test_bot_web_signature_cache_is_globally_bounded_and_mirror_scan_is_streamed():
    sync = read(WINDOWS)
    context = read(ROOT / "src" / "Bot" / "ChromeNs" / "ConversationContextStore.cs")
    capture = sync.split("private static void CaptureRecentConversations", 1)[1].split(
        "private static string CaptureTurn", 1
    )[0]
    signature_cache = sync.split("private static void RecordCapturedMessageSignature", 1)[1].split(
        "private static long PendingMessageSizeBytes", 1
    )[0]
    iterator = context.split(
        "internal static IEnumerable<ConversationMirrorSnapshot> EnumerateMirrorConversationSnapshots", 1
    )[1].split("public static List<ConversationMirrorSnapshot> GetMirrorConversationSnapshots", 1)[0]
    assert "EnumerateMirrorConversationSnapshots(" in capture
    assert "GetMirrorConversationSnapshots(" not in capture
    assert "signaturesToPrune" in capture
    assert "yield return snapshot" in iterator
    assert "MaxCapturedMessageSignaturesAcrossShops = 250000" in sync
    assert "CapturedSignatureOrder.Enqueue" in signature_cache
    assert "state.PendingMessages.ContainsKey(entry.MessageKey)" in signature_cache
    assert "RemoveCapturedMessageSignature(state, entry.MessageKey)" in signature_cache
    assert "captured_message_signature_count" in sync



def test_shopkey_rotation_invalidates_existing_web_sessions():
    console = read(CONSOLE)
    authorization = read(ROOT / "services" / "api-control-plane" / "bot_shop_authorization.py")
    assert 'request.session["bot_web_auth_version"]' in console
    assert 'session_version != int(client.get("auth_version") or 1)' in console
    assert "auth_version=auth_version+1" in authorization
    assert "本店 ShopAccessKey 已更新，请使用新 ShopAccessKey 重新登录" in console


def test_legacy_bot_web_admin_token_mutation_routes_are_retired():
    source = read(SERVICE)
    create = source[source.index('def admin_bot_web_create_client'):source.index('@router.get("/api/admin/bot-web/clients/{client_id}/token")')]
    reveal = source[source.index('def admin_bot_web_reveal_token'):source.index('@router.post("/api/admin/bot-web/clients/{client_id}/rotate")')]
    rotate = source[source.index('def admin_bot_web_rotate_token'):]
    assert "status_code=410" in create
    assert "独立客户端令牌已取消" in create
    assert "status_code=410" in reveal
    assert "不再提供客户端令牌" in reveal
    assert "status_code=410" in rotate
    assert "不再轮换客户端令牌" in rotate
    assert "INSERT INTO client_tokens" not in create
    assert "decrypt_secret" not in reveal
    assert "UPDATE client_tokens" not in rotate


def test_web_console_login_uses_resolved_shop_id_not_bearer_secret_for_shop_list():
    source = read(SERVICE)
    login = source.split('def bot_web_login(', 1)[1].split('@router.post("/api/bot-web/logout")', 1)[0]
    assert "shop_access_key = data.token.strip()" in login
    assert "resolve_shop_access_key(shop_access_key)" in login
    assert '_web_shops(int(client["id"]), str(client["shop_id"]))' in login
    assert "_web_shops(int(client[\"id\"]), shop_key)" not in login
    assert 'client["shop_id"] != shop_identity' in source


def test_web_console_uses_shared_shop_id_header_compatibility_parser():
    source = read(ROOT / "services" / "api-control-plane" / "bot_web_console.py")
    assert source.count("shop_authorization.request_shop_id(request)") >= 2


def test_bot_web_runtime_sync_accepts_canonical_shop_id_and_rejects_conflicting_legacy_alias():
    source = read(SERVICE)
    model = source[source.index("class SyncInput(BaseModel):"):source.index("class SettingsInput(BaseModel):")]
    runtime = source[source.index('def runtime_bot_web_sync('):source.index('@router.get("/api/admin/bot-web/clients")')]

    assert 'shop_id: str = Field(default="", max_length=64)' in model
    assert 'shop_key: str = Field(default="", max_length=64)' in model
    assert '@root_validator(skip_on_failure=True)' in model
    assert 'shop_id != legacy_shop_id' in model
    assert 'values["shop_key"] = identity' in model
    assert 'requested_shop_id = _safe(data.shop_id, 64)' in runtime
    assert 'bound_shop_id != requested_shop_id' in runtime
    assert 'data.shop_id' in runtime
    assert 'data.shop_key' not in runtime
    # Windows serializes canonical ShopId and the legacy alias side by side.
    assert '["shop_id"]' in read(WINDOWS)
