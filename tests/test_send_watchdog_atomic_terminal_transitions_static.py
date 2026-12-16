from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")




def test_app_startup_bootstraps_durable_send_watchdog_recovery():
    app = read("src/Bot/App.xaml.cs")
    watchdog = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    assert "SendDeliveryWatchdog.InitializeForApp()" in app
    assert "public static void InitializeForApp()" in watchdog
    observed = watchdog.split("public static void OnBuyerMessageObserved", 1)[1].split(
        "public static bool ExpectDelivery", 1
    )[0]
    assert "EnsureRecovered();" in observed


def test_send_watchdog_persists_pending_checks_and_recovers_without_replaying_sends():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    assert "class SendDeliveryWatchdogPendingRow" in source
    assert "create table if not exists SendDeliveryWatchdogPendingRow" in source
    assert "private static bool PersistPending(" in source
    assert "private static bool PersistTerminal(" in source
    recovery = source.split("private static void EnsureRecovered()", 1)[1].split(
        "public static void OnBuyerMessageObserved", 1
    )[0]
    assert "where Terminal=0 order by UpdatedAtTicks desc" in recovery
    assert "if (pending.Started == 0 || pending.PhysicalAttemptStarted == 0)" in recovery
    assert "PhysicalAttemptStarted integer not null default 0" in source
    assert "alter table SendDeliveryWatchdogPendingRow add column PhysicalAttemptStarted integer not null default 1" in source
    assert "PhysicalAttemptStarted = Interlocked.CompareExchange(ref pending.PhysicalAttemptStarted, 0, 0)" in source
    assert "MarkPhysicalSendStarted(" in source
    assert "MarkPhysicalSendRejected(" in source
    assert "pair.Value.PhysicalAttemptStarted == 0" in source
    assert "recoveries.Add(Tuple.Create(pending, remaining))" in recovery
    assert "foreach (var recovery in recoveries)" in recovery
    assert "Activate(recovery.Item1, recovery.Item2)" in recovery
    assert "// Activate outside StoreSync" in recovery
    assert "never replays a send" in source
    assert "SendText" not in recovery
    assert "Delivered integer not null default 0" in source
    assert "alter table SendDeliveryWatchdogPendingRow add column Delivered" in source
    assert "where Terminal<>0 and Delivered<>0 and UpdatedAtTicks>=?" in recovery
    assert "PersistTerminal(pending, submissionTicks > 0)" in source
    assert "RememberKnownBotAnswer(pending)" in source


def test_each_pending_delivery_has_one_terminalization_lock():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    pending = source.split("private sealed class PendingDelivery", 1)[1].split(
        "public static void OnBuyerMessageObserved", 1
    )[0]
    assert "public readonly object Sync = new object();" in pending
    assert "public int Terminal;" in pending


def test_submission_evidence_and_timeout_share_the_same_terminal_lock():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    submission = source.split("public static bool MarkSubmissionAccepted", 1)[1].split(
        "public static int CancelPending", 1
    )[0]
    timeout = source.split("await Task.Delay(Math.Max(0, delayMilliseconds));", 1)[1].split(
        "public static bool ConfirmDelivery", 1
    )[0]
    assert "lock (pending.Sync)" in submission
    assert "pending.Terminal != 0" in submission
    assert "pair.Value.PhysicalAttemptStarted != 0" in submission
    assert "pending.PhysicalAttemptStarted == 0" in submission
    assert "Pending.TryGetValue(pending.Id, out current)" in submission
    assert "if (matches.Count != 1) return false;" in submission
    assert "lock (pending.Sync)" in timeout
    assert "Pending.TryRemove(pending.Id, out removed)" in timeout
    assert "pending.Terminal = 1;" in timeout
    assert "submissionTicks = Interlocked.Read(ref pending.SubmissionAcceptedTicks);" in timeout
    assert "supersededByManual =" in timeout


