param(
    [ValidateSet('parent','child','crash-after-commit')][string]$Mode = 'parent',
    [string]$StatePath = '',
    [string]$OrderId = '',
    [string]$BotAssembly = 'src\Bot\bin\x64\Release\Bot.exe'
)
$ErrorActionPreference = 'Stop'
$BotAssembly = (Resolve-Path -LiteralPath $BotAssembly).Path
$bot = [Reflection.Assembly]::LoadFrom($BotAssembly)
$stateType = $bot.GetType('Bot.ChromeNs.CrossProcessAtomicStateFile', $true)
$flags = [Reflection.BindingFlags]'Public,NonPublic,Static'
$acquire = $stateType.GetMethod('Acquire', $flags)
$read = $stateType.GetMethod('ReadAllTextShared', $flags)
$write = $stateType.GetMethod('WriteAllTextAtomic', $flags)
if ($null -eq $acquire -or $null -eq $read -or $null -eq $write) {
    throw 'Cross-process atomic state-file methods are missing from the compiled Bot assembly.'
}

if ($Mode -ne 'parent') {
    if ([string]::IsNullOrWhiteSpace($StatePath) -or [string]::IsNullOrWhiteSpace($OrderId)) {
        throw 'Child process requires StatePath and OrderId.'
    }
    $lease = $acquire.Invoke($null, [object[]]@($StatePath, 'AutoDeliveryConfirmationLedger', 10000))
    if ($null -eq $lease -or !$lease.Acquired) { exit 3 }
    try {
        $readArgs = [object[]]::new(4)
        $readArgs[0] = $StatePath
        $readArgs[1] = 3
        $readArgs[2] = 30
        $readArgs[3] = ''
        $raw = [string]$read.Invoke($null, $readArgs)
        if (-not [string]::IsNullOrWhiteSpace([string]$readArgs[3])) {
            throw 'Unable to read durable confirmation barriers.'
        }
        if ([string]::IsNullOrWhiteSpace($raw)) {
            $document = [pscustomobject]@{ Schema = 1; Records = @() }
        } else {
            $document = ConvertFrom-Json -InputObject $raw -ErrorAction Stop
            if ($null -eq $document -or [int]$document.Schema -ne 1 -or $null -eq $document.Records) {
                throw 'Durable confirmation barrier document is invalid.'
            }
        }
        $records = @($document.Records | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) })
        if ($records -contains $OrderId) { exit 10 }
        $records += $OrderId
        $payload = [pscustomobject]@{ Schema = 1; Records = @($records | Sort-Object -Unique) } |
            ConvertTo-Json -Depth 5
        $writeArgs = [object[]]::new(6)
        $writeArgs[0] = $StatePath
        $writeArgs[1] = $payload
        $writeArgs[2] = 3
        $writeArgs[3] = 50
        $writeArgs[4] = ''
        $writeArgs[5] = $null
        $saved = [bool]$write.Invoke($null, $writeArgs)
        if (!$saved -or -not [string]::IsNullOrWhiteSpace([string]$writeArgs[4])) {
            throw 'Atomic confirmation barrier write failed.'
        }
        if ($Mode -eq 'crash-after-commit') {
            # Simulate a process dying after its durable at-most-once intent is
            # committed but before it can acknowledge the outcome to its caller.
            Stop-Process -Id $PID -Force
            exit 97
        }
        exit 0
    }
    finally {
        $lease.Dispose()
    }
}

$scriptPath = (Resolve-Path -LiteralPath $MyInvocation.MyCommand.Path).Path
$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('qnbot-delivery-cross-process-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
$statePath = Join-Path $tempRoot 'virtual-goods-auto-delivery-confirmation-ledger.json'
function Start-BarrierChild {
    param([string]$ChildMode, [string]$ChildOrderId)
    $arguments = @(
        '-NoProfile',
        '-NonInteractive',
        '-ExecutionPolicy Bypass',
        ('-File "' + $scriptPath + '"'),
        ('-Mode ' + $ChildMode),
        ('-StatePath "' + $statePath + '"'),
        ('-OrderId "' + $ChildOrderId + '"'),
        ('-BotAssembly "' + $BotAssembly + '"')
    ) -join ' '
    return Start-Process -FilePath 'powershell.exe' -ArgumentList $arguments -PassThru -NoNewWindow
}
try {
    # Each child is a separate PowerShell/.NET process. Concurrent read/modify/write
    # must preserve every barrier; a process-local lock would lose updates here.
    $children = @()
    for ($i = 0; $i -lt 16; $i++) {
        $children += Start-BarrierChild -ChildMode 'child' -ChildOrderId ('order-' + $i.ToString('D2'))
    }
    foreach ($child in $children) {
        $child.WaitForExit()
        if ($child.ExitCode -ne 0) { throw ('Concurrent barrier writer failed: exitCode=' + $child.ExitCode) }
    }
    $state = ConvertFrom-Json -InputObject ([System.IO.File]::ReadAllText($statePath))
    $records = @($state.Records)
    if ($records.Count -ne 16 -or @($records | Select-Object -Unique).Count -ne 16) {
        throw ('Cross-process updates lost or duplicated barriers: count=' + $records.Count)
    }

    # Commit an uncertain order, terminate the writer before acknowledgement, then
    # restart. The old barrier must survive and a repeated attempt must be rejected.
    $crash = Start-BarrierChild -ChildMode 'crash-after-commit' -ChildOrderId 'uncertain-order'
    $crash.WaitForExit()
    if ($crash.ExitCode -eq 0) { throw 'Crash injection unexpectedly exited normally.' }
    $afterCrash = ConvertFrom-Json -InputObject ([System.IO.File]::ReadAllText($statePath))
    if (@($afterCrash.Records) -notcontains 'uncertain-order') {
        throw 'Committed uncertain confirmation barrier did not survive process termination.'
    }

    $duplicate = Start-BarrierChild -ChildMode 'child' -ChildOrderId 'uncertain-order'
    $duplicate.WaitForExit()
    if ($duplicate.ExitCode -ne 10) {
        throw ('Restarted process did not reject a duplicate uncertain order barrier: exitCode=' + $duplicate.ExitCode)
    }

    # The crash abandoned the named mutex. A fresh process must recover it and commit
    # a different order without truncating any previously persisted barriers.
    $afterRestart = Start-BarrierChild -ChildMode 'child' -ChildOrderId 'after-restart-order'
    $afterRestart.WaitForExit()
    if ($afterRestart.ExitCode -ne 0) {
        throw ('Restarted process could not recover the abandoned cross-process mutex: exitCode=' + $afterRestart.ExitCode)
    }
    $finalState = ConvertFrom-Json -InputObject ([System.IO.File]::ReadAllText($statePath))
    $finalRecords = @($finalState.Records)
    foreach ($expected in @('uncertain-order','after-restart-order')) {
        if ($finalRecords -notcontains $expected) { throw ('Restart recovery lost barrier: ' + $expected) }
    }
    if ($finalRecords.Count -ne 18 -or @($finalRecords | Select-Object -Unique).Count -ne 18) {
        throw ('Unexpected final confirmation barrier count: ' + $finalRecords.Count)
    }
    Write-Host 'Auto-delivery cross-process barrier, crash-after-commit, duplicate rejection and restart recovery passed.'
}
finally {
    Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
}
