from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_windows_workflow_runs_runtime_recovery_probes_after_x64_build():
    workflow = read(".github/workflows/windows-build.yml")
    build = workflow.index("- name: Build Bot solution x64")
    auto_reply = workflow.index("- name: Run auto-reply multi-buyer concurrency runtime tests")
    delivery = workflow.index("- name: Run auto-delivery cross-process crash and restart runtime tests")
    image = workflow.index("- name: Run visual image knowledge lifecycle runtime tests")
    ui = workflow.index("- name: Run Windows knowledge center WPF UI operation acceptance")
    assert build < auto_reply < delivery < image < ui
    for script in (
        "tests\\windows\\test-auto-reply-concurrency.ps1",
        "tests\\windows\\test-auto-delivery-cross-process-recovery.ps1",
        "tests\\windows\\test-visual-image-knowledge-lifecycle.ps1",
        "tests\\windows\\test-knowledge-center-ui-acceptance.ps1",
    ):
        assert script in workflow
    parser = workflow[workflow.index("- name: Validate read-only acceptance diagnostics with Windows PowerShell 5.1 parser"):build]
    assert "test-auto-reply-concurrency.ps1" in parser
    assert "test-auto-delivery-cross-process-recovery.ps1" in parser
    assert "test-visual-image-knowledge-lifecycle.ps1" in parser
    assert "test-knowledge-center-ui-acceptance.ps1" in parser
    assert "test-knowledge-v2-device-comparator.ps1" in parser
    assert "test-auto-delivery-diagnostics.ps1" in parser
    assert "test-knowledge-v2-fact-scope.ps1" in parser
    assert "test-knowledge-v2-sqlite-recovery.ps1" in parser
    assert "test-updater-handoff-authority.ps1" in parser
    assert "powershell.exe -NoProfile -STA" in workflow


def test_auto_delivery_runtime_probe_exercises_the_production_ledger_across_crash_restart_cycles():
    script = read("tests/windows/test-auto-delivery-cross-process-recovery.ps1")
    assert "AutoDeliveryConfirmationLedger" in script
    assert "CrossProcessAtomicStateFile" in script
    assert "StatePath" in script
    assert "abandonedLease" in script
    assert "TryRecordIntent" in script
    assert "TryGetIntent" in script
    assert "MarkResolved" in script
    assert "Start-Process" in script
    assert "RedirectStandardOutput" in script
    assert "RedirectStandardError" in script
    assert "Wait-LedgerChild" in script
    assert "Get-LedgerChildDiagnostics" in script
    assert "WaitForExit(60000)" in script
    assert "StatusFile" in script
    assert "('-StatusFile ' + (Quote-ProcessArgument $statusPath))" in script
    assert "$arguments = $arguments -replace" not in script
    assert "WriteAllText($StatusFile, 'exit=0')" in script
    assert "WriteAllText($StatusFile, 'exit=10')" in script
    assert "status=" in script
    assert "crash-after-commit" in script
    assert "Stop-Process -Id $PID -Force" in script
    assert "first process to touch the ledger after the crash is a fresh child" in script
    assert "for ($cycle = 0; $cycle -lt 3; $cycle++)" in script
    assert "intent_persisted" in script
    assert "$duplicateStatus -ne 'exit=10'" in script
    assert "$resolvedStatus -ne 'exit=10'" in script
    assert "$expectedCount = 8 + 3 + 3" in script
    assert "finalRecords.Count -ne $expectedCount" in script
    assert "concurrent processes=8; uncertain crash/restart cycles=3" in script