def test_echo_manual_takeover_and_cancel_cannot_mutate_a_terminal_delivery():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    for start, end in (
        ("public static int CancelPending", "public static int MarkManualTakeover"),
        ("public static int MarkManualTakeover", "public static int CancelConversation"),
        ("public static int CancelConversation", "private static PendingDelivery FindPending"),
        ("public static bool ConfirmDelivery", "public static bool IsKnownBotAnswer"),
    ):
        method = source.split(start, 1)[1].split(end, 1)[0]
        assert "lock (pending.Sync)" in method
        assert "pending.Terminal != 0" in method
        if start == "public static int CancelPending":
            # A durable claim is distinct from physical dispatch. Cancellation can
            # clear an undispatched claim, but must retain any possible real send.
            assert "pair.Value.PhysicalAttemptStarted == 0" in method
            assert method.index("lock (pending.Sync)") < method.index(
                "Interlocked.CompareExchange(ref pending.PhysicalAttemptStarted, 0, 0) != 0"
            ) < method.index("Pending.TryRemove(")
            assert "|| !ReferenceEquals(current, pending)) continue;" in method
        assert "Pending.TryGetValue(" in method
        assert "pending.Terminal = 1;" in method or "SupersededByManual" in method


def test_watchdog_keeps_checkpoint_until_sqlite_terminal_transition_is_verified():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    persist = source.split("private static bool PersistTerminal(", 1)[1].split(
        "private static void RememberKnownBotAnswer", 1
    )[0]
    timeout = source.split("await Task.Delay(Math.Max(0, delayMilliseconds));", 1)[1].split(
        "public static bool ConfirmDelivery", 1
    )[0]
    assert "where Id = ? limit 1" in persist
    assert "persisted.Terminal != 0" in persist
    assert "persisted.Delivered == (delivered ? 1 : 0)" in persist
    assert timeout.index("PersistTerminal(pending, submissionTicks > 0)") < timeout.index(
        "Pending.TryRemove(pending.Id, out removed)"
    )
    assert "if (!PersistTerminal(pending, submissionTicks > 0))" in timeout
    assert "pending.Terminal = 0;" in timeout
    assert "Interlocked.Exchange(ref pending.VerificationScheduled, 0);" in timeout
    assert "Activate(pending, 5000);" in timeout
    assert "不发布成功/失败结果" in timeout


def test_accepted_send_proof_retries_durable_checkpoint_without_becoming_a_send_retry():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    retry = source.split("private static void SchedulePendingPersistenceRetry(", 1)[1].split(
        "private static bool PersistTerminal(", 1
    )[0]
    accepted = source.split("public static bool MarkSubmissionAccepted(", 1)[1].split(
        "public static int CancelPending(", 1
    )[0]
    assert "for (var attempt = 0; attempt < 6; attempt++)" in retry
    assert "Task.Delay(500 * (attempt + 1))" in retry
    assert "PersistPending(pending)" in retry
    assert "pending.Terminal != 0" in retry
    assert "ReferenceEquals(current, pending)" in retry
    assert "SchedulePendingPersistenceRetry(pending);" in accepted
    assert accepted.index("Interlocked.Exchange(ref pending.SubmissionAcceptedTicks") < accepted.index("SchedulePendingPersistenceRetry(pending);")
    assert "Keep the in-memory accepted proof" in accepted
    assert "false send failure" in accepted


def test_terminal_reply_turn_cleans_only_unstarted_delivery_watchdog_expectations():
    progress = read("src/Bot/ChromeNs/ResponseProgressTracker.cs")
    watchdog = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    for start, end in (
        ("public static void Fail(", "public static void Cancel("),
        ("public static void Cancel(", "public static void Complete("),
    ):
        method = progress.split(start, 1)[1].split(end, 1)[0]
        assert "CancelUnstartedDeliveryExpectation(" in method

    complete = progress.split("public static void Complete(", 1)[1].split(
        "private static void CancelUnstartedDeliveryExpectation", 1
    )[0]
    assert "CancelUnstartedDeliveryExpectation(" in complete

    cleanup = progress.split("private static void CancelUnstartedDeliveryExpectation(", 1)[1].split(
        "private static void PromoteCurrentTurn", 1
    )[0]
    assert "entry.Answer" in cleanup
    assert "SendDeliveryWatchdog.CancelPending(" in cleanup

    cancel = watchdog.split("public static int CancelPending(", 1)[1].split(
        "public static int MarkManualTakeover(", 1
    )[0]
    assert "pair.Value.PhysicalAttemptStarted == 0" in cancel
    assert "pending.PhysicalAttemptStarted, 0, 0) != 0" in cancel
    assert "Pending.TryRemove(" in cancel


