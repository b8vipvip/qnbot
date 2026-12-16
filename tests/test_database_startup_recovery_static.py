from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
RECOVERY = ROOT / "src" / "Bot" / "Common" / "DatabaseRecoveryService.cs"
STARTUP = ROOT / "src" / "Bot" / "StartUp" / "StartUp.cs"


def test_corrupt_bot_database_is_timestamped_and_recreated_without_touching_user_root():
    text = RECOVERY.read_text(encoding="utf-8-sig")
    assert '"PRAGMA integrity_check"' in text
    assert '".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")' in text
    assert "File.Move(databasePath, backupPath)" in text
    assert "new SQLiteHelper(databasePath, tableTypes, durableWrites: true)" in text
    assert "Directory.Delete" not in text
    assert "QianniuAiBot" not in text


def test_database_recovery_is_forced_before_wpf_app_construction():
    text = STARTUP.read_text(encoding="utf-8-sig")
    recovery = text.index("DbHelper.EnsureInitialized();")
    app = text.index("App app = new App();")
    assert recovery < app


def test_database_health_log_contract_is_observable():
    text = RECOVERY.read_text(encoding="utf-8-sig")
    for message in ("数据库健康检查开始", "数据库完整性: OK", "数据库完整性: FAILED", "自动恢复:", "备份路径:"):
        assert message in text

def test_sqlite_helper_handles_null_before_reflection_and_preserves_exception_stack():
    source = (ROOT / "src/BotLib/Db/Sqlite/SQLiteHelper.cs").read_text(encoding="utf-8-sig")
    sql = source.split("public static string GetSqlStr(object v)", 1)[1].split("public bool ContainsRecord", 1)[0]
    assert sql.index("if (v == null) return null;") < sql.index("v.GetType()")
    connection = source.split("private SQLiteConnection GetConnection()", 1)[1].split("public bool IsConnectionOpen", 1)[0]
    assert "Monitor.Exit(_synObj);" in connection
    assert "throw;" in connection
    assert "throw ex;" not in connection

def test_sqlite_idle_close_retains_connection_until_native_close_succeeds():
    helper = (ROOT / "src/BotLib/Db/Sqlite/SQLiteHelper.cs").read_text(encoding="utf-8-sig")
    close = helper.split("public bool TryCloseIdleConnection", 1)[1].split("private static int SweepIdleConnections", 1)[0]
    assert close.index("connection.Close();") < close.index("_conn = null;")
    native = (ROOT / "src/BotLib/Db/Sqlite/SQLite.cs").read_text(encoding="utf-8-sig")
    dispose = native.split("protected virtual void Dispose(bool disposing)", 1)[1].split("void OnTableChanged", 1)[0]
    assert "finally" not in dispose
    assert dispose.index("throw SQLiteException.New(r, msg);") < dispose.index("Handle = NullHandle;")
    assert "if(r != SQLite3.Result.OK) return;" in dispose


def test_sqlite_failed_release_preserves_managed_depth_until_native_success():
    source = (ROOT / "src/BotLib/Db/Sqlite/SQLite.cs").read_text(encoding="utf-8-sig")
    release = source.split("public void Release(string savepoint)", 1)[1].split(
        "void DoSavePointExecute(", 1
    )[0]
    point = source.split("void DoSavePointExecute(", 1)[1].split("public void Commit()", 1)[0]
    execute = point.index("Execute(cmd + savepoint);")
    platform_writes = point.split("#if NETFX_CORE || USE_SQLITEPCL_RAW || NETCORE", 1)[1].split("#endif", 1)[0]
    modern, fallback = platform_writes.split("#elif SILVERLIGHT", 1)
    silverlight, default = fallback.split("#else", 1)
    assert execute < point.index(platform_writes)
    assert modern.strip() == "Volatile.Write(ref _transactionDepth, depth);"
    assert silverlight.strip() == "_transactionDepth = depth;"
    assert default.strip() == "Volatile.Write(ref _transactionDepth, depth);"
    assert "RollbackTo(null, true);" in release
    wrapper = source.split("public void RunInTransaction(Action action)", 1)[1].split(
        "public int InsertAll(", 1
    )[0]
    assert wrapper.index("Release(savePoint);") < wrapper.index("Rollback();")


def test_sqlite_run_in_transaction_rollback_does_not_mask_original_failure():
    source = (ROOT / "src/BotLib/Db/Sqlite/SQLite.cs").read_text(encoding="utf-8-sig")
    wrapper = source.split("public void RunInTransaction(Action action)", 1)[1].split(
        "public int InsertAll(", 1
    )[0]
    error = wrapper.split("catch(Exception)", 1)[1]
    cleanup = error.index("Rollback();")
    recovery = error.index("catch", cleanup)
    rethrow = error.index("throw;", recovery)
    assert error.index("try {") < cleanup < recovery < rethrow


def test_startup_only_quarantines_a_confirmed_corruption_before_schema_initialization():
    text = RECOVERY.read_text(encoding="utf-8-sig")
    startup = text.split("internal static SQLiteHelper OpenOrRecover", 1)[1].split(
        "private static bool IsConfirmedCorruption", 1
    )[0]
    inspect = startup.index("using (var probe = new SQLiteConnection(databasePath, SQLiteOpenFlags.ReadWrite))")
    guarded = startup.index("catch (SQLiteException ex) when (IsConfirmedCorruption(ex.Result))")
    propagate = startup.index("throw;", startup.index("catch (Exception ex)", guarded))
    quarantine = startup.index("BackupCorruptDatabase(databasePath)")
    schema = startup.index("new SQLiteHelper(databasePath, tableTypes, durableWrites: true)")
    assert inspect < guarded < propagate < quarantine < schema
    assert 'if (string.IsNullOrWhiteSpace(integrity))' in startup
    classifier = text.split("private static bool IsConfirmedCorruption", 1)[1].split(
        "private static string BackupCorruptDatabase", 1
    )[0]
    assert "return primary == SQLite3.Result.Corrupt || primary == SQLite3.Result.NonDBFile;" in classifier


def test_sqlite_constructor_releases_nonnull_failed_open_handle_before_throwing():
    source = (ROOT / "src/BotLib/Db/Sqlite/SQLite.cs").read_text(encoding="utf-8-sig")
    constructor = source.split("public SQLiteConnection(SQLiteConnectionString connectionString)", 1)[1].split(
        "public void SetPragma()", 1
    )[0]
    failure = constructor.index("if(r != SQLite3.Result.OK)")
    close = constructor.index("SQLite3.Close(handle);", failure)
    error = constructor.index('throw SQLiteException.New(r, String.Format("Could not open database file:', close)
    success = constructor.index("Handle = handle;")
    assert failure < constructor.index("if(handle != NullHandle)", failure) < close < error < success
    assert success < constructor.index("_open = true;")
