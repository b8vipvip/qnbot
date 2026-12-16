param(
    [Parameter(Mandatory = $true)]
    [string]$UpdaterPath
)

$ErrorActionPreference = 'Stop'
$source = Get-Content -LiteralPath $UpdaterPath -Raw
$startMarker = 'function Get-FileSha256WithRetry'
$endMarker = 'function Get-DirectoryFingerprint'
$start = $source.IndexOf($startMarker, [StringComparison]::Ordinal)
$end = $source.IndexOf($endMarker, $start, [StringComparison]::Ordinal)
if ($start -lt 0 -or $end -le $start) {
    throw 'Could not isolate Get-FileSha256WithRetry from the updater source.'
}
$functionText = $source.Substring($start, $end - $start)
Invoke-Expression -Command $functionText

$root = Join-Path $env:TEMP ('qnbot-updater-hash-retry-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root -Force | Out-Null
$file = Join-Path $root 'locked-during-scan.bin'
$marker = $file + '.locked'
[System.IO.File]::WriteAllText($file, 'qnbot updater transient lock regression')

$job = $null
try {
    $job = Start-Job -ArgumentList $file, $marker -ScriptBlock {
        param([string]$TargetPath, [string]$MarkerPath)
        $stream = [System.IO.File]::Open(
            $TargetPath,
            [System.IO.FileMode]::Open,
            [System.IO.FileAccess]::ReadWrite,
            [System.IO.FileShare]::None)
        try {
            [System.IO.File]::WriteAllText($MarkerPath, 'locked')
            Start-Sleep -Milliseconds 1400
        }
        finally {
            $stream.Dispose()
        }
    }

    $lockDeadline = (Get-Date).AddSeconds(15)
    while (-not (Test-Path -LiteralPath $marker -PathType Leaf) -and (Get-Date) -lt $lockDeadline) {
        Start-Sleep -Milliseconds 50
    }
    if (-not (Test-Path -LiteralPath $marker -PathType Leaf)) {
        throw 'The test process did not acquire the exclusive file lock.'
    }

    $timer = [System.Diagnostics.Stopwatch]::StartNew()
    $actual = Get-FileSha256WithRetry -Path $file -MaxAttempts 10
    $timer.Stop()

    $waited = Wait-Job -Job $job -Timeout 10
    if ($null -eq $waited -or $job.State -ne 'Completed') {
        throw 'The exclusive-lock test process did not finish.'
    }
    Receive-Job -Job $job -ErrorAction Stop | Out-Null

    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $expectedBytes = $sha.ComputeHash([System.IO.File]::ReadAllBytes($file))
        $expected = ([BitConverter]::ToString($expectedBytes)).Replace('-', '').ToUpperInvariant()
    }
    finally {
        $sha.Dispose()
    }

    if (-not [string]::Equals($actual, $expected, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Retry helper returned the wrong SHA-256. expected=$expected actual=$actual"
    }
    if ($timer.ElapsedMilliseconds -lt 500) {
        throw "Retry helper did not wait for the exclusive lock to be released. elapsedMs=$($timer.ElapsedMilliseconds)"
    }

    Write-Output ("PASS: exclusive file lock was retried and SHA-256 verified; elapsedMs=" + $timer.ElapsedMilliseconds)
}
finally {
    if ($null -ne $job) {
        try { Stop-Job -Job $job -ErrorAction SilentlyContinue | Out-Null } catch { }
        try { Remove-Job -Job $job -Force -ErrorAction SilentlyContinue | Out-Null } catch { }
    }
    if (Test-Path -LiteralPath $root) {
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    }
}