def test_terminal_turn_cleanup_uses_compare_and_swap_for_current_conversation_pointer():
    progress = read("src/Bot/ChromeNs/ResponseProgressTracker.cs")
    remove = progress.split("private static bool TryRemoveTurn(", 1)[1].split(
        "private static void CleanupEntries", 1
    )[0]
    assert "((ICollection<KeyValuePair<string, string>>)CurrentTurns).Remove(" in remove
    assert "new KeyValuePair<string, string>(conversationKey, turnKey)" in remove
    assert "CurrentTurns.TryUpdate(conversationKey, replacement.TurnKey, turnKey)" in remove
    assert "CurrentTurns.TryRemove(conversationKey, out ignored)" not in remove
    assert "CurrentTurns[conversationKey] = replacement.TurnKey" not in remove

def test_expired_echo_cache_cleanup_preserves_concurrent_refresh():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    cleanup = source.split("private static void CleanupKnownAnswers()", 1)[1].split("private static string ConversationKey", 1)[0]
    assert "((ICollection<KeyValuePair<string, DateTime>>)KnownBotAnswers).Remove(pair)" in cleanup
    assert "KnownBotAnswers.TryRemove(pair.Key" not in cleanup

def test_watchdog_probe_evidence_is_bound_to_physical_attempt_start():
    from pathlib import Path
    source = (Path(__file__).resolve().parents[1] / "src/Bot/ChromeNs/SendDeliveryWatchdog.cs").read_text(encoding="utf-8-sig")
    assert "HasRecentBotEcho(pending.Buyer, pending.Answer, physicalStartedAt)" in source
    assert "latestPhysicalStart != physicalStartedAt || latestElapsed < VerifyDelayMilliseconds" in source
    assert "pending.PhysicalAttemptGeneration != physicalGeneration" in source
    assert "physicalGeneration = pending.PhysicalAttemptGeneration" in source


def test_rejected_physical_attempt_persistence_failure_preserves_original_start():
    from pathlib import Path
    source = (Path(__file__).resolve().parents[1] / "src/Bot/ChromeNs/SendDeliveryWatchdog.cs").read_text(encoding="utf-8-sig")
    rejected = source.split("public static bool MarkPhysicalSendRejected", 1)[1].split("public static bool MarkSubmissionAccepted", 1)[0]
    assert "var originalPhysicalStart = pending.WatchStartedAt;" in rejected
    assert "pending.PhysicalAttemptGeneration++;" in rejected
    assert "pending.WatchStartedAt = originalPhysicalStart;" in rejected

def test_text_echo_does_not_confirm_multiple_pending_watchdogs():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    confirm = source.split("public static bool ConfirmDelivery", 1)[1].split("internal static bool TryGetPhysicalEvidenceSince", 1)[0]
    assert confirm.index("if (matched.Count > 1) return false;") < confirm.index("foreach (var pair in matched)")


def test_submission_proof_requires_one_live_physical_watchdog_before_mutation():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    accepted = source.split("public static bool MarkSubmissionAccepted(", 1)[1].split(
        "public static int CancelPending(", 1
    )[0]
    live = accepted.index("pair.Value.Terminal == 0")
    unique = accepted.index("if (matches.Count != 1) return false;", live)
    chosen = accepted.index("var pending = matches[0];", unique)
    lock = accepted.index("lock (pending.Sync)", chosen)
    identity = accepted.index("!ReferenceEquals(current, pending)) return false;", lock)
    evidence = accepted.index("pending.SubmissionEvidence = evidence;", identity)
    persist = accepted.index("PersistPending(pending)", evidence)
    cache = accepted.index("KnownBotAnswers[", persist)
    assert live < unique < chosen < lock < identity < evidence < persist < cache
    assert "foreach" not in accepted


