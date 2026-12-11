"""Regressions for split knowledge managers and phrase preview parity."""
from pathlib import Path
ROOT = Path(__file__).resolve().parents[1]

def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")

def test_separate_managers_only_refresh_and_search_constructed_controls():
    s = read("src/Bot/Knowledge/KnowledgeV2BotReplyManagementPage.cs")
    assert "if (_presetManagerOnly) FilterPresets();\n            else FilterSources();" in s
    assert "if (_presetManagerOnly) RefreshPresets();\n            else RefreshSources();" in s
    assert "if (!_presetManagerOnly || _presetGrid == null) return;" in s
    assert "if (!_presetCatalogLoaded) return false;" in s
    assert "if (!CanEditPresetCatalog()) return;" in s

def test_knowledge_navigation_maps_legacy_children_to_real_hub_and_tabs():
    s = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    hub = s.split("private static string ResolveHubName", 1)[1].split("private void SelectNav", 1)[0]
    assert 'case "文本知识":' in hub
    assert 'case "图片知识": return "知识管理";' in hub
    tab = s.split("private static string ResolveTabKey", 1)[1].split("private void NotifyActivePageChanged", 1)[0]
    assert 'case "文本知识":' in tab
    assert 'case "短消息回复":\n                    return "短语直答";' in tab

def test_both_editors_bind_exact_shop_and_refuse_stale_or_failed_reads():
    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    short = read("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")
    preset = read("src/Bot/Knowledge/KnowledgeV2BotReplyManagementPage.cs")
    service = read("src/Bot/ChromeNs/BotReplyPresetService.cs")
    assert "RequireExactShop(string seller, string shopKey)" in ui
    assert "ShopContextLocator.ResolveRuntimeByShopKey(shopKey)" in ui
    assert "new LocalShortReplyManagerControl(_seller, _shopKey)" in ui
    manager = short.split("internal sealed class LocalShortReplyManagerControl", 1)[1]
    assert "RequireExactShop(_seller, _shopKey)" in manager
    assert "LoadForCurrentUi()" not in manager
    assert "SaveForCurrentUi(" not in manager
    assert "SaveForSellerUi(_seller, _all, _baseline)" in manager
    assert "_baseline = null;" in manager and "if (!EnsureCatalogLoaded()) return;" in manager
    assert "JsonConvert.SerializeObject(Load(shop))" in short
    assert "RequireExactShop(_seller, _shopKey)" in preset
    assert "GetPresets(shop.SellerNick, true)" in preset
    assert "SavePresets(shop.SellerNick, candidate, _presets)" in preset
    assert "if (throwOnError) throw;" in service
    assert "JsonConvert.SerializeObject(GetPresets(seller, true))" in service

def test_preview_matches_production_priority_and_does_not_consume_first_slot_on_phrase():
    s = read("src/Bot/Knowledge/KnowledgeV2SandboxConversation.cs")
    preview = s.split("private PreviewResult Preview(", 1)[1].split("private const int SandboxAiTimeoutSeconds", 1)[0]
    assert preview.index("EvaluateAutoReplyRule(message)") < preview.index("LocalShortReplyService.TryResolve(") < preview.index("FirstInquiryFixedReplyService.Load(_seller)")
    assert "previewOnly: true" in preview
    assert "&& prefix.Length == 0" not in preview
    assert "result.FirstInquiryConsumed" in s
    assert "miss.FirstInquiryConsumed = prefix.Length > 0;" in preview
    assert "direct.FirstInquiryConsumed = prefix.Length > 0;" in preview
    short = read("src/Bot/ChromeNs/DeterministicAutoReplyService.cs")
    assert "if (!previewOnly) SaveLocked(path, defaults, false);" in short
    assert 'if (previewOnly) return Clone(entries);' in short
