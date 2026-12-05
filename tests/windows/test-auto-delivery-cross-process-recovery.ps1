param(
    [ValidateSet('parent','child','crash-after-commit','duplicate')][string]$Mode = 'parent',
    [string]$ShopKey = '',
    [string]$Seller = '',
    [string]$OrderId = '',
    [string]$StatusFile = '',
    [string]$BotAssembly = 'src\Bot\bin\x64\Release\Bot.exe'
)
$ErrorActionPreference = 'Stop'
$BotAssembly = (Resolve-Path -LiteralPath $BotAssembly).Path
$bin = Split-Path $BotAssembly
$env:PATH = "$bin;$(Join-Path (Get-Location) 'src\Bin');$env:PATH"
$bot = [Reflection.Assembly]::LoadFrom($BotAssembly)
$ledgerType = $bot.GetType('Bot.ChromeNs.AutoDeliveryConfirmationLedger', $true)
$flags = [Reflection.BindingFlags]'Public,NonPublic,Static'
$initialize = $ledgerType.GetMethod('Initialize', $flags)
$tryRecord = $ledgerType.GetMethod('TryRecordIntent', $flags)
$tryGet = $ledgerType.GetMethod('TryGetIntent', $flags)
$markResolved = $ledgerType.GetMethod('MarkResolved', $flags)
$isSafeOrderId = $ledgerType.GetMethod('IsSafeOrderId', $flags)
$statePathMethod = $ledgerType.GetMethod('StatePath', [Reflection.BindingFlags]'NonPublic,Static')
$crossProcessType = $bot.GetType('Bot.ChromeNs.CrossProcessAtomicStateFile', $true)
$acquireCrossProcessLease = $crossProcessType.GetMethod('Acquire', $flags)
if ($null -eq $initialize -or $null -eq $tryRecord -or $null -eq $tryGet -or $null -eq $markResolved -or $null -eq $isSafeOrderId -or $null -eq $statePathMethod -or $null -eq $acquireCrossProcessLease) {
    throw 'AutoDeliveryConfirmationLedger runtime methods are missing from the compiled Bot assembly.'
}

if ($Mode -ne 'parent') {
    try {
        if ([string]::IsNullOrWhiteSpace($StatusFile)) {
            throw 'Ledger child requires a status-file path.'
        }
        $safeOrderId = [bool]$isSafeOrderId.Invoke($null, [object[]]@($OrderId))
        if ([string]::IsNullOrWhiteSpace($ShopKey) -or [string]::IsNullOrWhiteSpace($Seller) -or !$safeOrderId) {
            throw 'Ledger child requires ShopKey, Seller and a safe numeric order ID.'
        }
        $initialize.Invoke($null, [object[]]@()) | Out-Null
        $created = [bool]$tryRecord.Invoke($null, [object[]]@($ShopKey, $Seller, $OrderId, [DateTime]::Now))
        if ($Mode -eq 'crash-after-commit') {
            if (!$created) { throw 'The first durable confirmation intent was not committed.' }
            # Reacquire the production ledger mutex after its atomic commit, then terminate
            # without disposing the lease. The OS must mark this exact mutex abandoned.
            $statePath = [string]$statePathMethod.Invoke($null, [object[]]@())
            $abandonedLease = $acquireCrossProcessLease.Invoke(
                $null, [object[]]@($statePath, 'AutoDeliveryConfirmationLedger', 10000))
            if ($null -eq $abandonedLease -or !$abandonedLease.Acquired) {
                throw 'Unable to acquire the production ledger mutex for crash injection.'
            }
            Stop-Process -Id $PID -Force
            exit 97
        }
        if ($Mode -eq 'duplicate') {
            if ($created) {
                [IO.File]::WriteAllText($StatusFile, 'exit=0')
                exit 0
            }
            $readArgs = [object[]]@($ShopKey, $Seller, $OrderId, $false)
            $readable = [bool]$tryGet.Invoke($null, $readArgs)
            if ($readable -and [bool]$readArgs[3]) {
                [IO.File]::WriteAllText($StatusFile, 'exit=10')
                exit 10
            }
            throw 'Duplicate intent was rejected without a readable durable barrier.'
        }
        if (!$created) { throw 'A fresh cross-process confirmation intent was not committed.' }
        [IO.File]::WriteAllText($StatusFile, 'exit=0')
        exit 0
    }
    catch {
        if (-not [string]::IsNullOrWhiteSpace($StatusFile)) {
            try { [IO.File]::WriteAllText($StatusFile, ('error=' + $_.Exception.ToString())) } catch { }
        }
        [Console]::Error.WriteLine($_.Exception.ToString())
        exit 1
    }
}

