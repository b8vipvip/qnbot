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
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

public static class QnBotBuyerConcurrencyProbe
{
    public static void CheckSellerReceiptClaims(Type type)
    {
        const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var ctor = type.GetConstructor(Instance, null, new[] { typeof(string) }, null);
        var claim = type.GetMethod("TryClaim", Instance);
        var directory = Path.Combine(Path.GetTempPath(), "qnbot-receipt-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            // Invoke with native CLR strings and GUIDs, not PowerShell PSObject wrappers.
            var storeA = ctor.Invoke(new object[] { directory });
            var storeB = ctor.Invoke(new object[] { directory });
            var attemptA = Guid.NewGuid();
            var attemptB = Guid.NewGuid();
            var claimA = new object[] { "synthetic-shop", "synthetic-conversation", "synthetic-receipt", attemptA };
            var claimB = new object[] { "synthetic-shop", "synthetic-conversation", "synthetic-receipt", attemptB };
            if (claim.Invoke(storeA, claimA).ToString() != "OwnedByThisAttempt")
                throw new InvalidOperationException("First exact receipt claim did not commit.");
            if (claim.Invoke(storeB, claimA).ToString() != "OwnedByThisAttempt")
                throw new InvalidOperationException("Exact retry must be idempotent after reopening.");
            if (claim.Invoke(storeB, claimB).ToString() != "OwnedByAnotherAttempt")
                throw new InvalidOperationException("A second send attempt reused the same receipt.");
            if (claim.Invoke(storeB, new object[] { "synthetic-shop", "synthetic-other-conversation", "synthetic-receipt", attemptB }).ToString() != "OwnedByThisAttempt")
                throw new InvalidOperationException("Receipt claim leaked between conversations.");
            if (claim.Invoke(storeB, new object[] { "synthetic-shop", "", "synthetic-receipt", attemptB }).ToString() != "Unavailable")
                throw new InvalidOperationException("Missing conversation must remain unverified.");
        }
        finally { Directory.Delete(directory, true); }
    }

    public static void CheckDelayCallerCleanup(Type type)
    {
        const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
        var busy = type.GetField("_isBusy", PrivateInstance);
        var timer = type.GetField("_timer", PrivateInstance);
        var gate = type.GetField("_synobj", PrivateInstance);
        var call = type.GetMethod("CallAfterDelay", Type.EmptyTypes);
        var once = type.GetMethod("CallAfterDelay", new[] { typeof(Action), typeof(int), typeof(bool) });
        var roots = type.GetField("_set", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
        var count = roots.GetType().GetProperty("Count");
        int calls = 0;
        object instance = null;
        Action reusable = () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                call.Invoke(instance, null);
                throw new InvalidOperationException("Synthetic delayed callback failure after reschedule.");
            }
        };
        instance = Activator.CreateInstance(type, new object[] { reusable, 30, false });
        call.Invoke(instance, null);
        if (!SpinWait.SpinUntil(() =>
        {
            lock (gate.GetValue(instance))
                return Volatile.Read(ref calls) == 2 && !(bool)busy.GetValue(instance) && timer.GetValue(instance) == null;
        }, 5000))
            throw new InvalidOperationException("Throwing delayed callback discarded its requeue or left its timer busy.");

