[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$UpdaterPath)

$ErrorActionPreference = 'Stop'
$tokens = $null
$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile(
    (Resolve-Path $UpdaterPath), [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count -gt 0) { throw "Updater parser errors: $($parseErrors[0].Message)" }
$restoreAst = $ast.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq 'Restore-PersistentData'
}, $true)
if ($null -eq $restoreAst) { throw 'Restore-PersistentData was not found in updater source.' }
Invoke-Expression $restoreAst.Extent.Text

function Test-BackupComplete([string]$Path) {
    return (Test-Path -LiteralPath (Join-Path $Path '.complete') -PathType Leaf) -and
        (Test-Path -LiteralPath (Join-Path $Path 'backup-manifest.json') -PathType Leaf)
}
$script:FailStagedCopy = $false
function Copy-DirectoryContents([string]$Source, [string]$Destination) {
    if ($script:FailStagedCopy -and (Split-Path -Leaf $Destination).Contains('.restore-')) {
        throw 'Injected staging-copy interruption.'
    }
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    Get-ChildItem -LiteralPath $Source -Force -Recurse | ForEach-Object {
        $relative = $_.FullName.Substring($Source.TrimEnd('\').Length).TrimStart('\')
        $target = Join-Path $Destination $relative
        if ($_.PSIsContainer) {
            New-Item -ItemType Directory -Path $target -Force | Out-Null
        } else {
            $parent = Split-Path -Parent $target
            New-Item -ItemType Directory -Path $parent -Force | Out-Null
            Copy-Item -LiteralPath $_.FullName -Destination $target -Force
        }
    }
}
function Assert-DirectoryCopyMatches([string]$Source, [string]$Destination, [string]$Label) {
    $left = @(Get-ChildItem -LiteralPath $Source -File -Recurse | ForEach-Object {
        $_.FullName.Substring($Source.TrimEnd('\').Length) + '|' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    } | Sort-Object)
    $right = @(Get-ChildItem -LiteralPath $Destination -File -Recurse | ForEach-Object {
        $_.FullName.Substring($Destination.TrimEnd('\').Length) + '|' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    } | Sort-Object)
    if (($left -join "`n") -ne ($right -join "`n")) { throw "Fingerprint mismatch: $Label" }
}

$root = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-restore-test-' + [Guid]::NewGuid().ToString('N'))
$backup = Join-Path $root 'snapshot'
$persistent = Join-Path $root 'persistent'
try {
    $backupData = Join-Path $backup 'persistent\data'
    $liveData = Join-Path $persistent 'data'
    New-Item -ItemType Directory -Path $backupData -Force | Out-Null
    New-Item -ItemType Directory -Path $liveData -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $backupData 'value.txt') -Value 'snapshot-value'
    Set-Content -LiteralPath (Join-Path $liveData 'value.txt') -Value 'live-before-restore'
    Set-Content -LiteralPath (Join-Path $backup 'backup-manifest.json') -Value (@{
        schema = 1
        persistent = @(@{ name = 'data'; existed = $true })
    } | ConvertTo-Json -Depth 5)
    Set-Content -LiteralPath (Join-Path $backup '.complete') -Value 'validated'

    Restore-PersistentData -CompleteBackupDir $backup -PersistentRoot $persistent
    $restored = Get-Content -LiteralPath (Join-Path $liveData 'value.txt') -Raw
    if ($restored.Trim() -ne 'snapshot-value') { throw 'Verified snapshot content was not restored.' }
    $previous = @(Get-ChildItem -LiteralPath $persistent -Directory -Force | Where-Object { $_.Name -like '.data.pre-restore-*' })
    if ($previous.Count -ne 1 -or (Get-Content -LiteralPath (Join-Path $previous[0].FullName 'value.txt') -Raw).Trim() -ne 'live-before-restore') {
        throw 'Pre-restore live data was not preserved as recovery evidence.'
    }

    # Inject an interruption while building the staging directory. The live directory must remain untouched.
    $script:FailStagedCopy = $true
    Set-Content -LiteralPath (Join-Path $liveData 'value.txt') -Value 'live-before-interrupted-restore'
    $failed = $false
    try { Restore-PersistentData -CompleteBackupDir $backup -PersistentRoot $persistent }
    catch { $failed = $true }
    finally { $script:FailStagedCopy = $false }
    if (-not $failed) { throw 'Injected staging interruption did not fail the restore.' }
    $afterFailure = Get-Content -LiteralPath (Join-Path $liveData 'value.txt') -Raw
    if ($afterFailure.Trim() -ne 'live-before-interrupted-restore') {
        throw 'Interrupted staging copy changed live persistent data.'
    }

    # An absent snapshot entry is not permission to delete current user data.
    $manifest = @{
        schema = 1
        persistent = @(@{ name = 'shops'; existed = $false })
    }
    Set-Content -LiteralPath (Join-Path $backup 'backup-manifest.json') -Value ($manifest | ConvertTo-Json -Depth 5)
    $shops = Join-Path $persistent 'shops'
    New-Item -ItemType Directory -Path $shops -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $shops 'keep.txt') -Value 'keep-me'
    Restore-PersistentData -CompleteBackupDir $backup -PersistentRoot $persistent
    $preserved = @(Get-ChildItem -LiteralPath $persistent -Directory -Force | Where-Object { $_.Name -like '.shops.pre-restore-*' })
    if ($preserved.Count -ne 1 -or (Get-Content -LiteralPath (Join-Path $preserved[0].FullName 'keep.txt') -Raw).Trim() -ne 'keep-me') {
        throw 'Data absent from snapshot was deleted instead of preserved.'
    }

    Write-Host 'PASS: verified restore, interrupted staging, and absent-snapshot preservation.'
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