def test_auto_reply_runtime_probe_exercises_parallel_buyers_turns_and_human_takeover():
    script = read("tests/windows/test-auto-reply-concurrency.ps1")
    assert "Parallel.For(0, buyerCount" in script
    assert "buyerCount, int turns" in script
    assert "Enum]::Parse($eventKindType, 'SellerHumanReply')" in script
    assert "runtime-human-reply-" in script
    assert "human seller reply incorrectly cancelled an in-flight buyer generation" in script
    assert "Enum]::Parse($eventKindType, 'BuyerWithdrawal')" in script
    assert "independent generation" in script
    assert "Buyer withdrawal cancelled an older independent generation" in script
    assert "Conversation cleanup did not cancel every outstanding generation" in script
    assert "TokenProperty(firstObservation).IsCancellationRequested" in script
    assert "TokenProperty(observation).IsCancellationRequested" in script
    assert "BotActivityCoordinator" in script
    assert "GetHumanInteractionVersion" in script
    assert "IsSafeToAutoFocus" in script
    assert "buyers=8; turnsPerBuyer=12" in script


def test_knowledge_v2_sqlite_recovery_probe_covers_three_device_recursive_merge_and_tombstones():
    script = read("tests/windows/test-knowledge-v2-sqlite-recovery.ps1")
    assert "$mergeDbC = Open-Db" in script
    assert "$threeProofABC = Invoke-AtomicHistoryMerge" in script
    assert "$threeProofABC.SourceRevisionIds.Count -eq 3" in script
    assert "Third offline device adopts the persisted delete tombstone" in script
    assert "Third device cannot resurrect a stale active snapshot" in script


def test_image_knowledge_runtime_probe_covers_ocr_lease_attachment_withdrawal_and_cloud_restore():
    script = read("tests/windows/test-visual-image-knowledge-lifecycle.ps1")
    for required in (
        "RecoverStaleProcessing",
        "TryMarkProcessing",
        "SaveAutomatic",
        "RecordKnowledgeLink",
        "RecordSourceAttachmentReference",
        "BuildOcrFallbackHitInfo",
        "MarkObservationWithdrawn",
        "Delete",
        "BuildCloudSyncRequest",
        "ApplyCloudSyncResponse",
        "ReconcilePendingEvidenceRevocations",
        "EvidenceRevocationPending",
        "base_revision",
        "revision'] = 6",
        "AnalyzeForManualAsync",
        "Manual OCR fallback uses the same OCR-line AND rule and leaves image description empty",
    ):
        assert required in script
    assert "Expired OCR worker cannot commit" in script
    assert "Original source attachment bytes are deleted" in script
    assert "Stale cloud upsert cannot resurrect" in script
    assert "Restoring image bytes never silently re-enables facts" in script