        int originalCount = (int)count.GetValue(roots, null);
        int oneShotCalls = 0;
        Action oneShot = () =>
        {
            Interlocked.Increment(ref oneShotCalls);
            throw new InvalidOperationException("Synthetic one-shot delayed callback failure.");
        };
        once.Invoke(null, new object[] { oneShot, 30, false });
        if (!SpinWait.SpinUntil(() => Volatile.Read(ref oneShotCalls) == 1 && (int)count.GetValue(roots, null) == originalCount, 5000))
            throw new InvalidOperationException("Throwing one-shot delayed callback left a static root.");
    }

    private static object Property(object value, string name)
    {
        return value.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public).GetValue(value, null);
    }

    private static bool BoolProperty(object value, string name)
    {
        return (bool)Property(value, name);
    }

    private static long LongProperty(object value, string name)
    {
        return (long)Property(value, name);
    }

    private static CancellationToken TokenProperty(object value)
    {
        return (CancellationToken)Property(value, "CancellationToken");
    }

    private static bool IsCurrent(MethodInfo method, object agent, string seller, string buyer, long generation, string shopKey)
    {
        return (bool)method.Invoke(agent, new object[] { seller, buyer, generation, shopKey });
    }

    public static int Run(object agent, string seller, string shopKey, object humanEventKind, object withdrawalEventKind, int buyerCount, int turns)
    {
        if (agent == null) throw new ArgumentNullException("agent");
        var type = agent.GetType();
        var observe = type.GetMethod("ObserveBuyerMessage", BindingFlags.Instance | BindingFlags.Public);
        var record = type.GetMethod("RecordEvent", BindingFlags.Instance | BindingFlags.Public);
        var isCurrent = type.GetMethod("IsCurrent", BindingFlags.Instance | BindingFlags.Public);
        var cancelAll = type.GetMethod("CancelAll", BindingFlags.Instance | BindingFlags.Public);
        if (observe == null || record == null || isCurrent == null || cancelAll == null)
            throw new InvalidOperationException("BuyerSessionAgent runtime methods are missing.");

        var first = new ConcurrentDictionary<string, object>(StringComparer.Ordinal);
        var latest = new ConcurrentDictionary<string, object>(StringComparer.Ordinal);
        var history = new ConcurrentDictionary<string, ConcurrentBag<object>>(StringComparer.Ordinal);
        var accepted = 0;
        Parallel.For(0, buyerCount, buyerIndex =>
        {
            var buyer = "runtime-buyer-" + buyerIndex;
            var firstMessageKey = "runtime-message-" + buyerIndex + "-0";
            var firstObservation = observe.Invoke(agent, new object[] {
                seller, buyer, firstMessageKey, 1L, DateTime.Now, shopKey
            });
            if (firstObservation == null || BoolProperty(firstObservation, "Duplicate") || LongProperty(firstObservation, "Generation") <= 0)
                throw new InvalidOperationException("A unique buyer first turn was not accepted.");
            if (!first.TryAdd(buyer, firstObservation))
                throw new InvalidOperationException("First generation was recorded twice.");

            var buyerHistory = new ConcurrentBag<object>();
            buyerHistory.Add(firstObservation);
            history[buyer] = buyerHistory;
            latest[buyer] = firstObservation;
            Interlocked.Increment(ref accepted);

            // Human takeover is recorded while the first generation is still active.
            var humanAt = DateTime.Now;
            var human = record.Invoke(agent, new object[] {
                seller, buyer, humanEventKind, "runtime-human-reply-" + buyerIndex,
                2L, humanAt, humanAt, "runtime_manual_takeover", true, shopKey, null
            });
            if (!BoolProperty(human, "Accepted") || BoolProperty(human, "CancelledCurrentGeneration")
                || TokenProperty(firstObservation).IsCancellationRequested
                || !IsCurrent(isCurrent, agent, seller, buyer, LongProperty(firstObservation, "Generation"), shopKey))
                throw new InvalidOperationException("A human seller reply incorrectly cancelled an in-flight buyer generation.");

            var previousGeneration = LongProperty(firstObservation, "Generation");
            for (var turn = 1; turn < turns; turn++)
            {
                var messageKey = "runtime-message-" + buyerIndex + "-" + turn;
                var observation = observe.Invoke(agent, new object[] {
                    seller, buyer, messageKey, (long)(turn + 1), DateTime.Now, shopKey
                });
                if (observation == null)
                    throw new InvalidOperationException("A later ordinary buyer turn returned no observation.");
                var generation = LongProperty(observation, "Generation");
                if (BoolProperty(observation, "Duplicate") || generation <= previousGeneration)
                    throw new InvalidOperationException("A later ordinary turn did not receive its own independent generation.");
                if (TokenProperty(firstObservation).IsCancellationRequested
                    || !IsCurrent(isCurrent, agent, seller, buyer, LongProperty(firstObservation, "Generation"), shopKey)
                    || TokenProperty(observation).IsCancellationRequested
                    || !IsCurrent(isCurrent, agent, seller, buyer, generation, shopKey))
                    throw new InvalidOperationException("A later ordinary turn cancelled an earlier or current buyer generation.");
                buyerHistory.Add(observation);
                latest[buyer] = observation;
                previousGeneration = generation;
                Interlocked.Increment(ref accepted);
            }

            var current = latest[buyer];
            var currentGeneration = LongProperty(current, "Generation");
            var duplicate = observe.Invoke(agent, new object[] {
                seller, buyer, "runtime-message-" + buyerIndex + "-" + (turns - 1),
                (long)turns, DateTime.Now, shopKey
            });
            if (duplicate == null || !BoolProperty(duplicate, "Duplicate")
                || LongProperty(duplicate, "Generation") != currentGeneration)
                throw new InvalidOperationException("Duplicate buyer replay created a new generation.");
        });

        // A hard withdrawal cancels only the newest generation for that buyer.
        var targetBuyer = "runtime-buyer-0";
        var target = latest[targetBuyer];
        var targetGeneration = LongProperty(target, "Generation");
        var withdrawalAt = DateTime.Now.AddSeconds(1);
        var withdrawal = record.Invoke(agent, new object[] {
            seller, targetBuyer, withdrawalEventKind, "runtime-withdrawal-0",
            (long)(turns + 2), withdrawalAt, withdrawalAt, "runtime_withdrawal", true, shopKey, null
        });
        if (!BoolProperty(withdrawal, "Accepted") || !BoolProperty(withdrawal, "CancelledCurrentGeneration")
            || !TokenProperty(target).IsCancellationRequested
            || IsCurrent(isCurrent, agent, seller, targetBuyer, targetGeneration, shopKey))
            throw new InvalidOperationException("Buyer withdrawal did not cancel its own current generation.");

        foreach (var older in history[targetBuyer])
        {
            if (LongProperty(older, "Generation") == targetGeneration) continue;
            if (TokenProperty(older).IsCancellationRequested
                || !IsCurrent(isCurrent, agent, seller, targetBuyer, LongProperty(older, "Generation"), shopKey))
                throw new InvalidOperationException("Buyer withdrawal cancelled an older independent generation.");
        }

        for (var buyerIndex = 1; buyerIndex < buyerCount; buyerIndex++)
        {
            var buyer = "runtime-buyer-" + buyerIndex;
            foreach (var observation in history[buyer])
            {
                if (TokenProperty(observation).IsCancellationRequested
                    || !IsCurrent(isCurrent, agent, seller, buyer, LongProperty(observation, "Generation"), shopKey))
                    throw new InvalidOperationException("One buyer's withdrawal cancelled another buyer's generation.");
            }
        }

        for (var buyerIndex = 0; buyerIndex < buyerCount; buyerIndex++)
        {
            var buyer = "runtime-buyer-" + buyerIndex;
            cancelAll.Invoke(agent, new object[] { seller, buyer, "runtime_cleanup", shopKey });
            foreach (var observation in history[buyer])
            {
                if (!TokenProperty(observation).IsCancellationRequested
                    || IsCurrent(isCurrent, agent, seller, buyer, LongProperty(observation, "Generation"), shopKey))
                    throw new InvalidOperationException("Conversation cleanup did not cancel every outstanding generation.");
            }
        }
        return accepted;
    }
}
'@
Add-Type -TypeDefinition $helperSource -ReferencedAssemblies @(
    [System.Threading.Tasks.Parallel].Assembly.Location
)
$humanEventKind = [Enum]::Parse($eventKindType, 'SellerHumanReply')
$withdrawalEventKind = [Enum]::Parse($eventKindType, 'BuyerWithdrawal')
try {
    $accepted = [QnBotBuyerConcurrencyProbe]::Run($agent, $seller, $shopKey, $humanEventKind, $withdrawalEventKind, 8, 12)
}
catch {
    $exception = $_.Exception
    while ($null -ne $exception.InnerException -and ($exception -is [System.Reflection.TargetInvocationException] -or $exception -is [System.Management.Automation.MethodInvocationException] -or $exception -is [System.Management.Automation.RuntimeException])) {
        $exception = $exception.InnerException
    }
    if ($exception -is [System.AggregateException]) {
        $details = ($exception.Flatten().InnerExceptions | ForEach-Object {
            $_.GetType().FullName + ": " + $_.Message + [Environment]::NewLine + $_.StackTrace
        }) -join ([Environment]::NewLine + "---" + [Environment]::NewLine)
        Write-Error ("Buyer concurrency probe failed with inner exceptions:" + [Environment]::NewLine + $details) -ErrorAction Continue
        throw $exception
    }
    Write-Error ($exception.ToString()) -ErrorAction Continue
    throw
}
if ($accepted -ne 96) { throw ("Expected 96 independent buyer turns, got " + $accepted) }

