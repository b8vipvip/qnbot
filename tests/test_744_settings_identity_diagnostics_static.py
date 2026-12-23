from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def test_settings_identity_failure_has_machine_readable_reason_and_safe_guidance():
    source = (ROOT / "src" / "Bot" / "AssistWindow" / "Widget" / "RightPanel.SettingsEntry.cs").read_text(encoding="utf-8-sig")
    assert 'status=settings_identity_unresolved' in source
    assert '"shop_id_unresolved"' in source
    assert '"seller_display_unresolved"' in source
    assert 'titleClass=' in source
    assert 'shopRef=none' in source
    assert '稳定 TargetId/ShopKey 身份证据' in source
    assert '不能仅凭昵称猜测' in source


def test_settings_identity_failure_does_not_weaken_send_authority():
    source = (ROOT / "src" / "Bot" / "AssistWindow" / "Widget" / "RightPanel.SettingsEntry.cs").read_text(encoding="utf-8-sig")
    assert 'WndOption.MyShow(shopContext, Wnd)' in source
    assert 'ActiveShopSessionRegistry' not in source
    assert 'ValidateNativeSend' not in source


def test_settings_identity_dialog_uses_real_csharp_line_breaks():
    source = (ROOT / "src" / "Bot" / "AssistWindow" / "Widget" / "RightPanel.SettingsEntry.cs").read_text(encoding="utf-8-sig")
    assert r'"当前千牛接待窗口已经检测到，但尚未能唯一确认对应的店铺身份。\n\n"' in source
    assert r'+ guidance + "\n"' in source
