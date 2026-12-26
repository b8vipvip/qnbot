"""The missing-reception hint must tell users which Qianniu page to open."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def test_missing_reception_window_hint_explains_the_actual_user_action():
    source = (ROOT / "src/Bot/ControllerNs/DeskScanner.cs").read_text(encoding="utf-8-sig")
    assert "BuildReceptionWindowHint(qianniuRunning)" in source
    assert "internal static string BuildReceptionWindowHint(bool qianniuRunning)" in source
    assert "已检测到千牛进程，但还没有检测到接待会话窗口。" in source
    assert "尚未检测到千牛进程，请先启动千牛工作台。" in source
    assert "【客服/接待】或【接待】页面" in source
    assert "打开一个买家聊天会话" in source
    assert "仅停留在工作台首页、消息通知窗口或店铺管理页面不算接待窗口。" in source


def test_readme_has_a_short_reception_window_setup_guide():
    readme = (ROOT / "README.md").read_text(encoding="utf-8-sig")
    assert "## 千牛接待窗口说明" in readme
    assert "打开一个买家聊天会话" in readme
    assert "Bot 页面" in readme
