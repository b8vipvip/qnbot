param([string]$LogWriterSource = '')
$ErrorActionPreference = 'Stop'
if (-not $LogWriterSource) {
    $LogWriterSource = Join-Path $PSScriptRoot '../../src/BotLib/LogWriter.cs'
}

# Compile the real writer with its timer disabled to keep maintenance deterministic.
[Text.Encoding]::RegisterProvider([Text.CodePagesEncodingProvider]::Instance)
$timer = @'
namespace BotLib.Misc {
    public class NoReEnterTimer {
        public NoReEnterTimer(System.Action action, int interval, int delay) {}
        public void Stop() {}
    }
}
'@
$source = Get-Content -LiteralPath $LogWriterSource -Raw -Encoding utf8
# Inject IOExceptions at the rename and append-open boundaries. The production
# buffering, rotation decision, retry, and clear paths run unchanged.
$rename = 'File.Move(FileName, destination);'
if (-not $source.Contains($rename)) { throw 'Could not locate the rotation rename boundary.' }
$source = $source.Replace($rename, 'if (BotLib.Misc.RotationFixture.BlockRename) throw new IOException("fixture rename denied"); ' + $rename)
$open = 'FileStream stream = new FileStream(FileName, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.ReadWrite);'
if (-not $source.Contains($open)) { throw 'Could not locate the append-open boundary.' }
$source = $source.Replace($open, 'if (append && BotLib.Misc.RotationFixture.BlockAppendOpen) throw new IOException("fixture append open denied"); ' + $open)
$source += [Environment]::NewLine + $timer + [Environment]::NewLine + 'namespace BotLib.Misc { public static class RotationFixture { public static bool BlockRename; public static bool BlockAppendOpen; } }'
Add-Type -TypeDefinition $source

$directory = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-log-retention-' + [Guid]::NewGuid())
$null = [IO.Directory]::CreateDirectory($directory)
$writer = $null
try {
    $active = Join-Path $directory 'runtime.txt'
    $expired = @('runtime.20261002-010203-004.000.txt', 'runtime.20261002-010203-004.1000.txt')
    $keep = @('runtime.txt', 'runtime.manual-backup.txt', 'runtime.20261002-010203-004.0000.txt',
        'runtime.20260230-010203-004.001.txt', 'runtime.20261002-010203-004.001.copy.txt',
        'other.20261002-010203-004.001.txt')
    foreach ($name in ($expired + $keep)) {
        $path = Join-Path $directory $name
        [IO.File]::WriteAllText($path, $name)
        [IO.File]::SetLastWriteTimeUtc($path, [DateTime]::UtcNow.AddDays(-2))
    }
    $recent = 'runtime.20261002-010203-004.002.txt'
    [IO.File]::WriteAllText((Join-Path $directory $recent), $recent)

    $writer = [BotLib.LogWriter]::new($active, $false, 1024)
    foreach ($name in $expired) {
        if ([IO.File]::Exists((Join-Path $directory $name))) { throw "Expired archive retained: $name" }
    }
    foreach ($name in ($keep + @($recent))) {
        if (-not [IO.File]::Exists((Join-Path $directory $name))) { throw "Unexpected removal: $name" }
    }
    $writer.WriteLine('marker-after-maintenance')
    $writer.Flush()
    if (-not ([IO.File]::ReadAllText($active).Contains('marker-after-maintenance'))) {
        throw 'Active log did not accept new writes.'
    }
    Write-Host 'Log retention preserved active, recent, unrelated, and backup files; removed 2 expired archives.'
}
finally {
    if ($null -ne $writer) { $writer.Dispose() }
    [IO.Directory]::Delete($directory, $true)
}

foreach ($clearWhileBlocked in @($false, $true)) {
    $directory = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-log-rotation-' + [Guid]::NewGuid())
    $null = [IO.Directory]::CreateDirectory($directory)
    $writer = $null
    try {
        $active = Join-Path $directory 'runtime.txt'
        [IO.File]::WriteAllText($active, ('p' * 860))
        $writer = [BotLib.LogWriter]::new($active, $false, 1024)
        $first = 'first-buffered-record-' + ('x' * 180)
        $second = 'second-buffered-record'
        [BotLib.Misc.RotationFixture]::BlockRename = $true
        $writer.WriteLine($first)
        $writer.WriteLine($second)
        $writer.Flush()
        $writer.Flush()
        if ((Get-Item -LiteralPath $active).Length -gt 1024 -or [IO.File]::ReadAllText($active).Contains($first)) {
            throw 'Failed rotation overran the cap or wrote a buffered record to the full file.'
        }
        if ($clearWhileBlocked) { $writer.Clear() }
        [BotLib.Misc.RotationFixture]::BlockRename = $false
        $writer.Flush()
        $written = [IO.File]::ReadAllText($active)
        if ($clearWhileBlocked) {
            if ($written.Contains($first) -or $written.Contains($second)) {
                throw 'Clear resurrected buffered records after a failed rotation.'
            }
        } else {
            $archives = @(Get-ChildItem -LiteralPath $directory -Filter 'runtime.*.txt')
            if ($archives.Count -ne 1 -or $archives[0].Length -gt 1024) {
                throw 'Recovery did not complete a bounded archive.'
            }
            if ([regex]::Matches($written, [regex]::Escape($first)).Count -ne 1 -or
                [regex]::Matches($written, [regex]::Escape($second)).Count -ne 1 -or
                $written.IndexOf($first) -ge $written.IndexOf($second)) {
                throw 'Buffered records did not resume once, in order.'
            }
        }
    }
    finally {
        [BotLib.Misc.RotationFixture]::BlockRename = $false
        if ($null -ne $writer) { $writer.Dispose() }
        [IO.Directory]::Delete($directory, $true)
    }
}
Write-Host 'Log rotation recovered buffered records in order after a failed rename; Clear retained no old records.'