def test_order_history_confirmation_respects_attempt_boundary_and_not_text_cache():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    reconcile = source.split("internal static void ReconcileVerifiedOrderDelivery", 1)[1].split(
        "private static PendingDelivery FindPending", 1
    )[0]
    scope = reconcile.index("ResolveShop(seller, shopKey)")
    scoped_confirm = reconcile.index("ConfirmDeliveryCore(seller, buyer, answer, shopKey, notBefore)")
    ledger = reconcile.index("WatchStartedAtTicks>=?", scoped_confirm)
    assert scope < scoped_confirm < ledger
    assert "if (shopKey.Length == 0 || notBefore == DateTime.MinValue) return;" in reconcile
    assert "ConfirmDelivery(seller, buyer, answer, shopKey)" not in reconcile

    confirm = source.split("private static bool ConfirmDeliveryCore", 1)[1].split(
        "internal static bool TryGetPhysicalEvidenceSince", 1
    )[0]
    lock = confirm.index("lock (pending.Sync)")
    check = confirm.index("pending.WatchStartedAt < minimumPhysicalStart.Value", lock)
    exclude_operator = confirm.index("IsOperatorSource(pending.Source)", check)
    terminal = confirm.index("PersistTerminal(pending, true)", exclude_operator)
    skip_cache = confirm.index("if (minimumPhysicalStart.HasValue) return false;", terminal)
    cache = confirm.index("KnownBotAnswers.TryGetValue", skip_cache)
    assert lock < check < exclude_operator < terminal < skip_cache < cache


def test_physical_attempt_checkpoint_never_grants_two_dispatches():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    mark, acquire = source.split("public static bool MarkPhysicalSendStarted(", 1)[1].split(
        "private static bool TryStartPhysicalAttemptLocked(", 1
    )
    acquire = acquire.split("public static bool MarkPhysicalSendRejected(", 1)[0]
    lock = mark.index("lock (pending.Sync)")
    current = mark.index("!ReferenceEquals(current, pending)", lock)
    delegation = mark.index("TryStartPhysicalAttemptLocked(pending, () => PersistPending(pending))")
    assert lock < current < delegation
    refuse = acquire.index("if (pending.Started == 0 || pending.PhysicalAttemptStarted != 0) return false;")
    latch = acquire.index("Interlocked.Exchange(ref pending.PhysicalAttemptStarted, 1)", refuse)
    persist = acquire.index("if (persist()) return true;", latch)
    clear = acquire.index("Interlocked.Exchange(ref pending.PhysicalAttemptStarted, 0)", persist)
    assert refuse < latch < persist < clear


def test_progress_burst_consolidation_preserves_new_current_turn():
    progress = read("src/Bot/ChromeNs/ResponseProgressTracker.cs")
    merge = progress.split("private static void ConsolidatePendingBurstEntries(", 1)[1].split(
        "private static bool QuestionIncluded(", 1
    )[0]
    assert "CurrentTurns[conversationKey] =" not in merge
    assert "while (Entries.ContainsKey(selectedTurnKey))" in merge
    assert "CurrentTurns.TryAdd(conversationKey, selectedTurnKey)" in merge
    assert merge.index("if (Entries.ContainsKey(existingCurrent)) return;") < merge.index(
        "CurrentTurns.TryUpdate(conversationKey, selectedTurnKey, existingCurrent)"
    )


def test_observed_seller_echo_checks_source_and_receipt_under_physical_attempt_lock():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    raw = source.split("internal static bool ConfirmObservedSellerEcho(", 1)[1].split(
        "private static bool ConfirmDeliveryCore", 1
    )[0]
    assert "IncomingMessageSafety.TryGetMessageTimeUpperBound(message, out sourceUpperBound)" in raw
    assert "ReceivedAt >= physicalStart" in raw
    assert "SourceUpperBound >= physicalStart" in raw
    core = source.split("private static bool ConfirmDeliveryCore", 1)[1].split(
        "internal static bool TryGetPhysicalEvidenceSince", 1
    )[0]
    assert core.index("lock (pending.Sync)") < core.index(
        "!rawEcho.CanConfirm(pending.WatchStartedAt)"
    ) < core.index("PersistTerminal(pending, true)")
    assert core.index("if (rawEcho != null) return false;") < core.index("KnownBotAnswers.TryGetValue")

    monitor = read("src/Bot/ChromeNs/QnRuntimeSafetyMonitor.cs")
    marked = monitor.split("var botAuthoredText = texts.FirstOrDefault(IsExplicitBotAuthoredReply);", 1)[1].split(
        "if (IsSellerReplyOlderThanLatestBuyerTurn", 1
    )[0]
    assert "MarkDeliveryConfirmed" not in marked
    assert "continue;" in marked


