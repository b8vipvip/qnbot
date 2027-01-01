param(
    [string]$BotAssembly = 'src\Bot\bin\x64\Release\Bot.exe',
    [string]$DbPath = '',
    [ValidateSet('parent','before','after','startup')][string]$Mode = 'parent',
    [ValidateRange(10,14400)][int]$SoakSeconds = 60,
    [ValidateRange(5001,100000)][int]$CorpusSize = 10001,
    [string]$ShopKey = 'synthetic-shop',
    [string]$ProductId = '12345678',
    [string]$MetricsPath = ''
)
$ErrorActionPreference = 'Stop'
function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}
$BotAssembly = (Resolve-Path -LiteralPath $BotAssembly).Path
$bin = Split-Path $BotAssembly
$env:PATH = "$bin;$(Join-Path (Get-Location) 'src\Bin');$env:PATH"
$bot = [Reflection.Assembly]::LoadFrom($BotAssembly)
$lib = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'BotLib.dll'))
$helperType = $lib.GetType('BotLib.Db.Sqlite.SQLiteHelper', $true)
$rowType = $bot.GetType('Bot.Knowledge.KnowledgeV2RecordRow', $true)
$revType = $bot.GetType('Bot.Knowledge.KnowledgeV2ManualEditRevisionRow', $true)
$metaType = $bot.GetType('Bot.Knowledge.KnowledgeV2MetaRow', $true)

# Fast child paths initialize only the reflection handles and helpers they need.
# Parent-only regression probes below must not run in four concurrent startup children.
$atomType = $bot.GetType('Bot.Knowledge.KnowledgeV2AtomicFactRow', $true)
$recordType = $bot.GetType('Bot.Knowledge.KnowledgeV2Record', $true)
$repo = $bot.GetType('Bot.Knowledge.KnowledgeEngineV2Repository', $true)
$service = $bot.GetType('Bot.Knowledge.KnowledgeEngineV2Service', $true)
$semantics = $bot.GetType('Bot.Knowledge.KnowledgeEngineV2Semantics', $true)
$flags = [Reflection.BindingFlags]'Public,NonPublic,Static'
$toRow = $repo.GetMethod('ToRow', $flags)
$receiptFactory = $repo.GetMethod('RemoteMutationReceipt', $flags)
$readStrict = $helperType.GetMethod('ReadTableStrict').MakeGenericMethod($rowType)
$convertSnapshotRows = $repo.GetMethod('ConvertSnapshotRows', $flags)
$buildSnapshot = $service.GetMethod('BuildSnapshot', $flags)
$recallSnapshot = $service.GetMethod('Recall', $flags)
$scopeSnapshot = $service.GetMethod('BuildProductScopeCandidates', $flags)
$parseSnapshotQuery = $semantics.GetMethod('Parse', $flags)
$receiptKey = 'a' * 64

function Open-Db([string]$path) {
    $constructor = $helperType.GetConstructors() | Where-Object { $_.GetParameters().Count -eq 2 } | Select-Object -First 1
    if ($null -eq $constructor) { throw 'SQLiteHelper constructor not found' }
    $types = [Activator]::CreateInstance($constructor.GetParameters()[1].ParameterType)
    $types.Add($rowType); $types.Add($revType); $types.Add($metaType); $types.Add($atomType)
    $ctor = [object[]]::new(2)
    $ctor[0] = [string]$path
    $ctor[1] = $types
    return $constructor.Invoke($ctor)
}

function New-TestRow([string]$id, [string]$answer, [string]$product) {
    $r = [Activator]::CreateInstance($recordType)
    $r.Id = $id
    $r.Title = '商品操作说明'
    $r.Answer = $answer
    $r.ShortAnswer = $answer
    $r.Subject = '商品'
    $r.Intent = 'general'
    $r.Predicate = 'operation'
    $r.Enabled = $true
    $r.Status = 'active'
    $r.Type = 'business_fact'
    $r.SourceType = 'manual_reviewed_direct'
    $r.Authority = 1
    $r.Confidence = 1
    $r.ProductIds = [System.Collections.Generic.List[string]]@($product)
    $r.CreatedAt = [DateTime]::Now
    $r.UpdatedAt = $r.CreatedAt
    $r.LastVerifiedAt = $r.CreatedAt
    return $toRow.Invoke($null, [object[]]@($r))
}

function Convert-SnapshotRows([object]$rows) {
    $invokeArgs = [object[]]::new(1)
    $invokeArgs[0] = $rows
    return ,$convertSnapshotRows.Invoke($null, $invokeArgs)
}

if ($Mode -eq 'startup') {
    if ([string]::IsNullOrWhiteSpace($MetricsPath)) { throw 'Startup metrics path is required' }
    $process = [Diagnostics.Process]::GetCurrentProcess()
    $cpuStart = $process.TotalProcessorTime
    # Include SQLite connection construction in the measured per-shop startup path.
    $total = [Diagnostics.Stopwatch]::StartNew()
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $db = Open-Db $DbPath
    $openMs = $timer.Elapsed.TotalMilliseconds

    $timer.Restart()
    $rows = $readStrict.Invoke($db, @())
    $readMs = $timer.Elapsed.TotalMilliseconds

    $timer.Restart()
    $records = Convert-SnapshotRows $rows
    $convertMs = $timer.Elapsed.TotalMilliseconds

    $timer.Restart()
    $buildArgs = [object[]]::new(2)
    $buildArgs[0] = $ShopKey
    $buildArgs[1] = $records
    $snapshot = $buildSnapshot.Invoke($null, $buildArgs)
    $buildMs = $timer.Elapsed.TotalMilliseconds

    $timer.Restart()
    $query = $parseSnapshotQuery.Invoke($null, [object[]]@('商品操作说明', $null))
    # The fixture represents a complete standalone FAQ question, not a contextual
    # fragment. Keep the exact indexed buyer wording and pass product identity as
    # independent, trusted session context rather than synthetic natural language.
    Assert-True ($query.Normalized -eq '商品操作说明') 'Startup benchmark question must retain the exact indexed FAQ key'
    $query.ContextDependent = $false
    $query.Entities = [System.Collections.Generic.List[string]]@('product:' + $ProductId)
    # IsApplicable uses the production policy resolver and therefore needs the
    # same immutable ShopId-scoped strategy snapshot as the real decision path.
    $strategyRuleType = $bot.GetType('Bot.Knowledge.KnowledgeV2StrategyRule', $true)
    $strategyRulesType = [System.Collections.Generic.List``1].MakeGenericType([type[]]@($strategyRuleType))
    $queryType = $query.GetType()
    $queryType.GetProperty('StrategyShopId', [Reflection.BindingFlags]'Instance,Public,NonPublic').SetValue($query, $ShopKey, $null)
    $queryType.GetProperty('StrategyRules', [Reflection.BindingFlags]'Instance,Public,NonPublic').SetValue(
        $query, [Activator]::CreateInstance($strategyRulesType), $null)
    $parseMs = $timer.Elapsed.TotalMilliseconds

    $timer.Restart()
    $exactIndex = $snapshot.GetType().GetField('Exact').GetValue($snapshot)
    $exactBucketCount = 0
    if ($exactIndex.ContainsKey($query.Normalized)) { $exactBucketCount = $exactIndex[$query.Normalized].Count }
    $applicableMethod = $semantics.GetMethod('IsApplicable', $flags)
    $applicableArgs = [object[]]::new(3)
    $applicableArgs[0] = $records[0]
    $applicableArgs[1] = $query
    $applicableArgs[2] = $null
    $sampleApplicable = [bool]$applicableMethod.Invoke($null, $applicableArgs)
    Write-Host ("startup_probe shop={0}; normalized={1}; context_dependent={2}; product_conflict={3}; product_overflow={4}; exact_bucket={5}; sample_applicable={6}; applicability_reason={7}" -f $ShopKey,$query.Normalized,$query.ContextDependent,$query.ProductEvidenceConflict,$query.ProductReferenceOverflow,$exactBucketCount,$sampleApplicable,$applicableArgs[2])
    $matches = $recallSnapshot.Invoke($null, [object[]]@('', $snapshot, $query))
    $recallMs = $timer.Elapsed.TotalMilliseconds
    $ambiguousProperty = $query.GetType().GetProperty('RecallBudgetAmbiguous', [Reflection.BindingFlags]'Instance,Public,NonPublic')
    Assert-True (-not [bool]$ambiguousProperty.GetValue($query, $null)) "Shop $ShopKey identical-answer overflow must not invent a conflict"
    # The scope must cover the full corpus, but Recall applies a 96-candidate ranking budget.
    # Measure the independent completeness assertion separately from Recall itself.
    $timer.Restart()
    $scope = $scopeSnapshot.Invoke($null, [object[]]@($snapshot, $query))
    $scopeMs = $timer.Elapsed.TotalMilliseconds
    $expectedRecall = [Math]::Min(96, $CorpusSize)
    $timer.Restart()
    Assert-True ($records.Count -eq $CorpusSize) "Shop $ShopKey must load its complete corpus"
    Assert-True (($null -ne $scope) -and ($scope.Count -eq $CorpusSize)) "Shop $ShopKey must index its complete product scope"
    Assert-True ($matches.Count -eq $expectedRecall) "Shop $ShopKey recalled $($matches.Count) candidates; expected $expectedRecall"
    foreach ($candidate in $matches) {
        Assert-True ($scope.Contains($candidate)) "Shop $ShopKey recalled a candidate outside its product scope"
    }
    $snapshotShop = $snapshot.GetType().GetField('ShopKey').GetValue($snapshot)
    Assert-True ($snapshotShop -eq $ShopKey) "Snapshot shop identity must remain $ShopKey"
    $validationMs = $timer.Elapsed.TotalMilliseconds

    $total.Stop()
    $process.Refresh()
    $metrics = [ordered]@{
        shop = $ShopKey
        records = $records.Count
        open_ms = [Math]::Round($openMs, 2)
        read_ms = [Math]::Round($readMs, 2)
        convert_ms = [Math]::Round($convertMs, 2)
        build_ms = [Math]::Round($buildMs, 2)
        parse_ms = [Math]::Round($parseMs, 2)
        recall_ms = [Math]::Round($recallMs, 3)
        scope_ms = [Math]::Round($scopeMs, 2)
        validation_ms = [Math]::Round($validationMs, 2)
        total_ms = [Math]::Round($total.Elapsed.TotalMilliseconds, 2)
        cpu_ms = [Math]::Round(($process.TotalProcessorTime - $cpuStart).TotalMilliseconds, 2)
        peak_working_set_bytes = [long]$process.PeakWorkingSet64
        private_bytes = [long]$process.PrivateMemorySize64
    }
    [IO.File]::WriteAllText($MetricsPath, (ConvertTo-Json $metrics -Compress))
    exit 0
}
if ($Mode -ne 'parent') {
    $db = Open-Db $DbPath
    $row = New-TestRow 'r-00000' 'committed' '12345678'
    $receipt = $receiptFactory.Invoke($null, [object[]]@($receiptKey, 'rollback'))
    $revision = [Activator]::CreateInstance($revType)
    $revision.Id = 'b' * 32
    $revision.KnowledgeId = $row.Id
    $revision.Action = 'rollback'
    $revision.MessageRecordId = 'synthetic'
    $revision.PreviousJson = '{}'
    $revision.CurrentJson = '{}'
    $revision.CreatedAtTicks = [DateTime]::Now.Ticks
    $writes = [System.Collections.Generic.List[object]]::new()
    $writes.Add($row); $writes.Add($revision); $writes.Add($receipt)
    if ($Mode -eq 'before') {
        # Use the same actual SQLite connection transaction helper, then
        # terminate after writing but before its commit.
        $connectionType = $lib.GetType('BotLib.Db.Sqlite.SQLiteConnection', $true)
        $actionType = [System.Action[string]].GetGenericTypeDefinition().MakeGenericType([type[]]@($connectionType))
        $action = [scriptblock]{
            param($conn)
            foreach ($item in $writes) { $null = $conn.InsertOrReplace($item) }
            [IO.File]::WriteAllText($DbPath + '.before-marker', 'inside transaction')
            Stop-Process -Id $PID -Force
        }
        $db.RunInTransaction($action -as $actionType)
        throw 'Crash injection did not terminate child'
    }
    $db.SaveRecordsInTransaction($writes)
    [IO.File]::WriteAllText($DbPath + '.after-marker', 'committed before acknowledgement')
    Stop-Process -Id $PID -Force
    throw 'Crash injection did not terminate child'
}


# Exercise the actual BotLib connection against SQLite without any shop data.
# Releasing an outer savepoint with a deferred FK violation must throw and roll back.
$savepointConnectionType = $lib.GetType('BotLib.Db.Sqlite.SQLiteConnection', $true)
$savepointCtor = $savepointConnectionType.GetConstructor([type[]]@([string], [bool]))
$savepointDb = $savepointCtor.Invoke([object[]]@(':memory:', $true))
try {
    $null = $savepointDb.Execute('PRAGMA foreign_keys = ON', [object[]]@())
    $null = $savepointDb.Execute('CREATE TABLE Parent(Id INTEGER PRIMARY KEY)', [object[]]@())
    $null = $savepointDb.Execute('CREATE TABLE Child(ParentId INTEGER REFERENCES Parent(Id) DEFERRABLE INITIALLY DEFERRED)', [object[]]@())
    $failedRelease = $false
    try {
        $savepointDb.RunInTransaction(([scriptblock]{
            $null = $savepointDb.Execute('INSERT INTO Child VALUES (123)', [object[]]@())
        }) -as [System.Action])
    }
    catch {
        if ($_.Exception.ToString() -notmatch 'FOREIGN KEY') { throw }
        $failedRelease = $true
    }
    Assert-True $failedRelease 'The deferred constraint fails at savepoint release'
    $scalarMethod = $savepointConnectionType.GetMethods() | Where-Object { $_.Name -eq 'ExecuteScalar' -and $_.GetParameters().Count -eq 2 } | Select-Object -First 1
    $scalar = $scalarMethod.MakeGenericMethod([int])
    $argsForCount = [object[]]::new(2)
    $argsForCount[0] = 'SELECT count(*) FROM Child'
    $argsForCount[1] = [object[]]@()
    Assert-True ([int]$scalar.Invoke($savepointDb, $argsForCount) -eq 0) 'A failed savepoint release leaves no uncommitted rows visible on the connection'
    $savepointDb.RunInTransaction(([scriptblock]{
        $null = $savepointDb.Execute('INSERT INTO Parent VALUES (456)', [object[]]@())
        $null = $savepointDb.Execute('INSERT INTO Child VALUES (456)', [object[]]@())
    }) -as [System.Action])
    Assert-True ([int]$scalar.Invoke($savepointDb, $argsForCount) -eq 1) 'The same connection can commit a valid transaction after rollback'
    # ON CONFLICT ROLLBACK has already ended the native transaction when the
    # wrapper attempts cleanup. Surface the original UNIQUE error, not cleanup.
    $originalConstraintObserved = $false
    try {
        $savepointDb.RunInTransaction(([scriptblock]{
            $null = $savepointDb.Execute('INSERT INTO Parent VALUES (789)', [object[]]@())
            $null = $savepointDb.Execute('INSERT OR ROLLBACK INTO Parent VALUES (456)', [object[]]@())
        }) -as [System.Action])
    }
    catch {
        if ($_.Exception.ToString() -notmatch 'UNIQUE constraint failed' -or
            $_.Exception.ToString() -match 'cannot rollback') { throw }
        $originalConstraintObserved = $true
    }
    Assert-True $originalConstraintObserved 'The actual uniqueness failure survives cleanup after automatic native rollback'
    $argsForCount[0] = 'SELECT count(*) FROM Parent WHERE Id = 789'
    Assert-True ([int]$scalar.Invoke($savepointDb, $argsForCount) -eq 0) 'Automatically rolled back rows are not visible'
    $savepointDb.RunInTransaction(([scriptblock]{
        $null = $savepointDb.Execute('INSERT INTO Parent VALUES (890)', [object[]]@())
    }) -as [System.Action])
    $argsForCount[0] = 'SELECT count(*) FROM Parent WHERE Id = 890'
    Assert-True ([int]$scalar.Invoke($savepointDb, $argsForCount) -eq 1) 'Connection remains usable after automatic native rollback'
}
finally {
    $savepointDb.Close()
}

# Main Bot DB startup recovery must distinguish real native contention from a
# damaged file. Neither fixture uses a user directory or live database.
# Typed calls bypass PowerShell 5.1 PSObject wrappers in reflection object arrays.
$startupOpenDelegateType = [Func[string,object,object]].GetGenericTypeDefinition().MakeGenericType(
    [type[]]@([string], [System.Collections.Generic.List[Type]], $helperType))
