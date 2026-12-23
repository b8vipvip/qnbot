from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def test_generic_reception_caption_still_binds_when_finder_has_exact_shopkey():
    scanner = (ROOT / "src" / "Bot" / "ControllerNs" / "DeskScanner.cs").read_text(encoding="utf-8-sig")

    # The native caption can be generic while QnAccountFinder has already resolved
    # the HWND to one canonical ShopKey using stable TargetId evidence.
    assert "if (desk != null && !string.IsNullOrWhiteSpace(chatWnd.ShopKey))" in scanner
    assert "ShopContextLocator.ResolveRuntimeByShopKey(chatWnd.ShopKey)" in scanner
    assert '"native-window-shopkey-identity", chatWnd.ShopKey' in scanner
    assert "canonicalSeller" in scanner

    # Generic captions must never be used as the seller identity, and title-only
    # compatibility remains restricted to non-generic titles.
    assert "desk, chatWnd.Name, \"native-window-shopkey-identity\", chatWnd.ShopKey" not in scanner
    assert "else if (desk != null && !QnAccountFinder.IsGenericReceptionTitle(chatWnd.Name))" in scanner


def test_shopkey_mapping_failure_is_diagnostic_and_does_not_guess_another_shop():
    scanner = (ROOT / "src" / "Bot" / "ControllerNs" / "DeskScanner.cs").read_text(encoding="utf-8-sig")
    assert "native_window_shopkey_bind_rejected" in scanner
    assert "native_window_shopkey_resolution_failed" in scanner
    assert "native_window_canonical_seller_missing" in scanner
    assert "MyWebSocketServer.DiagnosticRef" not in scanner
    assert "FirstOrDefault" not in scanner[scanner.index("if (desk != null && !string.IsNullOrWhiteSpace(chatWnd.ShopKey))"):scanner.index("if (desk != null && desk.AssistWindow != null)")]
