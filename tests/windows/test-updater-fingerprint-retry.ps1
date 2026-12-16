param(
    [Parameter(Mandatory = $true)]
    [string]$UpdaterPath
)

$ErrorActionPreference = 'Stop'
$source = Get-Content -LiteralPath $UpdaterPath -Raw

$copyStart = $source.IndexOf('function Copy-FileWithRetry', [StringComparison]::Ordinal)
$copyEnd = $source.IndexOf('function Get-FileSha256WithRetry', $copyStart, [StringComparison]::Ordinal)
if ($copyStart -lt 0 -or $copyEnd -le $copyStart) {
    throw 'Could not isolate updater copy helpers from the updater source.'
}
Invoke-Expression -Command $source.Substring($copyStart, $copyEnd - $copyStart)

$hashStart = $source.IndexOf('function Get-FileSha256WithRetry', [StringComparison]::Ordinal)
$hashEnd = $source.IndexOf('function Get-DirectoryFingerprint', $hashStart, [StringComparison]::Ordinal)
if ($hashStart -lt 0 -or $hashEnd -le $hashStart) {
    throw 'Could not isolate Get-FileSha256WithRetry from the updater source.'
}
Invoke-Expression -Command $source.Substring($hashStart, $hashEnd - $hashStart)

function Wait-ForLockMarker([string]$MarkerPath, $Job) {
    $deadline = (Get-Date).AddSeconds(15)
    while (-not (Test-Path -LiteralPath $MarkerPath -PathType Leaf) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 50
    }
    if (-not (Test-Path -LiteralPath $MarkerPath -PathType Leaf)) {
        throw 'The test process did not acquire the exclusive file lock.'
    }
}

function Start-ExclusiveFileLockJob([string]$TargetPath, [string]$MarkerPath, [int]$HoldMilliseconds) {
    return Start-Job -ArgumentList $TargetPath, $MarkerPath, $HoldMilliseconds -ScriptBlock {
        param([string]$Path, [string]$Marker, [int]$HoldMs)
        $stream = [System.IO.File]::Open(
            $Path,
            [System.IO.FileMode]::Open,
            [System.IO.FileAccess]::ReadWrite,
            [System.IO.FileShare]::None)
        try {
            [System.IO.File]::WriteAllText($Marker, 'locked')
            Start-Sleep -Milliseconds $HoldMs
        }
        finally {
            $stream.Dispose()
        }
    }
}

function Complete-LockJob($Job) {
    $waited = Wait-Job -Job $Job -Timeout 15
    if ($null -eq $waited -or $Job.State -ne 'Completed') {
        throw 'The exclusive-lock test process did not finish.'
    }
    Receive-Job -Job $Job -ErrorAction Stop | Out-Null
}

