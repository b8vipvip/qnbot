$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$botExe = Join-Path $root 'src\Bot\bin\x64\Release\Bot.exe'
if (-not (Test-Path -LiteralPath $botExe -PathType Leaf)) {
    throw "Compiled Bot assembly not found: $botExe"
}

$assemblyDirectory = Split-Path -Parent $botExe
$resolveHandler = [System.ResolveEventHandler]{
    param($sender, $eventArgs)
    $assemblyName = ([System.Reflection.AssemblyName]::new($eventArgs.Name)).Name + '.dll'
    $candidate = Join-Path $assemblyDirectory $assemblyName
    if (Test-Path -LiteralPath $candidate -PathType Leaf) {
        return [System.Reflection.Assembly]::LoadFrom($candidate)
    }
    return $null
}
[AppDomain]::CurrentDomain.add_AssemblyResolve($resolveHandler)

$assembly = [System.Reflection.Assembly]::LoadFrom($botExe)
$flags = [System.Reflection.BindingFlags]'Instance,Public,NonPublic'
$contextType = $assembly.GetType('Bot.ShopScope.ShopContext', $true)
$pathType = $assembly.GetType('Bot.ShopScope.ShopScopedPathProvider', $true)
$pathInterface = $assembly.GetType('Bot.ShopScope.IShopScopedPathProvider', $true)
$storeType = $assembly.GetType('Bot.ShopScope.ShopTokenStore', $true)

$contextCtor = $contextType.GetConstructor(
    $flags, $null,
    [Type[]]@([string],[string],[string],[string],[bool],[string]),
    $null)
$pathCtor = $pathType.GetConstructor(
    $flags, $null, [Type[]]@([string],[string]), $null)
$storeCtor = $storeType.GetConstructor(
    $flags, $null, [Type[]]@($contextType,$pathInterface), $null)
if ($null -eq $contextCtor -or $null -eq $pathCtor -or $null -eq $storeCtor) {
    throw 'ShopKey DPAPI runtime types or constructors could not be resolved.'
}

$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-shopkey-dpapi-' + [Guid]::NewGuid().ToString('N'))
$userRoot = Join-Path $tempRoot 'user'
$legacyRoot = Join-Path $tempRoot 'legacy'
New-Item -ItemType Directory -Path $userRoot,$legacyRoot -Force | Out-Null

function New-ShopContext([string]$key, [string]$seller) {
    $ctorArgs = [object[]]::new(6)
    $ctorArgs[0] = [string]$key
    $ctorArgs[1] = [string]'qianniu'
    $ctorArgs[2] = [string]$seller
    $ctorArgs[3] = [string]$seller
    $ctorArgs[4] = [bool]$true
    $ctorArgs[5] = [string]$seller
    return $contextCtor.Invoke([System.Reflection.BindingFlags]::Default, $null, $ctorArgs, $null)
}
function New-TokenStore($shop) {
    $ctorArgs = [object[]]::new(2)
    $ctorArgs[0] = $shop
    $ctorArgs[1] = $paths
    return $storeCtor.Invoke([System.Reflection.BindingFlags]::Default, $null, $ctorArgs, $null)
}
function Read-Token($store) {
    $invokeArgs = [object[]]@($null,$null)
    $ok = [bool]$tryLoad.Invoke($store,$invokeArgs)
    return [pscustomobject]@{ Ok=$ok; Token=[string]$invokeArgs[0]; Error=[string]$invokeArgs[1] }
}

try {
    $pathArgs = [object[]]::new(2)
    $pathArgs[0] = [string]$userRoot
    $pathArgs[1] = [string]$legacyRoot
    $paths = $pathCtor.Invoke([System.Reflection.BindingFlags]::Default, $null, $pathArgs, $null)
    $save = $storeType.GetMethod('Save',$flags)
    $tryLoad = $storeType.GetMethod('TryLoad',$flags)
    $tokenPathProperty = $storeType.GetProperty('TokenPath',$flags)
    if ($null -eq $save -or $null -eq $tryLoad -or $null -eq $tokenPathProperty) {
        throw 'ShopTokenStore Save/TryLoad/TokenPath members could not be resolved.'
    }

    $shopA = New-ShopContext 'shop-a-stable-id' 'Seller A'
    $shopB = New-ShopContext 'shop-b-stable-id' 'Seller B'
    $storeA = New-TokenStore $shopA
    $storeB = New-TokenStore $shopB
    $pathA = [string]$tokenPathProperty.GetValue($storeA,$null)
    $pathB = [string]$tokenPathProperty.GetValue($storeB,$null)
    if ($pathA -eq $pathB) { throw 'Two shops unexpectedly share one DPAPI credential file.' }

    $keyA1 = 'qns_shop_A_' + [Guid]::NewGuid().ToString('N')
    $keyB = 'qns_shop_B_' + [Guid]::NewGuid().ToString('N')
    $keyA2 = 'qns_shop_A_rotated_' + [Guid]::NewGuid().ToString('N')
    $save.Invoke($storeA,[object[]]@($keyA1)) | Out-Null
    $save.Invoke($storeB,[object[]]@($keyB)) | Out-Null

    $documentA = Get-Content -LiteralPath $pathA -Raw | ConvertFrom-Json
    if ($documentA.algorithm -ne 'DPAPI-CurrentUser') { throw 'Shop A credential is not marked DPAPI-CurrentUser.' }
    if ($documentA.protected_token -match [regex]::Escape($keyA1)) { throw 'Plaintext ShopKey leaked into the credential file.' }

    $loadedA = Read-Token $storeA
    $loadedB = Read-Token $storeB
    if (-not $loadedA.Ok -or $loadedA.Token -ne $keyA1) { throw 'Shop A DPAPI round-trip failed.' }
    if (-not $loadedB.Ok -or $loadedB.Token -ne $keyB) { throw 'Shop B DPAPI round-trip failed.' }

    $originalA = Get-Content -LiteralPath $pathA -Raw
    $documentB = Get-Content -LiteralPath $pathB -Raw | ConvertFrom-Json
    $documentB.shop_key = 'shop-a-stable-id'
    $documentB | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $pathA -Encoding UTF8
    $crossShop = Read-Token $storeA
    if ($crossShop.Ok) { throw 'Shop B protected bytes were accepted in Shop A DPAPI scope.' }
    Set-Content -LiteralPath $pathA -Value $originalA -Encoding UTF8

    $save.Invoke($storeA,[object[]]@($keyA2)) | Out-Null
    Set-Content -LiteralPath $pathA -Value '{corrupt-json' -Encoding UTF8
    $recoveredA = Read-Token $storeA
    if (-not $recoveredA.Ok -or $recoveredA.Token -ne $keyA1) {
        throw 'Shop A credential backup recovery did not restore the last known-good DPAPI token.'
    }
    $stillB = Read-Token $storeB
    if (-not $stillB.Ok -or $stillB.Token -ne $keyB) {
        throw 'Shop A backup recovery changed or corrupted Shop B credentials.'
    }

    Write-Host 'ShopKey DPAPI runtime acceptance passed: CurrentUser round-trip, per-shop file isolation, cross-shop ciphertext rejection, plaintext exclusion and atomic backup recovery.'
}
finally {
    [AppDomain]::CurrentDomain.remove_AssemblyResolve($resolveHandler)
    Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
}
