from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]

# Keep the cleaned Windows client thin and the Ubuntu service authoritative.
def text(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_bot_api_page_only_exposes_control_plane_connection():
    xaml = text("src/Bot/Options/CtlRobotOptions.xaml")
    code = text("src/Bot/Options/CtlRobotOptions.ControlPlane.cs")
    assert "统一 API 服务" in xaml
    assert "店铺授权由各店铺设置中的【配置本店 ShopAccessKey】独立管理" in xaml
    assert "客户端令牌" not in xaml
    assert "打开 API 管理后台" in xaml
    assert "Visibility=\"Collapsed\"" in xaml
    assert "服务端控制面" in code
    assert "ControlPlaneClientToken" not in code
    assert "AiEndpointStore.SaveEndpoints(new[] { endpoint })" in code


def test_control_plane_owns_upstream_testing_and_routing():
    app = text("services/api-control-plane/app.py")
    for value in [
        'impersonate="chrome"',
        '"responses_text"',
        '"chat_text"',
        '"legacy_text"',
        '"responses_vision"',
        '"chat_vision"',
        "backup_text_models_json",
        "auto_test_interval_hours",
        "protocol_candidates",
        "model_candidates",
        '@app.post("/v1/chat/completions")',
        '@app.post("/v1/responses")',
    ]:
        assert value in app


def test_upstream_keys_stay_on_server():
    bot = text("src/Bot/Options/CtlRobotOptions.ControlPlane.cs")
    server = text("services/api-control-plane/app.py")
    assert "上游供应商密钥不会保存在本机" in bot
    assert "api_key_cipher" in server
    assert "encrypt_secret" in server
    assert "decrypt_secret" in server


def test_image_build_uses_isolated_docker_config_without_skipping_gate():
    workflow = text(".github/workflows/api-control-plane-ci.yml")
    build_step = workflow.split("      - name: Build Ubuntu container\n", 1)[1].split(
        "      - name:", 1
    )[0]
    assert "if: needs.smart-plan.outputs.image_required == 'true'" in build_step
    assert "DOCKER_CONFIG: ${{ runner.temp }}/docker-config-anonymous" in build_step
    assert 'mkdir -p "$DOCKER_CONFIG"' in build_step


def test_runtime_router_modules_are_included_in_container_and_deployment_package():
    dockerfile = text("services/api-control-plane/Dockerfile")
    copy_line = next(line for line in dockerfile.splitlines() if line.startswith("COPY app.py "))
    assert "bot_shop_authorization.py" in copy_line
    assert (ROOT / "services" / "api-control-plane" / "bot_shop_authorization.py").is_file()
    assert "image_knowledge_chunk_transfer.py" in copy_line
    assert (ROOT / "services" / "api-control-plane" / "image_knowledge_chunk_transfer.py").is_file()

    workflow = text(".github/workflows/api-control-plane-ci.yml")
    package_step = workflow.split("      - name: Upload Ubuntu deployment package\n", 1)[1]
    assert "services/api-control-plane/image_knowledge_chunk_transfer.py" in package_step