$openStartupDb = $bot.GetType('Bot.Common.DatabaseRecoveryService', $true).GetMethod('OpenOrRecover', $flags).CreateDelegate($startupOpenDelegateType)
$startupProbeRoot = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-main-db-recovery-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($startupProbeRoot)
try {
    $lockedPath = Join-Path $startupProbeRoot 'locked.db'
    $startupTables = [System.Collections.Generic.List[Type]]::new()
    $startupTables.Add($metaType)
    $startupSeed = [BotLib.Db.Sqlite.SQLiteConnection]::new([string]$lockedPath, $true)
    try {
        $null = $startupSeed.Execute('CREATE TABLE Fixture(Id INTEGER PRIMARY KEY)', [object[]]@())
        $null = $startupSeed.Execute('INSERT INTO Fixture VALUES (42)', [object[]]@())
    }
    finally { $startupSeed.Close() }
    $beforeBytes = [Convert]::ToBase64String([IO.File]::ReadAllBytes($lockedPath))
    $lockOwner = [BotLib.Db.Sqlite.SQLiteConnection]::new([string]$lockedPath, $true)
    try {
        $null = $lockOwner.Execute('BEGIN EXCLUSIVE', [object[]]@())
        $nativeContention = $false
        try {
            $null = $openStartupDb.Invoke([string]$lockedPath, $startupTables)
        }
        catch {
            $nativeFailure = $_.Exception.GetBaseException()
            if ($nativeFailure.GetType().FullName -ne 'BotLib.Db.Sqlite.SQLiteException' -or
                (([int]$nativeFailure.Result -band 255) -notin @(5, 6))) { throw }
            $nativeContention = $true
        }
        Assert-True $nativeContention 'Startup propagates native BUSY or LOCKED rather than attempting recovery'
        $null = $lockOwner.Execute('ROLLBACK', [object[]]@())
    }
    finally { $lockOwner.Close() }
    Assert-True ([Convert]::ToBase64String([IO.File]::ReadAllBytes($lockedPath)) -ceq $beforeBytes) 'The contended healthy database remains byte-for-byte unchanged'
    Assert-True (@([IO.Directory]::GetFiles($startupProbeRoot, 'locked.db.corrupt-*')).Count -eq 0) 'No backup is created for a healthy locked database'
    $afterUnlock = $openStartupDb.Invoke([string]$lockedPath, $startupTables)
    try {
        Assert-True ($null -ne $afterUnlock) 'The same database initializes after releasing the exclusive lock'
    }
    finally { [void]$afterUnlock.TryCloseIdleConnection([TimeSpan]::Zero) }

    $invalidPath = Join-Path $startupProbeRoot 'invalid.db'
    $invalidBytes = [byte[]]::new(1024)
    $invalidBytes[0] = 42
    [IO.File]::WriteAllBytes($invalidPath, $invalidBytes)
    # A zero journal header is non-hot. Preserve the entire journal as evidence
    # even when SQLite returns NOTADB before there is anything to recover.
    $journalBytes = [byte[]]::new(535)
    $journalBytes[512] = 123
    $canonicalJournal = $invalidPath + '-journal'
    [IO.File]::WriteAllBytes($canonicalJournal, $journalBytes)
    $recreatedDb = $openStartupDb.Invoke([string]$invalidPath, $startupTables)
    try {
        $family = @([IO.Directory]::GetFiles($startupProbeRoot, 'invalid.db.corrupt-*'))
        $backups = @($family | Where-Object { -not $_.EndsWith('-journal', [StringComparison]::Ordinal) })
        Assert-True ($backups.Count -eq 1 -and [Convert]::ToBase64String([IO.File]::ReadAllBytes($backups[0])) -ceq [Convert]::ToBase64String($invalidBytes)) 'Native NOTADB preserves the invalid original under a timestamped backup'
        $archivedJournal = $backups[0] + '-journal'
        Assert-True ($family.Count -eq 2 -and [IO.File]::Exists($archivedJournal)) 'The rollback journal follows the invalid database into the same backup family'
        Assert-True ([Convert]::ToBase64String([IO.File]::ReadAllBytes($archivedJournal)) -ceq [Convert]::ToBase64String($journalBytes)) 'The archived rollback journal is preserved byte-for-byte'
        Assert-True (-not [IO.File]::Exists($canonicalJournal)) 'The replacement does not inherit the quarantined rollback journal'
        $integrityMethod = $helperType.GetMethod('ExecuteScalar').MakeGenericMethod([string])
        $integrityDelegateType = [System.Func[string,object,object]].GetGenericTypeDefinition().MakeGenericType(
            [type[]]@([string], [object[]], [string]))
        $readStartupIntegrity = $integrityMethod.CreateDelegate($integrityDelegateType, $recreatedDb.PSObject.BaseObject)
        Assert-True ($readStartupIntegrity.Invoke('PRAGMA integrity_check', [object[]]@()) -ceq 'ok') 'Confirmed invalid data is replaced by an integrity-checked database'
    }
    finally { [void]$recreatedDb.TryCloseIdleConnection([TimeSpan]::Zero) }
    Write-Host 'Main database startup distinguishes native contention from confirmed corruption.'
}
finally { [IO.Directory]::Delete($startupProbeRoot, $true) }

# SQLiteHelper's shared connection is an operation lease. Close the native handle
# only after the lease is released, then verify that the same helper can reopen it.
[string]$leaseDbPath = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-sqlite-lease-' + [Guid]::NewGuid().ToString('N') + '.db')
$leaseTables = [System.Collections.Generic.List[Type]]::new()
$leaseTables.Add($metaType)
$leaseCtor = $helperType.GetConstructor([type[]]@([string],[System.Collections.Generic.List[Type]]))
$leaseCtorArgs = [object[]]::new(2)
$leaseCtorArgs[0] = [string]$leaseDbPath
$leaseCtorArgs[1] = $leaseTables
$leaseHelper = $leaseCtor.Invoke($leaseCtorArgs)
$leaseRow = [Activator]::CreateInstance($metaType)
$leaseRow.Key = 'connection-lease-recovery'
$leaseRow.Value = 'persisted-across-close'
$saveLeaseRowArgs = [object[]]::new(1)
$saveLeaseRowArgs[0] = $leaseRow
$helperType.GetMethod('SaveOneRecord').Invoke($leaseHelper,$saveLeaseRowArgs)
$isConnectionOpen = $helperType.GetProperty('IsConnectionOpen')
$closeIdleConnection = $helperType.GetMethod('TryCloseIdleConnection')
Assert-True ([bool]$isConnectionOpen.GetValue($leaseHelper)) 'SQLiteHelper opens a native connection for a database operation'
# A same-thread Monitor.TryEnter can reenter the transaction lease: idle close
# must still reject it, and the transaction must remain usable through commit.
$reentrantLeaseAction = [System.Action[BotLib.Db.Sqlite.SQLiteConnection]] {
    param([BotLib.Db.Sqlite.SQLiteConnection]$connection)
    Assert-True (-not $leaseHelper.TryCloseIdleConnection([TimeSpan]::Zero)) 'Idle reclamation rejects the current active lease owner'
    $null = $connection.Execute('CREATE TABLE ReentrantCloseFixture(Value INTEGER)', [object[]]@())
    $null = $connection.Execute('INSERT INTO ReentrantCloseFixture VALUES (7)', [object[]]@())
}
$leaseHelper.RunInTransaction($reentrantLeaseAction)
$leaseCommitRead = [BotLib.Db.Sqlite.SQLiteConnection]::new([string]$leaseDbPath, $true)
try {
    Assert-True ($leaseCommitRead.Execute('UPDATE ReentrantCloseFixture SET Value=8 WHERE Value=7', [object[]]@()) -eq 1) 'The lease owner can still commit after a rejected reentrant idle close'
}
finally { $leaseCommitRead.Close() }
Assert-True ([bool]$closeIdleConnection.Invoke($leaseHelper,[object[]]@([TimeSpan]::Zero))) 'SQLiteHelper closes an idle native connection'
Assert-True (!$isConnectionOpen.GetValue($leaseHelper)) 'SQLiteHelper reports the native handle closed after idle reclamation'
$readLeaseRows = $helperType.GetMethod('ReadTableStrict').MakeGenericMethod($metaType)
$leaseRows = $readLeaseRows.Invoke($leaseHelper,@())
Assert-True ($leaseRows.Count -eq 1 -and $leaseRows[0].Value -eq 'persisted-across-close') 'SQLiteHelper safely reopens the same database and preserves committed rows'
Assert-True ([bool]$isConnectionOpen.GetValue($leaseHelper)) 'SQLiteHelper reopens a native handle on the next operation'
Assert-True ([bool]$closeIdleConnection.Invoke($leaseHelper,[object[]]@([TimeSpan]::Zero))) 'SQLiteHelper closes the reopened idle connection'

# One process-wide weak registry reaps native handles from every SQLiteHelper
# consumer, including Revision, Feedback, Governance, Buyer Archive and Repository.
$helperFlags = [Reflection.BindingFlags]'Public,NonPublic,Static'
$globalReaper = $helperType.GetMethod('SweepIdleConnectionsForTesting',$helperFlags)
$globalMetrics = $helperType.GetMethod('GetConnectionCacheMetrics',$helperFlags)
Assert-True ($null -ne $globalReaper -and $null -ne $globalMetrics) 'Process-wide SQLite connection reaper and metrics are available'
$multiHelpers = [System.Collections.Generic.List[object]]::new()
$multiHelperPaths = [System.Collections.Generic.List[string]]::new()
for ($helperIndex = 0; $helperIndex -lt 4; $helperIndex++) {
    [string]$multiPath = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-sqlite-global-reaper-' + $helperIndex + '-' + [Guid]::NewGuid().ToString('N') + '.db')
    $multiArgs = [object[]]::new(2)
    $multiArgs[0] = $multiPath
    $multiArgs[1] = $leaseTables
    $multiHelper = $leaseCtor.Invoke($multiArgs)
    $multiRow = [Activator]::CreateInstance($metaType)
    $multiRow.Key = 'global-reaper-' + $helperIndex
    $multiRow.Value = 'multi-shop-helper'
    $saveArgs = [object[]]::new(1)
    $saveArgs[0] = $multiRow
    $helperType.GetMethod('SaveOneRecord').Invoke($multiHelper,$saveArgs) | Out-Null
    $multiHelpers.Add($multiHelper)
    $multiHelperPaths.Add($multiPath)
}
$globalMetricsArgs = [object[]]::new(2)
$globalMetricsArgs[0] = [int]0
$globalMetricsArgs[1] = [int]0
$globalMetrics.Invoke($null,$globalMetricsArgs) | Out-Null
Assert-True ([int]$globalMetricsArgs[1] -ge 4) 'SQLiteHelper global registry observes open handles across independent helper instances'
$globalClosed = [int]$globalReaper.Invoke($null,[object[]]@([TimeSpan]::Zero))
Assert-True ($globalClosed -ge 4) 'SQLiteHelper process-wide reaper closes idle handles across all helper instances'
foreach ($multiHelper in $multiHelpers) {
    Assert-True (!$isConnectionOpen.GetValue($multiHelper)) 'Process-wide SQLite reaper closes every idle shop database handle'
}
$multiRead = $readLeaseRows.Invoke($multiHelpers[0],@())
Assert-True ($multiRead.Count -eq 1 -and $multiRead[0].Value -eq 'multi-shop-helper') 'A globally reaped shop database reopens and preserves committed rows'
foreach ($multiHelper in $multiHelpers) {
    $closeIdleConnection.Invoke($multiHelper,[object[]]@([TimeSpan]::Zero)) | Out-Null
}
foreach ($multiPath in $multiHelperPaths) {
    Remove-Item -LiteralPath $multiPath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath ($multiPath + '-wal') -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath ($multiPath + '-shm') -Force -ErrorAction SilentlyContinue
}
Remove-Item -LiteralPath $leaseDbPath -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath ($leaseDbPath + '-wal') -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath ($leaseDbPath + '-shm') -Force -ErrorAction SilentlyContinue

# The shared ShopKey lock registry must not accumulate historical shop monitors.
$lockType = $bot.GetType('Bot.ShopScope.ShopKeyLockRegistry',$true)
$lockFlags = [Reflection.BindingFlags]'Public,NonPublic,Instance'
$lockRegistry = [Activator]::CreateInstance($lockType,$true)
$enterShopLock = $lockType.GetMethod('Enter',$lockFlags)
$lockCount = $lockType.GetProperty('Count',$lockFlags)
Assert-True ($null -ne $enterShopLock -and $null -ne $lockCount) 'Reference-counted ShopKey lock registry is available'
for ($lockIndex = 0; $lockIndex -lt 1200; $lockIndex++) {
    $lockLease = $enterShopLock.Invoke($lockRegistry,[object[]]@('registry-shop-' + $lockIndex))
    $lockLease.Dispose()
}
Assert-True ([int]$lockCount.GetValue($lockRegistry) -eq 0) 'ShopKey lock registry releases all 1200 unique shop entries'
$nestedLockA = $enterShopLock.Invoke($lockRegistry,[object[]]@('nested-shop'))
$nestedLockB = $enterShopLock.Invoke($lockRegistry,[object[]]@('nested-shop'))
Assert-True ([int]$lockCount.GetValue($lockRegistry) -eq 1) 'Nested same-shop operations share one lock entry'
$nestedLockB.Dispose()
Assert-True ([int]$lockCount.GetValue($lockRegistry) -eq 1) 'Nested lock entry remains while the outer operation is active'
$nestedLockA.Dispose()
Assert-True ([int]$lockCount.GetValue($lockRegistry) -eq 0) 'Nested shop lock entry is reclaimed after the final lease'