def test_captured_transport_rejection_cannot_retire_a_new_physical_generation():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    capture = source.split("internal static bool TryCapturePhysicalSendStarted", 1)[1].split(
        "private static bool TryStartPhysicalAttemptLocked", 1
    )[0]
    assert "string.IsNullOrWhiteSpace(expectedWatchdogId)" in capture
    assert "!string.Equals(pending.Id, expectedWatchdogId, StringComparison.Ordinal)" in capture
    assert capture.index("lock (pending.Sync)") < capture.index(
        "TryStartPhysicalAttemptLocked(pending, () => PersistPending(pending))"
    ) < capture.index("attempt = new CapturedPhysicalSend")
    retire = source.split("internal static bool TryCancelRejectedPhysicalSend", 1)[1].split(
        "private static bool TryResetPhysicalAttemptLocked", 1
    )[0]
    assert "!ReferenceEquals(pending, attempt.PendingIdentity)" in retire
    assert retire.index("lock (pending.Sync)") < retire.index(
        "pending.PhysicalAttemptGeneration != attempt.Generation"
    ) < retire.index("TryResetPhysicalAttemptLocked") < retire.index("PersistTerminal(pending)")
    assert "pending.SubmissionAcceptedTicks > 0" in retire


def test_cdp_no_submission_resets_only_its_captured_physical_attempt():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    reset = source.split("internal static bool TryResetRejectedPhysicalSend", 1)[1].split(
        "internal static bool TryCancelRejectedPhysicalSend", 1
    )[0]
    assert "!ReferenceEquals(pending, attempt.PendingIdentity)" in reset
    assert reset.index("lock (pending.Sync)") < reset.index(
        "pending.PhysicalAttemptGeneration != attempt.Generation"
    ) < reset.index("TryResetPhysicalAttemptLocked")
    assert "pending.SubmissionAcceptedTicks > 0" in reset
    assert "pending.PhysicalAttemptStarted == 0" in reset
    assert "PersistPending(pending)" in reset
    assert "PersistTerminal" not in reset
    assert "TryRemove" not in reset


def test_physical_attempt_id_schema_migrates_existing_rows_and_survives_reopen(tmp_path):
    import re
    import sqlite3

    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    create = re.search(r'DbHelper\.Db\.Execute\("(create table if not exists SendDeliveryWatchdogPendingRow [^"]+)"\)', source)[1]
    migrate = re.search(r'DbHelper\.Db\.Execute\("(alter table SendDeliveryWatchdogPendingRow add column PhysicalAttemptId [^"]+)"\)', source)[1]
    path = tmp_path / "watchdog.sqlite"
    with sqlite3.connect(path) as db:
        db.execute(create.replace(",PhysicalAttemptId text", ""))
        db.execute("insert into SendDeliveryWatchdogPendingRow(Id,Started,PhysicalAttemptStarted) values('legacy',1,1)")
        db.execute(migrate)
        db.execute(
            "insert into SendDeliveryWatchdogPendingRow(Id,Started,PhysicalAttemptStarted,PhysicalAttemptId) values('new',1,1,?)",
            ("1" * 32,),
        )
    db.close()
    with sqlite3.connect(path) as reopened:
        assert reopened.execute("select Id,PhysicalAttemptId from SendDeliveryWatchdogPendingRow order by Id").fetchall() == [
            ("legacy", None), ("new", "1" * 32),
        ]
    reopened.close()

    with sqlite3.connect(":memory:") as fresh:
        fresh.execute(create)
        assert any(row[1] == "PhysicalAttemptId" for row in fresh.execute("pragma table_info(SendDeliveryWatchdogPendingRow)"))
    fresh.close()
    assert "PhysicalAttemptId = pending.PhysicalAttemptId" in source
    assert "PhysicalAttemptId = RestorePhysicalAttemptId(row)" in source
    assert "Guid.TryParseExact(row.PhysicalAttemptId, " in source


def test_receipt_claim_storage_is_separate_and_commits_before_returning_ownership():
    project = read("src/Bot/Bot.csproj")
    store = read("src/Bot/ChromeNs/SellerReceiptClaimStore.cs")
    watchdog = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    assert r'ChromeNs\SellerReceiptClaimStore.cs' in project
    assert '"send-receipt-claims.sqlite3"' in store
    assert "PRAGMA journal_mode=WAL" in store and "PRAGMA synchronous=FULL" in store
    assert 'db.ExecuteScalar<int>("PRAGMA synchronous") != 2' in store
    assert 'db.Execute("BEGIN IMMEDIATE")' in store and 'db.Execute("ROLLBACK")' in store
    assert store.index('db.Execute("COMMIT")') < store.index("parsed == physicalAttemptId")
    assert "INSERT OR IGNORE" in store and "SELECT AttemptId" in store
    assert "ReceiptKey BLOB PRIMARY KEY NOT NULL" in store
    assert "SellerReceiptClaimStore" not in watchdog  # no production receipt path consumes unverified IDs


