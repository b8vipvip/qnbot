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
$source = (Get-Content -LiteralPath $LogWriterSource -Raw -Encoding utf8) + [Environment]::NewLine + $timer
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
