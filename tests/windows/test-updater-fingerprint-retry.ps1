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

# Release the genuine exclusive handle only once the production helper takes
# its retry path. A timed background job can release it before the first I/O
# on a busy CI runner, making the elapsed-time assertion meaningless.
$script:heldStream = $null
$script:observedRetries = 0

function Start-TestExclusiveFileLock([string]$Path) {
    $script:observedRetries = 0
    $script:heldStream = [System.IO.File]::Open(
        $Path,
        [System.IO.FileMode]::Open,
        [System.IO.FileAccess]::ReadWrite,
        [System.IO.FileShare]::None)
}

function Start-Sleep([int]$Milliseconds) {
    if ($null -ne $script:heldStream) {
        $script:observedRetries++
        $script:heldStream.Dispose()
        $script:heldStream = $null
        return
    }
    Microsoft.PowerShell.Utility\Start-Sleep -Milliseconds $Milliseconds
}

function Assert-RetriedWhileLocked([string]$Operation) {
    if ($script:observedRetries -ne 1) {
        throw "$Operation did not exercise the retry path with an exclusive file lock."
    }
}

$root = Join-Path $env:TEMP ('qnbot-updater-copy-retry-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root -Force | Out-Null
try {
    # Exercise the exact recursive directory-copy path used by package installation.
    $sourceRoot = Join-Path $root 'source'
    $destinationRoot = Join-Path $root 'destination'
    $nested = Join-Path $sourceRoot 'nested'
    New-Item -ItemType Directory -Path $nested -Force | Out-Null
    $sourceFile = Join-Path $nested 'SuperSocket.ProtoBase.dll'
    [System.IO.File]::WriteAllText($sourceFile, 'qnbot updater locked source copy regression')
    Start-TestExclusiveFileLock -Path $sourceFile
    Copy-DirectoryContents -Source $sourceRoot -Destination $destinationRoot

    $copiedFile = Join-Path $destinationRoot 'nested\SuperSocket.ProtoBase.dll'
    if (-not (Test-Path -LiteralPath $copiedFile -PathType Leaf)) {
        throw 'Recursive updater copy did not create the nested destination file.'
    }
    if ([System.IO.File]::ReadAllText($copiedFile) -ne 'qnbot updater locked source copy regression') {
        throw 'Recursive updater copy produced incorrect file contents.'
    }
    Assert-RetriedWhileLocked 'Recursive source copy'

    # Also cover a locked existing destination, which is the other common Windows
    # sharing-violation path when replacing a DLL in an installation directory.
    $source2 = Join-Path $root 'replacement-source.bin'
    $destination2 = Join-Path $root 'replacement-destination.bin'
    [System.IO.File]::WriteAllText($source2, 'replacement source contents')
    [System.IO.File]::WriteAllText($destination2, 'old destination contents')
    Start-TestExclusiveFileLock -Path $destination2
    Copy-FileWithRetry -SourceFile $source2 -DestinationFile $destination2 -MaxAttempts 10

    if ([System.IO.File]::ReadAllText($destination2) -ne 'replacement source contents') {
        throw 'Updater copy retry did not replace the locked destination file.'
    }
    Assert-RetriedWhileLocked 'Locked destination copy'

    # Retain the fingerprint regression so the original backup-read fix stays covered.
    $hashFile = Join-Path $root 'locked-during-scan.bin'
    [System.IO.File]::WriteAllText($hashFile, 'qnbot updater transient lock fingerprint regression')
    Start-TestExclusiveFileLock -Path $hashFile
    $actual = Get-FileSha256WithRetry -Path $hashFile -MaxAttempts 10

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
    Assert-RetriedWhileLocked 'Backup fingerprint'

    Write-Output "PASS: recursive copy, locked destination and SHA-256 each exercised retry under an exclusive lock."
}
finally {
    if ($null -ne $script:heldStream) {
        $script:heldStream.Dispose()
        $script:heldStream = $null
    }
    if (Test-Path -LiteralPath $root) {
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    }
}