def test_background_cache_only_echo_neither_confirms_nor_reports_definite_failure():
    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    verify = source.split("private static bool Activate(PendingDelivery", 1)[1].split(
        "private static bool CanConfirmPendingEcho", 1
    )[0]
    assert "unattributedEcho = qn != null" in verify
    assert "terminalUnattributedEcho = submissionTicks <= 0 && !supersededByManual" in verify
    assert "pending.SubmissionEvidence = UnattributedEchoEvidence;" in verify
    assert "PersistTerminal(pending, submissionTicks > 0)" in verify
    assert verify.index("if (submissionTicks > 0)") < verify.index("if (terminalUnattributedEcho)", verify.index("if (submissionTicks > 0)"))
    branch = verify.rsplit("if (terminalUnattributedEcho)", 1)[1].split("ReplyQualityMetricsService.RecordSendResult", 1)[0]
    assert "return;" in branch and "MarkDeliveryConfirmed" not in branch and "MarkDeliveryTimedOut" not in branch
    reset = source.split("private static bool TryResetPhysicalAttemptLocked", 1)[1].split(
        "public static bool MarkSubmissionAccepted(", 1
    )[0]
    assert reset.index("pending.SubmissionEvidence = string.Empty;") < reset.index("if (persist())")
    assert reset.index("if (persist())") < reset.index("pending.SubmissionEvidence = originalEvidence;")


def test_physical_evidence_read_cannot_convert_sqlite_step_failure_to_absence():
    watchdog = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    readback = watchdog.split("internal static bool TryGetPhysicalEvidenceSince", 1)[1].split(
        "public static bool IsKnownBotAnswer", 1
    )[0]
    assert readback.index("physicalEvidence = true;") < readback.index("try")
    assert 'DbHelper.Db.ExecuteScalar<int>(' in readback
    assert 'nameof(SendDeliveryWatchdogPendingRow)' in readback
    assert "where ShopKey=? and Seller=? and Buyer=? and (WatchStartedAtTicks>=? or WatchStartedAtTicks<=0)" in readback
    assert "(PhysicalAttemptStarted<>0 or Delivered<>0 or SubmissionAcceptedTicks>0)" in readback
    assert 'shopKey, seller, buyer, physicalAttemptSinceTicks) != 0;' in readback
    assert "return false;" in readback.split("catch (Exception ex)", 1)[1]
    assert "physicalEvidence =" not in readback.split("catch (Exception ex)", 1)[1]


def test_recovery_materializes_both_strict_reads_before_any_state_publication():
    helper = read("src/BotLib/Db/Sqlite/SQLiteHelper.cs")
    assert "public List<T> SelectStrict<T>" in helper
    strict = helper.split("public List<T> SelectStrict<T>", 1)[1].split("public List<object> Select(", 1)[0]
    assert "using (var conn = GetConnection())" in strict
    assert "return conn.QueryStrict<T>(" in strict

    source = read("src/Bot/ChromeNs/SendDeliveryWatchdog.cs")
    recovery = source.split("private static void EnsureRecovered()", 1)[1].split("public static void InitializeForApp()", 1)[0]
    terminal = "var recentDelivered = DbHelper.Db.SelectStrict<SendDeliveryWatchdogPendingRow>("
    pending = "var rows = DbHelper.Db.SelectStrict<SendDeliveryWatchdogPendingRow>("
    assert terminal in recovery and pending in recovery
    assert recovery.index(terminal) < recovery.index(pending) < recovery.index("KnownBotAnswers[")
    assert recovery.index(pending) < recovery.index("Pending.TryAdd(")
    assert recovery.index(pending) < recovery.index("Volatile.Write(ref _recoveryLoaded, 1)")
    assert "Volatile.Write(ref _recoveryLoaded, 1)" not in recovery.split("catch (Exception ex)", 1)[1]
