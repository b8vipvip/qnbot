using BotLib.Db.Sqlite;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Bot.ChromeNs
{
    internal enum SellerReceiptClaimResult
    {
        Unavailable,
        OwnedByThisAttempt,
        OwnedByAnotherAttempt
    }

    // A receipt claim is ownership of evidence, not delivery or permission to resend.
    // Callers must already have a validated, canonical receipt ID in an exact shop and
    // conversation. Independently observed ID aliases must never be claimed separately.
    internal sealed class SellerReceiptClaimStore
    {
        internal const string FileName = "send-receipt-claims.sqlite3";
        private readonly string _path;

        internal SellerReceiptClaimStore(string absoluteDirectory)
        {
            if (string.IsNullOrWhiteSpace(absoluteDirectory) || !Path.IsPathRooted(absoluteDirectory))
                throw new ArgumentException("An absolute receipt-store directory is required.", nameof(absoluteDirectory));
            // This is intentionally not bot.db and must not inherit its fast PRAGMAs.
            _path = Path.Combine(Path.GetFullPath(absoluteDirectory), FileName);
        }

        internal SellerReceiptClaimResult TryClaim(string shopKey, string conversationKey,
            string canonicalReceiptId, Guid physicalAttemptId)
        {
            if (!IsValidKey(shopKey) || !IsValidKey(conversationKey)
                || !IsValidKey(canonicalReceiptId) || physicalAttemptId == Guid.Empty)
                return SellerReceiptClaimResult.Unavailable;

            try
            {
                byte[] key;
                // Do not store customer/store identifiers or message text. A length-delimited
                // hash also separates fields without relying on reserved delimiters in IDs.
                using (var buffer = new MemoryStream())
                {
                    using (var writer = new BinaryWriter(buffer, new UTF8Encoding(false, true), true))
                    {
                        writer.Write(shopKey);
                        writer.Write(conversationKey);
                        writer.Write(canonicalReceiptId);
                    }
                    using (var hash = SHA256.Create()) key = hash.ComputeHash(buffer.ToArray());
                }

                using (var db = new SQLiteConnection(_path))
                {
                    db.BusyTimeout = TimeSpan.FromMilliseconds(350);
                    var journal = db.ExecuteScalar<string>("PRAGMA journal_mode");
                    if (!string.Equals(journal, "wal", StringComparison.OrdinalIgnoreCase))
                        journal = db.ExecuteScalar<string>("PRAGMA journal_mode=WAL");
                    if (!string.Equals(journal, "wal", StringComparison.OrdinalIgnoreCase))
                        return SellerReceiptClaimResult.Unavailable;
                    db.Execute("PRAGMA synchronous=FULL");
                    if (db.ExecuteScalar<int>("PRAGMA synchronous") != 2)
                        return SellerReceiptClaimResult.Unavailable;

                    db.Execute("CREATE TABLE IF NOT EXISTS SellerReceiptClaim (ReceiptKey BLOB PRIMARY KEY NOT NULL, AttemptId TEXT NOT NULL)");
                    db.Execute("BEGIN IMMEDIATE");
                    var committed = false;
                    try
                    {
                        var attemptId = physicalAttemptId.ToString("N");
                        db.Execute("INSERT OR IGNORE INTO SellerReceiptClaim(ReceiptKey,AttemptId) VALUES (?,?)", key, attemptId);
                        var owner = db.ExecuteScalar<string>("SELECT AttemptId FROM SellerReceiptClaim WHERE ReceiptKey=?", key);
                        Guid parsed;
                        if (string.IsNullOrEmpty(owner) || !Guid.TryParseExact(owner, "N", out parsed) || parsed == Guid.Empty)
                            return SellerReceiptClaimResult.Unavailable;
                        db.Execute("COMMIT");
                        committed = true;
                        return parsed == physicalAttemptId
                            ? SellerReceiptClaimResult.OwnedByThisAttempt
                            : SellerReceiptClaimResult.OwnedByAnotherAttempt;
                    }
                    finally
                    {
                        if (!committed)
                        {
                            try { db.Execute("ROLLBACK"); }
                            catch (SQLiteException) { /* SQLite may already have rolled back. */ }
                        }
                    }
                }
            }
            catch (SQLiteException) { return SellerReceiptClaimResult.Unavailable; }
            catch (IOException) { return SellerReceiptClaimResult.Unavailable; }
            catch (UnauthorizedAccessException) { return SellerReceiptClaimResult.Unavailable; }
            catch (EncoderFallbackException) { return SellerReceiptClaimResult.Unavailable; }
            catch (CryptographicException) { return SellerReceiptClaimResult.Unavailable; }
        }

        private static bool IsValidKey(string key)
        {
            // Give the caller an explicit unknown result rather than normalizing distinct
            // provider IDs or hashing unlimited externally supplied data.
            return !string.IsNullOrWhiteSpace(key) && key.Length <= 1024
                && string.Equals(key, key.Trim(), StringComparison.Ordinal)
                && key.IndexOf('\0') < 0;
        }
    }
}