$atomType = $bot.GetType('Bot.Knowledge.KnowledgeV2AtomicFactRow', $true)
$recordType = $bot.GetType('Bot.Knowledge.KnowledgeV2Record', $true)
$repo = $bot.GetType('Bot.Knowledge.KnowledgeEngineV2Repository', $true)
$service = $bot.GetType('Bot.Knowledge.KnowledgeEngineV2Service', $true)
$cloudSyncType = $bot.GetType('Bot.Knowledge.KnowledgeV2CloudSyncService', $true)
$imageServiceType = $bot.GetType('Bot.ChromeNs.VisualImageKnowledgeService', $true)
$semantics = $bot.GetType('Bot.Knowledge.KnowledgeEngineV2Semantics', $true)
$flags = [Reflection.BindingFlags]'Public,NonPublic,Static'
$toRow = $repo.GetMethod('ToRow', $flags)
$fromRow = $repo.GetMethod('FromRow', $flags)
$receiptFactory = $repo.GetMethod('RemoteMutationReceipt', $flags)
$readStrict = $helperType.GetMethod('ReadTableStrict').MakeGenericMethod($rowType)
$convertSnapshotRows = $repo.GetMethod('ConvertSnapshotRows', $flags)
$buildSnapshot = $service.GetMethod('BuildSnapshot', $flags)
$recallSnapshot = $service.GetMethod('Recall', $flags)
$scopeSnapshot = $service.GetMethod('BuildProductScopeCandidates', $flags)
$parseSnapshotQuery = $semantics.GetMethod('Parse', $flags)
$recallNgramsMethod = $semantics.GetMethod('RecallNgramsFromCompact', $flags)
$addRecallNgramsMethod = $semantics.GetMethod('AddRecallNgramsFromCompact', $flags)
$productCountMethod = $service.GetMethod('CountNormalizedProductIdsUpToTwo', $flags)
$receiptKey = 'a' * 64
function Assert-True([bool]$value, [string]$message) {
    if (!$value) { throw $message }
}
Assert-True ($null -ne $recallNgramsMethod -and $null -ne $addRecallNgramsMethod) 'Bulk ngram index helper methods are available'
foreach ($sampleText in @('', 'x', 'abababababababababababababab', ('abcdefghijklmnopqrstuvwxyz' * 4), 'abcdeABCDE12345abcdeABCDE12345')) {
    foreach ($limit in @(1, 24)) {
        $expectedArgs = [object[]]::new(3)
        $expectedArgs[0] = [string]$sampleText
        $expectedArgs[1] = [int]2
        $expectedArgs[2] = [int]$limit
        $expectedNgrams = $recallNgramsMethod.Invoke($null, $expectedArgs)
        $targetNgrams = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $scratchSeen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $scratchOrdered = [System.Collections.Generic.List[string]]::new()
        $bulkArgs = [object[]]::new(6)
        $bulkArgs[0] = [string]$sampleText
        $bulkArgs[1] = [int]2
        $bulkArgs[2] = [int]$limit
        $bulkArgs[3] = $targetNgrams
        $bulkArgs[4] = $scratchSeen
        $bulkArgs[5] = $scratchOrdered
        $addRecallNgramsMethod.Invoke($null, $bulkArgs)
        $expectedSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($gram in $expectedNgrams) { $expectedSet.Add([string]$gram) | Out-Null }
        Assert-True ($expectedSet.SetEquals($targetNgrams)) 'Bulk ngram helper preserves the original selected posting-key set'
    }
}
$productCountMethod = $service.GetMethod('CountNormalizedProductIdsUpToTwo', $flags)
Assert-True ($null -ne $productCountMethod) 'Cold snapshot product-scope counter is available'
$emptyProducts = [System.Collections.Generic.List[string]]::new()
$productCountArgs = [object[]]::new(1)
$productCountArgs[0] = $emptyProducts
Assert-True ([int]$productCountMethod.Invoke($null, $productCountArgs) -eq 0) 'Empty product scope remains unscoped'
$duplicateProducts = [System.Collections.Generic.List[string]]::new()
$duplicateProducts.Add('12345678'); $duplicateProducts.Add('product:12345678'); $duplicateProducts.Add('PRODUCT:12345678')
$productCountArgs[0] = $duplicateProducts
Assert-True ([int]$productCountMethod.Invoke($null, $productCountArgs) -eq 1) 'Equivalent normalized product IDs remain a single-product scope'
$multipleProducts = [System.Collections.Generic.List[string]]::new()
$multipleProducts.Add('12345678'); $multipleProducts.Add('87654321')
$productCountArgs[0] = $multipleProducts
Assert-True ([int]$productCountMethod.Invoke($null, $productCountArgs) -eq 2) 'Distinct normalized product IDs remain a multi-product scope'
$imageIdValidator = $imageServiceType.GetMethod('IsSafeEntityId',$flags)
$imagePathValidator = $imageServiceType.GetMethod('IsManagedImagePath',$flags)
Assert-True ($imageIdValidator.Invoke($null,@('image-abc_123'))) 'Safe image knowledge IDs are accepted'
Assert-True (!$imageIdValidator.Invoke($null,@('../outside'))) 'Path traversal image knowledge IDs are rejected'
Assert-True (!$imageIdValidator.Invoke($null,@('folder\\outside'))) 'Backslash image knowledge IDs are rejected'
[string]$imageRoot = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), 'qnbot-image-guard-' + [Guid]::NewGuid().ToString('N'))
[string]$imageInside = [System.IO.Path]::Combine($imageRoot, 'image.png')
[string]$imageOutside = [System.IO.Path]::Combine($imageRoot, '..', 'outside.png')
[object[]]$imageInsideArgs = @([string]$imageInside, [string]$imageRoot)
[object[]]$imageOutsideArgs = @([string]$imageOutside, [string]$imageRoot)
Assert-True ($imagePathValidator.Invoke($null,$imageInsideArgs)) 'Managed image paths inside the shop root are accepted'
Assert-True (!$imagePathValidator.Invoke($null,$imageOutsideArgs)) 'Managed image paths outside the shop root are rejected'
$imageEntryType = $bot.GetType('Bot.ChromeNs.VisualImageKnowledgeEntry', $true)
$imageTombstoneType = $bot.GetType('Bot.ChromeNs.VisualImageKnowledgeSyncTombstone', $true)
$entryStateComparer = $imageServiceType.GetMethod('SameImageEntryState',$flags)
$tombstoneStateComparer = $imageServiceType.GetMethod('SameImageTombstoneState',$flags)
$expectedEntry = [Activator]::CreateInstance($imageEntryType,$true)
$currentEntry = [Activator]::CreateInstance($imageEntryType,$true)
foreach ($entry in @($expectedEntry,$currentEntry)) {
    $entry.EntityId = 'image-state-test'
    $entry.ShopKey = 'shop-state-test'
    $entry.Seller = 'seller-state-test'
    $entry.ImageSha256 = 'a' * 64
    $entry.ImagePath = $imageInside
    $entry.ImageName = 'test.png'
    $entry.OcrText = 'ocr'
    $entry.HitInfo = ''
    $entry.Description = 'test'
    $entry.Enabled = $true
    $entry.CreatedAtTicks = 100
    $entry.UpdatedAtTicks = 200
    $entry.SyncDirty = $true
    $entry.CloudRevision = 3
}
[object[]]$entryStateArgs = @($expectedEntry,$currentEntry)
Assert-True ($entryStateComparer.Invoke($null,$entryStateArgs)) 'Unchanged image row passes save compare-and-swap'
$currentEntry.UpdatedAtTicks = 201
Assert-True (!$entryStateComparer.Invoke($null,$entryStateArgs)) 'Concurrent image edit invalidates stale save compare-and-swap'
$expectedTombstone = [Activator]::CreateInstance($imageTombstoneType,$true)
$currentTombstone = [Activator]::CreateInstance($imageTombstoneType,$true)
foreach ($tombstone in @($expectedTombstone,$currentTombstone)) {
    $tombstone.EntityId = 'image-state-test'
    $tombstone.ShopKey = 'shop-state-test'
    $tombstone.Seller = 'seller-state-test'
    $tombstone.ImageSha256 = 'a' * 64
    $tombstone.DeletedAtTicks = 300
    $tombstone.SyncDirty = $true
    $tombstone.CloudRevision = 3
}
[object[]]$tombstoneStateArgs = @($expectedTombstone,$currentTombstone)
Assert-True ($tombstoneStateComparer.Invoke($null,$tombstoneStateArgs)) 'Unchanged image tombstone passes save compare-and-swap'
$currentTombstone.CloudRevision = 4
Assert-True (!$tombstoneStateComparer.Invoke($null,$tombstoneStateArgs)) 'Concurrent image delete invalidates stale save compare-and-swap'
$mergeMethod = $cloudSyncType.GetMethod('MergeCloudAndLocal',$flags)
$evidenceKey = 'human-evidence-auto-add:' + ('c' * 64)
$cloudActiveEvidence = [Activator]::CreateInstance($recordType)
$cloudActiveEvidence.Id = 'cloud-generated-id'
$cloudActiveEvidence.Title = 'verified human answer'
$cloudActiveEvidence.Answer = 'verified answer'
$cloudActiveEvidence.SourceType = 'ai_auto_learned_human_evidence'
$cloudActiveEvidence.SourceId = $evidenceKey
$cloudActiveEvidence.Enabled = $true
$cloudActiveEvidence.Status = 'active'
$localDeletedEvidence = [Activator]::CreateInstance($recordType)
$localDeletedEvidence.Id = 'local-generated-id'
$localDeletedEvidence.Title = 'verified human answer'
$localDeletedEvidence.Answer = 'verified answer'
$localDeletedEvidence.SourceType = 'ai_auto_learned_human_evidence'
$localDeletedEvidence.SourceId = $evidenceKey
$localDeletedEvidence.Enabled = $false
$localDeletedEvidence.Status = 'deleted'
$recordListType = [System.Collections.Generic.List[object]].GetGenericTypeDefinition().MakeGenericType([type[]]@($recordType))
$cloudRecords = [Activator]::CreateInstance($recordListType)
$localRecords = [Activator]::CreateInstance($recordListType)
$cloudRecords.Add($cloudActiveEvidence)
$localRecords.Add($localDeletedEvidence)
[object[]]$mergeArgs = @($cloudRecords,$localRecords,$true,$null)
$mergedEvidence = $mergeMethod.Invoke($null,$mergeArgs)
$mergedCloudId = @($mergedEvidence | Where-Object { $_.Id -eq 'cloud-generated-id' })
$mergedLocalId = @($mergedEvidence | Where-Object { $_.Id -eq 'local-generated-id' })
Assert-True ($mergedCloudId.Count -eq 1 -and !$mergedCloudId[0].Enabled -and $mergedCloudId[0].Status -eq 'deleted') 'Local delete tombstone wins across independently generated cloud evidence IDs'
Assert-True ($mergedLocalId.Count -eq 1 -and !$mergedLocalId[0].Enabled -and $mergedLocalId[0].Status -eq 'deleted') 'Original local tombstone ID is preserved during evidence-key delete reconciliation'
$cloudDeletedEvidence = [Activator]::CreateInstance($recordType)
$cloudDeletedEvidence.Id = 'cloud-deleted-id'
$cloudDeletedEvidence.Title = 'verified human answer'
$cloudDeletedEvidence.Answer = 'verified answer'
$cloudDeletedEvidence.SourceType = 'ai_auto_learned_human_evidence'
$cloudDeletedEvidence.SourceId = $evidenceKey
$cloudDeletedEvidence.Enabled = $false
$cloudDeletedEvidence.Status = 'deleted'
$localActiveEvidence = [Activator]::CreateInstance($recordType)
$localActiveEvidence.Id = 'local-active-id'
$localActiveEvidence.Title = 'verified human answer'
$localActiveEvidence.Answer = 'verified answer'
$localActiveEvidence.SourceType = 'ai_auto_learned_human_evidence'
$localActiveEvidence.SourceId = $evidenceKey
$localActiveEvidence.Enabled = $true
$localActiveEvidence.Status = 'active'
$cloudRecords.Clear(); $localRecords.Clear()
$cloudRecords.Add($cloudDeletedEvidence); $localRecords.Add($localActiveEvidence)
$mergedEvidence = $mergeMethod.Invoke($null,[object[]]@($cloudRecords,$localRecords,$true,$null))
$mergedLocalActiveId = @($mergedEvidence | Where-Object { $_.Id -eq 'local-active-id' })
Assert-True ($mergedLocalActiveId.Count -eq 1 -and !$mergedLocalActiveId[0].Enabled -and $mergedLocalActiveId[0].Status -eq 'deleted') 'Cloud delete tombstone wins across independently generated local evidence IDs'
function Open-Db([string]$path) {
    $constructor = $helperType.GetConstructors() | Where-Object { $_.GetParameters().Count -eq 2 } | Select-Object -First 1
    if ($null -eq $constructor) { throw 'SQLiteHelper constructor not found' }
    $types = [Activator]::CreateInstance($constructor.GetParameters()[1].ParameterType)
    $types.Add($rowType); $types.Add($revType); $types.Add($metaType); $types.Add($atomType)
    $ctor = [object[]]::new(2)
    $ctor[0] = [string]$path
    $ctor[1] = $types
    return $constructor.Invoke($ctor)
}
function New-TestRow([string]$id, [string]$answer, [string]$product) {
    $r = [Activator]::CreateInstance($recordType)
    $r.Id = $id
    $r.Title = '商品操作说明'
    $r.Answer = $answer
    $r.ShortAnswer = $answer
    $r.Subject = '商品'
    $r.Intent = 'general'
    $r.Predicate = 'operation'
    $r.Enabled = $true
    $r.Status = 'active'
    $r.Type = 'business_fact'
    $r.SourceType = 'manual_reviewed_direct'
    $r.Authority = 1
    $r.Confidence = 1
    $r.ProductIds = [System.Collections.Generic.List[string]]@($product)
    $r.CreatedAt = [DateTime]::Now
    $r.UpdatedAt = $r.CreatedAt
    $r.LastVerifiedAt = $r.CreatedAt
    return $toRow.Invoke($null, [object[]]@($r))
}
function Read-Row($db, $type, [string]$key, [string]$value) {
    return $db.ReadOneRecordByPropertyValue($type, $key, $value)
}
function Convert-SnapshotRows([object]$rows) {
    $invokeArgs = [object[]]::new(1)
    $invokeArgs[0] = $rows
    # Keep the List<KnowledgeV2Record> as one object; PowerShell otherwise
    # enumerates generic collections into the caller's pipeline.
    return ,$convertSnapshotRows.Invoke($null, $invokeArgs)
}
$root = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-v2-sqlite-' + [Guid]::NewGuid().ToString('N'))
New-Item -Path $root -ItemType Directory | Out-Null
try {
    $DbPath = Join-Path $root 'knowledge.db'
    $db = Open-Db $DbPath
    $writes = [System.Collections.Generic.List[object]]::new()
    $timer = [Diagnostics.Stopwatch]::StartNew()
    for ($i = 0; $i -lt $CorpusSize; $i++) {
        $product = [string](20000000 + $i)
        if ($i -eq 0) { $product = '12345678' }
        $writes.Add((New-TestRow ('r-' + $i.ToString('D5')) 'original' $product))
    }
    $db.SaveRecordsInTransaction($writes)
    $writeMs = $timer.ElapsedMilliseconds
    $initialRows = $readStrict.Invoke($db, @())
    Assert-True ($initialRows.Count -eq $CorpusSize) 'Strict typed SQLite read must contain the full initial corpus'
    $exe = Join-Path $PSHOME 'powershell.exe'
    foreach ($phase in @('before','after')) {
        & $exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $PSCommandPath -BotAssembly $BotAssembly -DbPath $DbPath -Mode $phase
        Assert-True (Test-Path ($DbPath + '.' + $phase + '-marker')) "Crash child must reach $phase boundary"
        Assert-True ($LASTEXITCODE -ne 0) "Child must terminate abnormally at $phase boundary"
        $readback = Open-Db $DbPath
        $row = Read-Row $readback $rowType 'Id' 'r-00000'
        $receipt = Read-Row $readback $metaType 'Key' ('remote_mutation:' + $receiptKey)
        $revision = Read-Row $readback $revType 'Id' ('b' * 32)
        if ($phase -eq 'before') {
            Assert-True ($row.Answer -eq 'original' -and $null -eq $receipt -and $null -eq $revision) 'Interrupted uncommitted mutation must roll back all rows'
        } else {
            Assert-True ($row.Answer -eq 'committed' -and $receipt.Value -eq 'rollback' -and $revision.Action -eq 'rollback') 'Committed mutation and receipt must survive termination together'
        }
        Assert-True ($readback.ReadTable($rowType).Count -eq $CorpusSize) 'Crash must not truncate corpus'
    }
    $listType = [System.Collections.Generic.List[string]].GetGenericTypeDefinition().MakeGenericType([type[]]@($recordType))
    $build = $service.GetMethod('BuildSnapshot', $flags)
    $recall = $service.GetMethod('Recall', $flags)
    $parse = $semantics.GetMethod('Parse', $flags)

    # A build that read corpus version N must be rejected if a writer commits
    # version N+1 before publication. A current version may publish atomically.
    $stateType = $repo.GetNestedType('RepositoryState', [Reflection.BindingFlags]'NonPublic')
    $syntheticState = [Activator]::CreateInstance($stateType, $true)
    $stateVersion = $stateType.GetField('CorpusVersion', [Reflection.BindingFlags]'Public,NonPublic,Instance')
    $stateVersion.SetValue($syntheticState, [long]11)
    $publishFence = $repo.GetMethod('TryPublishSnapshotAtVersion',
        [Reflection.BindingFlags]'NonPublic,Static', $null,
        [type[]]@($stateType, [long], [System.Action]), $null)
    $staleMarker = Join-Path $root 'stale-snapshot-must-not-publish.marker'
    $staleAction = [System.Action]{ [IO.File]::WriteAllText($staleMarker, 'published') }
    $staleAccepted = $publishFence.Invoke($null, [object[]]@($syntheticState, [long]10, $staleAction))
    Assert-True (!$staleAccepted -and !(Test-Path -LiteralPath $staleMarker)) 'A stale snapshot is rejected after a concurrent corpus commit'
    $currentMarker = Join-Path $root 'current-snapshot-may-publish.marker'
    $currentAction = [System.Action]{ [IO.File]::WriteAllText($currentMarker, 'published') }
    $currentAccepted = $publishFence.Invoke($null, [object[]]@($syntheticState, [long]11, $currentAction))
    Assert-True ($currentAccepted -and (Test-Path -LiteralPath $currentMarker)) 'A snapshot matching the committed corpus version may publish'

    $query = $parse.Invoke($null, [object[]]@('商品ID:12345678 商品操作说明', $null))
    # Explicit product scope must narrow broad shared intent/predicate/title postings
    # while preserving eligible unscoped generic knowledge for a single-product query.
    $scopeRecords = [Activator]::CreateInstance($listType)
    $scopeSpecificRow = New-TestRow 'scope-specific' 'scoped answer' '12345678'
    $scopeGenericRow = New-TestRow 'scope-generic' 'generic answer' ''
    $scopeWrongRow = New-TestRow 'scope-wrong' 'wrong product answer' '87654321'
    $scopeSpecific = $fromRow.Invoke($null, [object[]]@($scopeSpecificRow))
    $scopeGeneric = $fromRow.Invoke($null, [object[]]@($scopeGenericRow))
    $scopeWrong = $fromRow.Invoke($null, [object[]]@($scopeWrongRow))
    $scopeGeneric.ProductIds.Clear()
    $scopeRecords.Add($scopeSpecific)
    $scopeRecords.Add($scopeGeneric)
    $scopeRecords.Add($scopeWrong)
    $scopeSnapshot = $build.Invoke($null, [object[]]@('scope-test', $scopeRecords))
    $scopeMatches = $recall.Invoke($null, [object[]]@('', $scopeSnapshot, $query))
    Assert-True ($scopeMatches.Count -eq 2 -and $scopeMatches.Contains(0) -and $scopeMatches.Contains(1) -and !$scopeMatches.Contains(2)) 'Single-product recall keeps matching and unscoped generic knowledge but excludes wrong products'
    $genericQuery = $parse.Invoke($null, [object[]]@('商品操作说明', $null))
    $genericMatches = $recall.Invoke($null, [object[]]@('', $scopeSnapshot, $genericQuery))
    Assert-True ($genericMatches.Count -eq 3) 'Queries without product scope retain the full lexical candidate set'
    $readback = Open-Db $DbPath
    $base = [GC]::GetTotalMemory($true)
    $latencies = [System.Collections.Generic.List[double]]::new()
    $readLatencies = [System.Collections.Generic.List[double]]::new()
    $convertLatencies = [System.Collections.Generic.List[double]]::new()
    $buildLatencies = [System.Collections.Generic.List[double]]::new()
    $recallLatencies = [System.Collections.Generic.List[double]]::new()
    # Separate SQLite materialization, JSON/model conversion, index construction,
    # and recall. This keeps the cold-start optimization target evidence-based.
    for ($round = 0; $round -lt 20; $round++) {
        $timer.Restart()
        $readRows = $readStrict.Invoke($readback, @())
        $readLatencies.Add($timer.Elapsed.TotalMilliseconds)

        $timer.Restart()
        $records = Convert-SnapshotRows $readRows
        $target = -1
        for ($recordIndex = 0; $recordIndex -lt $records.Count; $recordIndex++) {
            if ($records[$recordIndex].Id -eq 'r-00000') { $target = $recordIndex; break }
        }
        $convertLatencies.Add($timer.Elapsed.TotalMilliseconds)

        $args2 = [object[]]::new(2)
        $args2[0] = 'sqlite-synthetic'
        $args2[1] = $records
        $timer.Restart()
        $snapshot = $build.Invoke($null, $args2)
        $buildLatencies.Add($timer.Elapsed.TotalMilliseconds)

        $timer.Restart()
        $matches = $recall.Invoke($null, [object[]]@('', $snapshot, $query))
        $recallLatencies.Add($timer.Elapsed.TotalMilliseconds)
        Assert-True ($target -ge 0 -and $matches.Contains($target)) 'Persisted applicable product must be retrieved'
        $roundTotalMs = $readLatencies[$round] + $convertLatencies[$round] + $buildLatencies[$round] + $recallLatencies[$round]
        $latencies.Add($roundTotalMs)
    }
    function Get-P95([System.Collections.Generic.List[double]]$values) {
        $sortedValues = @($values | Sort-Object)
        return $sortedValues[[int][Math]::Ceiling($sortedValues.Count * 0.95) - 1]
    }
    $p95 = Get-P95 $latencies
    $readP95 = Get-P95 $readLatencies
    $convertP95 = Get-P95 $convertLatencies
    $buildP95 = Get-P95 $buildLatencies
    $recallP95 = Get-P95 $recallLatencies
    $retained = [GC]::GetTotalMemory($true) - $base
    # Emit every phase before enforcing thresholds so a cold CI regression identifies
    # the actual bottleneck instead of reporting only the aggregate failure.
    Write-Host ("Windows SQLite: {0} records, write_ms={1}, reload_rebuild_recall_p95_ms={2:N1}, read_p95_ms={3:N1}, convert_p95_ms={4:N1}, build_p95_ms={5:N1}, recall_p95_ms={6:N3}, retained_bytes_delta={7}" -f $CorpusSize,$writeMs,$p95,$readP95,$convertP95,$buildP95,$recallP95,$retained)
    Assert-True ($p95 -lt 5000) "50,001-record cold reload/rebuild/recall p95 exceeded 5s: $p95 (read=$readP95, convert=$convertP95, build=$buildP95, recall=$recallP95)"
    Assert-True ($buildP95 -lt 4000) "50,001-record index build p95 exceeded 4s: $buildP95"
    Assert-True ($retained -lt 256MB) "50,001-record cold rebuild retained too much managed memory: $retained"
    # The large shared posting bucket is immutable across answer-only edits.
    $cloneSnapshot = $service.GetMethod('CloneSnapshot', $flags)
    $replaceIndexes = $service.GetMethod('ReplaceRecordInIndexes', $flags)
    $nextSnapshot = $cloneSnapshot.Invoke($null, [object[]]@($snapshot))
    $snapshotType = $snapshot.GetType()
    $exactField = $snapshotType.GetField('Exact')
    $oldExact = $exactField.GetValue($snapshot)
    $nextExact = $exactField.GetValue($nextSnapshot)
    $compact = $semantics.GetMethod('Compact', $flags)
    $titleKey = $compact.Invoke($null, [object[]]@('商品操作说明'))
    $oldBucket = $oldExact[$titleKey]
    $priorRecord = $records[$target]
    $replacementRecord = $fromRow.Invoke($null, [object[]]@((New-TestRow 'r-00000' '价格10元' '12345678')))
    $replaceIndexes.Invoke($null, [object[]]@($nextSnapshot,$priorRecord,$replacementRecord,$target)) | Out-Null
    Assert-True ([object]::ReferenceEquals($oldExact,$nextExact)) 'Answer-only update shares the unchanged exact index map'
    Assert-True ([object]::ReferenceEquals($oldBucket,$nextExact[$titleKey])) 'Answer-only update must retain common posting bucket by reference'
    Assert-True ($oldBucket.Count -eq $CorpusSize) 'Shared posting bucket retains all requested owners'
    $replacementRecord.Title = '独立新标题'
    $nextTitleKey = $compact.Invoke($null, [object[]]@($replacementRecord.Title))
    $replaceIndexes.Invoke($null, [object[]]@($nextSnapshot,$priorRecord,$replacementRecord,$target)) | Out-Null
    $nextExact = $exactField.GetValue($nextSnapshot)
    Assert-True (![object]::ReferenceEquals($oldExact,$nextExact)) 'Changed exact index map is copied only when its postings change'
    Assert-True ($oldBucket.Contains($target) -and $oldBucket.Count -eq $CorpusSize) 'Prior snapshot readers retain unchanged bucket'
    Assert-True (!$nextExact[$titleKey].Contains($target) -and $nextExact[$nextTitleKey].Contains($target)) 'Changed postings move only updated record'
    $compactCheck = $service.GetMethod('ShouldCompactSnapshot',$flags)
    $inactiveField = $snapshotType.GetField('InactiveCount')
    Assert-True ($inactiveField.GetValue($snapshot) -eq 0 -and $inactiveField.GetValue($nextSnapshot) -eq 0) 'Cloned live corpus carries inactive count'
    $inactiveField.SetValue($nextSnapshot,[int]1024)
    Assert-True ($compactCheck.Invoke($null,[object[]]@($nextSnapshot))) 'Cached inactive threshold triggers compaction without full scan'
    Assert-True (!$compactCheck.Invoke($null,[object[]]@($snapshot))) 'Previous snapshot inactive counter is independent'
    # A durable reservation is not proof that a physical send has started.
    $watchdogType = $bot.GetType('Bot.ChromeNs.SendDeliveryWatchdog', $true)
    $watchdogFlags = [Reflection.BindingFlags]'Public,NonPublic,Static'
    $pendingType = $watchdogType.GetNestedType('PendingDelivery',[Reflection.BindingFlags]'NonPublic')
    $canConfirmPendingEcho = $watchdogType.GetMethod('CanConfirmPendingEcho',$watchdogFlags)
    $pendingStarted = $pendingType.GetField('Started',[Reflection.BindingFlags]'Public,NonPublic,Instance')
    $physicalAttemptStarted = $pendingType.GetField('PhysicalAttemptStarted',[Reflection.BindingFlags]'Public,NonPublic,Instance')
    $pendingEcho = [Activator]::CreateInstance($pendingType,$true)
    $pendingStarted.SetValue($pendingEcho,[int]1)
    $physicalAttemptStarted.SetValue($pendingEcho,[int]0)
    Assert-True (-not [bool]$canConfirmPendingEcho.Invoke($null,[object[]]@($pendingEcho))) 'A reserved but undispatched answer cannot confirm a markerless seller echo'
    $physicalAttemptStarted.SetValue($pendingEcho,[int]1)
    Assert-True ([bool]$canConfirmPendingEcho.Invoke($null,[object[]]@($pendingEcho))) 'A seller echo may confirm only after the physical-send fence starts'
    $pendingStarted.SetValue($pendingEcho,[int]0)
    Assert-True (-not [bool]$canConfirmPendingEcho.Invoke($null,[object[]]@($pendingEcho))) 'Physical-attempt bit without an active reservation cannot confirm an echo'

    # Feedback cache TTLs must remove expired objects and enforce a global shop LRU.
    $feedbackType = $bot.GetType('Bot.Knowledge.KnowledgeEngineV2FeedbackService', $true)
    $feedbackFlags = [Reflection.BindingFlags]'Public,NonPublic,Static'
    $aggregateCaches = $feedbackType.GetField('AggregateCaches',$feedbackFlags).GetValue($null)
    $pendingReplies = $feedbackType.GetField('Pending',$feedbackFlags).GetValue($null)
    $aggregateCacheType = $feedbackType.GetNestedType('AggregateCache',[Reflection.BindingFlags]'NonPublic')
    $cacheExpiry = $aggregateCacheType.GetField('ExpiresUtc',[Reflection.BindingFlags]'Public,NonPublic,Instance')
    $cacheLastAccess = $aggregateCacheType.GetField('LastAccessUtcTicks',[Reflection.BindingFlags]'Public,NonPublic,Instance')
    $aggregateCaches.Clear()
    $cacheNow = [DateTime]::UtcNow
    $expiredCache = [Activator]::CreateInstance($aggregateCacheType,$true)
    $cacheExpiry.SetValue($expiredCache,$cacheNow.AddMinutes(-1))
    $cacheLastAccess.SetValue($expiredCache,[long]($cacheNow.Ticks - 300000000))
    $olderCache = [Activator]::CreateInstance($aggregateCacheType,$true)
    $cacheExpiry.SetValue($olderCache,$cacheNow.AddMinutes(1))
    $cacheLastAccess.SetValue($olderCache,[long]($cacheNow.Ticks - 200000000))
    $newerCache = [Activator]::CreateInstance($aggregateCacheType,$true)
    $cacheExpiry.SetValue($newerCache,$cacheNow.AddMinutes(1))
    $cacheLastAccess.SetValue($newerCache,[long]$cacheNow.Ticks)
    $aggregateCaches.TryAdd('feedback-expired-test',$expiredCache) | Out-Null
    $aggregateCaches.TryAdd('feedback-old-test',$olderCache) | Out-Null
    $aggregateCaches.TryAdd('feedback-new-test',$newerCache) | Out-Null
    $pendingType = $feedbackType.GetNestedType('PendingReply',[Reflection.BindingFlags]'NonPublic')
    $pendingSentAt = $pendingType.GetField('SentAt',[Reflection.BindingFlags]'Public,NonPublic,Instance')
    $pendingReplies.Clear()
    $expiredPending = [Activator]::CreateInstance($pendingType,$true)
    $pendingSentAt.SetValue($expiredPending,[DateTime]::Now.AddMinutes(-10))
    $pendingReplies.TryAdd('feedback-expired-pending-test',$expiredPending) | Out-Null
    $trimFeedbackCaches = $feedbackType.GetMethod('TrimRuntimeCachesForTesting',$feedbackFlags)
    $trimFeedbackCaches.Invoke($null,[object[]]@([int]1,[DateTime]::UtcNow)) | Out-Null
    Assert-True (!$aggregateCaches.ContainsKey('feedback-expired-test')) 'Expired feedback aggregate cache is physically removed'
    Assert-True (!$aggregateCaches.ContainsKey('feedback-old-test')) 'Global feedback aggregate LRU removes the oldest idle shop'
    Assert-True ($aggregateCaches.ContainsKey('feedback-new-test') -and $aggregateCaches.Count -eq 1) 'Feedback aggregate cache preserves the most recently accessed shop within the global budget'
    Assert-True (!$pendingReplies.ContainsKey('feedback-expired-pending-test')) 'Expired buyer feedback correlation is reclaimed even when the cache is below the old 200-entry cleanup threshold'
    $aggregateCaches.Clear()
    $pendingReplies.Clear()

    # Exercise the real cache eviction policy without requiring multiple shops
    # or mutating the SQLite corpus. Older readers retain the original object.
    $cloudFlags = [Reflection.BindingFlags]'Public,NonPublic,Static'
    $states = $cloudSyncType.GetField('States',$cloudFlags).GetValue($null)
    $stateType = $states.GetType().GetGenericArguments()[1]
    $evictState = $cloudSyncType.GetMethod('EvictStateForShop',$cloudFlags)
    $tryAcquireState = $cloudSyncType.GetMethod('TryAcquireState',$cloudFlags)
    $releaseState = $cloudSyncType.GetMethod('ReleaseStateAfterSync',$cloudFlags)
    $stateFlags = [Reflection.BindingFlags]'Public,NonPublic,Instance'
    $syncingField = $stateType.GetField('Syncing',$stateFlags)
    $evictWhenIdleField = $stateType.GetField('EvictWhenIdle',$stateFlags)
    $idleCloudState = [Activator]::CreateInstance($stateType,$true)
    $states.TryAdd('disabled-shop-memory-test',$idleCloudState) | Out-Null
    $evictState.Invoke($null,@('disabled-shop-memory-test'))
    Assert-True (!$states.ContainsKey('disabled-shop-memory-test')) 'Disabled shop cloud merge baseline is evicted immediately when idle'
    $busyCloudState = [Activator]::CreateInstance($stateType,$true)
    $states.TryAdd('busy-shop-memory-test',$busyCloudState) | Out-Null
    $busyAcquireArgs = [object[]]::new(2)
    $busyAcquireArgs[0] = 'busy-shop-memory-test'
    $busyAcquireArgs[1] = $busyCloudState
    Assert-True ([bool]$tryAcquireState.Invoke($null,$busyAcquireArgs)) 'Cloud sync acquires an operation slot before touching a state'
    $evictState.Invoke($null,@('busy-shop-memory-test'))
    Assert-True ($evictWhenIdleField.GetValue($busyCloudState) -eq 1 -and $states.ContainsKey('busy-shop-memory-test')) 'Busy cloud sync state defers eviction until its lease is released'
    $releaseState.Invoke($null,@('busy-shop-memory-test',$busyCloudState))
    Assert-True (!$states.ContainsKey('busy-shop-memory-test')) 'Busy cloud sync state is evicted after sync completion'

    # Global cloud-baseline LRU: preserve the current shop, evict oldest idle shops,
    # and defer eviction for a state that still owns a sync lease.
    $trimCloudCache = $cloudSyncType.GetMethod('TrimStateCacheForTesting',$cloudFlags)
    $lastCloudAccess = $stateType.GetField('LastAccessUtcTicks',$stateFlags)
    $states.Clear()
    $cloudNowTicks = [DateTime]::UtcNow.Ticks
    for ($cloudIndex = 0; $cloudIndex -lt 8; $cloudIndex++) {
        $cloudState = [Activator]::CreateInstance($stateType,$true)
        $lastCloudAccess.SetValue($cloudState,[long]($cloudNowTicks - (($cloudIndex + 1) * 10000000)))
        $states.TryAdd(('cloud-lru-shop-' + $cloudIndex),$cloudState) | Out-Null
    }
    $protectedCloudState = [Activator]::CreateInstance($stateType,$true)
    $lastCloudAccess.SetValue($protectedCloudState,[long]$cloudNowTicks)
    $states.TryAdd('cloud-lru-protected',$protectedCloudState) | Out-Null
    $trimCloudCache.Invoke($null,[object[]]@('cloud-lru-protected',[int]4,[int]100,[long]1048576)) | Out-Null
    Assert-True ($states.Count -le 4 -and $states.ContainsKey('cloud-lru-protected')) 'Cloud baseline LRU stays within global state budget and protects current sync'
    Assert-True (!$states.ContainsKey('cloud-lru-shop-7')) 'Cloud baseline LRU evicts the oldest idle shop first'

    # Exercise the global record/byte budgets with real in-memory baseline entries,
    # not only empty state objects. Two 2-record shops fit; the remaining LRU shops
    # must be removed until both global limits are satisfied.
    $states.Clear()
    $baselineField = $stateType.GetField('Baseline',$stateFlags)
    $baselineEntryType = $cloudSyncType.GetNestedType('BaselineEntry',[Reflection.BindingFlags]'Public,NonPublic')
    $baselineHashField = $baselineEntryType.GetField('CombinedHash',[Reflection.BindingFlags]'Public,Instance')
    for ($cloudIndex = 0; $cloudIndex -lt 5; $cloudIndex++) {
        $cloudState = [Activator]::CreateInstance($stateType,$true)
        $lastCloudAccess.SetValue($cloudState,[long]($cloudNowTicks - (($cloudIndex + 1) * 10000000)))
        $baseline = $baselineField.GetValue($cloudState)
        for ($recordIndex = 0; $recordIndex -lt 2; $recordIndex++) {
            $entry = [Activator]::CreateInstance($baselineEntryType)
            $baselineHashField.SetValue($entry,[string]('a' * 64))
            $baseline.Add(('r' + $cloudIndex + $recordIndex),$entry)
        }
        $states.TryAdd(('cloud-record-shop-' + $cloudIndex),$cloudState) | Out-Null
    }
    $protectedRecordState = [Activator]::CreateInstance($stateType,$true)
    $lastCloudAccess.SetValue($protectedRecordState,[long]$cloudNowTicks)
    $protectedBaseline = $baselineField.GetValue($protectedRecordState)
    for ($recordIndex = 0; $recordIndex -lt 2; $recordIndex++) {
        $entry = [Activator]::CreateInstance($baselineEntryType)
        $baselineHashField.SetValue($entry,[string]('b' * 64))
        $protectedBaseline.Add(('p' + $recordIndex),$entry)
    }
    $states.TryAdd('cloud-record-protected',$protectedRecordState) | Out-Null
    $trimCloudCache.Invoke($null,[object[]]@('cloud-record-protected',[int]10,[int]5,[long]4096)) | Out-Null
    Assert-True ($states.Count -eq 2 -and $states.ContainsKey('cloud-record-protected') -and $states.ContainsKey('cloud-record-shop-0')) 'Cloud baseline LRU enforces global record and estimated-byte budgets while protecting the current shop'
    Assert-True (!$states.ContainsKey('cloud-record-shop-4') -and !$states.ContainsKey('cloud-record-shop-3') -and !$states.ContainsKey('cloud-record-shop-2') -and !$states.ContainsKey('cloud-record-shop-1')) 'Cloud baseline record/byte pressure evicts least-recently-used baselines first'
    $shouldCacheBaseline = $cloudSyncType.GetMethod('ShouldCacheBaseline',$cloudFlags)
    Assert-True ([bool]$shouldCacheBaseline.Invoke($null,[object[]]@([int]40000,[long]16777216))) 'Per-shop baseline cache accepts values exactly at configured limits'
    Assert-True (-not [bool]$shouldCacheBaseline.Invoke($null,[object[]]@([int]40001,[long]1))) 'Per-shop baseline cache rejects record counts above its limit'
    Assert-True (-not [bool]$shouldCacheBaseline.Invoke($null,[object[]]@([int]1,[long]16777217))) 'Per-shop baseline cache rejects estimated bytes above its limit'

    $states.Clear()
    $busyLruState = [Activator]::CreateInstance($stateType,$true)
    $states.TryAdd('cloud-lru-busy',$busyLruState) | Out-Null
    $busyLruAcquireArgs = [object[]]::new(2)
    $busyLruAcquireArgs[0] = 'cloud-lru-busy'
    $busyLruAcquireArgs[1] = $busyLruState
    Assert-True ([bool]$tryAcquireState.Invoke($null,$busyLruAcquireArgs)) 'Cloud LRU busy state owns a real sync slot'
    $lastCloudAccess.SetValue($busyLruState,[long]($cloudNowTicks - 1000000000))
    for ($cloudIndex = 0; $cloudIndex -lt 4; $cloudIndex++) {
        $cloudState = [Activator]::CreateInstance($stateType,$true)
        $lastCloudAccess.SetValue($cloudState,[long]($cloudNowTicks - (($cloudIndex + 2) * 10000000)))
        $states.TryAdd(('cloud-lru-idle-' + $cloudIndex),$cloudState) | Out-Null
    }
    $trimCloudCache.Invoke($null,[object[]]@('never-protect',[int]2,[int]100,[long]1048576)) | Out-Null
    Assert-True ($states.ContainsKey('cloud-lru-busy') -and $evictWhenIdleField.GetValue($busyLruState) -eq 1) 'Cloud LRU marks busy states for deferred eviction without removing active leases'
    $releaseState.Invoke($null,@('cloud-lru-busy',$busyLruState))
    Assert-True (!$states.ContainsKey('cloud-lru-busy')) 'Cloud LRU releases deferred state after sync lease ends'
    $states.Clear()

    # Two active shops may materialize baselines concurrently; a third must wait
    # for a slot so transient full-snapshot dictionaries cannot scale with shop count.
    $activeCloudStates = @()
    for ($cloudIndex = 0; $cloudIndex -lt 3; $cloudIndex++) {
        $cloudState = [Activator]::CreateInstance($stateType,$true)
        $shopKey = 'cloud-slot-shop-' + $cloudIndex
        $states.TryAdd($shopKey,$cloudState) | Out-Null
        $args = [object[]]::new(2)
        $args[0] = $shopKey
        $args[1] = $cloudState
        $acquired = [bool]$tryAcquireState.Invoke($null,$args)
        if ($cloudIndex -lt 2) {
            Assert-True $acquired 'Cloud sync admits up to two concurrent shop snapshots'
            $activeCloudStates += ,@($shopKey,$cloudState)
        } else {
            Assert-True (!$acquired) 'Cloud sync backpressures additional shops while both snapshot slots are occupied'
        }
    }
    foreach ($active in $activeCloudStates) {
        $releaseState.Invoke($null,@($active[0],$active[1]))
    }
    $states.Clear()

    # Bot Web signature memory has one process-wide LRU budget across shops.
    # An unacknowledged message keeps its signature until the exact message is sent.
    $botWebType = $bot.GetType('Bot.ChromeNs.BotWebConsoleSyncService',$true)
    $webFlags = [Reflection.BindingFlags]'Public,NonPublic,Static'
    $webStates = $botWebType.GetField('States',$webFlags).GetValue($null)
    $webStateType = $webStates.GetType().GetGenericArguments()[1]
    $signatureCountField = $botWebType.GetField('_capturedMessageSignatureCount',$webFlags)
    $signatureOrder = $botWebType.GetField('CapturedSignatureOrder',$webFlags).GetValue($null)
    $recordSignature = $botWebType.GetMethod('RecordCapturedMessageSignature',$webFlags)
    $trimSignatures = $botWebType.GetMethod('TrimCapturedMessageSignaturesForTesting',$webFlags)
    $webStateFlags = [Reflection.BindingFlags]'Public,NonPublic,Instance'
    $capturedField = $webStateType.GetField('CapturedMessageSignatures',$webStateFlags)
    $pendingField = $webStateType.GetField('PendingMessages',$webStateFlags)
    $webMessageType = $botWebType.GetNestedType('WebMessage',$webFlags)
    Assert-True ($null -ne $recordSignature -and $null -ne $trimSignatures) 'Bot Web global signature budget helpers are available'
    $webStates.Clear()
    $signatureOrder.Clear()
    $signatureCountField.SetValue($null,[int]0)
    $protectedWebState = [Activator]::CreateInstance($webStateType,$true)
    $protectedCaptured = $capturedField.GetValue($protectedWebState)
    $protectedPending = $pendingField.GetValue($protectedWebState)
    $protectedMessage = [Activator]::CreateInstance($webMessageType,$true)
    $protectedMessage.MessageKey = 'shop-0-key-0'
    $protectedPending.TryAdd('shop-0-key-0',$protectedMessage) | Out-Null
    $webStates.TryAdd('signature-shop-0',$protectedWebState) | Out-Null
    $recordArgs = [object[]]::new(4)
    $recordArgs[0] = $protectedWebState
    $recordArgs[1] = 'signature-shop-0'
    $recordArgs[2] = 'shop-0-key-0'
    $recordArgs[3] = 'sig-0-0'
    $recordSignature.Invoke($null,$recordArgs) | Out-Null
    for ($shopIndex = 0; $shopIndex -lt 3; $shopIndex++) {
        $webState = if ($shopIndex -eq 0) { $protectedWebState } else { [Activator]::CreateInstance($webStateType,$true) }
        $shopKey = 'signature-shop-' + $shopIndex
        if ($shopIndex -gt 0) { $webStates.TryAdd($shopKey,$webState) | Out-Null }
        for ($messageIndex = 0; $messageIndex -lt 3; $messageIndex++) {
            if ($shopIndex -eq 0 -and $messageIndex -eq 0) { continue }
            $recordArgs = [object[]]::new(4)
            $recordArgs[0] = $webState
            $recordArgs[1] = $shopKey
            $recordArgs[2] = 'shop-' + $shopIndex + '-key-' + $messageIndex
            $recordArgs[3] = 'sig-' + $shopIndex + '-' + $messageIndex
            $recordSignature.Invoke($null,$recordArgs) | Out-Null
        }
    }
    Assert-True ([int]$signatureCountField.GetValue($null) -eq 9) 'Bot Web signature count aggregates all shops'
    $trimArgs = [object[]]::new(1)
    $trimArgs[0] = [int]5
    $trimSignatures.Invoke($null,$trimArgs) | Out-Null
    Assert-True ([int]$signatureCountField.GetValue($null) -eq 5) 'Bot Web signature LRU trims to the requested global budget'
    Assert-True ($protectedCaptured.ContainsKey('shop-0-key-0') -and $protectedPending.ContainsKey('shop-0-key-0')) 'Bot Web never evicts a signature whose message is still pending acknowledgement'
    $webStates.Clear()
    $signatureOrder.Clear()
    $signatureCountField.SetValue($null,[int]0)

    $cache = $service.GetField('Snapshots',$flags).GetValue($null)
    $trimCache = $service.GetMethod('TrimSnapshotCacheCore',$flags)
    $lastAccess = $snapshotType.GetField('LastAccessUtcTicks')
    $weight = $snapshotType.GetField('EstimatedCacheBytes')
    $nowTicks = [DateTime]::UtcNow.Ticks
    $cache.Clear()
    $lastAccess.SetValue($snapshot,[long]($nowTicks-1000))
    $lastAccess.SetValue($nextSnapshot,[long]$nowTicks)
    $cache['old-shop'] = $snapshot
    $cache['hot-shop'] = $nextSnapshot
    Assert-True ($weight.GetValue($snapshot) -gt 0) 'Large corpus has positive cache weight'
    $trimCache.Invoke($null,[object[]]@('hot-shop',[long]$nowTicks,[long]$weight.GetValue($nextSnapshot),[int]1,[long]1000000)) | Out-Null
    Assert-True (!$cache.ContainsKey('old-shop') -and $cache.ContainsKey('hot-shop')) 'Cache budget evicts LRU while protecting current publication'
    Assert-True ($oldBucket.Count -eq $CorpusSize) 'Eviction preserves in-flight snapshot readers'
    $trimCache.Invoke($null,[object[]]@($null,[long]($nowTicks+2000000),[long]::MaxValue,[int]24,[long]1000000)) | Out-Null
    Assert-True ($cache.Count -eq 0) 'Idle snapshot is reclaimable without new writes'
    $metricsMethod = $service.GetMethod('GetSnapshotCacheMetrics',$flags)
    $metrics = $metricsMethod.Invoke($null,@())
    Assert-True ($metrics.SnapshotCount -ge 0) 'Cache metrics report snapshot count'
    Assert-True ($metrics.EstimatedSnapshotBytes -ge 0) 'Cache metrics report estimated index memory'
    Assert-True ($metrics.ProcessPrivateBytes -gt 0) 'Cache metrics sample actual process private bytes'
    Assert-True ($metrics.ProcessWorkingSetBytes -gt 0) 'Cache metrics sample actual process working set'

    # Reference-counted keyed locks must not accumulate one monitor per historical ShopKey.
    $enterShopLock = $service.GetMethod('EnterShopLock',$flags)
    $buildLocks = $service.GetField('BuildLocks',$flags).GetValue($null)
    $settingsLocks = $service.GetField('SettingsLocks',$flags).GetValue($null)
    Assert-True ($null -ne $enterShopLock) 'Shop-scoped keyed lock lease helper is available'
    for ($lockIndex = 0; $lockIndex -lt 1200; $lockIndex++) {
        $lease = $enterShopLock.Invoke($null,[object[]]@($buildLocks,('retired-build-shop-' + $lockIndex)))
        $lease.Dispose()
        $lease = $enterShopLock.Invoke($null,[object[]]@($settingsLocks,('retired-settings-shop-' + $lockIndex)))
        $lease.Dispose()
    }
    Assert-True ($buildLocks.Count -eq 0) 'Build lock registry retires thousands of idle per-shop locks'
    Assert-True ($settingsLocks.Count -eq 0) 'Settings lock registry retires thousands of idle per-shop locks'
    $outerLease = $enterShopLock.Invoke($null,[object[]]@($buildLocks,'reentrant-shop-lock'))
    $innerLease = $enterShopLock.Invoke($null,[object[]]@($buildLocks,'reentrant-shop-lock'))
    Assert-True ($buildLocks.Count -eq 1) 'reentrant settings/build lock leases retain one registry entry'
    $innerLease.Dispose()
    Assert-True ($buildLocks.Count -eq 1) 'nested lease keeps the shared lock entry alive'
    $outerLease.Dispose()
    Assert-True ($buildLocks.Count -eq 0) 'last nested lease retires the shared lock entry'

    $settingsCache = $service.GetField('SettingsCache',$flags).GetValue($null)
    $settingsType = $service.GetNestedType('RuntimeSettings',$flags)
    $expiredSettings = [Activator]::CreateInstance($settingsType,$true)
    $expiredSettings.ExpiresAt = [DateTime]::Now.AddMinutes(-1)
    $liveSettings = [Activator]::CreateInstance($settingsType,$true)
    $liveSettings.ExpiresAt = [DateTime]::Now.AddMinutes(10)
    $settingsCache.TryAdd('expired-settings-shop',$expiredSettings) | Out-Null
    $settingsCache.TryAdd('live-settings-shop',$liveSettings) | Out-Null
    $trimSettings = $service.GetMethod('TrimExpiredSettingsCache',$flags)
    $trimSettings.Invoke($null,[object[]]@([DateTime]::Now))
    Assert-True (!$settingsCache.ContainsKey('expired-settings-shop')) 'expired settings cache entries are reclaimed without a snapshot eviction'
    Assert-True ($settingsCache.ContainsKey('live-settings-shop')) 'settings cache sweep preserves unexpired entries'
    $removedSettings = $null
    $settingsCache.TryRemove('live-settings-shop',[ref]$removedSettings) | Out-Null

    # The Bot Web outbox is bounded across all shops, not just one shop at a time.
    $botWebSync = $bot.GetType('Bot.ChromeNs.BotWebConsoleSyncService',$true)
    $botWebStateType = $botWebSync.GetNestedType('ShopWebState',$flags)
    $webMessageType = $botWebSync.GetNestedType('WebMessage',$flags)
    $tryGlobalEnqueue = $botWebSync.GetMethod('TryEnqueueWithinGlobalBudget',$flags)
    $removeAcknowledged = $botWebSync.GetMethod('RemoveAcknowledgedMessages',$flags)
    $clearPending = $botWebSync.GetMethod('ClearPendingMessages',$flags)
    $pendingCountField = $botWebSync.GetField('_pendingMessageCountAcrossShops',$flags)
    $pendingBytesField = $botWebSync.GetField('_pendingMessageBytesAcrossShops',$flags)
    $maxPendingCount = [int]$botWebSync.GetField('MaxPendingMessagesAcrossShops',$flags).GetRawConstantValue()
    $maxPendingBytes = [long]$botWebSync.GetField('MaxPendingMessageBytesAcrossShops',$flags).GetRawConstantValue()
    Assert-True ($null -ne $tryGlobalEnqueue -and $null -ne $removeAcknowledged -and $null -ne $clearPending) 'Bot Web global pending budget helpers are available'
    $baselinePendingCount = [int]$pendingCountField.GetValue($null)
    $baselinePendingBytes = [long]$pendingBytesField.GetValue($null)
    $queueState = [Activator]::CreateInstance($botWebStateType,$true)
    $message = [Activator]::CreateInstance($webMessageType,$true)
    $message.MessageKey = 'global-budget-message'
    $message.Seller = 'seller'
    $message.Buyer = 'buyer'
    $message.Role = 'user'
    $message.Text = 'global budget test'
    $message.OccurredAt = [DateTime]::Now
    $messageBytesMethod = $botWebSync.GetMethod('PendingMessageSizeBytes',$flags)
    $messageBytes = [long]$messageBytesMethod.Invoke($null,[object[]]@($message))
    $accepted = [bool]$tryGlobalEnqueue.Invoke($null,[object[]]@($queueState,$message,$null,1,$messageBytes))
    Assert-True $accepted 'Bot Web accepts a message while the aggregate queue is below budget'
    Assert-True ([int]$pendingCountField.GetValue($null) -eq ($baselinePendingCount + 1)) 'Bot Web global message count increments exactly once'
    Assert-True ([long]$pendingBytesField.GetValue($null) -eq ($baselinePendingBytes + $messageBytes)) 'Bot Web global payload bytes increment exactly once'

    $replacement = [Activator]::CreateInstance($webMessageType,$true)
    $replacement.MessageKey = 'global-budget-message'
    $replacement.Seller = 'seller'
    $replacement.Buyer = 'buyer'
    $replacement.Role = 'user'
    $replacement.Text = ('replacement payload ' * 8)
    $replacement.OccurredAt = [DateTime]::Now
    $replacementBytes = [long]$messageBytesMethod.Invoke($null,[object[]]@($replacement))
    $accepted = [bool]$tryGlobalEnqueue.Invoke($null,[object[]]@($queueState,$replacement,$message,1,$replacementBytes))
    Assert-True $accepted 'Replacing a pending message adjusts bytes without incrementing global count'
    Assert-True ([int]$pendingCountField.GetValue($null) -eq ($baselinePendingCount + 1)) 'Replacing a pending message preserves global count'
    Assert-True ([long]$pendingBytesField.GetValue($null) -eq ($baselinePendingBytes + $replacementBytes)) 'Replacing a pending message updates global byte accounting'
    $messageSnapshot = [Array]::CreateInstance($webMessageType,1)
    $messageSnapshot.SetValue($message,0)
    $removeAcknowledged.Invoke($null,[object[]]@($queueState,$messageSnapshot))
    Assert-True ([int]$pendingCountField.GetValue($null) -eq ($baselinePendingCount + 1)) 'An obsolete message snapshot cannot acknowledge a newer replacement'
    $messageSnapshot.SetValue($replacement,0)
    $removeAcknowledged.Invoke($null,[object[]]@($queueState,$messageSnapshot))
    Assert-True ([int]$pendingCountField.GetValue($null) -eq $baselinePendingCount) 'Acknowledging the exact message snapshot releases global count'
    Assert-True ([long]$pendingBytesField.GetValue($null) -eq $baselinePendingBytes) 'Acknowledging the exact message snapshot releases global bytes'

    $pendingCountField.SetValue($null,[int]$maxPendingCount)
    $blockedState = [Activator]::CreateInstance($botWebStateType,$true)
    $blockedMessage = [Activator]::CreateInstance($webMessageType,$true)
    $blockedMessage.MessageKey = 'global-count-limit'
    $blockedMessage.Text = 'blocked'
    $blockedMessage.OccurredAt = [DateTime]::Now
    $blockedBytes = [long]$messageBytesMethod.Invoke($null,[object[]]@($blockedMessage))
    $accepted = [bool]$tryGlobalEnqueue.Invoke($null,[object[]]@($blockedState,$blockedMessage,$null,1,$blockedBytes))
    Assert-True (!$accepted -and $blockedState.PendingMessages.Count -eq 0) 'Global message-count limit rejects without losing the retry source'
    $pendingCountField.SetValue($null,$baselinePendingCount)

    $pendingBytesField.SetValue($null,[long]($maxPendingBytes - $blockedBytes + 1))
    $accepted = [bool]$tryGlobalEnqueue.Invoke($null,[object[]]@($blockedState,$blockedMessage,$null,1,$blockedBytes))
    Assert-True (!$accepted -and $blockedState.PendingMessages.Count -eq 0) 'Global payload-byte limit rejects without mutating the shop queue'
    $pendingBytesField.SetValue($null,$baselinePendingBytes)

    $clearState = [Activator]::CreateInstance($botWebStateType,$true)
    $clearMessage = [Activator]::CreateInstance($webMessageType,$true)
    $clearMessage.MessageKey = 'global-clear-message'
    $clearMessage.Text = 'clear test'
    $clearMessage.OccurredAt = [DateTime]::Now
    $clearBytes = [long]$messageBytesMethod.Invoke($null,[object[]]@($clearMessage))
    $accepted = [bool]$tryGlobalEnqueue.Invoke($null,[object[]]@($clearState,$clearMessage,$null,1,$clearBytes))
    Assert-True $accepted 'Bot Web accepts a message before explicit queue clear'
    $clearPending.Invoke($null,[object[]]@($clearState))
    Assert-True ([int]$pendingCountField.GetValue($null) -eq $baselinePendingCount) 'Disabling message sync releases global pending count'
    Assert-True ([long]$pendingBytesField.GetValue($null) -eq $baselinePendingBytes) 'Disabling message sync releases global pending bytes'

    # Cache eviction releases shop-scoped working memory together with
    # its idle immutable index; an active shop remains protected.
    $trimCache = $service.GetMethod('TrimSnapshotCacheCore',$flags)
    $cache = $service.GetField('Snapshots',$flags).GetValue($null)
    $working = $service.GetField('Working',$flags).GetValue($null)
    $cache.Clear()
    $working.Clear()
    $workingKeyMethod = $service.GetMethod('WorkingKey',$flags)
    $memoryType = $working.GetType().GetGenericArguments()[1]
    $idleWorkingKeyA = $workingKeyMethod.Invoke($null,@('idle-shop','idle-seller','buyer-a'))
    $idleWorkingKeyB = $workingKeyMethod.Invoke($null,@('idle-shop','idle-seller','buyer-b'))
    $otherWorkingKey = $workingKeyMethod.Invoke($null,@('other-shop','other-seller','buyer-a'))
    $idleSnapshot = [Activator]::CreateInstance($snapshotType)
    $snapshotType.GetField('ShopKey').SetValue($idleSnapshot,'idle-shop')
    $snapshotType.GetField('EstimatedCacheBytes').SetValue($idleSnapshot,[long]1)
    $snapshotType.GetField('LastAccessUtcTicks').SetValue($idleSnapshot,[DateTime]::UtcNow.AddHours(-2).Ticks)
    $cache.TryAdd('idle-shop',$idleSnapshot) | Out-Null
    $working.TryAdd($idleWorkingKeyA,[Activator]::CreateInstance($memoryType)) | Out-Null
    $working.TryAdd($idleWorkingKeyB,[Activator]::CreateInstance($memoryType)) | Out-Null
    $working.TryAdd($otherWorkingKey,[Activator]::CreateInstance($memoryType)) | Out-Null
    $trimCache.Invoke($null,[object[]]@($null,[DateTime]::UtcNow.Ticks,0L,1,[TimeSpan]::FromMinutes(30).Ticks))
    Assert-True (!$cache.ContainsKey('idle-shop')) 'Idle snapshot evicted'
    Assert-True (!$working.ContainsKey($idleWorkingKeyA) -and !$working.ContainsKey($idleWorkingKeyB)) 'All buyer working memory for the evicted shop is released'
    Assert-True ($working.ContainsKey($otherWorkingKey)) 'Evicting one shop preserves another shop working memory'

    # Build real indexes for 25 shops from the same 5k-record corpus. This
    # exercises aggregate cache pressure and compares estimates with process
    # private bytes/working set rather than treating estimates as hard limits.
    $cache.Clear()
    $working.Clear()
    $pressureRecords = [Activator]::CreateInstance($listType)
    foreach ($record in $records | Select-Object -First 5001) { $pressureRecords.Add($record) }

    # Equal-length aliases can create very different n-gram posting sets. The
    # cache estimate must account for index cardinality, not only source text.
    $estimateRecord = $service.GetMethod(
        'EstimateRecordCacheBytes',$flags,$null,[type[]]@($recordType),$null)
    if ($null -eq $estimateRecord) { throw 'Single-record cache estimator overload was not found.' }
    $indexHeavy = [Activator]::CreateInstance($recordType)
    $indexHeavy.Title = '商品操作说明'
    $indexHeavy.Answer = '支持常见商品问题'
    $indexHeavy.ShortAnswer = $indexHeavy.Answer
    $indexHeavy.Intent = 'general'
    $indexHeavy.Predicate = 'operation'
    $indexHeavy.Aliases = [System.Collections.Generic.List[string]]@('abcdef','ghijkl','mnopqr','stuvwx')
    $lowEntropy = [Activator]::CreateInstance($recordType)
    $lowEntropy.Title = $indexHeavy.Title
    $lowEntropy.Answer = $indexHeavy.Answer
    $lowEntropy.ShortAnswer = $lowEntropy.Answer
    $lowEntropy.Intent = 'general'
    $lowEntropy.Predicate = 'operation'
    $lowEntropy.Aliases = [System.Collections.Generic.List[string]]@('aaaaaa','aaaaaa','aaaaaa','aaaaaa')
    $heavyEstimate = [long]$estimateRecord.Invoke($null,[object[]]@($indexHeavy))
    $lowEstimate = [long]$estimateRecord.Invoke($null,[object[]]@($lowEntropy))
    Assert-True ($heavyEstimate -gt $lowEstimate) 'Cache estimate includes distinct n-gram index postings'

    $publishCache = $service.GetMethod('PublishSnapshot',$flags)
    for ($shop = 0; $shop -lt 25; $shop++) {
        $args2[0] = ('pressure-shop-' + $shop)
        $args2[1] = $pressureRecords
        $pressureSnapshot = $build.Invoke($null,$args2)
        $publishCache.Invoke($null,@($pressureSnapshot)) | Out-Null
    }
    $workingMemoryType = $working.GetType().GetGenericArguments()[1]
    for ($buyer = 0; $buyer -lt 25; $buyer++) {
        $memory = [Activator]::CreateInstance($workingMemoryType)
        $memory.Seller = ("pressure-seller-" + $buyer)
        $memory.Buyer = ("pressure-buyer-" + $buyer)
        $memory.Subject = '会员'
        $memory.Predicate = 'eligibility'
        $memory.Entities = [System.Collections.Generic.List[string]]@('product:12345678','product:87654321')
        $memory.ObjectReferences = [System.Collections.Generic.List[string]]@('型号:a','颜色:红色')
        $working.TryAdd(("pressure-memory-" + $buyer),$memory) | Out-Null
    }
    $pressureMetrics = $metricsMethod.Invoke($null,@())
    $budgetField = $service.GetField('SnapshotCacheBudgetBytes',$flags)
    $maxShopsField = $service.GetField('SnapshotCacheMaxShops',$flags)
    Assert-True ($pressureMetrics.SnapshotCount -le $maxShopsField.GetValue($null)) 'Multi-shop cache stays within shop-count budget'
    Assert-True ($pressureMetrics.EstimatedSnapshotBytes -le $budgetField.GetValue($null)) 'Multi-shop snapshot index stays within its budget'
    Assert-True ($pressureMetrics.WorkingMemoryEntryCount -eq 25) 'Cache metrics count buyer working-memory entries separately from shops'
    Assert-True ($pressureMetrics.EstimatedWorkingMemoryBytes -gt 0) 'Cache metrics estimate per-buyer working-memory bytes'
    Assert-True ($pressureMetrics.EstimatedTotalCacheBytes -ge ($pressureMetrics.EstimatedSnapshotBytes + $pressureMetrics.EstimatedWorkingMemoryBytes)) 'Total estimate includes indexes and working memory'
    Assert-True ($pressureMetrics.ProcessPrivateBytes -gt 0 -and $pressureMetrics.ProcessWorkingSetBytes -gt 0) 'Multi-shop pressure records real process memory'
    Assert-True ($pressureMetrics.ProcessPrivateBytes -ge $pressureMetrics.EstimatedTotalCacheBytes) 'Estimated retained cache is a bounded subset of measured private bytes'
    $estimatePrivateRatio = [math]::Round(($pressureMetrics.EstimatedTotalCacheBytes / [double]$pressureMetrics.ProcessPrivateBytes), 3)
    Write-Host ("Knowledge V2 multi-shop cache: shops={0}, workingMemoryEntries={1}, estimatedTotalBytes={2}, privateBytes={3}, workingSetBytes={4}, estimatePrivateRatio={5}" -f
        $pressureMetrics.SnapshotCount,$pressureMetrics.WorkingMemoryEntryCount,$pressureMetrics.EstimatedTotalCacheBytes,$pressureMetrics.ProcessPrivateBytes,$pressureMetrics.ProcessWorkingSetBytes,$estimatePrivateRatio)
    # Even continuously active buyers cannot grow the in-memory context cache
# without bound, and one shop cannot monopolize the global budget.
$working.Clear()
$workingKeyMethod = $service.GetMethod('WorkingKey',$flags)
$shopPrefixMethod = $service.GetMethod('WorkingShopPrefix',$flags)
$sweepWorking = $service.GetMethod('SweepExpiredWorkingMemoryIfDue',$flags)
$lastSweepField = $service.GetField('_lastWorkingMemorySweepTicks',$flags)
$hardWorkingLimit = [int]$service.GetField('HardWorkingMemoryLimit',$flags).GetValue($null)
$hardPerShopLimit = [int]$service.GetField('HardWorkingMemoryLimitPerShop',$flags).GetValue($null)
$workingMemoryType = $working.GetType().GetGenericArguments()[1]
$lastSweepField.SetValue($null,[long]0)
for ($buyer = 0; $buyer -lt ($hardPerShopLimit + 188); $buyer++) {
    $memory = [Activator]::CreateInstance($workingMemoryType)
    $memory.Seller = 'hard-cap-seller'
    $memory.Buyer = ('hard-cap-buyer-' + $buyer)
    $memory.UpdatedAt = [DateTime]::Now
    $memory.LastObservedAt = [DateTime]::Now
    $key = $workingKeyMethod.Invoke($null,@('hard-cap-shop',$memory.Seller,$memory.Buyer))
    $working.TryAdd($key,$memory) | Out-Null
}
$sweepWorking.Invoke($null,@())
Assert-True ($working.Count -le $hardPerShopLimit) 'One busy shop is capped even while all buyer contexts are active'
$working.Clear()
$lastSweepField.SetValue($null,[long]0)
for ($buyer = 0; $buyer -lt ($hardWorkingLimit + 904); $buyer++) {
    $shopIndex = $buyer % 20
    $shopKey = 'global-cap-shop-' + $shopIndex
    $memory = [Activator]::CreateInstance($workingMemoryType)
    $memory.Seller = ('global-cap-seller-' + $shopIndex)
    $memory.Buyer = ('global-cap-buyer-' + $buyer)
    $memory.UpdatedAt = [DateTime]::Now
    $memory.LastObservedAt = [DateTime]::Now
    $key = $workingKeyMethod.Invoke($null,@($shopKey,$memory.Seller,$memory.Buyer))
    $working.TryAdd($key,$memory) | Out-Null
}
$sweepWorking.Invoke($null,@())
Assert-True ($working.Count -le $hardWorkingLimit) 'Global active buyer context cache is hard capped'
$shopCounts = @{}
foreach ($pair in $working.ToArray()) {
    $prefix = [string]$shopPrefixMethod.Invoke($null,@($pair.Key))
    if (!$shopCounts.ContainsKey($prefix)) { $shopCounts[$prefix] = 0 }
    $shopCounts[$prefix]++
}
$maxShopWorking = 0
foreach ($value in $shopCounts.Values) { if ($value -gt $maxShopWorking) { $maxShopWorking = $value } }
Assert-True ($maxShopWorking -le $hardPerShopLimit) 'Global pressure also preserves the per-shop hard limit'
$working.Clear()
Write-Host 'Windows SQLite commit-boundary crash recovery passed.'
    # Exercise actual revision sync code with two separate persistent SQLite files.
    # A simulated server envelope is sufficient for storage/ack replay tests;
    # this is not a live two-PC or network acceptance result.
    $buildRevision = $repo.GetMethod('BuildRevisionSyncRequestCore', $flags)
    $applyRevision = $repo.GetMethod('ApplyRevisionSyncResponseCore', $flags)
    $jsonAssembly = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'Newtonsoft.Json.dll'))
    $jobject = $jsonAssembly.GetType('Newtonsoft.Json.Linq.JObject', $true)
    $parseObject = $jobject.GetMethod('Parse', [type[]]@([string]))
    function Json-Object([string]$json) {
        return ,$parseObject.Invoke($null, [object[]]@($json))
    }
    function Revision-Request($database, [string]$scope) {
        return ,$buildRevision.Invoke($null, [object[]]@($database, $scope))
    }
    function Apply-Revision($database, [string]$scope, $request, $response) {
        $arguments = [object[]]::new(4)
        $arguments[0] = $database
        $arguments[1] = $scope
        $arguments[2] = $request
        $arguments[3] = $response
        return $applyRevision.Invoke($null, $arguments)
    }
    # A damaged/legacy negative cursor must be normalized to zero so the server
    # can replay the immutable history instead of rejecting every sync with HTTP 400.
    $negativeCursorDb = Open-Db (Join-Path $root 'negative-cursor.db')
    $negativeScope = 'https://synthetic.invalid|negative-cursor-shop'
    $revisionCheckpointKeyMethod = $repo.GetMethod('RevisionSyncCheckpointKey',$flags)
    $negativeCheckpointKey = $revisionCheckpointKeyMethod.Invoke($null,[object[]]@($negativeScope))
    $negativeCheckpoint = [Activator]::CreateInstance($metaType)
    $negativeCheckpoint.Key = $negativeCheckpointKey
    $negativeCheckpoint.Value = '{"epoch":"epoch-negative","cursor":-1}'
    $negativeCursorDb.SaveOneRecord($negativeCheckpoint)
    $negativeRequest = Revision-Request $negativeCursorDb $negativeScope
    Assert-True ([long]$negativeRequest['cursor'] -eq 0) 'Negative persisted revision cursor is clamped to zero for safe replay'

    $deviceAPath = Join-Path $root 'device-a.db'
    $deviceBPath = Join-Path $root 'device-b.db'
    $deviceA = Open-Db $deviceAPath
    $deviceB = Open-Db $deviceBPath
    $deviceA.SaveOneRecord((New-TestRow 'r-a' 'device-a-active' '12345678'))
    $deviceB.SaveOneRecord((New-TestRow 'r-a' 'device-b-active' '12345678'))
    $revision = [Activator]::CreateInstance($revType)
    $revision.Id = 'c' * 32
    $revision.KnowledgeId = 'r-a'
    $revision.Action = 'apply'
    $revision.MessageRecordId = 'synthetic-evidence'
    $revision.PreviousJson = '{}'
    $revision.CurrentJson = '{}'
    $revision.CreatedAtTicks = [DateTime]::Now.Ticks
    $deviceA.SaveOneRecord($revision)
    $scope = 'https://synthetic.invalid|shop-1'
    $requestA = Revision-Request $deviceA $scope
    $wireA = $requestA.ToString() | ConvertFrom-Json
    Assert-True (@($wireA.rows).Count -eq 1) 'Device A must upload local revision'
    $rowJson = ConvertTo-Json -InputObject @($wireA.rows) -Depth 8 -Compress
    $responseA = Json-Object ('{"epoch":"epoch-one","cursor":1,"has_more":false,"ack_ids":["' + $revision.Id + '"],"rows":' + $rowJson + '}')
    $null = Apply-Revision $deviceA $scope $requestA $responseA
    $requestB = Revision-Request $deviceB $scope
    $responseB = Json-Object ('{"epoch":"epoch-one","cursor":1,"has_more":false,"ack_ids":[],"rows":' + $rowJson + '}')
    $null = Apply-Revision $deviceB $scope $requestB $responseB
    $deviceA = Open-Db $deviceAPath
    $deviceB = Open-Db $deviceBPath
    $afterA = (Revision-Request $deviceA $scope).ToString() | ConvertFrom-Json
    $afterB = (Revision-Request $deviceB $scope).ToString() | ConvertFrom-Json
    Assert-True (@($afterA.rows).Count -eq 0 -and @($afterB.rows).Count -eq 0) 'Acknowledged revisions must not re-upload after reopening databases'
    Assert-True ($afterA.local_revision_count -eq 1 -and $afterA.local_revision_digest -eq $afterB.local_revision_digest) 'Two persisted histories must converge to the same digest'
    Assert-True ((Read-Row $deviceB $rowType 'Id' 'r-a').Answer -eq 'device-b-active') 'History sync must not overwrite active corpus'
    $revision.Id = 'a' * 32
    $deviceA.SaveOneRecord($revision)
    $newA = (Revision-Request $deviceA $scope).ToString() | ConvertFrom-Json
    Assert-True (@($newA.rows).Count -eq 1 -and $newA.rows[0].Id -eq $revision.Id) 'New lower-sort revision ID must not be missed'
    $otherScope = (Revision-Request $deviceA 'https://synthetic.invalid|shop-2').ToString() | ConvertFrom-Json
    Assert-True (@($otherScope.rows).Count -eq 2) 'Acknowledgements must be scope-isolated'
    $staleRejected = $false
    try { $null = Apply-Revision $deviceB $scope $requestB $responseB } catch { $staleRejected = $true }
    Assert-True $staleRejected 'Delayed response cannot replay a stale revision checkpoint'
    $atomParent = New-TestRow 'r-atom' '价格10元' '12345678'
    $deviceB.SaveOneRecord($atomParent)
    $snapshotRecord = $fromRow.Invoke($null, [object[]]@($atomParent))
    $serialize = $jsonAssembly.GetType('Newtonsoft.Json.JsonConvert', $true).GetMethod('SerializeObject', [type[]]@([object]))
    $atomRevision = [Activator]::CreateInstance($revType)
    $atomRevision.Id = 'd' * 32
    $atomRevision.KnowledgeId = 'r-atom'
    $atomRevision.Action = 'apply'
    $atomRevision.MessageRecordId = 'exact-source'
    $atomRevision.PreviousJson = '{}'
    $atomRevision.CurrentJson = $serialize.Invoke($null, [object[]]@($snapshotRecord))
    $atomRevision.CreatedAtTicks = [DateTime]::Now.Ticks
    $remoteRows = '[' + $serialize.Invoke($null, [object[]]@($atomRevision)) + ']'
    $requestProjection = Revision-Request $deviceB $scope
    $responseProjection = Json-Object ('{"epoch":"epoch-one","cursor":2,"has_more":false,"ack_ids":[],"rows":' + $remoteRows + '}')
    $null = Apply-Revision $deviceB $scope $requestProjection $responseProjection
    $deviceB = Open-Db $deviceBPath
    $atoms = @($deviceB.ReadTable($atomType) | Where-Object { $_.KnowledgeId -eq 'r-atom' })
    Assert-True ($atoms.Count -eq 1) 'Received exact parent revision materializes one persisted atomic projection'
    Assert-True ($atoms[0].RevisionId -eq $atomRevision.Id -and $atoms[0].EvidenceReference -eq 'exact-source') 'Projection persists immutable revision evidence'
    # A non-empty but forged provenance pair must not pass the current-projection fast path.
    $tamperedAtom = $atoms[0]
    $tamperedAtom.RevisionId = 'f' * 32
    $tamperedAtom.EvidenceReference = 'forged-source'
    $stateType = $repo.GetNestedType('RepositoryState', [Reflection.BindingFlags]'NonPublic')
    $state = [Activator]::CreateInstance($stateType, $true)
    $stateType.GetField('Db', [Reflection.BindingFlags]'Instance,Public,NonPublic').SetValue($state, $deviceB)
    $ensureAtomic = $repo.GetMethod('EnsureAtomicProjection', $flags)
    $ensureArgs = [object[]]::new(4)
    $ensureArgs[0] = $state
    $ensureArgs[1] = $snapshotRecord
    $ensureArgs[2] = $null
    $ensureArgs[3] = $null
    $repairedAtoms = @($ensureAtomic.Invoke($null, $ensureArgs))
    Assert-True ($repairedAtoms.Count -eq 1 -and $repairedAtoms[0].RevisionId -eq $atomRevision.Id -and $repairedAtoms[0].EvidenceReference -eq 'exact-source') 'Forged non-empty atomic provenance is repaired from the matching committed revision'
    $atoms = @($deviceB.ReadTable($atomType) | Where-Object { $_.KnowledgeId -eq 'r-atom' })
    Assert-True ($atoms.Count -eq 1 -and $atoms[0].RevisionId -eq $atomRevision.Id -and $atoms[0].EvidenceReference -eq 'exact-source') 'SQLite atomic projection persists repaired provenance'
    Assert-True ((Read-Row $deviceB $rowType 'Id' 'r-atom').Answer -eq '价格10元') 'Projection sync never changes parent'
    $foreignRevision = [Activator]::CreateInstance($revType)
    $foreignRevision.Id = 'e' * 32
    $foreignRevision.KnowledgeId = 'r-a'
    $foreignRevision.Action = 'apply'
    $foreignRevision.MessageRecordId = 'wrong-source'
    $foreignRevision.PreviousJson = '{}'
    $foreignRevision.CurrentJson = $atomRevision.CurrentJson
    $foreignRevision.CreatedAtTicks = [DateTime]::Now.Ticks
    $foreignRows = '[' + $serialize.Invoke($null, [object[]]@($foreignRevision)) + ']'
    $foreignRequest = Revision-Request $deviceB $scope
    $foreignResponse = Json-Object ('{"epoch":"epoch-one","cursor":3,"has_more":false,"ack_ids":[],"rows":' + $foreignRows + '}')
    $null = Apply-Revision $deviceB $scope $foreignRequest $foreignResponse
    Assert-True (@($deviceB.ReadTable($atomType)).Count -eq 1) 'Foreign revision snapshot cannot materialize atoms'
    # Verify the bounded digest against the original wire canonicalization
    # across multiple pages, including non-ASCII snapshot content.
    $digestDb = Open-Db (Join-Path $root 'digest-pages.db')
    $digestRows = [System.Collections.Generic.List[object]]::new()
    for ($i=0; $i -lt 257; $i++) {
        $entry = [Activator]::CreateInstance($revType)
        $entry.Id = $i.ToString('x32')
        $entry.KnowledgeId = 'digest-id'
        $entry.Action = 'apply'
        $entry.MessageRecordId = '事实来源'
        $entry.PreviousJson = '{"Id":"digest-id"}'
        $entry.CurrentJson = '{"Id":"digest-id","Answer":"价格10元"}'
        $entry.CreatedAtTicks = [long](1000+$i)
        $digestRows.Add($entry)
    }
    $digestDb.SaveRecordsInTransaction($digestRows)
    $digestCore = $repo.GetMethod('RevisionHistoryDigestCore',$flags)
    $digestArgs = [object[]]@($digestDb,[int]0)
    $actualDigest = $digestCore.Invoke($null,$digestArgs)
    $canonicalRows = foreach ($entry in $digestRows) {
        $fields = @($entry.KnowledgeId,$entry.MessageRecordId,$entry.Action,$entry.PreviousJson,$entry.CurrentJson) |
            ForEach-Object { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($_)) }
        (@($entry.Id) + @($fields) + @([string]$entry.CreatedAtTicks)) -join [char]10
    }
    $referenceSha = [Security.Cryptography.SHA256]::Create()
    try {
        $expectedDigest = [BitConverter]::ToString($referenceSha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($canonicalRows -join [char]10)))).Replace('-','').ToLowerInvariant()
    } finally { $referenceSha.Dispose() }
    Assert-True ($digestArgs[1] -eq 257 -and $actualDigest -eq $expectedDigest) 'Paged history digest preserves exact wire format and count'
    # Same-epoch server rollback resets just the revision acknowledgements.
    $resetRequest = Revision-Request $deviceB $scope
    $resetResponse = Json-Object '{"epoch":"epoch-one","cursor":0,"reset_required":true,"has_more":false,"ack_ids":[],"rows":[]}'
    $needReplay = Apply-Revision $deviceB $scope $resetRequest $resetResponse
    Assert-True $needReplay 'Same-epoch reset must request another sync'
    $deviceB = Open-Db $deviceBPath
    $afterReset = (Revision-Request $deviceB $scope).ToString() | ConvertFrom-Json
    Assert-True ($afterReset.cursor -eq 0 -and @($afterReset.rows).Count -eq 3) 'Reset persists replay of all local revisions'
    Assert-True ((Read-Row $deviceB $rowType 'Id' 'r-atom').Answer -eq '价格10元') 'History reset does not overwrite current parent'
    Write-Host 'Independent SQLite revision sync and persisted acknowledgement regression passed.'

    # Exercise the exact production atomic-history reconstruction using revisions
    # read back from two independent SQLite files, including a second merge generation.
    $atomicRowBuilder = $repo.GetMethod('BuildAtomicFactRows', $flags)
    $mergeHistory = $cloudSyncType.GetMethod('TryBuildIndependentAtomicMergeFromHistory', $flags)
    $recordFingerprint = $cloudSyncType.GetMethod('RecordContentFingerprint', $flags)
    $deserialize = $jsonAssembly.GetType('Newtonsoft.Json.JsonConvert', $true).GetMethod(
        'DeserializeObject', [type[]]@([string],[type]))
    function Clone-AtomicRecord($source) {
        $json = $serialize.Invoke($null, [object[]]@($source))
        return $deserialize.Invoke($null, [object[]]@($json,$recordType))
    }
    function New-AtomicRecord([string]$id, [string]$answer) {
        $row = New-TestRow $id $answer '12345678'
        $record = $fromRow.Invoke($null, [object[]]@($row))
        $record.Title = '商品ID:12345678 价格和有效期'
        $record.Answer = $answer
        $record.ShortAnswer = $answer
        $productIds = [System.Collections.Generic.List[string]]::new()
        $productIds.Add('12345678')
        $record.ProductIds = $productIds
        $record.SourceType = 'manual_reviewed_direct'
        $record.Enabled = $true
        $record.Status = 'active'
        $record.Type = 'business_fact'
        $record.Authority = 1
        $record.Confidence = 1
        return $record
    }
    function New-AtomicRevision($before, $after, [string]$atomId, [string]$operator) {
        $revisionRow = [Activator]::CreateInstance($revType)
        $revisionRow.Id = [Guid]::NewGuid().ToString('N').ToLowerInvariant()
        $revisionRow.KnowledgeId = $before.Id
        $revisionRow.Action = 'apply'
        $revisionRow.MessageRecordId = 'atomic-fact:' + $atomId + ';operator:' + $operator
        $revisionRow.PreviousJson = $serialize.Invoke($null, [object[]]@($before))
        $revisionRow.CurrentJson = $serialize.Invoke($null, [object[]]@($after))
        $revisionRow.CreatedAtTicks = [DateTime]::Now.Ticks
        return $revisionRow
    }
    function Read-MergedRevisionRows($leftDb, $rightDb) {
        # Reflection cannot convert List[object] to IEnumerable[KnowledgeV2ManualEditRevisionRow].
        $revisionListType = [System.Collections.Generic.List[object]].GetGenericTypeDefinition().MakeGenericType([type[]]@($revType))
        $result = [Activator]::CreateInstance($revisionListType)
        foreach ($row in $leftDb.ReadTable($revType)) { $result.Add($row) }
        foreach ($row in $rightDb.ReadTable($revType)) { $result.Add($row) }
        return ,$result
    }
    function Invoke-AtomicHistoryMerge($cloudRecord, $localRecord, [string]$fingerprint, $rows) {
        $arguments = [object[]]::new(4)
        $arguments[0] = $cloudRecord
        $arguments[1] = $localRecord
        $arguments[2] = $fingerprint
        $arguments[3] = $rows
        return $mergeHistory.Invoke($null, $arguments)
    }
    $mergeDbA = Open-Db (Join-Path $root 'atomic-device-a.db')
    $mergeDbB = Open-Db (Join-Path $root 'atomic-device-b.db')
    $atomicBase = New-AtomicRecord 'atomic-sqlite' '价格10元，有效期30天'
    $mergeDbA.SaveOneRecord($toRow.Invoke($null, [object[]]@($atomicBase)))
    $mergeDbB.SaveOneRecord($toRow.Invoke($null, [object[]]@($atomicBase)))
    $baseAtoms = $atomicRowBuilder.Invoke($null, [object[]]@($atomicBase,'',''))
    $priceAtom = @($baseAtoms | Where-Object { $_.FactKey -like '*price*' })[0]
    $validityAtom = @($baseAtoms | Where-Object { $_.FactKey -ne $priceAtom.FactKey })[0]
    Assert-True ($null -ne $priceAtom -and $null -ne $validityAtom) 'Persisted merge fixture has two independent atomic facts'
    $branchA = Clone-AtomicRecord $atomicBase
    $branchA.Answer = '价格20元，有效期30天'
    $branchA.ShortAnswer = $branchA.Answer
    $branchB = Clone-AtomicRecord $atomicBase
    $branchB.Answer = '价格10元，有效期60天'
    $branchB.ShortAnswer = $branchB.Answer
    $revisionA = New-AtomicRevision $atomicBase $branchA $priceAtom.Id 'device-a'
    $revisionB = New-AtomicRevision $atomicBase $branchB $validityAtom.Id 'device-b'
    $mergeDbA.SaveOneRecord($revisionA)
    $mergeDbB.SaveOneRecord($revisionB)
    $persistedRevisions = Read-MergedRevisionRows $mergeDbA $mergeDbB
    $baseFingerprint = $recordFingerprint.Invoke($null, [object[]]@($atomicBase))
    $firstProof = Invoke-AtomicHistoryMerge $branchA $branchB $baseFingerprint $persistedRevisions
    Assert-True ($null -ne $firstProof -and $firstProof.Merged.Answer -eq '价格20元，有效期60天') 'Two committed SQLite branches merge independent facts'
    Assert-True ($firstProof.SourceRevisionIds.Count -eq 2) 'First merge proof retains both persisted source revisions'

    # Persist the composite merge transition exactly as production does, then make
    # two new independent edits from that merged baseline on separate devices.
    $firstMergeRevision = [Activator]::CreateInstance($revType)
    $firstMergeRevision.Id = [Guid]::NewGuid().ToString('N').ToLowerInvariant()
    $firstMergeRevision.KnowledgeId = $atomicBase.Id
    $firstMergeRevision.Action = 'apply'
    $firstMergeRevision.MessageRecordId = 'atomic-merge:' + $revisionA.Id + '+' + $revisionB.Id
    $firstMergeRevision.PreviousJson = $serialize.Invoke($null, [object[]]@($atomicBase))
    $firstMergeRevision.CurrentJson = $serialize.Invoke($null, [object[]]@($firstProof.Merged))
    $firstMergeRevision.CreatedAtTicks = [DateTime]::Now.Ticks
    $mergeDbA.SaveOneRecord($firstMergeRevision)
    $mergeDbB.SaveOneRecord($firstMergeRevision)
    $mergeDbA.SaveOneRecord($toRow.Invoke($null, [object[]]@($firstProof.Merged)))
    $mergeDbB.SaveOneRecord($toRow.Invoke($null, [object[]]@($firstProof.Merged)))
    $secondAtoms = $atomicRowBuilder.Invoke($null, [object[]]@($firstProof.Merged,'',''))
    $secondPriceAtom = @($secondAtoms | Where-Object { $_.FactKey -like '*price*' })[0]
    $secondValidityAtom = @($secondAtoms | Where-Object { $_.FactKey -ne $secondPriceAtom.FactKey })[0]
    $branchA2 = Clone-AtomicRecord $firstProof.Merged
    $branchA2.Answer = '价格25元，有效期60天'
    $branchA2.ShortAnswer = $branchA2.Answer
    $branchB2 = Clone-AtomicRecord $firstProof.Merged
    $branchB2.Answer = '价格20元，有效期90天'
    $branchB2.ShortAnswer = $branchB2.Answer
    $revisionA2 = New-AtomicRevision $firstProof.Merged $branchA2 $secondPriceAtom.Id 'device-a-second'
    $revisionB2 = New-AtomicRevision $firstProof.Merged $branchB2 $secondValidityAtom.Id 'device-b-second'
    $mergeDbA.SaveOneRecord($revisionA2)
    $mergeDbB.SaveOneRecord($revisionB2)
    $persistedRevisions = Read-MergedRevisionRows $mergeDbA $mergeDbB
    $secondFingerprint = $recordFingerprint.Invoke($null, [object[]]@($firstProof.Merged))
    $secondProof = Invoke-AtomicHistoryMerge $branchA2 $branchB2 $secondFingerprint $persistedRevisions
    Assert-True ($null -ne $secondProof -and $secondProof.Merged.Answer -eq '价格25元，有效期90天') 'Second-generation SQLite merge uses the persisted composite baseline'
    Assert-True ($secondProof.SourceRevisionIds.Count -eq 2) 'Second-generation merge keeps only its two independent branch witnesses'

    # Three independent devices: A and B merge two facts first; C retains an
    # independent third-fact edit from the original baseline. Reconstruct the
    # composite branch from committed history, then merge it with C's branch.
    $mergeDbC = Open-Db (Join-Path $root 'atomic-device-c.db')
    $threeBase = New-AtomicRecord 'atomic-three-device' '价格10元，并且有效期30天，并且支持电视'
    $threeBase.Title = '商品ID:12345678 价格、有效期和设备支持'
    foreach ($database in @($mergeDbA,$mergeDbB,$mergeDbC)) {
        $database.SaveOneRecord($toRow.Invoke($null, [object[]]@($threeBase)))
    }
    $threeAtoms = $atomicRowBuilder.Invoke($null, [object[]]@($threeBase,'',''))
    # Numeric atom keys carry both the business kind and unit. An explicit
    # validity period is a validity fact, not an unqualified duration.
    $threePriceAtoms = @($threeAtoms | Where-Object { $_.FactKey -like '*numeric:price:元' -and $_.FactValue -eq '10元' })
    $threeValidityAtoms = @($threeAtoms | Where-Object { $_.FactKey -like '*numeric:validity:天' -and $_.FactValue -eq '30天' })
    $threeCapabilityAtoms = @($threeAtoms | Where-Object { $_.FactKey -like '*capability:电视' -and $_.FactValue -eq '1' })
    Assert-True ($threeAtoms.Count -ge 3 -and $threePriceAtoms.Count -eq 1 -and $threeValidityAtoms.Count -eq 1 -and $threeCapabilityAtoms.Count -eq 1) 'Three-device fixture exposes three separately scoped atomic facts'
    $threePriceAtom = $threePriceAtoms[0]
    $threeValidityAtom = $threeValidityAtoms[0]
    $threeCapabilityAtom = $threeCapabilityAtoms[0]

    $threeBranchA = Clone-AtomicRecord $threeBase
    $threeBranchA.Answer = $threeBranchA.Answer.Replace('10元','20元')
    $threeBranchA.ShortAnswer = $threeBranchA.Answer
    $threeBranchB = Clone-AtomicRecord $threeBase
    $threeBranchB.Answer = $threeBranchB.Answer.Replace('30天','60天')
    $threeBranchB.ShortAnswer = $threeBranchB.Answer
    $threeBranchC = Clone-AtomicRecord $threeBase
    $threeBranchC.Answer = $threeBranchC.Answer.Replace('支持电视','不支持电视')
    $threeBranchC.ShortAnswer = $threeBranchC.Answer
    $threeRevisionA = New-AtomicRevision $threeBase $threeBranchA $threePriceAtom.Id 'device-a-three-way'
    $threeRevisionB = New-AtomicRevision $threeBase $threeBranchB $threeValidityAtom.Id 'device-b-three-way'
    $threeRevisionC = New-AtomicRevision $threeBase $threeBranchC $threeCapabilityAtom.Id 'device-c-three-way'
    $mergeDbA.SaveOneRecord($threeRevisionA)
    $mergeDbB.SaveOneRecord($threeRevisionB)
    $mergeDbC.SaveOneRecord($threeRevisionC)
    $threeBaseFingerprint = $recordFingerprint.Invoke($null, [object[]]@($threeBase))
    $threeRowsAB = Read-MergedRevisionRows $mergeDbA $mergeDbB
    $threeProofAB = Invoke-AtomicHistoryMerge $threeBranchA $threeBranchB $threeBaseFingerprint $threeRowsAB
    Assert-True ($null -ne $threeProofAB -and $threeProofAB.Merged.Answer.Contains('20元') -and $threeProofAB.Merged.Answer.Contains('60天')) 'First two devices produce a committed-history composite branch'

    $threeMergeRevision = [Activator]::CreateInstance($revType)
    $threeMergeRevision.Id = [Guid]::NewGuid().ToString('N').ToLowerInvariant()
    $threeMergeRevision.KnowledgeId = $threeBase.Id
    $threeMergeRevision.Action = 'apply'
    $threeMergeRevision.MessageRecordId = 'atomic-merge:' + [string]::Join('+', $threeProofAB.SourceRevisionIds)
    $threeMergeRevision.PreviousJson = $serialize.Invoke($null, [object[]]@($threeBase))
    $threeMergeRevision.CurrentJson = $serialize.Invoke($null, [object[]]@($threeProofAB.Merged))
    $threeMergeRevision.CreatedAtTicks = [DateTime]::Now.Ticks
    $mergeDbA.SaveOneRecord($threeMergeRevision)
    $mergeDbA.SaveOneRecord($toRow.Invoke($null, [object[]]@($threeProofAB.Merged)))
    $threeRowsAll = Read-MergedRevisionRows $mergeDbA $mergeDbB
    foreach ($revisionRow in $mergeDbC.ReadTable($revType)) { $threeRowsAll.Add($revisionRow) }
    $threeProofABC = Invoke-AtomicHistoryMerge $threeProofAB.Merged $threeBranchC $threeBaseFingerprint $threeRowsAll
    Assert-True ($null -ne $threeProofABC -and $threeProofABC.Merged.Answer.Contains('20元') -and $threeProofABC.Merged.Answer.Contains('60天') -and $threeProofABC.Merged.Answer.Contains('不支持电视')) 'Third device merges its independent capability edit with the persisted A+B composite'
    Assert-True ($threeProofABC.SourceRevisionIds.Count -eq 3) 'Three-device recursive proof retains all three independent leaf revisions'
    $threeMergeFinalRevision = [Activator]::CreateInstance($revType)
    $threeMergeFinalRevision.Id = [Guid]::NewGuid().ToString('N').ToLowerInvariant()
    $threeMergeFinalRevision.KnowledgeId = $threeBase.Id
    $threeMergeFinalRevision.Action = 'apply'
    $threeMergeFinalRevision.MessageRecordId = 'atomic-merge:' + [string]::Join('+', $threeProofABC.SourceRevisionIds)
    $threeMergeFinalRevision.PreviousJson = $serialize.Invoke($null, [object[]]@($threeBase))
    $threeMergeFinalRevision.CurrentJson = $serialize.Invoke($null, [object[]]@($threeProofABC.Merged))
    $threeMergeFinalRevision.CreatedAtTicks = [DateTime]::Now.Ticks
    $threeFinalWrites = [System.Collections.Generic.List[object]]::new()
    $threeFinalWrites.Add($threeMergeFinalRevision)
    $threeFinalWrites.Add($toRow.Invoke($null, [object[]]@($threeProofABC.Merged)))
    $mergeDbC.SaveRecordsInTransaction($threeFinalWrites)
    Write-Host 'Three-device recursive atomic merge preserved all three independent source revisions.'

    $conflictA = Clone-AtomicRecord $firstProof.Merged
    $conflictA.Answer = '价格25元，有效期60天'
    $conflictA.ShortAnswer = $conflictA.Answer
    $conflictB = Clone-AtomicRecord $firstProof.Merged
    $conflictB.Answer = '价格30元，有效期60天'
    $conflictB.ShortAnswer = $conflictB.Answer
    $conflictRevisionA = New-AtomicRevision $firstProof.Merged $conflictA $secondPriceAtom.Id 'device-a-conflict'
    $conflictRevisionB = New-AtomicRevision $firstProof.Merged $conflictB $secondPriceAtom.Id 'device-b-conflict'
    $mergeDbA.SaveOneRecord($conflictRevisionA)
    $mergeDbB.SaveOneRecord($conflictRevisionB)
    $persistedRevisions = Read-MergedRevisionRows $mergeDbA $mergeDbB
    $conflictProof = Invoke-AtomicHistoryMerge $conflictA $conflictB $secondFingerprint $persistedRevisions
    Assert-True ($null -eq $conflictProof) 'Same-fact conflicting SQLite edits remain unresolved'

    # A real persisted delete revision must block restoring an older active snapshot
    # through full-corpus import, and the tombstone must win a two-device merge.
    $deleteDbA = Open-Db (Join-Path $root 'delete-device-a.db')
    $deleteDbB = Open-Db (Join-Path $root 'delete-device-b.db')
    $deleteActive = New-AtomicRecord 'delete-sqlite' '价格10元，有效期30天'
    $deleteTombstone = Clone-AtomicRecord $deleteActive
    $deleteTombstone.Enabled = $false
    $deleteTombstone.Status = 'deleted'
    $deleteTombstone.UpdatedAt = [DateTime]::Now
    $deleteRevision = [Activator]::CreateInstance($revType)
    $deleteRevision.Id = [Guid]::NewGuid().ToString('N').ToLowerInvariant()
    $deleteRevision.KnowledgeId = $deleteActive.Id
    $deleteRevision.Action = 'delete'
    $deleteRevision.MessageRecordId = 'knowledge-center-delete'
    $deleteRevision.PreviousJson = $serialize.Invoke($null, [object[]]@($deleteActive))
    $deleteRevision.CurrentJson = $serialize.Invoke($null, [object[]]@($deleteTombstone))
    $deleteRevision.CreatedAtTicks = [DateTime]::Now.Ticks
    $deleteDbA.SaveOneRecord($toRow.Invoke($null, [object[]]@($deleteActive)))
    $deleteWrites = [System.Collections.Generic.List[object]]::new()
    $deleteWrites.Add($toRow.Invoke($null, [object[]]@($deleteTombstone)))
    $deleteWrites.Add($deleteRevision)
    $deleteDbB.SaveRecordsInTransaction($deleteWrites)
    $cloudDeleteRecords = [Activator]::CreateInstance($recordListType)
    $localDeleteRecords = [Activator]::CreateInstance($recordListType)
    $cloudDeleteRecords.Add($fromRow.Invoke($null, [object[]]@((Read-Row $deleteDbA $rowType 'Id' 'delete-sqlite'))))
    $localDeleteRecords.Add($fromRow.Invoke($null, [object[]]@((Read-Row $deleteDbB $rowType 'Id' 'delete-sqlite'))))
    $deleteMergeArgs = [object[]]::new(4)
    $deleteMergeArgs[0] = $cloudDeleteRecords
    $deleteMergeArgs[1] = $localDeleteRecords
    $deleteMergeArgs[2] = $true
    $deleteMergeArgs[3] = $null
    $mergedDelete = $mergeMethod.Invoke($null, $deleteMergeArgs)
    Assert-True ($mergedDelete.Count -eq 1 -and !$mergedDelete[0].Enabled -and $mergedDelete[0].Status -eq 'deleted') 'Persisted delete tombstone wins cloud/local SQLite merge'

    # A concurrent cloud edit must remain available as a disabled review candidate,
    # but an unchanged stale cloud snapshot must not create a duplicate candidate.
    $editedCloudDelete = Clone-AtomicRecord $deleteActive
    $editedCloudDelete.Answer = '价格15元，有效期30天'
    $editedCloudDelete.ShortAnswer = $editedCloudDelete.Answer
    $deleteDbA.SaveOneRecord($toRow.Invoke($null, [object[]]@($editedCloudDelete)))
    $cloudDeleteRecords.Clear()
    $cloudDeleteRecords.Add($fromRow.Invoke($null, [object[]]@((Read-Row $deleteDbA $rowType 'Id' 'delete-sqlite'))))
    $editedDeleteMerge = $mergeMethod.Invoke($null, $deleteMergeArgs)
    $editedDeleteTombstone = @($editedDeleteMerge | Where-Object { $_.Id -eq 'delete-sqlite' })
    $editedDeleteCandidate = @($editedDeleteMerge | Where-Object {
        $_.SourceType -eq 'cloud_sync_conflict_candidate' -and $_.SourceId -eq 'delete-sqlite'
    })
    Assert-True ($editedDeleteTombstone.Count -eq 1 -and !$editedDeleteTombstone[0].Enabled -and $editedDeleteTombstone[0].Status -eq 'deleted') 'Local delete remains authoritative against a concurrent cloud edit'
    Assert-True ($editedDeleteCandidate.Count -eq 1 -and !$editedDeleteCandidate[0].Enabled -and $editedDeleteCandidate[0].Status -eq 'candidate') 'Concurrent cloud answer is preserved only as a disabled review candidate'

    $repositoryState = [Activator]::CreateInstance($repo.GetNestedType('RepositoryState', [Reflection.BindingFlags]'NonPublic'), $true)
    $repo.GetNestedType('RepositoryState', [Reflection.BindingFlags]'NonPublic').GetField(
        'Db', [Reflection.BindingFlags]'Instance,Public,NonPublic').SetValue($repositoryState, $deleteDbB)
    $appendAtomic = $repo.GetMethod('AppendMissingAtomicProjections', $flags)
    $resurrectionRecords = [Activator]::CreateInstance($listType)
    $resurrectionRecords.Add($deleteActive)
    $resurrectionWrites = [System.Collections.Generic.List[object]]::new()
    $resurrectionWrites.Add($toRow.Invoke($null, [object[]]@($deleteActive)))
    $resurrectionRejected = $false
    $resurrectionArgs = [object[]]::new(3)
    $resurrectionArgs[0] = $repositoryState
    $resurrectionArgs[1] = $resurrectionRecords
    $resurrectionArgs[2] = $resurrectionWrites
    try { $null = $appendAtomic.Invoke($null, $resurrectionArgs) }
    catch { $resurrectionRejected = $true }
    Assert-True $resurrectionRejected 'Committed SQLite delete revision blocks stale active snapshot resurrection'

    # A third device that was offline during deletion must receive the committed
    # tombstone and must not restore its older active snapshot on reconnect.
    $deleteDbC = Open-Db (Join-Path $root 'delete-device-c.db')
    $deleteDbC.SaveOneRecord($toRow.Invoke($null, [object[]]@($deleteActive)))
    $thirdCloudDeleteRecords = [Activator]::CreateInstance($recordListType)
    $thirdLocalDeleteRecords = [Activator]::CreateInstance($recordListType)
    $thirdCloudDeleteRecords.Add($deleteTombstone)
    $thirdLocalDeleteRecords.Add($deleteActive)
    $thirdDeleteMerge = $mergeMethod.Invoke($null,[object[]]@($thirdCloudDeleteRecords,$thirdLocalDeleteRecords,$true,$null))
    Assert-True ($thirdDeleteMerge.Count -eq 1 -and !$thirdDeleteMerge[0].Enabled -and $thirdDeleteMerge[0].Status -eq 'deleted') 'Third offline device adopts the persisted delete tombstone'
    $thirdDeleteWrites = [System.Collections.Generic.List[object]]::new()
    $thirdDeleteWrites.Add($toRow.Invoke($null, [object[]]@($thirdDeleteMerge[0])))
    $thirdDeleteWrites.Add($deleteRevision)
    $deleteDbC.SaveRecordsInTransaction($thirdDeleteWrites)
    $thirdRepositoryState = [Activator]::CreateInstance($repo.GetNestedType('RepositoryState', [Reflection.BindingFlags]'NonPublic'), $true)
    $repo.GetNestedType('RepositoryState', [Reflection.BindingFlags]'NonPublic').GetField(
        'Db', [Reflection.BindingFlags]'Instance,Public,NonPublic').SetValue($thirdRepositoryState, $deleteDbC)
    $thirdResurrectionArgs = [object[]]::new(3)
    $thirdResurrectionArgs[0] = $thirdRepositoryState
    $thirdResurrectionArgs[1] = $resurrectionRecords
    $thirdResurrectionArgs[2] = [System.Collections.Generic.List[object]]::new()
    $thirdResurrectionRejected = $false
    try { $null = $appendAtomic.Invoke($null, $thirdResurrectionArgs) }
    catch { $thirdResurrectionRejected = $true }
    Assert-True $thirdResurrectionRejected 'Third device cannot resurrect a stale active snapshot after receiving the delete revision'
    Write-Host 'Three-device recursive atomic merge and three-device delete resurrection guards passed.'
    Write-Host 'SQLite recursive atomic merge, conflict, delete tombstone and resurrection guards passed.'

    # Continuous bounded recall with periodic persisted updates and index rebuilds.
    # Report per-window latency and post-GC retained heap; keep only a bounded window
    # of measurements so the test harness cannot itself cause unbounded growth.
    # The copy-on-write and multi-shop fixtures above intentionally retain the
    # original corpus. Give the soak its own fully rebuilt snapshot before
    # measuring so the first periodic rebuild replaces an equivalent live set.
    function Read-SoakSnapshot {
        $soakRecords = [Activator]::CreateInstance($listType)
        $soakTarget = -1
        $soakRows = $readStrict.Invoke($db, @())
        $soakRecords = Convert-SnapshotRows $soakRows
        for ($recordIndex = 0; $recordIndex -lt $soakRecords.Count; $recordIndex++) {
            if ($soakRecords[$recordIndex].Id -eq 'r-00000') { $soakTarget = $recordIndex; break }
        }
        Assert-True ($soakTarget -ge 0) 'Soak corpus contains the applicable product'
        $buildArgs = [object[]]::new(2)
        $buildArgs[0] = 'sqlite-soak'
        $buildArgs[1] = $soakRecords
        return [pscustomobject]@{
            Snapshot = $buildSnapshot.Invoke($null, $buildArgs)
            Target = $soakTarget
        }
    }
    $soakState = Read-SoakSnapshot
    $warm = [GC]::GetTotalMemory($true)
    $process = [Diagnostics.Process]::GetCurrentProcess()
    $process.Refresh()
    $privateStart = $process.PrivateMemorySize64
    $handlesStart = $process.HandleCount
    $soak = [Diagnostics.Stopwatch]::StartNew()
    $window = [System.Collections.Generic.List[double]]::new()
    $nextReport = 10
    $count = 0
    $maxP95 = 0.0
    while ($soak.Elapsed.TotalSeconds -lt $SoakSeconds) {
        $timer.Restart()
        $matches = $recall.Invoke($null, [object[]]@('', $soakState.Snapshot, $query))
        Assert-True ($matches.Contains($soakState.Target)) 'Soak lost applicable product'
        $window.Add($timer.Elapsed.TotalMilliseconds)
        $count++
        if ($count % 250 -eq 0) {
            $db.SaveOneRecord((New-TestRow 'r-00000' 'committed' '12345678'))
            $soakState = Read-SoakSnapshot
        }
        if ($soak.Elapsed.TotalSeconds -ge $nextReport -or $soak.Elapsed.TotalSeconds -ge $SoakSeconds) {
            $ordered = @($window | Sort-Object)
            $windowP95 = $ordered[[int][Math]::Ceiling($ordered.Count * 0.95) - 1]
            $maxP95 = [Math]::Max($maxP95, $windowP95)
            $heap = [GC]::GetTotalMemory($true)
            $process.Refresh()
            Write-Host ("soak_seconds={0:N1}; recalls={1}; p95_ms={2:N2}; heap_delta={3}; private_bytes={4}; handles={5}" -f $soak.Elapsed.TotalSeconds,$count,$windowP95,($heap-$warm),$process.PrivateMemorySize64,$process.HandleCount)
            $window.Clear()
            $nextReport += 10
        }
    }
    $process.Refresh()
    $finalHeapDelta = [GC]::GetTotalMemory($true) - $warm
    Assert-True ($count -gt 0) 'Soak must exercise actual recall'
    Assert-True ($finalHeapDelta -lt 64MB) "Retained managed heap grew excessively: $finalHeapDelta"
    Assert-True (($process.HandleCount - $handlesStart) -lt 128) 'Process handle count grew excessively'
    Assert-True ($maxP95 -lt 50) "Product-scoped recall p95 exceeded 50ms: $maxP95"
    Write-Host ("SQLite soak passed: seconds={0:N1}; recalls={1}; max_p95_ms={2:N2}; heap_delta={3}; private_delta={4}; handles_delta={5}" -f $soak.Elapsed.TotalSeconds,$count,$maxP95,$finalHeapDelta,($process.PrivateMemorySize64-$privateStart),($process.HandleCount-$handlesStart))

    # Concurrent cold-start profile: four isolated shops each read, convert and
    # build their own 5k-record index in separate processes. Capture aggregate
    # peak working set/private bytes and normalized CPU utilization while all
    # shops are starting; each process also verifies its own product scope.
    $shopCount = 4
    $shopCorpusSize = 5001
    $shopProcesses = New-Object System.Collections.ArrayList
    $shopMetricsPaths = New-Object System.Collections.ArrayList
    $shopProducts = New-Object System.Collections.ArrayList
    for ($shop = 0; $shop -lt $shopCount; $shop++) {
        $shopDbPath = Join-Path $root ("shop-" + $shop + ".db")
        $shopProduct = [string](50000000 + $shop)
        $shopDb = Open-Db $shopDbPath
        $shopWrites = [System.Collections.Generic.List[object]]::new()
        for ($i = 0; $i -lt $shopCorpusSize; $i++) {
            $shopWrites.Add((New-TestRow ("shop-" + $shop + "-r-" + $i.ToString('D5')) 'shop scoped answer' $shopProduct))
        }
        $shopDb.SaveRecordsInTransaction($shopWrites)
        $metricsPath = Join-Path $root ("shop-" + $shop + ".metrics.json")
        $shopMetricsPaths.Add($metricsPath)
        $shopProducts.Add($shopProduct)
    }

    $multiShopTimer = [Diagnostics.Stopwatch]::StartNew()
    for ($shop = 0; $shop -lt $shopCount; $shop++) {
        $shopDbPath = Join-Path $root ("shop-" + $shop + ".db")
        $metricsPath = [string]$shopMetricsPaths[$shop]
        $shopKey = "startup-shop-" + $shop
        $shopProduct = [string]$shopProducts[$shop]
        $arguments = @(
            '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
            '-File', ('"' + $PSCommandPath + '"'),
            '-BotAssembly', ('"' + $BotAssembly + '"'),
            '-DbPath', ('"' + $shopDbPath + '"'),
            '-Mode', 'startup',
            '-CorpusSize', [string]$shopCorpusSize,
            '-ShopKey', $shopKey,
            '-ProductId', $shopProduct,
            '-MetricsPath', ('"' + $metricsPath + '"')
        )
        # Own the process handle and drain both streams while each child runs.
        $startInfo = New-Object System.Diagnostics.ProcessStartInfo
        $startInfo.FileName = $exe
        $startInfo.Arguments = $arguments -join ' '
        $startInfo.UseShellExecute = $false
        $startInfo.CreateNoWindow = $true
        $startInfo.RedirectStandardOutput = $true
        $startInfo.RedirectStandardError = $true
        $child = [System.Diagnostics.Process]::Start($startInfo)
        $shopProcesses.Add([pscustomobject]@{
            Process = $child
            Stdout = $child.StandardOutput.ReadToEndAsync()
            Stderr = $child.StandardError.ReadToEndAsync()
        }) | Out-Null
    }

    $peakAggregateWorkingSet = 0L
    $peakAggregatePrivate = 0L
    $peakCpuPercent = 0.0
    $lastCpuMs = 0.0
    $lastWallMs = 0.0
    do {
        $active = 0
        $aggregateWorkingSet = 0L
        $aggregatePrivate = 0L
        $aggregateCpuMs = 0.0
        foreach ($shopProcess in $shopProcesses) {
            $child = $shopProcess.Process
            if (!$child.HasExited) {
                $active++
                try {
                    $live = Get-Process -Id $child.Id -ErrorAction Stop
                    $aggregateWorkingSet += [long]$live.WorkingSet64
                    $aggregatePrivate += [long]$live.PrivateMemorySize64
                    $aggregateCpuMs += $live.TotalProcessorTime.TotalMilliseconds
                } catch { }
            }
        }
        $peakAggregateWorkingSet = [Math]::Max($peakAggregateWorkingSet, $aggregateWorkingSet)
        $peakAggregatePrivate = [Math]::Max($peakAggregatePrivate, $aggregatePrivate)
        $wallMs = $multiShopTimer.Elapsed.TotalMilliseconds
        if ($lastWallMs -gt 0 -and $wallMs -gt $lastWallMs) {
            $cpuPercent = 100.0 * ($aggregateCpuMs - $lastCpuMs) /
                (($wallMs - $lastWallMs) * [Math]::Max(1, [Environment]::ProcessorCount))
            $peakCpuPercent = [Math]::Max($peakCpuPercent, [Math]::Max(0.0, $cpuPercent))
        }
        $lastCpuMs = $aggregateCpuMs
        $lastWallMs = $wallMs
        if ($active -gt 0) { Start-Sleep -Milliseconds 100 }
    } while ($active -gt 0)

    for ($shop = 0; $shop -lt $shopProcesses.Count; $shop++) {
        $shopProcess = $shopProcesses[$shop]
        $child = $shopProcess.Process
        try {
            $child.WaitForExit()
            $exitCode = $child.ExitCode
            $stdout = $shopProcess.Stdout.GetAwaiter().GetResult()
            $stderr = $shopProcess.Stderr.GetAwaiter().GetResult()
            if ($exitCode -ne 0) {
                foreach ($output in @($stdout, $stderr)) {
                    $output -split '\r?\n' | Select-Object -Last 30 | ForEach-Object { Write-Host "[startup-shop-${shop}] $_" }
                }
            }
            Assert-True ($exitCode -eq 0) "Concurrent shop startup child $($child.Id) failed with exit code $exitCode"
        } finally {
            $child.Dispose()
        }
    }
    $multiShopTimer.Stop()
    $shopMetrics = @()
    foreach ($metricsPath in $shopMetricsPaths) {
        Assert-True (Test-Path -LiteralPath $metricsPath) "Missing concurrent shop metrics: $metricsPath"
        $shopMetrics += (Get-Content -LiteralPath $metricsPath -Raw | ConvertFrom-Json)
    }
    foreach ($metric in $shopMetrics) {
        Write-Host ("Shop startup detail: shop={0}; open_ms={1}; read_ms={2}; convert_ms={3}; build_ms={4}; parse_ms={5}; recall_ms={6}; scope_ms={7}; validation_ms={8}; total_ms={9}; cpu_ms={10}" -f $metric.shop,$metric.open_ms,$metric.read_ms,$metric.convert_ms,$metric.build_ms,$metric.parse_ms,$metric.recall_ms,$metric.scope_ms,$metric.validation_ms,$metric.total_ms,$metric.cpu_ms)
    }
    Assert-True ($shopMetrics.Count -eq $shopCount) 'All concurrent shops must report startup metrics'
    Assert-True (($shopMetrics | Measure-Object -Property records -Sum).Sum -eq ($shopCount * $shopCorpusSize)) 'Concurrent shop corpus counts must remain isolated and complete'
    Assert-True (($shopMetrics | Select-Object -ExpandProperty shop -Unique).Count -eq $shopCount) 'Concurrent shop snapshots must retain unique shop identities'
    Assert-True ($peakAggregateWorkingSet -gt 0 -and $peakAggregatePrivate -gt 0) 'Concurrent startup must capture aggregate memory peaks'
    $aggregateCpuMs = ($shopMetrics | Measure-Object -Property cpu_ms -Sum).Sum
    $maxShopBuildMs = ($shopMetrics | Measure-Object -Property build_ms -Maximum).Maximum
    $maxShopTotalMs = ($shopMetrics | Measure-Object -Property total_ms -Maximum).Maximum
    $harnessWallMs = $multiShopTimer.Elapsed.TotalMilliseconds
    # Wall time includes four PowerShell host/assembly launches. The per-child
    # total_ms is the product-path metric (DB open + read + convert + build + recall).
    $orchestrationOverheadMs = [Math]::Max(0.0, $harnessWallMs - $maxShopTotalMs)
    Assert-True ($maxShopTotalMs -lt 8000) "A 5k-record shop cold startup exceeded 8s: $maxShopTotalMs"
    Assert-True ($maxShopBuildMs -lt 5000) "A 5k-record shop index build exceeded 5s: $maxShopBuildMs"
    Assert-True ($peakAggregateWorkingSet -lt 2GB) "Concurrent shop startup working set exceeded 2GB: $peakAggregateWorkingSet"
    Assert-True ($peakAggregatePrivate -lt 2GB) "Concurrent shop startup private bytes exceeded 2GB: $peakAggregatePrivate"
    Write-Host ("Multi-shop isolated-process stress passed: shops={0}; records={1}; harness_wall_ms={2:N1}; max_shop_total_ms={3:N1}; max_shop_build_ms={4:N1}; orchestration_overhead_ms={5:N1}; peak_aggregate_working_set_bytes={6}; peak_aggregate_private_bytes={7}; peak_cpu_utilization_percent={8:N1}; aggregate_cpu_ms={9:N1}" -f $shopCount,($shopCount*$shopCorpusSize),$harnessWallMs,$maxShopTotalMs,$maxShopBuildMs,$orchestrationOverheadMs,$peakAggregateWorkingSet,$peakAggregatePrivate,$peakCpuPercent,$aggregateCpuMs)
} finally {
    # SQLiteHelper reaps idle native handles process-wide. This root is isolated
    # test data, so remove only this test-owned directory and never live shop data.
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
# Expected abnormal child exits are consumed by assertions above; do not leak
# their exit status to the GitHub Actions PowerShell wrapper.
exit 0
