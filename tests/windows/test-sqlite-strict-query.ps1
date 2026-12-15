param([string]$SQLiteSource = '')
$ErrorActionPreference = 'Stop'
if (-not $SQLiteSource) {
    $SQLiteSource = Join-Path $PSScriptRoot '../../src/BotLib/Db/Sqlite/SQLite.cs'
}
$sqliteLibrary = if ($IsWindows) {
    (Resolve-Path (Join-Path $PSScriptRoot '../../src/Bin/sqlite3.dll')).Path
} else {
    'libsqlite3.so.0'
}
$source = Get-Content -LiteralPath $SQLiteSource -Raw -Encoding utf8
$fixture = @'
namespace BotLib.Db.Sqlite
{
    public class StrictReadFixtureRow
    {
        public long Value { get; set; }
    }

    public static class StrictReadFixture
    {
        private static void Check(bool condition, string check)
        {
            if (!condition) throw new Exception(check);
        }

        [DllImport("sqlite3", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_next_stmt")]
        private static extern IntPtr NextStatement(IntPtr db, IntPtr stmt);

        private static void VerifyBindFailure(SQLiteConnection conn)
        {
            bool rejected = false;
            try { conn.ExecuteScalar<int>("SELECT ?", new object()); }
            catch (NotSupportedException error)
            {
                Check(error.Message.Contains("Cannot store type:"), "Original binding error changed.");
                rejected = true;
            }
            Check(rejected, "Unsupported binding did not throw.");
            Check(NextStatement(conn.Handle, IntPtr.Zero) == IntPtr.Zero, "Failed binding leaked the prepared statement.");
            Check(conn.ExecuteScalar<int>("SELECT 1") == 1, "Connection unusable after failed binding.");
            Check(NextStatement(conn.Handle, IntPtr.Zero) == IntPtr.Zero, "Successful query leaked a statement.");
        }

        private static void ExpectStepError(Action action, string label)
        {
            try { action(); }
            catch (SQLiteException error)
            {
                Check(error.Result == SQLite3.Result.Error && error.Message.Contains("integer overflow"),
                    label + ": original SQLite status/message not preserved.");
                return;
            }
            throw new Exception(label + ": native error was silently treated as EOF.");
        }

        private static List<StrictReadFixtureRow> StrictQuery(SQLiteConnection conn, string sql)
        {
            var method = typeof(SQLiteConnection).GetMethod("QueryStrict", BindingFlags.Instance | BindingFlags.NonPublic);
            // Run the baseline behavior too, rather than fail at source compilation.
            if (method == null) return conn.Query<StrictReadFixtureRow>(sql);
            try
            {
                return (List<StrictReadFixtureRow>)method.MakeGenericMethod(typeof(StrictReadFixtureRow))
                    .Invoke(conn, new object[] { sql, new object[0] });
            }
            catch (TargetInvocationException ex) { throw ex.InnerException; }
        }

        private static StrictReadFixtureRow StrictFirst(SQLiteConnection conn)
        {
            var table = conn.Table<StrictReadFixtureRow>();
            var method = table.GetType().GetMethod("FirstOrDefaultStrict", BindingFlags.Instance | BindingFlags.NonPublic);
            if (method == null) return table.FirstOrDefault();
            try { return (StrictReadFixtureRow)method.Invoke(table, null); }
            catch (TargetInvocationException ex) { throw ex.InnerException; }
        }

        private static void VerifyNamedSavepointRollback(SQLiteConnection conn)
        {
            conn.Execute("CREATE TABLE NamedSavepointFixture(Value INTEGER)");
            conn.RunInTransaction(() =>
            {
                conn.Execute("INSERT INTO NamedSavepointFixture VALUES (1)");
                var inner = conn.SaveTransactionPoint();
                conn.Execute("INSERT INTO NamedSavepointFixture VALUES (2)");
                conn.RollbackTo(inner);
                conn.Execute("INSERT INTO NamedSavepointFixture VALUES (3)");
                conn.RollbackTo(inner);
                Check(conn.IsInTransaction, "Repeated rollback-to must retain the named savepoint.");
                conn.Release(inner);
                conn.RunInTransaction(() => conn.Execute("INSERT INTO NamedSavepointFixture VALUES (4)"));
                Check(conn.IsInTransaction, "Nested callbacks must leave the outer transaction active.");
            });
            Check(!conn.IsInTransaction, "The outer transaction did not close.");
            var outermost = conn.SaveTransactionPoint();
            conn.Execute("INSERT INTO NamedSavepointFixture VALUES (9)");
            conn.RollbackTo(outermost);
            Check(conn.IsInTransaction, "Outermost rollback-to must retain the transaction.");
            conn.RollbackTo(outermost);
            conn.Release(outermost);
            Check(!conn.IsInTransaction && conn.ExecuteScalar<int>("SELECT SUM(Value) FROM NamedSavepointFixture") == 5,
                "Only committed values survived nested and outermost rollback-to.");
        }

        public static void Run(string library)
        {
            NativeLibrary.SetDllImportResolver(typeof(SQLiteConnection).Assembly, (name, assembly, path) =>
                name == "sqlite3" ? NativeLibrary.Load(library) : IntPtr.Zero);
            using (var conn = new SQLiteConnection(":memory:"))
            {
                VerifyNamedSavepointRollback(conn);
                VerifyBindFailure(conn);
                const string partial = "SELECT 1 AS Value UNION ALL SELECT abs(-9223372036854775808)";
                Check(conn.Query<StrictReadFixtureRow>(partial).Single().Value == 1, "Legacy typed-read behavior changed.");
                ExpectStepError(() => StrictQuery(conn, partial), "Strict failure after first row");
                ExpectStepError(() => StrictQuery(conn, "SELECT abs(-9223372036854775808) AS Value"), "Strict failure before first row");
                Check(StrictQuery(conn, "SELECT 1 AS Value WHERE 0").Count == 0, "An empty strict query is not a failure.");
                Check(StrictQuery(conn, "SELECT 1 AS Value UNION ALL SELECT 2").Select(x => x.Value)
                    .SequenceEqual(new long[] { 1, 2 }), "Strict normal results changed.");

                conn.Execute("CREATE VIEW StrictReadFixtureRow AS SELECT abs(-9223372036854775808) AS Value");
                ExpectStepError(() => StrictFirst(conn), "Strict first row lookup");
                conn.Execute("DROP VIEW StrictReadFixtureRow");
                conn.Execute("CREATE VIEW StrictReadFixtureRow AS SELECT 7 AS Value WHERE 0");
                Check(StrictFirst(conn) == null, "A missing row must still return null.");
                conn.Execute("DROP VIEW StrictReadFixtureRow");
                conn.Execute("CREATE VIEW StrictReadFixtureRow AS SELECT 7 AS Value");
                Check(StrictFirst(conn).Value == 7, "Strict first result changed.");
                conn.Execute("DROP VIEW StrictReadFixtureRow");
            }
        }
    }
}
'@
Add-Type -TypeDefinition ($source + [Environment]::NewLine + $fixture)
[BotLib.Db.Sqlite.StrictReadFixture]::Run($sqliteLibrary)
Write-Host 'SQLite strict reads passed: native failures surfaced, empty and valid reads preserved, legacy unchanged.'
