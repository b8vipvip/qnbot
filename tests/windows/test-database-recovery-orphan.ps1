param([string]$RecoverySource = '')
$ErrorActionPreference = 'Stop'
$runNativePolicy = -not $RecoverySource
if ($runNativePolicy) {
    $RecoverySource = Join-Path $PSScriptRoot '../../src/Bot/Common/DatabaseRecoveryService.cs'
}
$source = Get-Content -LiteralPath $RecoverySource -Raw -Encoding utf8
# Freeze only the timestamp used to name quarantined files; real File.Move and filesystem checks remain in use.
$clock = 'DateTime.Now.ToString("yyyyMMdd-HHmmss")'
if (-not $source.Contains($clock)) { throw 'Could not locate the backup timestamp.' }
$source = $source.Replace($clock, '"20261214-090000"')
# Compile the production startup guard with observable stand-ins for the probe and schema open.
$fixture = @'
namespace BotLib
{
    internal static class Log
    {
        internal static void Info(string value) { }
        internal static void Error(string value) { }
    }
}

namespace BotLib.Db.Sqlite
{
    internal enum SQLiteOpenFlags { ReadWrite }
    internal static class SQLite3 { internal enum Result { Corrupt = 11, NonDBFile = 26 } }
    internal class SQLiteException : Exception { internal SQLite3.Result Result { get; set; } }
    internal class SQLiteConnection : IDisposable
    {
        internal static int ProbeCount;
        internal SQLiteConnection(string path, SQLiteOpenFlags flags) { ProbeCount++; }
        internal T ExecuteScalar<T>(string sql) { return (T)(object)"ok"; }
        public void Dispose() { }
    }

    internal class SQLiteHelper
    {
        internal static int OpenCount;
        internal SQLiteHelper(string path, List<Type> types, bool durableWrites) { if (!durableWrites) throw new InvalidOperationException("Expected durable startup helper."); OpenCount++; }
        internal T ExecuteScalar<T>(string sql) { return (T)(object)"ok"; }
    }
}

namespace Bot.Common
{
    public static class OrphanRecoveryFixture
    {
        private static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static void VerifyOccupiedBackupFamily(string root)
        {
            string main = Path.Combine(root, "corrupted.db");
            string stem = main + ".corrupt-20261214-090000";
            File.WriteAllText(main, "main fixture");
            File.WriteAllText(main + "-wal", "wal fixture");
            File.WriteAllText(main + "-shm", "shm fixture");
            File.WriteAllText(stem + "-wal", "older archived WAL");
            Directory.CreateDirectory(stem + "-1-shm");
            File.WriteAllText(stem + "-2-journal", "older archived journal");

            string expected = stem + "-3";
            var backup = typeof(DatabaseRecoveryService).GetMethod("BackupCorruptDatabase",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            string selected;
            try { selected = (string)backup.Invoke(null, new object[] { main }); }
            catch (System.Reflection.TargetInvocationException error)
            {
                throw new Exception("Quarantine selected an occupied database family.", error.InnerException);
            }
            Check(selected == expected, "Quarantine did not pick the first entirely free destination.");
            Check(File.ReadAllText(expected) == "main fixture" && File.ReadAllText(expected + "-wal") == "wal fixture"
                && File.ReadAllText(expected + "-shm") == "shm fixture", "Quarantine did not preserve the source family.");
            Check(!File.Exists(main) && !File.Exists(main + "-wal") && !File.Exists(main + "-shm"),
                "Quarantine left source family members at canonical paths.");
            Check(!File.Exists(stem) && !File.Exists(stem + "-1") && !File.Exists(stem + "-2")
                && File.ReadAllText(stem + "-wal") == "older archived WAL" && Directory.Exists(stem + "-1-shm")
                && File.ReadAllText(stem + "-2-journal") == "older archived journal", "Quarantine modified old backup data.");
        }

        public static void Run(string root)
        {
            var tables = new List<Type>();
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            {
                var main = Path.Combine(root, "orphan" + suffix.Substring(1) + ".db");
                File.WriteAllText(main + suffix, "retained file");
                var refused = false;
                try { DatabaseRecoveryService.OpenOrRecover(main, tables); }
                catch (IOException error) { refused = error.Message.Contains("recovery sidecars remain"); }
                Check(refused, "Startup did not refuse missing main with " + suffix);
                Check(!File.Exists(main) && File.ReadAllText(main + suffix) == "retained file",
                    "Startup modified a database family that needs recovery.");
            }
            Check(SQLiteHelper.OpenCount == 0 && SQLiteConnection.ProbeCount == 0,
                "Orphan detection happened after a database was opened.");

            DatabaseRecoveryService.OpenOrRecover(Path.Combine(root, "fresh.db"), tables);
            Check(SQLiteHelper.OpenCount == 1 && SQLiteConnection.ProbeCount == 0,
                "Fresh startup without leftovers must still work.");

            var existing = Path.Combine(root, "existing.db");
            File.WriteAllText(existing, "existing database fixture");
            File.WriteAllText(existing + "-wal", "known sidecar");
            DatabaseRecoveryService.OpenOrRecover(existing, tables);
            Check(SQLiteHelper.OpenCount == 2 && SQLiteConnection.ProbeCount == 1,
                "An existing database with sidecars must still follow the normal integrity path.");
            VerifyOccupiedBackupFamily(root);
        }
    }
}
'@
Add-Type -TypeDefinition ($source + [Environment]::NewLine + $fixture)
$root = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-orphan-recovery-' + [Guid]::NewGuid())
$null = [IO.Directory]::CreateDirectory($root)
try {
    [Bot.Common.OrphanRecoveryFixture]::Run($root)
    Write-Host 'SQLite recovery preserved orphan sidecars, normal startup and occupied backup families.'
}
finally {
    [IO.Directory]::Delete($root, $true)
}


if ($runNativePolicy) {
    # Compile the real SQLite types in a separate process from the stand-ins above.
    $pwsh = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })
    & $pwsh -NoProfile -File (Join-Path $PSScriptRoot 'test-botdb-durable-policy.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Native bot.db durability regression failed.' }
}
