param([string]$SQLiteLibrary = '')
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '../..')
if (-not $SQLiteLibrary) {
    $SQLiteLibrary = if ($IsWindows) {
        (Resolve-Path (Join-Path $root 'src/Bin/sqlite3.dll')).Path
    } else {
        'libsqlite3.so.0'
    }
}
$probe = @'
using System;
using System.IO;
using System.Collections.Generic;
using Bot.Common;
using System.Runtime.InteropServices;
using BotLib.Db.Sqlite;
namespace BotLib.Extensions { public static class FixtureExtensions { public static string xSlice(this string s,int a,int b){throw new NotSupportedException();} } }
namespace BotLib { internal static class Log { public static void Exception(Exception e){} public static void Info(string s){} public static void Error(string s){} } }
public static class Probe {
 sealed class AbortFixture : Exception {}
 static void Check(bool x,string s){if(!x)throw new Exception(s);}
 static void VerifyRollback(string path){
  var helper=DatabaseRecoveryService.OpenOrRecover(path,new List<Type>());
  var journal=helper.ExecuteScalar<string>("PRAGMA journal_mode");
  var sync=helper.ExecuteScalar<int>("PRAGMA synchronous");
  helper.Execute("PRAGMA page_size=1024"); helper.Execute("PRAGMA cache_size=8");
  helper.Execute("CREATE TABLE Fixture(Id INTEGER PRIMARY KEY,Body TEXT)");
  helper.RunInTransaction(db=>{for(int i=0;i<250;i++)db.Execute("INSERT INTO Fixture VALUES(?,'before')",i);});
  var aborted = false;
  try {helper.RunInTransaction(db=>{db.Execute("UPDATE Fixture SET Body=hex(zeroblob(1500))");throw new AbortFixture();});}
  catch(AbortFixture){ aborted = true; }
  Check(aborted,"rollback fixture did not raise the expected abort");
  bool intact;
  try {intact=helper.ExecuteScalar<int>("SELECT COUNT(*) FROM Fixture WHERE Body='before'")==250 &&
    helper.ExecuteScalar<int>("SELECT COUNT(*) FROM Fixture")==250 && helper.ExecuteScalar<string>("PRAGMA integrity_check")=="ok";}
  catch(SQLiteException ex){intact=false;Console.WriteLine("native SQLite read error after rollback: "+ex.Result);}
  Check(intact,"ordinary bot.db rollback did not restore original data");
  Check(journal=="delete"&&sync==2,"bot.db durable policy did not apply");
  Check(helper.TryCloseIdleConnection(TimeSpan.Zero),"idle close failed");
  Check(helper.ExecuteScalar<string>("PRAGMA journal_mode")=="delete"&&helper.ExecuteScalar<int>("PRAGMA synchronous")==2,"reopen did not retain durability");
  Check(helper.TryCloseIdleConnection(TimeSpan.Zero),"reopened durable handle did not close");
  Console.WriteLine("Durable bot.db restored all rows and passed integrity_check.");
 }
 static void Refusal(string path){
  var ctor=typeof(SQLiteHelper).GetConstructor(new Type[]{typeof(string),typeof(List<Type>),typeof(bool)});
  Check(ctor!=null,"durable helper constructor missing");
  SQLiteHelper helper;
  using(var existing=new SQLiteConnection(path)){
   Check(existing.ExecuteScalar<string>("PRAGMA journal_mode=WAL")=="wal","could not stage WAL");
   existing.Execute("CREATE TABLE Fixture(Id INTEGER)");
   existing.Execute("BEGIN IMMEDIATE");
   helper=(SQLiteHelper)ctor.Invoke(new object[]{path,null,true});
   bool rejected=false;
   try{helper.ExecuteScalar<string>("PRAGMA journal_mode");}
   catch(SQLiteException){rejected=true;}
   catch(InvalidOperationException){rejected=true;}
   Check(rejected&&!helper.IsConnectionOpen,"failed config published a handle");
   existing.Execute("ROLLBACK");
  }
  Check(helper.ExecuteScalar<string>("PRAGMA journal_mode")=="delete","same helper did not acquire DELETE after contention");
  Check(helper.TryCloseIdleConnection(TimeSpan.Zero),"same helper did not release its native handle");
  Console.WriteLine("refused unavailable journal transition and clean retry succeeded");
 }
 public static void Run(string dir, string library){
  NativeLibrary.SetDllImportResolver(typeof(SQLiteConnection).Assembly,(n,a,p)=>n=="sqlite3"?NativeLibrary.Load(library):IntPtr.Zero);
  Directory.CreateDirectory(dir);
  var legacy = new SQLiteHelper(Path.Combine(dir,"legacy.db"));
  Check(legacy.ExecuteScalar<string>("PRAGMA journal_mode")=="off" && legacy.ExecuteScalar<int>("PRAGMA synchronous")==0,
   "legacy helper defaults changed");
  Check(legacy.TryCloseIdleConnection(TimeSpan.Zero), "legacy handle did not close");
  VerifyRollback(Path.Combine(dir,"bot.db"));
  Refusal(Path.Combine(dir,"refusal.db"));
 }
}
'@
$temp = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-botdb-durability-' + [Guid]::NewGuid())
[void][IO.Directory]::CreateDirectory($temp)
try {
    $fixturePath = Join-Path $temp 'Probe.cs'
    [IO.File]::WriteAllText($fixturePath, $probe)
    Add-Type -Path @(
        (Join-Path $root 'src/BotLib/Db/Sqlite/SQLite.cs'),
        (Join-Path $root 'src/BotLib/Db/Sqlite/SQLiteHelper.cs'),
        (Join-Path $root 'src/Bot/Common/DatabaseRecoveryService.cs'),
        $fixturePath
    ) -IgnoreWarnings
    [Probe]::Run((Join-Path $temp 'db'), $SQLiteLibrary)
} finally {
    Remove-Item -LiteralPath $temp -Recurse -Force
}
