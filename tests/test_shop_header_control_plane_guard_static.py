from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def test_openai_shop_headers_are_guarded_by_control_plane_and_shop_context():
    source = (ROOT / "src/Bot/ChromeNs/MyOpenAI.cs").read_text(encoding="utf-8")
    assert source.count("if (authority.IsControlPlane && authority.Shop != null)") >= 2
    assert source.count('request.Headers.TryAddWithoutValidation("X-Shop-Id", authority.Shop.ShopId);') >= 2
    assert source.count('request.Headers.TryAddWithoutValidation("X-Shop-Key", authority.Shop.ShopId);') >= 2


def test_api_tester_shop_headers_are_guarded_by_control_plane_endpoint_match():
    source = (ROOT / "src/Bot/Options/CtlRobotOptions.ApiManagement.cs").read_text(encoding="utf-8")
    guard = "if (controlPlaneUrl.Length > 0 && endpointUrl.StartsWith(controlPlaneUrl, StringComparison.OrdinalIgnoreCase))"
    assert guard in source
    block = source.split(guard, 1)[1].split("\n                        }", 1)[0]
    assert 'http.DefaultRequestHeaders.TryAddWithoutValidation("X-Shop-Id", activeShop.ShopId);' in block
    assert 'http.DefaultRequestHeaders.TryAddWithoutValidation("X-Shop-Key", activeShop.ShopId);' in block
