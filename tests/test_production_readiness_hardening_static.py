from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_startup_language_repair_is_non_destructive_while_qianniu_is_running():
    bootstrap = read("src/Bot/StartUp/BootStrap.cs")

    assert "LanguageStartupSafetyGate.CheckAndRepairLanguageSafely" in bootstrap
    assert "ActiveResourceHasCurrentMarkers" in bootstrap
    assert "TryGetActiveResourceZip" in bootstrap
    assert "QNInject.IsInjected(resourceDirectory.FullName)" in bootstrap
    assert "已由QNInject权威扫描确认为当前版本" in bootstrap
    assert "为保护登录态，本次启动不关闭WebView、不清缓存、不覆盖资源" in bootstrap
    assert "20260714-zh-cn-v9" not in bootstrap
    assert "20260713-hans-all-pages-v3" not in bootstrap

    gate = bootstrap[bootstrap.index("internal static class LanguageStartupSafetyGate"):]
    not_running = gate.index("if (!IsQianniuRunning())")
    legacy_repair = gate.index("LanguageRepairService.CheckAndRepairLanguage()")
    running_check = gate.index("TryGetActiveResourceZip")
    assert not_running < legacy_repair < running_check
    assert "KillWorkbenchProcesses" not in gate
    assert "StopQianniu" not in gate


def test_injection_self_heal_stays_alive_in_degraded_mode_without_qianniu_restart():
    repair = read("src/Bot/Update/BotUpdateStartupConnection.Fast.cs")

    assert "RunDegradedRecoveryAsync" in repair
    assert "DegradedRetryDelay = TimeSpan.FromSeconds(30)" in repair
    degraded = repair[repair.index("private static async Task RunDegradedRecoveryAsync"):]
    assert "while (true)" in degraded
    assert "AuthoritativeCdpSessionCount <= 0" in repair
    assert "snapshot.CdpReady" in repair
    assert "snapshot.InjectionConnected" in repair
    assert "MyWebSocketServer.WSocketSvrInst.Start();" in degraded
    assert "保护千牛进程与登录态" in degraded
    assert "保护千牛进程与登录态" in degraded
    assert "不会把standby页面误判为恢复成功" in degraded
    assert "TryRestartQianniuOnceAsync" not in degraded
    assert "process.Kill" not in degraded
    assert "QianniuRecoveryManager.RequestRecover" not in repair
    assert "KillQianniu" not in repair


def test_post_update_recovery_is_version_bound_but_non_destructive():
    repair = read("src/Bot/Update/BotUpdateStartupConnection.Fast.cs")
    health = read("src/Bot/Update/UpdateStartupHealthService.cs")

    assert "UpdateStartupHealthService.IsPostUpdateLaunchAuthorized()" in repair
    assert "UpdateStartupHealthService.IsPostUpdateStartupReady()" in repair
    assert "PostUpdateReconnectWindow = TimeSpan.FromSeconds(120)" in repair
    assert 'WaitForInjectionAsync(PostUpdateReconnectWindow, "post-update-preserve-session")' in repair
    assert "TryRestartQianniuOnceAsync" not in repair
    assert "Process.Start" not in repair
    assert "不自动重启千牛" in repair
    assert "不操作登录界面" in repair
    assert "IsPostUpdateLaunchAuthorized" in health
    assert "IsPostUpdateStartupReady" in health
    assert "QIANNIU_BOT_UPDATE_EXPECTED_VERSION" in health


def test_desk_scanner_rejects_login_and_workbench_shells_and_selects_one_desk_per_shop():
    finder = read("src/Bot/Automation/ChatDeskNs/Automators/QnAccountFinder.cs")

    assert "IsNonReceptionWorkbenchTitle" in finder
    assert 'value.IndexOf("千牛登录"' in finder
    assert 'value.Equals("千牛工作台"' in finder
    assert 'value.EndsWith("-千牛工作台"' in finder

    generic = finder[finder.index("public static bool IsGenericReceptionTitle"):finder.index("public static bool IsSystemNotificationTitle")]
    assert 'value.Equals("千牛工作台"' not in generic

    candidate = finder[finder.index("private static bool IsReceptionCandidate"):finder.index("private static int GetReceptionCandidateCount")]
    assert "IsNonReceptionWorkbenchTitle(title)" in candidate
    assert 'title.IndexOf("千牛"' not in candidate

    open_windows = finder[finder.index("public virtual IList<QnChatWnd> GetOpenChatWnds"):finder.index("private static int GetReceptionEvidenceScore")]
    assert ".GroupBy(candidate => candidate.ShopKey.Length > 0" in open_windows
    assert '? "shop:" + candidate.ShopKey' in open_windows
    assert ': "seller:" + candidate.Seller' in open_windows
    assert ".GroupBy(candidate => candidate.Seller" not in open_windows
    assert ".OrderByDescending(candidate => candidate.Score)" in open_windows
    assert ".ThenBy(candidate => candidate.Pid)" in open_windows
    assert ".ThenBy(candidate => candidate.Hwnd)" in open_windows
    assert "GetReceptionEvidenceScore" in open_windows


def test_imsdk_production_logging_is_sanitized_and_verbose_trace_is_opt_in():
    log = read("src/BotLib/Log.cs")

    assert 'ImsdkVerboseTraceEnvironmentKey = "QNBOT_IMSDK_VERBOSE_TRACE"' in log
    assert "NormalizeProductionDiagnostic" in log
    assert "IMSDK API扫描摘要" in log
    assert "IMSDK调用追踪摘要" in log
    assert "elapsed < 2000" in log
    assert "return null;" in log
    normalizer = log[log.index("internal static string NormalizeProductionDiagnostic"):log.index("private static bool IsImsdkVerboseTraceEnabled")]
    assert 'payload["targetId"]' not in normalizer
    assert 'payload["ccode"]' not in normalizer
    assert 'payload["conversation"]' not in normalizer

    server = read("src/Bot/ChromeNs/MyWebSocketServer.cs")
    assert 'wMsg.Type == "imsdkApiScan"' in server
    assert 'wMsg.Type == "imsdkInvokeTrace"' in server


def test_qnbot_status_logging_redacts_identity_and_coalesces_repeated_state():
    log = read("src/BotLib/Log.cs")
    server = read("src/Bot/ChromeNs/MyWebSocketServer.cs")

    assert 'Log.Info("千牛注入状态: " + wMsg.Response)' in server
    assert 'text.IndexOf("千牛注入状态:"' in log
    assert "return NormalizeInjectionStatus(text);" in log
    assert "InjectionStatusRepeatWindow = TimeSpan.FromSeconds(30)" in log

    status = log[log.index("private static string NormalizeInjectionStatus"):log.index("private static string ReadBooleanStatus")]
    assert 'JObject.Parse(json)' in status
    assert 'payload["loginNick"]' in status
    assert 'payload["conversationNick"]' in status
    assert 'sellerPresent=' in status
    assert 'buyerPresent=' in status
    assert 'payloadLength=' in status
    assert 'repeatsSuppressed=' in status
    assert "_suppressedInjectionStatusCount++" in status
    assert "return null;" in status
    assert 'summary += json' not in status
    assert 'summary += text' not in status
    assert 'return text' not in status

    assert 'ReadBooleanStatus(payload, "hasLoginID")' in status
    assert 'ReadBooleanStatus(payload, "hasImsdk")' in status
    assert 'ReadBooleanStatus(payload, "hasQN")' in status
    assert 'ReadBooleanStatus(payload, "hasVs")' in status