$directory = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-log-fragment-' + [Guid]::NewGuid())
$null = [IO.Directory]::CreateDirectory($directory)
$writer = $null
try {
    $active = Join-Path $directory 'runtime.txt'
    $writer = [BotLib.LogWriter]::new($active, $false, 1024)
    $entry = ('a' * 1150) + ('b' * 1150)
    [BotLib.Misc.RotationFixture]::BlockRename = $true
    $writer.WriteLine($entry)
    $writer.Flush()
    $partial = (@([IO.File]::ReadAllLines($active) -match '^[ab]+$') -join '')
    if (-not $partial -or $partial.Length -ge $entry.Length -or -not $entry.StartsWith($partial)) {
        throw 'Expected only a prefix of the split record before rotation recovered.'
    }
    [BotLib.Misc.RotationFixture]::BlockRename = $false
    $writer.Flush()
    $paths = @(Get-ChildItem -LiteralPath $directory -Filter 'runtime.*.txt' | Sort-Object Name | ForEach-Object FullName)
    $paths += $active
    $fragments = foreach ($path in $paths) {
        if ((Get-Item -LiteralPath $path).Length -gt 1024) { throw 'Recovered segment exceeded its cap.' }
        [IO.File]::ReadAllLines($path) -match '^[ab]+$'
    }
    if (($fragments -join '') -cne $entry) { throw 'Retry lost, duplicated, or reordered split fragments.' }
    Write-Host 'Split log entry resumed exactly after a failed rotation.'
}
finally {
    [BotLib.Misc.RotationFixture]::BlockRename = $false
    if ($null -ne $writer) { $writer.Dispose() }
    [IO.Directory]::Delete($directory, $true)
}

$directory = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-log-open-' + [Guid]::NewGuid())
$null = [IO.Directory]::CreateDirectory($directory)
$writer = $null
try {
    $active = Join-Path $directory 'runtime.txt'
    $writer = [BotLib.LogWriter]::new($active, $false, 1024)
    [BotLib.Misc.RotationFixture]::BlockAppendOpen = $true
    $writer.WriteLine('first-open-retry-record')
    $writer.WriteLine('second-open-retry-record')
    $writer.Flush()
    $writer.Flush()
    if ([IO.File]::Exists($active)) { throw 'Blocked append unexpectedly wrote a segment.' }
    [BotLib.Misc.RotationFixture]::BlockAppendOpen = $false
    $writer.WriteLine('third-open-retry-record')
    $writer.Flush()
    $writer.Flush()
    $markers = @([IO.File]::ReadAllLines($active) -match 'open-retry-record')
    if (($markers -join ',') -cne 'first-open-retry-record,second-open-retry-record,third-open-retry-record') {
        throw 'Append-open retry lost, duplicated, or reordered records.'
    }
    Write-Host 'Append-open failure preserves buffered records exactly once and in order.'
}
finally {
    [BotLib.Misc.RotationFixture]::BlockAppendOpen = $false
    if ($null -ne $writer) { $writer.Dispose() }
    [IO.Directory]::Delete($directory, $true)
}

# A directory occupying a generated name is a collision, not a rename outage.
$directory = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-log-dir-collision-' + [Guid]::NewGuid())
[void][IO.Directory]::CreateDirectory($directory)
$writer = $null
try {
    $active = Join-Path $directory 'runtime.txt'
    $seed = 'x' * 1024
    [IO.File]::WriteAllText($active, $seed)
    [IO.File]::SetLastWriteTimeUtc($active, [DateTime]::UtcNow.AddMinutes(-1))
    $stamp = [IO.File]::GetLastWriteTimeUtc($active).ToLocalTime().ToString(
        'yyyyMMdd-HHmmss-fff', [Globalization.CultureInfo]::InvariantCulture)
    $stem = Join-Path $directory "runtime.$stamp"
    [void][IO.Directory]::CreateDirectory("$stem.000.txt")
    [IO.File]::WriteAllText("$stem.001.txt", 'occupied-file')
    $writer = [BotLib.LogWriter]::new($active, $false, 1024)
    $writer.WriteLine('after-archive-collision')
    $writer.Flush()
    if (![IO.Directory]::Exists("$stem.000.txt") -or [IO.File]::ReadAllText("$stem.001.txt") -cne 'occupied-file') {
        throw 'Rotation modified an occupied archive path.'
    }
    if (![IO.File]::Exists("$stem.002.txt") -or [IO.File]::ReadAllText("$stem.002.txt") -cne $seed) {
        throw 'Rotation did not preserve the old segment at the next free archive path.'
    }
    if ([IO.File]::ReadAllText($active) -notmatch 'after-archive-collision') {
        throw 'The active log did not resume after skipping occupied archive paths.'
    }
    Write-Host 'Rotation skips occupied directory and file names without modifying either.'
}
finally {
    if ($null -ne $writer) { $writer.Dispose() }
    [IO.Directory]::Delete($directory, $true)
}
