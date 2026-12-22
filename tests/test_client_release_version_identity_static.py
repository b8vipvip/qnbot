from pathlib import Path

ROOT = Path(__file__).resolve().parents[1] / "src" / "Bot"

def test_display_version_uses_release_metadata():
    source = (ROOT / "StartUp/Params.cs").read_text(encoding="utf-8-sig")
    assert '"v" + Bot.UpdateNs.BotUpdateService.CurrentVersion' in source
    assert "VersionStr = ShareUtil.ConvertVersionToString" not in source

def test_runtime_reporting_uses_release_version():
    for path in ("ChromeNs/MyOpenAI.cs", "ChromeNs/BuyerStreamingReplyPipeline.cs",
                 "Options/CtlRobotOptions.ApiManagement.cs", "Knowledge/ClientDataCloudBackupService.cs",
                 "ChromeNs/BotWebConsoleSyncService.cs"):
        source = (ROOT / path).read_text(encoding="utf-8-sig")
        assert "Bot.UpdateNs.BotUpdateService.CurrentVersion" in source
        assert "/9.5.2" not in source
