from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def test_legacy_client_toggle_endpoint_rejects_internal_shop_runtime_principals():
    source = (ROOT / "services/api-control-plane/app.py").read_text(encoding="utf-8")
    start = source.index('def admin_toggle_client(')
    end = source.index('\ndef admin_delete_client(', start)
    endpoint = source[start:end]

    assert '"SELECT enabled,is_internal FROM client_tokens WHERE id=?"' in endpoint
    assert 'if bool(row["is_internal"]):' in endpoint
    assert "内部店铺运行身份不能通过旧客户端令牌接口启停" in endpoint
    assert endpoint.index('if bool(row["is_internal"]):') < endpoint.index(
        'conn.execute("UPDATE client_tokens SET enabled=? WHERE id=?", (enabled, client_id))'
    )
