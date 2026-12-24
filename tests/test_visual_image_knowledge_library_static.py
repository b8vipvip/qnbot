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
        "SQLiteHelper",
        "$jValueType = $jsonAssembly.GetType('Newtonsoft.Json.Linq.JValue', $true)",
        "return ,$response",
        "[Activator]::CreateInstance($jValueType",
        "$sqliteCtor.GetParameters()[1].ParameterType",
        "$sqliteArgs = [object[]]::new(2)",
        "$sqliteArgs[0] = [string]$imageDbPath",
        "[string]$sourcePath = Join-Path $tempRoot 'buyer-original.png'",
        "$selectJobArgs[1] = [object[]]@([string]$jobId)",
        "$selectRetryArgs[1] = [object[]]@([string]$jobId)",
        "$recoveredRows = $selectJobs.Invoke($null,$selectJobArgs)",
        "$retryRows = $selectJobs.Invoke($null,$selectRetryArgs)",
        "Select-Object -First 1",
        "$replaceAllV2Args = [object[]]::new(2)",
        "$replaceAllV2Args[1] = $v2Records",
        "$selectTombstonesMethod = $imageServiceType.GetMethod('SelectTombstones',$flags)",
        "$tombstoneArgs[1] = [object[]]@([string]$saved.EntityId,[string]$shopKey,[string]$seller)",
        "$deleteIds = @($deleteRequest['deletes'] | ForEach-Object { [string]$_.id })",
        "$toUtcIsoMethod = $imageServiceType.GetMethod('ToUtcIso',$flags)",
        "$filteredTombstoneArgs[0] = [string]'where ShopKey = ? and Seller = ? and SyncDirty = 1 and IdentityRetiredOnly = 0 order by DeletedAtTicks asc, EntityId asc'",
        "$baseTombstones = $selectTombstonesMethod.Invoke($null,$baseTombstoneArgs)",
        "$dirtyTombstones = $selectTombstonesMethod.Invoke($null,$dirtyTombstoneArgs)",
        "$identityTombstones = $selectTombstonesMethod.Invoke($null,$identityTombstoneArgs)",
        "$filteredBeforeBuild = $selectTombstonesMethod.Invoke($null,$filteredTombstoneArgs)",
        "$filteredAfterBuild = $selectTombstonesMethod.Invoke($null,$filteredTombstoneArgs)",
        "$deletedTombstone.DeletedAtTicks",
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
    for required in (
        "FlaUI.UIA3.UIA3Automation",
        "Application]::Attach($TargetPid)",
        "KnowledgeCenterV2.Navigation",
        "KnowledgeCenterV2.HubTabs",
        "KnowledgeV2.Records.Add",
        "KnowledgeV2.Editor.Title",
        "KnowledgeV2.Editor.Answer",
        "KnowledgeV2.Editor.Cancel",
        "KnowledgeV2.Editor.Save",
        "$imageTabSelection.Pattern.Select()",
        "KnowledgeV2.ImageKnowledge.Grid",
        "KnowledgeV2.ImageKnowledge.Search",
        "KnowledgeV2.ImageKnowledge.ViewOriginal",
        "KnowledgeV2.ImageKnowledge.Status",
        "KnowledgeV2.ImageKnowledge.PreviewWindow",
        "KnowledgeV2.ImageKnowledge.PreviewImage",
        "KnowledgeV2.ImageKnowledge.Editor.ScrollViewer",
        "KnowledgeV2.ImageKnowledge.Preview.ScrollViewer",
        "function Move-WindowByCaption(",
        "function Assert-ScrollPatternMoves(",
        "function Assert-ScrollBarThumbDragMoves(",
        "mouse_event([uint32]0x0002",
        "mouse_event([uint32]0x0004",
        "Assert-ScrollBarThumbDragMoves $editorScrollViewer 'Vertical'",
        "Assert-ScrollBarThumbDragMoves $previewScrollViewer 'Horizontal'",
        "Assert-ScrollBarThumbDragMoves $previewScrollViewer 'Vertical'",
        "preview moved aside to expose editor scrollbar",
        "Both image windows remain open",
        "Preview moved below editor title bar while both windows remain open",
        "real mouse drag",
        "Image preview native title bar moved window",
        "Image editor native title bar moved independently",
        "Image editor vertical scrollbar works",
        "Image preview horizontal and vertical scrollbars work",
        "Find-OwnedWindowById(",
        "Wait-OwnedWindowById(",
        "Activate-ButtonAndWaitForOwnedWindow $imageViewButton",
        "Original list preview remains open after editor opened (same HWND)",
        "$originalListPreviewHandle = [int]$previewWindow.Properties.NativeWindowHandle.Value",
        "Activate-ButtonAndWaitForOwnedWindow $editorPreviewButton",
        "Editor view-original action reused the same preview HWND",
        "$editorPreviewHandle -ne $originalListPreviewHandle",
        "Patterns.Invoke",
        "Pointer click fallback",
        "$imageStatusText -match '共\\s*1\\s*条图片知识'",

        "WriteableBitmap",
        "VisualImageKnowledgeService",
        "Bot.ShopScope.ShopSettingsScope",
        "$enterShopScope",
        "$shopSettingsScope.Dispose()",
        "Original list preview remains open after editor opened (same HWND)",
        "Original list preview closed after save verification",
        "$previewWindowWrapper.Close()",
        "Original image preview decoded",
        "Wait-EditorClosed",
        "这条修改将被取消，不应写入文本知识",
        "Saved edit did not persist",
        "Quote-ProcessArgument",
    ):
        assert required in script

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
    assert 'SetAutomationId(root, "KnowledgeV2.ImageKnowledge.Root")' in image
    assert 'SetAutomationId(\n                _listStatus, "KnowledgeV2.ImageKnowledge.Status")' in image
    assert 'factory.SetValue(System.Windows.Automation.AutomationProperties.AutomationIdProperty' in image
    assert 'image, "KnowledgeV2.ImageKnowledge.PreviewImage"' in image
    assert 'preview, "KnowledgeV2.ImageKnowledge.PreviewWindow"' in image
    assert 'SetAutomationId(this, "KnowledgeCenterV2.Window")' in window