$coordinator = $bot.GetType('Bot.ChromeNs.BotActivityCoordinator', $true)
$versionMethod = $coordinator.GetMethod('GetHumanInteractionVersion', [Reflection.BindingFlags]'Public,NonPublic,Static')
$markMethod = $coordinator.GetMethod('MarkHumanInteraction', [Reflection.BindingFlags]'Public,NonPublic,Static')
$safeMethod = $coordinator.GetMethod('IsSafeToAutoFocus', [Reflection.BindingFlags]'Public,NonPublic,Static')
$before = [long]$versionMethod.Invoke($null, [object[]]@($seller, $shopKey))
$markMethod.Invoke($null, [object[]]@($seller, 'runtime manual takeover', $shopKey))
$after = [long]$versionMethod.Invoke($null, [object[]]@($seller, $shopKey))
if ($after -le $before) { throw 'Manual takeover did not advance the shop-scoped interaction version.' }
$safeArgs = [object[]]@($seller, '', $shopKey)
$isSafe = [bool]$safeMethod.Invoke($null, $safeArgs)
if ($isSafe -or [string]::IsNullOrWhiteSpace([string]$safeArgs[1])) {
    throw 'Shop-scoped manual interaction did not block the next automatic foreground action.'
}
# Publish a delayed low-version sample after a newer same-shop sample. Include
# seller-wide version N as the pre-takeover baseline the guard may have captured.
$publish = $coordinator.GetMethod('PublishHumanInteraction', [Reflection.BindingFlags]'NonPublic,Static')
$humanRecord = $coordinator.GetNestedType('HumanRecord', [Reflection.BindingFlags]'NonPublic')
$reorderSeller = 'synthetic-manual-reorder-seller'
$reorderShop = 'synthetic-manual-reorder-shop'
$older = [Activator]::CreateInstance($humanRecord, $true)
$priorDefault = [Activator]::CreateInstance($humanRecord, $true)
$newer = [Activator]::CreateInstance($humanRecord, $true)
$humanRecord.GetField('Version').SetValue($older, [long]101)
$humanRecord.GetField('Version').SetValue($priorDefault, [long]102)
$humanRecord.GetField('Version').SetValue($newer, [long]103)
$publish.Invoke($null, [object[]]@($reorderSeller, $priorDefault))
$capturedVersion = [long]$versionMethod.Invoke($null, [object[]]@($reorderSeller, $reorderShop))
if ($capturedVersion -ne 102) { throw 'Expected seller-wide baseline before new shop activity.' }
$key = $reorderShop + '#' + $reorderSeller
$publish.Invoke($null, [object[]]@($key, $newer))
$publish.Invoke($null, [object[]]@($key, $older))
$currentVersion = [long]$versionMethod.Invoke($null, [object[]]@($reorderSeller, $reorderShop))
if ($currentVersion -ne 103) {
    throw 'A delayed manual writer masked a newer shop interaction version.'
}
# Call the production checkpoint transition with synthetic rows and fake disk writes.
# No shop, transport or watchdog-store initialization is needed.
$watchdogType = $bot.GetType('Bot.ChromeNs.SendDeliveryWatchdog', $true)
$pendingType = $watchdogType.GetNestedType('PendingDelivery', [Reflection.BindingFlags]'NonPublic')
$acquireMarker = $watchdogType.GetMethod('TryStartPhysicalAttemptLocked', [Reflection.BindingFlags]'NonPublic,Static')
$row = [Activator]::CreateInstance($pendingType, $true)
$owned = $pendingType.GetField('Started')
$physical = $pendingType.GetField('PhysicalAttemptStarted')
$generation = $pendingType.GetField('PhysicalAttemptGeneration')
$attemptId = $pendingType.GetField('PhysicalAttemptId')
$resetMarker = $watchdogType.GetMethod('TryResetPhysicalAttemptLocked', [Reflection.BindingFlags]'NonPublic,Static')
$writes = [System.Collections.Generic.List[int]]::new()
$persistOk = [System.Func[bool]] { $writes.Add(1); return $true }
$persistFail = [System.Func[bool]] { $writes.Add(0); return $false }
if ([bool]$acquireMarker.Invoke($null, [object[]]@($row, $persistOk))) { throw 'An unclaimed attempt must not grant a dispatch.' }
$owned.SetValue($row, [int]1)
if ([bool]$acquireMarker.Invoke($null, [object[]]@($row, $persistFail))) { throw 'A failed checkpoint write must not grant a dispatch.' }
if ([int]$physical.GetValue($row) -ne 0) { throw 'Failed checkpoint must clear the in-memory marker.' }
if (-not [bool]$acquireMarker.Invoke($null, [object[]]@($row, $persistOk))) { throw 'First durable checkpoint should grant one dispatch.' }
$firstGeneration = [long]$generation.GetValue($row)
if ([bool]$acquireMarker.Invoke($null, [object[]]@($row, $persistOk))) { throw 'The already marked attempt granted a second dispatch.' }
if ($writes.Count -ne 2 -or [long]$generation.GetValue($row) -ne $firstGeneration) { throw 'Duplicate attempt altered a checkpoint or generation.' }
$firstAttemptId = [string]$attemptId.GetValue($row)
if ($firstAttemptId -notmatch '^[0-9a-f]{32}$') { throw 'A physical attempt did not receive a durable ID.' }
if ([bool]$resetMarker.Invoke($null, [object[]]@($row, $persistFail))) { throw 'A failed reset must forbid fallback.' }
if ([string]$attemptId.GetValue($row) -ne $firstAttemptId) { throw 'Failed reset changed the physical attempt ID.' }
if (-not [bool]$resetMarker.Invoke($null, [object[]]@($row, $persistOk))) { throw 'Verified rejection did not reset the marker.' }
if ($null -ne $attemptId.GetValue($row)) { throw 'A reset retry reused the prior attempt ID.' }
if (-not [bool]$acquireMarker.Invoke($null, [object[]]@($row, $persistOk))) { throw 'A fresh physical attempt should be authorized after reset.' }
$nextAttemptId = [string]$attemptId.GetValue($row)
if ($nextAttemptId -notmatch '^[0-9a-f]{32}$' -or $nextAttemptId -eq $firstAttemptId) { throw 'A fallback physical attempt requires a fresh ID.' }
# Exercise the compiled receipt store against a dedicated temporary database.
# No live send, chat, receipt payload, or bot.db is used.
$receiptStoreType = $bot.GetType('Bot.ChromeNs.SellerReceiptClaimStore', $true)
[QnBotBuyerConcurrencyProbe]::CheckSellerReceiptClaims($receiptStoreType)
# Exercise production fulfillment evidence classification without a CDP client,
# customer conversation, real order, or merchant API.
$tradeQnType = $bot.GetType('Bot.ChromeNs.QN', $true)
$tradeClassifier = $tradeQnType.GetMethod('ClassifyAutoDeliveryPreflight', [Reflection.BindingFlags]'NonPublic,Static')
$contract = $tradeClassifier.GetParameters()[0].ParameterType
$jsonAssembly = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'Newtonsoft.Json.dll'))
$json = $jsonAssembly.GetType('Newtonsoft.Json.JsonConvert', $true)
$deserializeTrade = $json.GetMethod('DeserializeObject', [type[]]@([string], [type]))
function Get-FakeFulfillmentKind([string]$body, [string]$id) {
    $response = $deserializeTrade.Invoke($null, [object[]]@($body, $contract))
    $result = $tradeClassifier.Invoke($null, [object[]]@($response, 'synthetic-seller', 'synthetic-buyer', $id))
    return $result.GetType().GetProperty('Kind').GetValue($result, $null).ToString()
}
$parentId = '9999999999990001'
$childId = '9999999999990002'
$tradeWithParentReceipt = '{"data":{"orders":[{"bizOrderId":"9999999999990001","consignTime":"2026-01-01T01:00:00Z","itemList":[{"subOrderId":"9999999999990002"}]}]}}'
if ((Get-FakeFulfillmentKind $tradeWithParentReceipt $parentId) -ne 'Completed') {
    throw 'An exact parent order receipt must confirm the parent.'
}
if ((Get-FakeFulfillmentKind $tradeWithParentReceipt $childId) -ne 'Deferred') {
    throw 'A parent shipment receipt must not confirm a different child order.'
}
if ((Get-FakeFulfillmentKind '{"data":{"orders":[]}}' $childId) -ne 'Deferred') {
    throw 'Missing receipt evidence must remain deferred.'
}
$ambiguousReceipt = '{"data":{"orders":[{"bizOrderId":"9999999999990001","consignTime":"2026-01-01T01:00:00Z","itemList":[{"subOrderId":"9999999999990002"},{"subOrderId":"9999999999990002"}]}]}}'
if ((Get-FakeFulfillmentKind $ambiguousReceipt $childId) -ne 'Deferred') {
    throw 'Ambiguous same-child receipt evidence must remain deferred.'
}
# Synthetic key collision check: same names in two shops do not share encrypted IDs.
$identityKeyBuilder = $tradeQnType.GetMethod('BuildAutoDeliveryBuyerIdentityCacheKey', [Reflection.BindingFlags]'NonPublic,Static')
$firstShopIdentity = $identityKeyBuilder.Invoke($null, [object[]]@('synthetic-shop-one', 'same-seller', 'same-buyer'))
$secondShopIdentity = $identityKeyBuilder.Invoke($null, [object[]]@('synthetic-shop-two', 'same-seller', 'same-buyer'))
$normalizedIdentity = $identityKeyBuilder.Invoke($null, [object[]]@('synthetic-shop-one', ' Same-Seller ', ' Same-Buyer '))
$unknownShopIdentity = $identityKeyBuilder.Invoke($null, [object[]]@('', 'same-seller', 'same-buyer'))
if ($firstShopIdentity.Equals($secondShopIdentity) -or -not $firstShopIdentity.Equals($normalizedIdentity) -or $null -ne $unknownShopIdentity) {
    throw 'Synthetic encrypted buyer identity cache violated exact shop scoping.'
}
# Directly exercise the production expiry sweep with a synthetic UTC clock.
$cacheFlags = [Reflection.BindingFlags]'NonPublic,Static'
$rememberIdentity = $tradeQnType.GetMethod('RememberAutoDeliveryBuyerIdentity', $cacheFlags)
$sweepIdentity = $tradeQnType.GetMethod('SweepExpiredAutoDeliveryBuyerIdentities', $cacheFlags)
$identityCache = $tradeQnType.GetField('AutoDeliveryBuyerIdentityCache', $cacheFlags).GetValue($null)
$clock = [DateTime]::UtcNow
$rememberIdentity.Invoke($null, [object[]]@($firstShopIdentity, 'synthetic-expired-id', $clock))
$rememberIdentity.Invoke($null, [object[]]@($secondShopIdentity, 'synthetic-fresh-id', $clock.AddMinutes(1)))
$sweepIdentity.Invoke($null, [object[]]@($clock.AddMinutes(20)))
if ($identityCache.ContainsKey($firstShopIdentity) -or -not $identityCache.ContainsKey($secondShopIdentity)) {
    throw 'Synthetic expiry sweep did not remove precisely the expired cache entry.'
}
# Replay an old expiry snapshot after the same synthetic ID is observed again.
$feedbackType = $bot.GetType('Bot.ChromeNs.KnowledgeEngineV2FeedbackBridge', $true)
$feedbackFlags = [Reflection.BindingFlags]'NonPublic,Static'
$feedbackSeen = $feedbackType.GetField('Seen', $feedbackFlags).GetValue($null)
$removeFeedbackSeen = $feedbackType.GetMethod('RemoveSeenIfCurrent', $feedbackFlags)
$fakeFeedbackKey = 'synthetic-feedback-receipt-for-expiry-race'
$freshStamp = [DateTime]::Now
$staleSnapshot = [System.Collections.Generic.KeyValuePair[string,DateTime]]::new($fakeFeedbackKey, $freshStamp.AddHours(-3))
$freshSnapshot = [System.Collections.Generic.KeyValuePair[string,DateTime]]::new($fakeFeedbackKey, $freshStamp)
$feedbackSeen[$fakeFeedbackKey] = $freshStamp
if ([bool]$removeFeedbackSeen.Invoke($null, [object[]]@($staleSnapshot)) -or -not $feedbackSeen.ContainsKey($fakeFeedbackKey)) {
    throw 'Stale Knowledge V2 expiry removed a fresh synthetic feedback receipt.'
}
if (-not [bool]$removeFeedbackSeen.Invoke($null, [object[]]@($freshSnapshot)) -or $feedbackSeen.ContainsKey($fakeFeedbackKey)) {
    throw 'Matching Knowledge V2 expiry snapshot did not remove its synthetic feedback receipt.'
}
# Exercise the compiled scheduler with synthetic delegates; no WPF or merchant calls.
$delayCallerType = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'BotLib.dll')).GetType('BotLib.Misc.DelayCaller', $true)
[QnBotBuyerConcurrencyProbe]::CheckDelayCallerCleanup($delayCallerType)
Write-Host 'Delayed callback timer retirement and one-shot root cleanup passed.'
# Exercise compiled metrics saving without reading or writing the normal user profile.
$metricsType = $bot.GetType('Bot.ChromeNs.ReplyQualityMetricsService', $true)
$metricsFlags = [Reflection.BindingFlags]'NonPublic,Static'
$saveMetrics = $metricsType.GetMethod('SaveInternal', $metricsFlags).CreateDelegate([Action[string]])
$metricsCache = $metricsType.GetField('_cache', $metricsFlags)
$metricsDirty = $metricsType.GetField('_dirty', $metricsFlags)
$metricsPending = $metricsType.GetField('_pendingWrites', $metricsFlags)
$metricsTemp = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-metrics-runtime-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($metricsTemp)
try {
    $metricsPath = Join-Path $metricsTemp 'reply-quality-metrics.json'
    $priorMetrics = '{"Days":[{"Date":"2026-01-01","RoutePreset":7}]}'
    [IO.File]::WriteAllText($metricsPath, $priorMetrics)
    $priorMetricsBytes = [Convert]::ToBase64String([IO.File]::ReadAllBytes($metricsPath))
    $expectedCache = [Activator]::CreateInstance($metricsCache.FieldType, $true)
    $dayType = $bot.GetType('Bot.ChromeNs.ReplyQualityDailyMetric', $true)
    $syntheticDay = [Activator]::CreateInstance($dayType, $true)
    $dayType.GetProperty('Date').SetValue($syntheticDay, '2026-01-02')
    $dayType.GetProperty('RoutePreset').SetValue($syntheticDay, 11)
    $expectedCache.Days.Add($syntheticDay)
    $metricsCache.SetValue($null, $expectedCache)
    $metricsDirty.SetValue($null, $true)
    $metricsPending.SetValue($null, 1)
    $noDeleteShare = [IO.File]::Open($metricsPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
    try {
        $saveMetrics.Invoke([string]$metricsPath)
        if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($metricsPath)) -cne $priorMetricsBytes -or
            -not [bool]$metricsDirty.GetValue($null) -or [int]$metricsPending.GetValue($null) -ne 1) {
            throw 'Failed metrics replacement changed the incumbent or discarded the pending snapshot.'
        }
    } finally {
        $noDeleteShare.Dispose()
    }
    $saveMetrics.Invoke([string]$metricsPath)
    $persistedMetrics = [IO.File]::ReadAllText($metricsPath) | ConvertFrom-Json
    if ($persistedMetrics.Days[0].RoutePreset -ne 11 -or
        [bool]$metricsDirty.GetValue($null) -or [int]$metricsPending.GetValue($null) -ne 0) {
        throw 'Metrics retry did not persist the intended snapshot and acknowledge the pending write.'
    }
} finally {
    $metricsCache.SetValue($null, $null)
    $metricsDirty.SetValue($null, $false)
    $metricsPending.SetValue($null, 0)
    [IO.Directory]::Delete($metricsTemp, $true)
}
Write-Host 'Reply quality metrics atomic replacement failure and retry passed.'
Write-Host ("Auto-reply runtime concurrency passed: buyers=8; turnsPerBuyer=12; accepted={0}; manualVersion={1}->{2}" -f $accepted,$before,$after)
