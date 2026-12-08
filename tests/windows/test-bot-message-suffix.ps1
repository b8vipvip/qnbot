param([string]$BotAssembly = 'src\Bot\bin\x64\Release\Bot.exe')
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $BotAssembly).Path)
$flags = [Reflection.BindingFlags]'Public,NonPublic,Static'
$type = $assembly.GetType('Bot.ChromeNs.BotMessageSuffixService', $true)
$hasConfigured = $type.GetMethod('HasConfiguredSuffix', $flags, $null, [Type[]]@([string], [string]), $null)
$isBotEcho = $type.GetMethod('IsBotAuthoredEcho', $flags, $null, [Type[]]@([string], [string]), $null)
$strip = $type.GetMethod('StripConfiguredSuffixAndTransportMarker', $flags, $null, [Type[]]@([string], [string]), $null)

function Assert-Equal($actual, $expected, [string]$label) {
    if ($actual -ne $expected) { throw "$label : expected $expected, actual $actual" }
}

if ($null -eq $hasConfigured -or $null -eq $isBotEcho -or $null -eq $strip) {
    throw 'Configured Bot suffix recognition methods were not found in the compiled assembly.'
}

Assert-Equal ($hasConfigured.Invoke($null, [object[]]@('自动回复 [BOT]', '[BOT]'))) $true 'custom suffix is recognized'
Assert-Equal ($hasConfigured.Invoke($null, [object[]]@('自动回复 [BOT][A]', '[BOT]'))) $true 'custom suffix before Qianniu transport marker is recognized'
Assert-Equal ($hasConfigured.Invoke($null, [object[]]@('自动回复 [AI]', '[BOT]'))) $false 'legacy AI marker is not treated as the configured custom suffix'
Assert-Equal ($hasConfigured.Invoke($null, [object[]]@('自动回复 [AI]', ''))) $false 'empty configured suffix disables suffix recognition'
Assert-Equal ($isBotEcho.Invoke($null, [object[]]@('自动回复 [A]', ''))) $true 'Qianniu transport marker remains independently recognizable'
Assert-Equal ($isBotEcho.Invoke($null, [object[]]@('自动回复 [AI]', '[BOT]'))) $false 'unconfigured AI spelling is not Bot authorship evidence'
Assert-Equal ($strip.Invoke($null, [object[]]@('自动回复 [BOT][A]', '[BOT]'))) '自动回复' 'custom suffix and transport marker are stripped for comparison'
Assert-Equal ($strip.Invoke($null, [object[]]@('自动回复 [AI]', '[BOT]'))) '自动回复 [AI]' 'unconfigured marker is preserved as message text'

Write-Host 'Configured Bot message suffix runtime regressions passed.'
