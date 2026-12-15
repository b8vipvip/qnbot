using System;
using System.Collections.Generic;
using System.IO;
using BotLib;
using BotLib.Db.Sqlite;

namespace Bot.Common
{
    internal static class DatabaseRecoveryService
    {
        internal static SQLiteHelper OpenOrRecover(string databasePath, List<Type> tableTypes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(databasePath));
            Log.Info("数据库健康检查开始: path=" + databasePath);

            Exception corruption = null;
            if (File.Exists(databasePath))
            {
                try
                {
                    // Read health before schema initialization and release the native handle
                    // before any rename. Allow SQLite to recover a hot journal itself;
                    // do not create a database in the health probe.
                    using (var probe = new SQLiteConnection(databasePath, SQLiteOpenFlags.ReadWrite))
                    {
                        var integrity = probe.ExecuteScalar<string>("PRAGMA integrity_check");
                        if (string.IsNullOrWhiteSpace(integrity))
                            throw new IOException("SQLite integrity_check returned no result.");
                        if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
                            corruption = new InvalidDataException("SQLite integrity_check: " + integrity);
                    }
                }
                catch (SQLiteException ex) when (IsConfirmedCorruption(ex.Result))
                {
                    corruption = ex;
                }
                catch (Exception ex)
                {
                    Log.Error("数据库完整性检查未完成; 不执行自动恢复: " + ex.Message);
                    throw;
                }
            }

            else if (File.Exists(databasePath + "-wal") || File.Exists(databasePath + "-shm")
                || File.Exists(databasePath + "-journal"))
            {
                // A missing main file with leftover SQLite sidecars is not a fresh database.
                // Keep the files untouched for recovery rather than creating over this state.
                throw new IOException("SQLite main database is missing while recovery sidecars remain: " + databasePath);
            }

            if (corruption != null)
            {
                Log.Error("数据库完整性: FAILED; reason=" + corruption.Message);
                var backupPath = BackupCorruptDatabase(databasePath);
                Log.Info("自动恢复: true");
                Log.Info("备份路径: " + (backupPath ?? "<database did not exist>"));
            }
            else
            {
                Log.Info("自动恢复: false");
                Log.Info("备份路径: <none>");
            }

            // Schema initialization failures (locked, unreadable, or migration problems)
            // must surface; they must never result in moving or recreating the database.
            var database = new SQLiteHelper(databasePath, tableTypes, durableWrites: true);
            if (corruption != null)
            {
                var recoveredIntegrity = database.ExecuteScalar<string>("PRAGMA integrity_check");
                if (!string.Equals(recoveredIntegrity, "ok", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("新数据库完整性检查失败: " + recoveredIntegrity, corruption);
                Log.Info("数据库恢复完成；新数据库完整性: OK");
            }
            Log.Info("数据库完整性: OK");
            return database;
        }

        private static bool IsConfirmedCorruption(SQLite3.Result result)
        {
            // Extended SQLite codes keep the primary result in the low byte.
            var primary = (SQLite3.Result)((int)result & 0xff);
            return primary == SQLite3.Result.Corrupt || primary == SQLite3.Result.NonDBFile;
        }

        private static string BackupCorruptDatabase(string databasePath)
        {
            if (!File.Exists(databasePath)) return null;

            var suffix = ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backupPath = databasePath + suffix;
            for (var sequence = 1; BackupFamilyOccupied(backupPath); sequence++)
            {
                backupPath = databasePath + suffix + "-" + sequence;
            }

            File.Move(databasePath, backupPath);
            MoveSidecarIfPresent(databasePath + "-wal", backupPath + "-wal");
            MoveSidecarIfPresent(databasePath + "-shm", backupPath + "-shm");
            MoveSidecarIfPresent(databasePath + "-journal", backupPath + "-journal");
            return backupPath;
        }

        private static bool BackupFamilyOccupied(string path)
        {
            return PathOccupied(path) || PathOccupied(path + "-wal") || PathOccupied(path + "-shm")
                || PathOccupied(path + "-journal");
        }

        private static bool PathOccupied(string path)
        {
            return File.Exists(path) || Directory.Exists(path);
        }

        private static void MoveSidecarIfPresent(string source, string destination)
        {
            if (File.Exists(source)) File.Move(source, destination);
        }
    }
}
