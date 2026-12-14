param([string]$RecoverySource = '')
$ErrorActionPreference = 'Stop'
if (-not $RecoverySource) {
    $RecoverySource = Join-Path $PSScriptRoot '../../src/Bot/Common/DatabaseRecoveryService.cs'
}
$source = Get-Content -LiteralPath $RecoverySource -Raw -Encoding utf8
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
        internal SQLiteHelper(string path, List<Type> types) { OpenCount++; }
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
        }
    }
}
'@
Add-Type -TypeDefinition ($source + [Environment]::NewLine + $fixture)
$root = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-orphan-recovery-' + [Guid]::NewGuid())
$null = [IO.Directory]::CreateDirectory($root)
try {
    [Bot.Common.OrphanRecoveryFixture]::Run($root)
    Write-Host 'SQLite orphan sidecars preserved; normal fresh/existing startup unchanged.'
}
finally {
    [IO.Directory]::Delete($root, $true)
}