def test_windows_knowledge_center_acceptance_drives_real_wpf_controls_and_persists_edits():
    script = read("tests/windows/test-knowledge-center-ui-acceptance.ps1")
    image_page = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    assert 'window, "KnowledgeV2.ImageKnowledge.Editor.Window"' in image_page
    for required in (
        "FlaUI.UIA3.UIA3Automation",
        "$nativeDependencyRoot = Join-Path (Get-Location) 'src\\Bin'",
        "$nativeSqlitePath = Join-Path $nativeDependencyRoot 'sqlite3.dll'",
        "SetDllDirectory($nativeDependencyRoot)",
        '$env:PATH = "$bin;$nativeDependencyRoot;$env:PATH"',
        "Application]::Attach($TargetPid)",
        "KnowledgeCenterV2.Navigation",
        "KnowledgeCenterV2.HubTabs",
        "KnowledgeV2.Records.Add",
        "function Activate-EditorButton(",
        "$button.Focus()",
        "$button.Click($true)",
        "$invoke.Pattern.Invoke()",
        "$button.FocusNative()",
        "Before add action:",
        "UIA InvokePattern:",
        "Pointer click fallback:",
        "Native keyboard fallback:",
        "create knowledge",
        "edit knowledge",
        "[FlaUI.Core.Input.Keyboard]::Press",
        "$_.AutomationId -eq $id -and !$_.IsOffscreen -and $_.IsEnabled",
        "KnowledgeV2.Editor.Title",
        "KnowledgeV2.Editor.Answer",
        "KnowledgeV2.Editor.Cancel",
        "KnowledgeV2.Editor.Save",
        "[FlaUI.Core.Definitions.ControlType]::TabItem",
        "$imageTab.Patterns.SelectionItem",
        "$imageTabSelection.Pattern.Select()",
        "KnowledgeV2.ImageKnowledge.Grid",
        "KnowledgeV2.ImageKnowledge.Search",
        "KnowledgeV2.ImageKnowledge.ViewOriginal",
        "KnowledgeV2.ImageKnowledge.Status",
        "KnowledgeV2.ImageKnowledge.PreviewWindow",
        "KnowledgeV2.ImageKnowledge.PreviewImage",
        "function Find-OwnedWindowById(",
        "function Wait-OwnedWindowById(",
        "$ownerWindow.FindFirstDescendant($id)",
        "$desktop.FindFirstDescendant($id)",
        "Activate-ButtonAndWaitForOwnedWindow $imageViewButton",
        "Original list preview remains open after editor opened (same HWND)",
        "$originalListPreviewHandle = [int]$previewWindow.Properties.NativeWindowHandle.Value",
        "Activate-ButtonAndWaitForOwnedWindow $editorPreviewButton",
        "Editor view-original action reused the same preview HWND",
        "$editorPreviewHandle -ne $originalListPreviewHandle",
        "Patterns.Invoke",
        "Pointer click fallback",
        "$imageStatusText -match '共\\s*1\\s*条图片知识'",
        "Original list preview remains open after editor opened (same HWND)",
        "WriteableBitmap",
        "VisualImageKnowledgeService",
        "Bot.ShopScope.ShopSettingsScope",
        "$enterShopScope",
        "$shopSettingsScope.Dispose()",
        "$previewWindowWrapper.Close()",
        "Original image preview decoded",
        "$imageGrid.IsOffscreen -or $imageSearch.IsOffscreen",
        "Wait-EditorWindow",
        "Wait-EditorClosed",
        "Find-EditorWindow",
        "KnowledgeV2.Editor.Window",
        "$ownerWindow.FindFirstDescendant($id)",
        "$desktop.FindFirstDescendant($id)",
        "$imageEditorId = 'KnowledgeV2.ImageKnowledge.Editor.Window'",
        "'edit image knowledge' $imageEditorId",
        "'verify saved image knowledge edit' $imageEditorId",
        "Wait-EditorClosed $app $automation $window -id $imageEditorId",
        "Get-AllVisibleWindows",
        "$automation.GetDesktop().FindAllChildren()",
        "visibleWindows=",
        "function Wait-TopWindowById(",
        "function Activate-ButtonAndWaitForEditorClosed(",
        "Cancel persisted an unintended edit",
        "confirm discard edit",
        "Before cancel action:",
        "$cancel.IsOffscreen",
        "function Get-WindowTitle($window)",
        "(Get-WindowTitle $_) -eq $name -or $_.Name -eq $name",
        "WPF dispatcher exception",
        "这条修改将被取消，不应写入文本知识",
        "Saved edit did not persist",
        "Quote-ProcessArgument",
    ):
        assert required in script

    finder_start = script.index("function Wait-OwnedDiscardDialog(")
    finder_end = script.index("function Wait-TopWindowByName(", finder_start)
    finder = script[finder_start:finder_end]
    assert "KnowledgeV2.Editor.DiscardDialog" in finder
    assert "Get-AllVisibleWindows $application $automation" in finder
    assert "@($editorWindow,$ownerWindow)" in finder
    assert "$root.FindFirstDescendant($id)" in finder
    assert "$candidate.Properties.ProcessId.Value -ne $processId" in finder
    assert "$candidate.AutomationId -eq $id -and !$candidate.IsOffscreen -and $candidate.IsEnabled" in finder
    activate = script.index("$cancelInvoke.Pattern.Invoke()")
    cancel = script.index("$cancel.Click($true)", activate)
    confirm = script.index("$confirm = Wait-OwnedDiscardDialog $app $automation $window $editor $TargetPid")
    assert activate < cancel < confirm
    discard = script.index("$yes = Wait-Enabled (Wait-ElementById $confirm 'KnowledgeV2.Editor.Discard.Confirm')")
    close = script.index("Activate-ButtonAndWaitForEditorClosed $yes $app $automation $window 'confirm discard edit'")
    verify = script.index("if ($afterCancel -ne $OriginalAnswer)")
    verify_saved = script.index("if ($persisted -ne $UpdatedAnswer)")
    close_identity = script.index("$editor.AutomationId -ne 'KnowledgeV2.Editor.Window' -or $editor.Properties.ProcessId.Value -ne $TargetPid")
    window_wrapper = script.index("[FlaUI.Core.AutomationElements.Window]::new($editor.FrameworkAutomationElement)")
    close_saved_editor = script.index("$editorWindow.Close()", window_wrapper)
    wait_closed = script.index("Wait-EditorClosed $app $automation $window", close_saved_editor)
    open_image_tab = script.index("$imageTabSelection.Pattern.Select()", wait_closed)
    image_grid = script.index("$imageGrid = Wait-ElementById $window 'KnowledgeV2.ImageKnowledge.Grid'", open_image_tab)
    image_search = script.index("$imageSearch = Wait-ElementById $window 'KnowledgeV2.ImageKnowledge.Search'", image_grid)
    image_button = script.index("$imageViewButton = Wait-Enabled (Wait-ElementById $imageGrid 'KnowledgeV2.ImageKnowledge.ViewOriginal')", image_search)
    preview_window = script.index("$previewWindow = Activate-ButtonAndWaitForOwnedWindow $imageViewButton", image_button)
    preview_image = script.index("$previewImage = Wait-ElementById $previewWindow 'KnowledgeV2.ImageKnowledge.PreviewImage'", preview_window)
    preview_close = script.index("$previewWindowWrapper.Close()", preview_image)
    assert open_image_tab < image_grid < image_search < image_button < preview_window < preview_image < preview_close
    seed = script.index("# Seed one real shop-scoped image with valid PNG bytes.")
    show = script.index("$show.Invoke($null,[object[]]@($null,$seller,$shopKey))")
    assert seed < show
    dispose = script.index("$automation.Dispose()", preview_close)
    publish = script.index("[IO.File]::Move(($LogPath + '.result.tmp'), ($LogPath + '.result'))", dispose)
    child_exit = script.index("exit 0", publish)
    wait_process = script.index("$uiProcess.WaitForExit()", child_exit)
    deadline_failure = script.index("if ($completion.TimedOut)", wait_process)
    read_result = script.index("[IO.File]::ReadAllText($statusPath) -ceq 'passed'", deadline_failure)
    reject_failure = script.index("if (!$passed -or ($null -ne $exitCode -and $exitCode -ne 0))", read_result)
    assert image_search < dispose < publish < child_exit < wait_process < deadline_failure < read_result < reject_failure

    assert cancel < confirm < discard < close < verify < verify_saved
    assert verify_saved < close_identity < window_wrapper < close_saved_editor < wait_closed < open_image_tab
    assert "$editor.Close()" not in script

    ui = read("src/Bot/Knowledge/KnowledgeCenterV2Ui.cs")
    records = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    image = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    window = read("src/Bot/Knowledge/KnowledgeCenterWindow.cs")
    assert 'SetAutomationId(_nav, "KnowledgeCenterV2.Navigation")' in ui
    assert 'SetAutomationId(_tabs, "KnowledgeCenterV2.HubTabs")' in ui
    for automation_id in (
        "KnowledgeV2.Records.Add",
        "KnowledgeV2.Records.Search",
        "KnowledgeV2.Records.SearchButton",
        "KnowledgeV2.Records.EditRow",
        "KnowledgeV2.Editor.Title",
        "KnowledgeV2.Editor.Answer",
        "KnowledgeV2.Editor.Cancel",
        "KnowledgeV2.Editor.Save",
    ):
        assert automation_id in records
    assert 'SetAutomationId(_grid, "KnowledgeV2.ImageKnowledge.Grid")' in image
    assert 'SetAutomationId(_search, "KnowledgeV2.ImageKnowledge.Search")' in image
    assert 'SetAutomationId(\n                _listStatus, "KnowledgeV2.ImageKnowledge.Status")' in image
    assert 'factory.SetValue(System.Windows.Automation.AutomationProperties.AutomationIdProperty' in image
    assert 'factory.AddHandler(Button.ClickEvent, click, true)' in image
    assert 'image, "KnowledgeV2.ImageKnowledge.PreviewImage"' in image
    assert 'preview, "KnowledgeV2.ImageKnowledge.PreviewWindow"' in image
    assert 'SetAutomationId(this, "KnowledgeCenterV2.Window")' in window
    assert "var workArea = SystemParameters.WorkArea;" in records
    assert "var editorHeight = Math.Max(520, Math.Min(760, workArea.Height - 40));" in records

