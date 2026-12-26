from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_shop_authorization_separates_shop_id_access_key_hash_and_runtime_principal():
    source = read("services/api-control-plane/bot_shop_authorization.py")
    assert "shop_key_hash TEXT PRIMARY KEY" in source
    assert "shop_identity_key TEXT NOT NULL UNIQUE" in source
    assert "runtime_client_id INTEGER NOT NULL UNIQUE" in source
    assert "FOREIGN KEY(runtime_client_id) REFERENCES client_tokens(id)" in source
    assert '"shop_id": str(row["shop_identity_key"])' in source
    assert '"shop_key": str(row["shop_identity_key"])' in source


def test_parent_client_binding_distinguishes_owner_client_from_runtime_principal():
    source = read("services/api-control-plane/bot_client_shop_binding.py")
    assert "PRIMARY KEY(client_id, shop_key)" in source
    assert "runtime_client_id INTEGER" in source
    assert "PRIMARY KEY(client_id, shop_key)" in source
    assert "runtime_client_id INTEGER NOT NULL" in source


def test_knowledge_v2_tenant_key_is_shop_id_and_client_id_is_runtime_principal():
    source = read("services/api-control-plane/knowledge_v2_sync.py")
    assert "shop_key TEXT NOT NULL UNIQUE" in source
    assert "tenant_id INTEGER NOT NULL, client_id INTEGER NOT NULL" in source
    assert "registered_client_id INTEGER NOT NULL" in source
    assert "FOREIGN KEY(client_id) REFERENCES client_tokens(id)" in source


def test_runtime_tables_that_omit_shop_id_remain_principal_scoped():
    ai = read("services/api-control-plane/bot_web_ai_model_settings.py")
    rules = read("services/api-control-plane/store_rule_sync.py")
    enabled = read("services/api-control-plane/bot_web_bot_enabled.py")
    assert "client_id INTEGER PRIMARY KEY" in ai
    assert "client_id INTEGER PRIMARY KEY" in rules
    assert "client_id INTEGER PRIMARY KEY" in enabled
    assert "FOREIGN KEY(client_id) REFERENCES client_tokens(id)" in ai
    assert "FOREIGN KEY(client_id) REFERENCES client_tokens(id)" in rules


def test_image_knowledge_and_chunk_upload_use_composite_shop_scope():
    image = read("services/api-control-plane/bot_web_conversation_knowledge.py")
    chunks = read("services/api-control-plane/image_knowledge_chunk_transfer.py")
    assert "UNIQUE(client_id, shop_key, image_sha256)" in image
    assert "PRIMARY KEY(client_id,shop_key)" in image
    assert "PRIMARY KEY(client_id,shop_key,id)" in image
    assert "PRIMARY KEY(client_id,shop_key,upload_id)" in chunks
    assert "PRIMARY KEY(client_id,shop_key,upload_id,offset_bytes)" in chunks


def test_message_trace_and_ai_request_shop_key_columns_are_business_shop_ids():
    traces = read("services/api-control-plane/message_processing_traces.py")
    ai = read("services/api-control-plane/ai_request_records.py")
    assert "shop_key TEXT NOT NULL" in traces
    assert "UNIQUE(client_id, event_id)" in traces
    assert "shop_key TEXT NOT NULL DEFAULT ''" in ai
    assert '"shop_id": shop_id, "shop_key": shop_id' in traces


def test_database_scope_matrix_documents_implicit_and_explicit_tenant_keys():
    doc = read("docs/SHOP_ID_DATABASE_SCOPE_MATRIX.md")
    for table in (
        "bot_shop_authorizations",
        "bot_client_shop_binding",
        "bot_knowledge_v2_tenants",
        "bot_web_ai_model_settings",
        "bot_store_rule_state",
        "bot_message_processing_traces",
        "bot_web_image_knowledge",
        "bot_web_image_upload_sessions",
        "bot_conditional_business_advice",
        "bot_conversation_reads",
        "bot_messages",
        "wecom_handoff_tickets",
        "bot_client_data_backups",
    ):
        assert table in doc
    assert "不能全局替换或统一改名" in doc
    assert "不直接重命名历史 SQLite 列" in doc


def test_principal_scoped_message_handoff_and_backup_tables_are_explicitly_mapped():
    console = read("services/api-control-plane/bot_web_console.py")
    wecom = read("services/api-control-plane/wecom_bridge.py")
    backup = read("services/api-control-plane/client_data_backup.py")
    assert "UNIQUE(client_id, message_key)" in console
    assert "FOREIGN KEY(client_id) REFERENCES client_tokens(id)" in console
    assert "CREATE TABLE IF NOT EXISTS wecom_handoff_tickets" in wecom
    assert "client_id INTEGER NOT NULL" in wecom
    assert "claim_client_id INTEGER" in wecom
    assert "CREATE TABLE IF NOT EXISTS bot_client_data_backups" in backup
    assert "client_id INTEGER PRIMARY KEY" in backup
    assert "RuntimePrincipalId" in read("docs/SHOP_ID_DATABASE_SCOPE_MATRIX.md")


def test_database_matrix_records_wecom_and_cloud_backup_principal_scopes():
    doc = read("docs/SHOP_ID_DATABASE_SCOPE_MATRIX.md")
    assert "| `wecom_handoff_tickets` |" in doc
    assert "| `bot_client_data_backups` |" in doc
    assert "| `bot_messages` / `bot_commands` |" in doc
    assert "工单本身没有显式 ShopId 列" in doc
    assert "云备份元数据按运行时主体保存" in doc


def test_conditional_advice_internal_scope_uses_shop_id_but_keeps_legacy_storage_column():
    source = read("services/api-control-plane/conditional_business_advice.py")
    assert "def _scope_hash(shop_id: str" in source
    assert "def _append_event(conn, shop_id: str" in source
    assert "def _mark_expired_reservations_uncertain(conn, shop_id: str" in source
    assert "def _scope_for_payload(shop_id: str" in source
    assert "client_id, shop_id = _runtime_scope(request, x_shop_key)" in source
    assert "WHERE shop_key=?" in source
    assert "PRIMARY KEY(shop_key, scope_hash)" in source
    assert 'shop_id != str(client.get("shop_id") or client.get("shop_key") or "")' in source


def test_ai_request_admin_filters_prefer_shop_id_and_reject_conflicting_legacy_alias():
    source = read("services/api-control-plane/ai_request_records.py")
    assert "def _resolve_shop_filter(shop_id: str, legacy_shop_key: str)" in source
    assert 'shop_id: str = Query("", max_length=160)' in source
    assert 'shop_key: str = Query("", max_length=160)' in source
    assert "shop_id 与旧 shop_key 店铺身份不一致" in source
    assert "_where(client_id, _resolve_shop_filter(shop_id, shop_key), status, model.strip())" in source
    assert 'clauses.append("shop_key=?")' in source
