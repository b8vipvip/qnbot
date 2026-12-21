from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_tray_never_reconstructs_shop_labels_from_historical_profiles_without_live_qn():
    tray = read("src/Bot/AssistWindow/NotifyIcon/WndNotifyIcon.xaml.cs")
    refresh = tray.split("public async Task RefreshBoundSellerMenuAsync()", 1)[1]

    assert "if (contexts.Count == 0)" in refresh
    no_live_qn = refresh.split("if (contexts.Count == 0)", 1)[1].split(
        "var bound =", 1
    )[0]
    assert "notifyIcon.RemoveItem(tag)" in no_live_qn
    assert "_boundShopMenuTags.Clear()" in no_live_qn
    assert "return;" in no_live_qn
    assert "new ShopProfileStore" not in no_live_qn
    assert "profiles[0].ToContext()" not in no_live_qn


def test_tray_shop_names_are_rendered_only_after_live_qn_identity_is_resolved():
    tray = read("src/Bot/AssistWindow/NotifyIcon/WndNotifyIcon.xaml.cs")
    refresh = tray.split("public async Task RefreshBoundSellerMenuAsync()", 1)[1]

    assert "if (qn.Seller == null) continue;" in refresh
    assert "ShopContextLocator.ResolveRuntimeBySeller(qn)" in refresh
    assert refresh.index("if (contexts.Count == 0)") < refresh.index("var bound =")
    assert "profilesByKey.TryGetValue(key, out profile)" in refresh