def test_ocr_fallback_joins_each_recognized_line_as_one_and_term():
    auto = read("src/Bot/ChromeNs/VisualImageKnowledgeAutoImportService.cs")
    fallback = auto.split("private static string BuildOcrFallbackHitInfo(", 1)[1].split(
        "private static string RedactSensitiveText(", 1
    )[0]
    assert r'Regex.Split(safeText, @"[\r\n]+")' in fallback
    assert 'string.Join("|", terms)' in fallback
    assert "IsValidHitInfoRules(line)" in fallback
    assert 'Regex.Replace(line, @"[|｜]+", " ")' in fallback


def test_automatic_image_knowledge_deduplicates_by_normalized_ocr_text():
    auto = read("src/Bot/ChromeNs/VisualImageKnowledgeAutoImportService.cs")
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    process = auto.split("private static async Task ProcessJobAsync(", 1)[1].split(
        "private static void NotifyKnowledgeCreated(", 1
    )[0]
    save = service.split("internal static VisualImageKnowledgeEntry SaveAutomatic(", 1)[1].split(
        "internal static bool IsValidHitInfoRules(", 1
    )[0]
    assert "FindByOcrText(" in process
    assert "FindByOcrTextUnsafe(" in save
    assert "NormalizeOcrForDedup" in service
    assert "OcrText" in service
    assert "ShopKey" in service and "Seller" in service