# Isolate the actual production ledger under the CI runner's LocalApplicationData.
# Preserve and restore every file this ledger may migrate or mutate.
$dataRoot = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'QianniuAiBot\data'
New-Item -ItemType Directory -Path $dataRoot -Force | Out-Null
$ledgerPath = Join-Path $dataRoot 'virtual-goods-auto-delivery-confirmation-ledger.json'
$ledgerMarkerPath = $ledgerPath + '.initialized'
$queuePath = Join-Path $dataRoot 'virtual-goods-auto-delivery-queue.json'
$queueMarkerPath = $queuePath + '.initialized'
$managedPaths = @($ledgerPath, $ledgerMarkerPath, $queuePath, $queueMarkerPath)
$backups = @{}
foreach ($managedPath in $managedPaths) {
    if ([IO.File]::Exists($managedPath)) {
        $backups[$managedPath] = [IO.File]::ReadAllBytes($managedPath)
    } else {
        $backups[$managedPath] = $null
    }
    Remove-Item -LiteralPath $managedPath -Force -ErrorAction SilentlyContinue
}

$scriptPath = (Resolve-Path -LiteralPath $MyInvocation.MyCommand.Path).Path
$shopKey = 'qn_' + [Guid]::NewGuid().ToString('N').Substring(0,12).ToLowerInvariant()
$seller = 'delivery-recovery-' + [Guid]::NewGuid().ToString('N').Substring(0,8)
$children = [System.Collections.Generic.List[System.Diagnostics.Process]]::new()
$childLogs = @{}
$childLogRoot = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-auto-delivery-ledger-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $childLogRoot -Force | Out-Null
function Get-LedgerChildDiagnostics([System.Diagnostics.Process]$process) {
    if ($null -eq $process) { return 'process object is null' }
    $process.Refresh()
    $paths = $childLogs[$process.Id]
    $stdout = ''
    $stderr = ''
    $status = '<missing>'
    if ($null -ne $paths) {
        if ([IO.File]::Exists($paths.StdOut)) { $stdout = [IO.File]::ReadAllText($paths.StdOut) }
        if ([IO.File]::Exists($paths.StdErr)) { $stderr = [IO.File]::ReadAllText($paths.StdErr) }
        if ([IO.File]::Exists($paths.Status)) { $status = [IO.File]::ReadAllText($paths.Status) }
    }
    $exitCode = '<unavailable>'
    if ($process.HasExited) { try { $exitCode = [string]$process.ExitCode } catch { } }
    return ('pid=' + $process.Id + '; hasExited=' + $process.HasExited + '; exitCode=' + $exitCode + '; status=' + $status + '; stdout=' + $stdout + '; stderr=' + $stderr)
}
function Wait-LedgerChild([System.Diagnostics.Process]$process, [string]$purpose) {
    if ($null -eq $process) { throw ($purpose + ': child process was not created.') }
    if (-not $process.WaitForExit(60000)) {
        try { Stop-Process -Id $process.Id -Force } catch { }
        throw ($purpose + ': child process timed out after 60 seconds; ' + (Get-LedgerChildDiagnostics $process))
    }
    $process.Refresh()
    if (-not $process.HasExited) {
        throw ($purpose + ': WaitForExit returned but child is still running; ' + (Get-LedgerChildDiagnostics $process))
    }
}
function Quote-ProcessArgument([string]$value) {
    return ([string][char]34 + $value + [string][char]34)
}
function Start-LedgerChild {
    param([string]$ChildMode, [string]$ChildOrderId)
    $stdoutPath = Join-Path $childLogRoot ($ChildMode + '-' + $ChildOrderId + '.stdout.log')
    $stderrPath = Join-Path $childLogRoot ($ChildMode + '-' + $ChildOrderId + '.stderr.log')
    $statusPath = Join-Path $childLogRoot ($ChildMode + '-' + $ChildOrderId + '.status')
    $arguments = @(
        '-NoProfile','-NonInteractive','-ExecutionPolicy Bypass',
        ('-File ' + (Quote-ProcessArgument $scriptPath)),
        ('-Mode ' + $ChildMode),
        ('-ShopKey ' + (Quote-ProcessArgument $shopKey)),
        ('-Seller ' + (Quote-ProcessArgument $seller)),
        ('-OrderId ' + (Quote-ProcessArgument $ChildOrderId)),
        ('-StatusFile ' + (Quote-ProcessArgument $statusPath)),
        ('-BotAssembly ' + (Quote-ProcessArgument $BotAssembly))
    ) -join ' '
    $process = Start-Process -FilePath 'powershell.exe' -ArgumentList $arguments -PassThru -NoNewWindow -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath
    $children.Add($process)
    $childLogs[$process.Id] = [pscustomobject]@{ StdOut = $stdoutPath; StdErr = $stderrPath; Status = $statusPath }
    return $process
}
function Read-LedgerIntent([string]$targetOrderId) {
    $readArgs = [object[]]@($shopKey, $seller, $targetOrderId, $false)
    $readable = [bool]$tryGet.Invoke($null, $readArgs)
    if (!$readable) { throw ('Unable to read durable confirmation intent: ' + $targetOrderId) }
    return [bool]$readArgs[3]
}
try {
    $initialize.Invoke($null, [object[]]@()) | Out-Null

    # Eight independent PowerShell processes concurrently write through the real
    # AutoDeliveryConfirmationLedger API. A process-local lock cannot pass this test.
    $normalOrders = @()
    $writers = @()
    for ($i = 0; $i -lt 8; $i++) {
        $orderId = (1000000000000000L + $i).ToString()
        $normalOrders += $orderId
        $writers += Start-LedgerChild -ChildMode 'child' -ChildOrderId $orderId
    }
    foreach ($writer in $writers) {
        Wait-LedgerChild -process $writer -purpose 'Concurrent ledger writer'
        $writerStatus = [IO.File]::ReadAllText($childLogs[$writer.Id].Status).Trim()
        if ($writerStatus -ne 'exit=0') {
            throw ('Concurrent ledger writer failed: ' + (Get-LedgerChildDiagnostics $writer))
        }
    }
    foreach ($orderId in $normalOrders) {
        if (-not (Read-LedgerIntent $orderId)) {
            throw ('Cross-process ledger lost a committed order intent: ' + $orderId)
        }
    }

    # Repeat three full process-crash/restart cycles. Each crash happens after the
    # irreversible intent is committed but before the caller can learn the outcome.
    $uncertainOrders = @()
    $restartOrders = @()
    for ($cycle = 0; $cycle -lt 3; $cycle++) {
        $uncertainOrder = (2000000000000000L + $cycle).ToString()
        $uncertainOrders += $uncertainOrder
        $crash = Start-LedgerChild -ChildMode 'crash-after-commit' -ChildOrderId $uncertainOrder
        Wait-LedgerChild -process $crash -purpose 'Crash-injection child'
        $crashStderr = ''
        if ([IO.File]::Exists($childLogs[$crash.Id].StdErr)) {
            $crashStderr = [IO.File]::ReadAllText($childLogs[$crash.Id].StdErr)
        }
        if ([IO.File]::Exists($childLogs[$crash.Id].Status) -or -not [string]::IsNullOrWhiteSpace($crashStderr)) {
            throw ('Crash injection did not terminate abruptly: ' + (Get-LedgerChildDiagnostics $crash))
        }
        # The first process to touch the ledger after the crash is a fresh child.
        # Its TryRecordIntent call must recover the abandoned mutex and deny replay.
        $duplicate = Start-LedgerChild -ChildMode 'duplicate' -ChildOrderId $uncertainOrder
        Wait-LedgerChild -process $duplicate -purpose 'Duplicate-intent recovery child'
        $duplicateStatus = [IO.File]::ReadAllText($childLogs[$duplicate.Id].Status).Trim()
        if ($duplicateStatus -ne 'exit=10') {
            throw ('Restarted process did not recover the abandoned mutex and reject a duplicate uncertain intent: ' + (Get-LedgerChildDiagnostics $duplicate))
        }

        if (-not (Read-LedgerIntent $uncertainOrder)) {
            throw ('Committed uncertain confirmation intent did not survive process termination: ' + $uncertainOrder)
        }
        $document = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($ledgerPath))
        $record = @($document.Records | Where-Object { $_.OrderId -eq $uncertainOrder -and $_.ShopKey -eq $shopKey -and $_.Seller -eq $seller }) | Select-Object -First 1
        if ($null -eq $record -or $record.Resolution -ne 'intent_persisted' -or $null -ne $record.ResolvedAt) {
            throw ('Uncertain order must remain unresolved and at-most-once after restart: ' + $uncertainOrder)
        }

        $restartOrder = (3000000000000000L + $cycle).ToString()
        $restartOrders += $restartOrder
        $afterRestart = Start-LedgerChild -ChildMode 'child' -ChildOrderId $restartOrder
        Wait-LedgerChild -process $afterRestart -purpose 'Post-restart ledger writer'
        $restartStatus = [IO.File]::ReadAllText($childLogs[$afterRestart.Id].Status).Trim()
        if ($restartStatus -ne 'exit=0') {
            throw ('Fresh process could not recover the abandoned mutex and commit a new order: ' + (Get-LedgerChildDiagnostics $afterRestart))
        }
        if (-not (Read-LedgerIntent $restartOrder)) {
            throw ('Post-restart order intent was not readable: ' + $restartOrder)
        }
    }

    # A resolved barrier remains a permanent duplicate-confirmation denial until its
    # retention policy expires; a resolved UI result never authorizes a second click.
    $resolvedOrder = $normalOrders[0]
    if (-not [bool]$markResolved.Invoke($null, [object[]]@($shopKey, $seller, $resolvedOrder, 'completed'))) {
        throw 'Unable to persist the completed confirmation resolution.'
    }
    $resolvedDuplicate = Start-LedgerChild -ChildMode 'duplicate' -ChildOrderId $resolvedOrder
    Wait-LedgerChild -process $resolvedDuplicate -purpose 'Resolved duplicate-intent child'
    $resolvedStatus = [IO.File]::ReadAllText($childLogs[$resolvedDuplicate.Id].Status).Trim()
    if ($resolvedStatus -ne 'exit=10') {
        throw ('Resolved order was not protected against a duplicate confirmation: ' + (Get-LedgerChildDiagnostics $resolvedDuplicate))
    }

    $finalDocument = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($ledgerPath))
    $finalRecords = @($finalDocument.Records | Where-Object { $_.ShopKey -eq $shopKey -and $_.Seller -eq $seller })
    $expectedCount = 8 + 3 + 3
    if ($finalRecords.Count -ne $expectedCount -or @($finalRecords.Key | Select-Object -Unique).Count -ne $expectedCount) {
        throw ('Unexpected final ledger record count or duplicate keys: count=' + $finalRecords.Count)
    }
    Write-Host 'Auto-delivery production ledger passed: concurrent processes=8; uncertain crash/restart cycles=3; duplicate intents denied after restart and resolution.'
}
finally {
    foreach ($child in $children) {
        if ($null -ne $child -and -not $child.HasExited) {
            try { Stop-Process -Id $child.Id -Force } catch { }
            try { $child.WaitForExit() } catch { }
        }
    }
    if ([IO.Directory]::Exists($childLogRoot)) {
        Write-Host ('Auto-delivery child diagnostics: ' + $childLogRoot)
    }
    foreach ($managedPath in $managedPaths) {
        if ($null -ne $backups[$managedPath]) {
            [IO.File]::WriteAllBytes($managedPath, [byte[]]$backups[$managedPath])
        } else {
            Remove-Item -LiteralPath $managedPath -Force -ErrorAction SilentlyContinue
        }
    }
}