def test_knowledge_v2_repository_state_initializes_sqlite_once_per_shop_under_contention():
    source = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    assert "ConcurrentDictionary<string, Lazy<RepositoryState>> States" in source
    assert "LazyThreadSafetyMode.ExecutionAndPublication" in source
    assert ")).Value;" in source
    assert "ConcurrentDictionary.GetOrAdd may invoke its value factory more than once." in source
    get_state = source[source.index("private static RepositoryState GetState(ShopContext shop)"): ]
    assert "new Lazy<RepositoryState>(() =>" in get_state
    assert "new SQLiteHelper(path" in get_state

def test_knowledge_v2_discard_is_safe_before_lazy_editor_controls_are_created():
    source = read("src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs")
    discard = source[
        source.index("private void DiscardEditorChanges()"):
        source.index("private void CancelCurrentEdit()")
    ]
    assert "if (_title == null)" in discard
    assert "_editorDirty = false;" in discard
    assert "UpdateEditorActionState();" in discard
    assert "return;" in discard
    new_record = source[
        source.index("private void NewRecord()"):
        source.index("private void RollbackLastBotCorrection()")
    ]
    assert "DiscardEditorChanges();" in new_record
    assert "ShowEditorWindow(_selected, \"新增知识\");" in new_record


def test_compiled_restart_attaches_synthetic_fulfillment_receipts_without_replay():
    script = read("tests/windows/test-auto-delivery-cross-process-recovery.ps1")
    receipt = script.split("if ($Mode -eq 'receipt-recovery')", 1)[1].split(
        '$created = [bool]$tryRecord.Invoke', 1
    )[0]
    assert receipt.index("$tryGet.Invoke") < receipt.index("ClassifyAutoDeliveryPreflight")
    assert receipt.index("$classifier.Invoke") < receipt.index("$markResolved.Invoke")
    assert receipt.index("$markResolved.Invoke") < receipt.index("$tryRecord.Invoke")
    crash = script.split("if ($Mode -eq 'crash-after-commit')", 1)[1].split("if ($Mode -eq 'duplicate')", 1)[0]
    assert crash.index("if (!$created)") < crash.index("'.fake-dispatch'") < crash.index("Stop-Process")
    for case in ("matched", "missing", "wrong-scope", "ambiguous"):
        assert f"Case = '{case}'" in script
    assert "Start-LedgerChild -ChildMode 'receipt-recovery'" in script
    assert "$fakeDispatches.Count -ne $uncertainOrders.Count" in script
    assert "$receiptRows[0].Resolution -ne $scenario.Resolution" in script
    assert "Invoke-WebRequest" not in receipt
    assert "Invoke-RestMethod" not in receipt


def test_fulfillment_child_requires_exact_status_even_without_windows_exit_metadata():
    script = read("tests/windows/test-auto-delivery-cross-process-recovery.ps1")
    parent = script.split("foreach ($scenario in $receiptScenarios)", 1)[1].split(
        "$receiptDocument =", 1
    )[0]
    wait = parent.index("Wait-LedgerChild")
    optional_exit = parent.index("try { $receiptExitCode = $receipt.ExitCode } catch { }", wait)
    known_failure = parent.index("IsNullOrWhiteSpace([string]$receiptExitCode) -and $receiptExitCode -ne 0", optional_exit)
    required = parent.index("-not [IO.File]::Exists($receiptStatusPath)", known_failure)
    exact = parent.index("('receipt=' + $scenario.Expected)", required)
    assert wait < optional_exit < known_failure < required < exact
