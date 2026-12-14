param([string]$FeedbackSource = '')
$ErrorActionPreference = 'Stop'
if (-not $FeedbackSource) {
    $FeedbackSource = Join-Path $PSScriptRoot '../../src/Bot/Knowledge/KnowledgeEngineV2FeedbackService.cs'
}
$source = Get-Content -LiteralPath $FeedbackSource -Raw -Encoding utf8

function Get-MethodBlock([string]$Start, [string]$End) {
    $first = $source.IndexOf($Start, [StringComparison]::Ordinal)
    if ($first -lt 0) { throw "Missing source block: $Start" }
    $last = $source.IndexOf($End, $first + $Start.Length, [StringComparison]::Ordinal)
    if ($last -lt 0) { throw "Missing source block boundary: $End" }
    return $source.Substring($first, $last - $first)
}

# Use the actual feedback methods and predicates, with deterministic candidate
# replacement immediately after lookup and no dependency on a shop or database.
$methods = @(
    (Get-MethodBlock 'private sealed class PendingReply' 'private sealed class Aggregate')
    (Get-MethodBlock 'public static void ObserveBuyerMessage' 'public static void ObserveSellerMessage')
    (Get-MethodBlock 'public static void ObserveWithdrawal' 'public static double GetQualityAdjustment')
    (Get-MethodBlock 'private static bool IsAfterSend' 'private static string FeedbackAckKey')
    (Get-MethodBlock 'private static bool RemovePending' 'private static void CleanupPending')
    (Get-MethodBlock 'private static bool IsPositiveAcknowledgement' 'private static string Truncate')
)
# The method is absent on the baseline, which must still compile and fail a
# behavioral assertion rather than fail source extraction.
if ($source.Contains('private static bool IsCurrentPending(')) {
    $methods += (Get-MethodBlock 'private static bool IsCurrentPending' 'private static bool RemovePending')
}
$top = @'
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
public static class FeedbackAttemptRegression
{
    private static readonly ConcurrentDictionary<string, PendingReply> Pending =
        new ConcurrentDictionary<string, PendingReply>();
    private static readonly List<string> Events = new List<string>();
    private static readonly List<string> Failures = new List<string>();
    private static bool ReplaceOnLookup;
    private static PendingReply Old;
    private static PendingReply Current;

    private static bool TryGetPending(string seller, string buyer, out PendingReply pending)
    {
        var key = PendingKey("shop-a", buyer);
        if (!Pending.TryGetValue(key, out pending)) return false;
        if (ReplaceOnLookup) {
            Current = NewReply("current", pending.SentAt);
            Pending[key] = Current;
            ReplaceOnLookup = false;
        }
        return true;
    }

    private static PendingReply NewReply(string id, DateTime sentAt)
    {
        return new PendingReply { ShopKey = "shop-a", Seller = "seller", Buyer = "buyer",
            KnowledgeId = id, Question = "question", Answer = "answer", SentAt = sentAt };
    }

    private static void AppendEvent(string seller, string buyer, string id, string kind,
        string question, string answer, string evidence)
    {
        Events.Add(id + ":" + kind);
    }

    private static string Truncate(string value, int max)
    {
        return value.Length <= max ? value : value.Substring(0, max);
    }

    private static DateTime Reset(bool replace)
    {
        var now = DateTime.Now;
        Events.Clear();
        Pending.Clear();
        Old = NewReply("old", now.AddSeconds(-5));
        Current = Old;
        Pending[PendingKey(Old.ShopKey, Old.Buyer)] = Old;
        ReplaceOnLookup = replace;
        if (Old.BuyerFollowup || Old.WithdrawalRecorded) throw new Exception("Invalid fixture state.");
        return now;
    }

    private static void Check(bool condition, string assertion)
    {
        if (!condition) Failures.Add(assertion);
    }

    public static void Run()
    {
        Failures.Clear();
        var now = Reset(true);
        ObserveBuyerMessage("seller", "buyer", "不对", now);
        Check(Events.Count == 0 && !Old.NegativeBuyerReaction && !Old.BuyerFollowup,
            "A late negative event penalized the superseded answer.");
        Events.Clear();
        ObserveBuyerMessage("seller", "buyer", "不对", now);
        ObserveBuyerMessage("seller", "buyer", "不对", now);
        Check(Events.SequenceEqual(new[] { "current:buyer_negative" }) && Current.NegativeBuyerReaction,
            "The current answer should record its negative event once.");

        now = Reset(true);
        ObserveWithdrawal("seller", "buyer", "verified fixture", now);
        Check(Events.Count == 0 && !Old.WithdrawalRecorded,
            "A late withdrawal penalized the superseded answer.");
        Events.Clear();
        ObserveWithdrawal("seller", "buyer", "verified fixture", now);
        ObserveWithdrawal("seller", "buyer", "verified fixture", now);
        Check(Events.SequenceEqual(new[] { "current:withdrawal" }) && Current.WithdrawalRecorded,
            "The current answer should record its withdrawal once.");

        now = Reset(true);
        ObserveBuyerMessage("seller", "buyer", "谢谢", now);
        Check(Events.Count == 0, "A late acceptance removed the superseded answer.");
        ObserveBuyerMessage("seller", "buyer", "谢谢", now);
        Check(Events.SequenceEqual(new[] { "current:accepted" }), "The current answer should still be accepted.");
        if (Failures.Count > 0) throw new Exception(string.Join(" ", Failures));
    }
'@
Add-Type -TypeDefinition ($top + [Environment]::NewLine + ($methods -join [Environment]::NewLine) + '}')
[FeedbackAttemptRegression]::Run()
Write-Host 'Feedback-attempt regressions passed: superseded signals ignored; current signals retained once.'
