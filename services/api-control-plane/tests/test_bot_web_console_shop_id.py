from pathlib import Path

import bot_shop_authorization
import bot_web_console


def test_web_shop_selector_exposes_shop_id_and_legacy_shop_key_alias(monkeypatch):
    monkeypatch.setattr(
        bot_shop_authorization,
        "resolve_shop_identity",
        lambda shop_id: {"id": 41, "shop_id": shop_id, "seller": "Seller A"},
    )

    assert bot_web_console._web_shops(41, "shop-a") == [
        {"shop_id": "shop-a", "shop_key": "shop-a", "seller": "Seller A"}
    ]


def test_web_console_status_payload_sets_canonical_and_legacy_shop_fields():
    source = Path(bot_web_console.__file__).read_text(encoding="utf-8")
    assert '"shop_id": auth_row["shop_identity_key"]' in source
    assert 'status_data["shop_id"] = canonical_shop_id' in source
    assert 'status_data["shop_key"] = canonical_shop_id' in source
    assert 'SELECT shop_key AS shop_id,shop_key,seller FROM bot_client_shop_binding' in source
