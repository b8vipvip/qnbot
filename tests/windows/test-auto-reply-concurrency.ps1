param(
    [string]$BotAssembly = 'src\Bot\bin\x64\Release\Bot.exe'
)
$ErrorActionPreference = 'Stop'
$BotAssembly = (Resolve-Path -LiteralPath $BotAssembly).Path
$bin = Split-Path $BotAssembly
$env:PATH = "$bin;$(Join-Path (Get-Location) 'src\Bin');$env:PATH"
$bot = [Reflection.Assembly]::LoadFrom($BotAssembly)
$agentType = $bot.GetType('Bot.ChromeNs.BuyerSessionAgent', $true)
$eventKindType = $bot.GetType('Bot.ChromeNs.BuyerSessionEventKind', $true)
$agent = [Activator]::CreateInstance($agentType)
$shopKey = 'qn_0123456789ab'
$seller = 'runtime-seller'
$helperSource = @'
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Bot.ChromeNs;

public static class QnBotBuyerConcurrencyProbe
{
    public static int Run(BuyerSessionAgent agent, string seller, string shopKey, int buyerCount, int turns)
    {
        if (agent == null) throw new ArgumentNullException("agent");
        var first = new ConcurrentDictionary<string, BuyerSessionAgentObservation>(StringComparer.Ordinal);
        var latest = new ConcurrentDictionary<string, BuyerSessionAgentObservation>(StringComparer.Ordinal);
        var accepted = 0;
        Parallel.For(0, buyerCount, buyerIndex =>
        {
            var buyer = "runtime-buyer-" + buyerIndex;
            var firstMessageKey = "runtime-message-" + buyerIndex + "-0";
            var firstObservation = agent.ObserveBuyerMessage(
                seller, buyer, firstMessageKey, 1, DateTime.Now, shopKey);
            if (firstObservation == null || firstObservation.Duplicate || firstObservation.Generation <= 0)
                throw new InvalidOperationException("A unique buyer first turn was not accepted.");
            if (!first.TryAdd(buyer, firstObservation))
                throw new InvalidOperationException("First generation was recorded twice.");

            // The seller takes over while this buyer generation is still active.
            // A human reply is an observation, not a cancellation of the generation.
            var humanAt = DateTime.Now;
            var human = agent.RecordEvent(
                seller, buyer, BuyerSessionEventKind.SellerHumanReply,
                "runtime-human-reply-" + buyerIndex, 2,
                humanAt, humanAt, "runtime_manual_takeover", true, shopKey);
            if (!human.Accepted || human.CancelledCurrentGeneration
                || firstObservation.CancellationToken.IsCancellationRequested
                || !agent.IsCurrent(seller, buyer, firstObservation.Generation, shopKey))
                throw new InvalidOperationException("A human seller reply incorrectly cancelled an in-flight buyer generation.");

            for (var turn = 1; turn < turns; turn++)
            {
                var messageKey = "runtime-message-" + buyerIndex + "-" + turn;
                var observation = agent.ObserveBuyerMessage(
                    seller, buyer, messageKey, turn + 1, DateTime.Now, shopKey);
                if (observation == null || observation.Duplicate || observation.Generation != firstObservation.Generation)
                    throw new InvalidOperationException("A later ordinary turn did not reuse the active buyer generation.");
                if (firstObservation.CancellationToken.IsCancellationRequested
                    || !agent.IsCurrent(seller, buyer, firstObservation.Generation, shopKey))
                    throw new InvalidOperationException("A later ordinary turn cancelled an in-flight generation.");
                latest[buyer] = observation;
                Interlocked.Increment(ref accepted);
            }
            Interlocked.Increment(ref accepted); // Count the first buyer turn.

            var current = latest[buyer];
            var duplicate = agent.ObserveBuyerMessage(
                seller, buyer, "runtime-message-" + buyerIndex + "-" + (turns - 1),
                turns, DateTime.Now, shopKey);
            if (duplicate == null || !duplicate.Duplicate || duplicate.Generation != current.Generation)
                throw new InvalidOperationException("Duplicate buyer replay created a new generation.");
        });
        // A hard withdrawal for one buyer cancels only that buyer's current generation.
        var targetBuyer = "runtime-buyer-0";
        var target = latest[targetBuyer];
        var withdrawalAt = DateTime.Now.AddSeconds(1);
        var withdrawal = agent.RecordEvent(
            seller, targetBuyer, BuyerSessionEventKind.BuyerWithdrawal,
            "runtime-withdrawal-0", turns + 2,
            withdrawalAt, withdrawalAt, "runtime_withdrawal", true, shopKey);
        if (!withdrawal.Accepted || !withdrawal.CancelledCurrentGeneration
            || !target.CancellationToken.IsCancellationRequested
            || agent.IsCurrent(seller, targetBuyer, target.Generation, shopKey))
            throw new InvalidOperationException("Buyer withdrawal did not cancel its own current generation.");

        for (var buyerIndex = 1; buyerIndex < buyerCount; buyerIndex++)
        {
            var buyer = "runtime-buyer-" + buyerIndex;
            var observation = latest[buyer];
            if (observation.CancellationToken.IsCancellationRequested
                || !agent.IsCurrent(seller, buyer, observation.Generation, shopKey))
                throw new InvalidOperationException("One buyer's withdrawal cancelled another buyer's generation.");
        }

        for (var buyerIndex = 0; buyerIndex < buyerCount; buyerIndex++)
            agent.CancelAll(seller, "runtime-buyer-" + buyerIndex, "runtime_cleanup", shopKey);
        return accepted;
    }
}
'@
Add-Type -TypeDefinition $helperSource -ReferencedAssemblies @(
    $BotAssembly,
    [System.Core].Assembly.Location
)
$accepted = [QnBotBuyerConcurrencyProbe]::Run($agent, $seller, $shopKey, 8, 12)
if ($accepted -ne 96) { throw ("Expected 96 independent buyer turns, got " + $accepted) }

$coordinator = $bot.GetType('Bot.ChromeNs.BotActivityCoordinator', $true)
$versionMethod = $coordinator.GetMethod('GetHumanInteractionVersion', [Reflection.BindingFlags]'Public,NonPublic,Static')
$markMethod = $coordinator.GetMethod('MarkHumanInteraction', [Reflection.BindingFlags]'Public,NonPublic,Static')
$safeMethod = $coordinator.GetMethod('IsSafeToAutoFocus', [Reflection.BindingFlags]'Public,NonPublic,Static')
$before = [long]$versionMethod.Invoke($null, [object[]]@($seller, $shopKey))
$markMethod.Invoke($null, [object[]]@($seller, 'runtime manual takeover', $shopKey))
$after = [long]$versionMethod.Invoke($null, [object[]]@($seller, $shopKey))
if ($after -le $before) { throw 'Manual takeover did not advance the shop-scoped interaction version.' }
$safeArgs = [object[]]::new(3)
$safeArgs[0] = $seller
$safeArgs[1] = ''
$safeArgs[2] = $shopKey
$isSafe = [bool]$safeMethod.Invoke($null, $safeArgs)
if ($isSafe -or [string]::IsNullOrWhiteSpace([string]$safeArgs[1])) {
    throw 'Shop-scoped manual interaction did not block the next automatic foreground action.'
}
Write-Host ("Auto-reply runtime concurrency passed: buyers=8; turnsPerBuyer=12; accepted={0}; manualVersion={1}->{2}" -f $accepted,$before,$after)
