from pathlib import Path
import re

ROOT = Path(__file__).resolve().parents[1]


def read(rel):
    return (ROOT / rel).read_text(encoding="utf-8-sig")


def test_server_ocr_reuses_shop_control_plane_credentials():
    text = read("src/Bot/ChromeNs/LocalOcrService.cs")
    assert "ShopControlPlaneConnectionStore" in text
    assert "ResolveRuntimeByShopKey(shopKey)" in text
    assert "ResolveRuntimeBySellerNick" in text
    assert 'Source = "shop-control-plane"' in text
    assert "AiEndpointStore.GetEnabledEndpoints" in text  # compatibility fallback only
    assert "LocalOcrWorker.exe" not in text


def test_ocr_first_passes_seller_scope():
    text = read("src/Bot/ChromeNs/OcrFirstKnowledgeDecisionService.cs")
    assert "task.SellerNick," in text
    assert "task.ShopKey," in text
    assert "LocalOcrService.TryRecognizeAsync" in text


def test_runtime_reserves_threadpool_capacity_for_deadline_continuations():
    text = read("src/Bot/App.xaml.cs")
    assert "ThreadPool.GetMinThreads" in text
    assert "ThreadPool.SetMinThreads" in text
    assert "运行时线程池抗饥饿保护已启用" in text
    assert "Environment.ProcessorCount * 8" in text


def test_diagnostic_json_paths_do_not_use_first_last_brace_extraction():
    send = read("src/Bot/ChromeNs/SendFailureAnomalyService.cs")
    slow = read("src/Bot/ChromeNs/SlowResponseAnomalyService.cs")
    helper = read("src/Bot/ChromeNs/BuyerReplyOutputGuard.cs")
    assert "StructuredJsonObjectRecovery" in send
    assert "StructuredJsonObjectRecovery" in slow
    assert "ExtractBalancedObjects" in helper
    assert "inString" in helper and "escaped" in helper
    assert "LastIndexOf('}')" not in send
    assert "LastIndexOf('}')" not in slow


def test_handoff_docs_track_current_runtime_contract_instead_of_2026_08_pending_todos():
    incident = read("docs/QIANNIU_SEND_RELIABILITY_INCIDENTS.md")
    progress = read("docs/QIANNIU_CHAT_AUTOMATION_PROGRESS.md")
    handoff = read("docs/PROJECT_HANDOFF_CONTEXT.md")

    assert "bot-v1.1.1213" in incident
    assert "bot-v1.1.1139" in incident  # retained as historical incident evidence, not a pending TODO
    assert "BuyerActionAccepted" in progress
    assert "55 秒绝对期限覆盖" in progress
    assert "1.5 秒" in progress and "9 秒" in progress
    assert "当前没有开放 PR" in handoff
    assert "当前没有开放 Issue" in handoff
    current_release = re.search(r"当前正式客户端：`(bot-v1\.1\.\d+)`", handoff)
    assert current_release is not None
    release_baseline = handoff.split("## 3. Current release baseline", 1)[1]
    assert f"Latest stable release：`{current_release.group(1)}`" in release_baseline
    assert "真实千牛订单、双设备和多店 A→B→A 属于环境验收" in handoff



def test_current_handoff_release_baseline_uses_tag_only_and_preserves_environment_boundary():
    handoff = read("docs/PROJECT_HANDOFF_CONTEXT.md")
    progress = read("docs/QIANNIU_CHAT_AUTOMATION_PROGRESS.md")
    current_release = re.search(r"当前正式客户端：`(bot-v1\.1\.\d+)`", handoff)
    assert current_release is not None
    release_tag = f"GitHub Release tag `{current_release.group(1)}`"
    assert release_tag in handoff
    assert release_tag in progress
    assert "真实千牛订单、双设备和多店 A→B→A 属于环境验收" in handoff
    assert "当前没有开放 PR" in handoff
    assert "当前没有开放 Issue" in handoff
    for document in (handoff, progress):
        assert "https://" not in document.lower()
        assert "http://" not in document.lower()
