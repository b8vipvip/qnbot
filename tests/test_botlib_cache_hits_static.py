from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def test_cache_try_get_value_reports_a_successful_nonexpired_read():
    source = (ROOT / "src/BotLib/Collection/Cache.cs").read_text(encoding="utf-8-sig")
    method = source.split("public bool TryGetValue(", 1)[1].split("public VT GetValue", 1)[0]
    expired, hit = method.split("else", 1)
    assert "Remove(key);" in expired
    assert "rt = true;" not in expired
    assert hit.index("value = data.TheData;") < hit.index("rt = true;") < hit.index("return rt;")


def test_asset_cache_does_not_pin_an_unavailable_resource():
    source = (ROOT / "src/Bot/Asset/AssetImageHelper.cs").read_text(encoding="utf-8-sig")
    assert source.count("true, image => image != null);") == 2