$root = Join-Path $env:TEMP ('qnbot-updater-copy-retry-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root -Force | Out-Null
$jobs = @()
try {
    # Exercise the exact recursive directory-copy path used by package installation.
    $sourceRoot = Join-Path $root 'source'
    $destinationRoot = Join-Path $root 'destination'
    $nested = Join-Path $sourceRoot 'nested'
    New-Item -ItemType Directory -Path $nested -Force | Out-Null
    $sourceFile = Join-Path $nested 'SuperSocket.ProtoBase.dll'
    $sourceMarker = $sourceFile + '.locked'
    [System.IO.File]::WriteAllText($sourceFile, 'qnbot updater locked source copy regression')

    $sourceJob = Start-ExclusiveFileLockJob -TargetPath $sourceFile -MarkerPath $sourceMarker -HoldMilliseconds 1400
    $jobs += $sourceJob
    Wait-ForLockMarker -MarkerPath $sourceMarker -Job $sourceJob

    $copyTimer = [System.Diagnostics.Stopwatch]::StartNew()
    Copy-DirectoryContents -Source $sourceRoot -Destination $destinationRoot
    $copyTimer.Stop()
    Complete-LockJob -Job $sourceJob

    $copiedFile = Join-Path $destinationRoot 'nested\SuperSocket.ProtoBase.dll'
    if (-not (Test-Path -LiteralPath $copiedFile -PathType Leaf)) {
        throw 'Recursive updater copy did not create the nested destination file.'
    }
    if ([System.IO.File]::ReadAllText($copiedFile) -ne 'qnbot updater locked source copy regression') {
        throw 'Recursive updater copy produced incorrect file contents.'
    }
    if ($copyTimer.ElapsedMilliseconds -lt 500) {
        throw "Recursive updater copy did not wait for the exclusive source lock. elapsedMs=$($copyTimer.ElapsedMilliseconds)"
    }

    # Also cover a locked existing destination, which is the other common Windows
    # sharing-violation path when replacing a DLL in an installation directory.
    $source2 = Join-Path $root 'replacement-source.bin'
    $destination2 = Join-Path $root 'replacement-destination.bin'
    $destinationMarker = $destination2 + '.locked'
    [System.IO.File]::WriteAllText($source2, 'replacement source contents')
    [System.IO.File]::WriteAllText($destination2, 'old destination contents')

    $destinationJob = Start-ExclusiveFileLockJob -TargetPath $destination2 -MarkerPath $destinationMarker -HoldMilliseconds 1400
    $jobs += $destinationJob
    Wait-ForLockMarker -MarkerPath $destinationMarker -Job $destinationJob

    $destinationTimer = [System.Diagnostics.Stopwatch]::StartNew()
    Copy-FileWithRetry -SourceFile $source2 -DestinationFile $destination2 -MaxAttempts 10
    $destinationTimer.Stop()
    Complete-LockJob -Job $destinationJob

    if ([System.IO.File]::ReadAllText($destination2) -ne 'replacement source contents') {
        throw 'Updater copy retry did not replace the locked destination file.'
    }
    if ($destinationTimer.ElapsedMilliseconds -lt 500) {
        throw "Updater copy retry did not wait for the exclusive destination lock. elapsedMs=$($destinationTimer.ElapsedMilliseconds)"
    }

    # Retain the fingerprint regression so the original backup-read fix stays covered.
    $hashFile = Join-Path $root 'locked-during-scan.bin'
    $hashMarker = $hashFile + '.locked'
    [System.IO.File]::WriteAllText($hashFile, 'qnbot updater transient lock fingerprint regression')
    $hashJob = Start-ExclusiveFileLockJob -TargetPath $hashFile -MarkerPath $hashMarker -HoldMilliseconds 1400
    $jobs += $hashJob
    Wait-ForLockMarker -MarkerPath $hashMarker -Job $hashJob

    $hashTimer = [System.Diagnostics.Stopwatch]::StartNew()
    $actual = Get-FileSha256WithRetry -Path $hashFile -MaxAttempts 10
    $hashTimer.Stop()
    Complete-LockJob -Job $hashJob

    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $expectedBytes = $sha.ComputeHash([System.IO.File]::ReadAllBytes($hashFile))
        $expected = ([BitConverter]::ToString($expectedBytes)).Replace('-', '').ToUpperInvariant()
    }
    finally {
        $sha.Dispose()
    }
    if (-not [string]::Equals($actual, $expected, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Retry helper returned the wrong SHA-256. expected=$expected actual=$actual"
    }
    if ($hashTimer.ElapsedMilliseconds -lt 500) {
        throw "Fingerprint retry did not wait for the exclusive lock. elapsedMs=$($hashTimer.ElapsedMilliseconds)"
    }

    Write-Output ("PASS: recursive copy, locked source, locked destination and SHA-256 retries verified; sourceMs=" + $copyTimer.ElapsedMilliseconds + "; destinationMs=" + $destinationTimer.ElapsedMilliseconds + "; hashMs=" + $hashTimer.ElapsedMilliseconds)
}
finally {
    foreach ($job in $jobs) {
        try { Stop-Job -Job $job -ErrorAction SilentlyContinue | Out-Null } catch { }
        try { Remove-Job -Job $job -Force -ErrorAction SilentlyContinue | Out-Null } catch { }
    }
    if (Test-Path -LiteralPath $root) {
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    }
}