def test_image_preview_is_modeless_and_hit_info_has_line_preserving_auto_organizer():
    image = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    preview = image.split("private void ShowImagePreview(", 1)[1].split(
        "private static UIElement BuildPreviewContent(", 1
    )[0]
    assert "preview.Show();" in preview
    assert "preview.ShowDialog();" not in preview
    editor = image.split("private void OpenEditorWindow(", 1)[1].split(
        "private UIElement BuildEditorContent(", 1
    )[0]
    assert "window.Show();" in editor
    assert "window.Activate();" in editor
    assert "window.ShowDialog();" not in editor
    assert "var owner = Window.GetWindow(this);" in preview
    assert "var placementOwner = _editorWindow ?? owner;" in preview
    assert "if (_previewWindow != null && _previewWindow.IsVisible)" in preview
    assert "if (owner != null) preview.Owner = owner;" in preview
    assert "_previewWindow.Close();" not in preview
    assert "_previewWindow.Activate();" in preview
    assert "KnowledgeV2.ImageKnowledge.Editor.ViewOriginal" in image
    assert "factory.AddHandler(Button.ClickEvent, click, true)" in image
    assert "KnowledgeV2.ImageKnowledge.NormalizeHitInfo" in image
    assert "KnowledgeV2.ImageKnowledge.HitInfo" in image
    assert "KnowledgeV2.ImageKnowledge.Description" in image
    assert "KnowledgeV2.ImageKnowledge.Save" in image
    assert "WindowStyle = WindowStyle.SingleBorderWindow" in image
    assert "KnowledgeV2.ImageKnowledge.Editor.ScrollViewer" in image
    assert "KnowledgeV2.ImageKnowledge.Preview.ScrollViewer" in image
    assert "var dragHandle = new Button" not in image
    assert "Preview.DragHandle" not in image
    assert "previewWindow.DragMove();" not in image
    assert "ResizeMode = ResizeMode.CanResizeWithGrip" in image
    organizer = image.split("internal static string OrganizeHitInfoSeparators(", 1)[1].split(
        "private void NormalizeHitInfo(", 1
    )[0]
    assert r'Regex.Split(value ?? string.Empty, @"(\r\n|\r|\n)")' in image
    assert r'Regex.Replace(line, @"[^\S\r\n]+", "|")' in organizer
    assert r'Regex.Replace(line, @"\|{2,}", "|")' in organizer
    assert "string.Concat(parts)" in organizer


def test_image_hit_info_and_terms_match_without_order_or_position_constraints():
    service = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    matcher = service.split("private static bool TryMatchHitInfo(", 1)[1].split(
        "private static string BuildContext(", 1
    )[0]
    assert "rule.All(term => normalizedOcr.Contains(term))" in matcher
    assert "AND keywords match regardless of OCR order and position" in read(
        "tests/windows/test-visual-image-knowledge-lifecycle.ps1"
    )
    image = read("src/Bot/Knowledge/KnowledgeV2VisualUnderstandingPage.cs")
    assert "顺序/位置不限" in image
    assert "未用 | 分隔的整段文字会被当作一个关键词" in image
    web = read("services/api-control-plane/static/bot-web.html")
    assert "顺序/位置不限" in web
    assert "未用 | 分隔的整段文字会作为一个关键词" in web


def test_auto_import_uses_canonical_shop_id_in_memory_and_legacy_shop_key_storage():
    auto = read("src/Bot/ChromeNs/VisualImageKnowledgeAutoImportService.cs")
    assert "Enqueue(\n            string shopId, string seller" in auto
    assert "var jobId = Sha256(shopId + \"|\" + messageKey);" in auto
    assert "ResolveRuntimeByShopId(job.ShopKey)" in auto
    assert "ResolveRuntimeByShopId(shopId)" in auto
    assert "string.Equals(shop.ShopId, shopId" in auto
    assert "string.Equals(shop.ShopId, job.ShopKey" in auto
    assert "public string ShopKey { get; set; }" in auto
    assert "ShopKey text not null" in auto
    assert "where JobId = ?" in auto
