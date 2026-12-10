param(
    [string]$BotAssembly = 'src\Bot\bin\x64\Release\Bot.exe'
)
$ErrorActionPreference = 'Stop'
$BotAssembly = (Resolve-Path -LiteralPath $BotAssembly).Path
$bin = Split-Path $BotAssembly
$env:PATH = "$bin;$(Join-Path (Get-Location) 'src\Bin');$env:PATH"
$bot = [Reflection.Assembly]::LoadFrom($BotAssembly)
$lib = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'BotLib.dll'))
$jsonAssembly = [Reflection.Assembly]::LoadFrom((Join-Path $bin 'Newtonsoft.Json.dll'))
$helperType = $lib.GetType('BotLib.Db.Sqlite.SQLiteHelper', $true)
$jObjectType = $jsonAssembly.GetType('Newtonsoft.Json.Linq.JObject', $true)
$jArrayType = $jsonAssembly.GetType('Newtonsoft.Json.Linq.JArray', $true)
$jValueType = $jsonAssembly.GetType('Newtonsoft.Json.Linq.JValue', $true)
$flags = [Reflection.BindingFlags]'Public,NonPublic,Static'
function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (!$Condition) { throw $Message }
}
function Get-Sha256([byte[]]$bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

function New-ImageEntry([string]$id, [string]$ocr, [string]$hitInfo, [string]$description) {
    $entry = [Activator]::CreateInstance($imageEntryType, $true)
    $entry.EntityId = $id
    $entry.ImageName = 'runtime-auto-import.png'
    $entry.OcrText = $ocr
    $entry.HitInfo = $hitInfo
    $entry.Description = $description
    $entry.Enabled = $true
    return $entry
}
function New-V2EvidenceRecord([string]$id, [string]$title, [string]$answer, [string[]]$imageIds, [string[]]$messageRefs) {
    $record = [Activator]::CreateInstance($v2RecordType)
    $record.Id = $id
    $record.Title = $title
    $record.Answer = $answer
    $record.ShortAnswer = $answer
    $record.Subject = '商品'
    $record.Intent = 'general'
    $record.Predicate = 'operation'
    $record.Type = 'business_fact'
    $record.SourceType = 'manual_reviewed_direct'
    $record.Enabled = $true
    $record.Status = 'active'
    $record.Authority = 1.0
    $record.Confidence = 1.0
    $record.CreatedAt = [DateTime]::Now
    $record.UpdatedAt = [DateTime]::Now
    $record.EvidenceImageKnowledgeIds = [System.Collections.Generic.List[string]]::new()
    foreach ($value in $imageIds) { $record.EvidenceImageKnowledgeIds.Add($value) }
    $record.EvidenceImageMessageRefs = [System.Collections.Generic.List[string]]::new()
    foreach ($value in $messageRefs) { $record.EvidenceImageMessageRefs.Add($value) }
    $record.EvidenceOrderRefs = [System.Collections.Generic.List[string]]::new()
    return $record
}
function New-CloudResponse($shopKey, [long]$revision, $upsert, $delete) {
    $response = [Activator]::CreateInstance($jObjectType)
    $response['shop_key'] = [Activator]::CreateInstance($jValueType,[object[]]@([string]$shopKey))
    $response['revision'] = [Activator]::CreateInstance($jValueType,[object[]]@([long]$revision))
    $upserts = [Activator]::CreateInstance($jArrayType)
    if ($null -ne $upsert) { $upserts.Add($upsert) }
    $deletes = [Activator]::CreateInstance($jArrayType)
    if ($null -ne $delete) { $deletes.Add($delete) }
    $response['upserts'] = $upserts
    $response['deletes'] = $deletes
    $response['conflicts'] = [Activator]::CreateInstance($jArrayType)
    return ,$response
}
function Get-ImageEntry([string]$shopKey, [string]$seller, [string]$id) {
    $loadImageMethod = $imageServiceType.GetMethod('Load',$flags)
    $items = $loadImageMethod.Invoke($null,[object[]]@($shopKey,$seller))
    return @($items | Where-Object { $_.EntityId -eq $id } | Select-Object -First 1)[0]
}
function Get-V2Record([string]$seller, [string]$id) {
    $loadV2Method = $repoType.GetMethod('LoadAll',$flags)
    $items = $loadV2Method.Invoke($null,[object[]]@($seller))
    return @($items | Where-Object { $_.Id -eq $id } | Select-Object -First 1)[0]
}

$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('qnbot-image-lifecycle-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
$shopKey = 'qn_' + [Guid]::NewGuid().ToString('N').Substring(0,12).ToLowerInvariant()
$seller = 'image-lifecycle-seller'
$buyer = 'image-lifecycle-buyer'
$messageKey = 'image-lifecycle-message-' + [Guid]::NewGuid().ToString('N')
$shop = $null
$scope = $null
$originalDb = $null
$profilesField = $null
$originalProfiles = $null
$defaultShopRoot = ''
$globalShopRoots = [System.Collections.Generic.List[string]]::new()
$globalShops = [System.Collections.Generic.List[object]]::new()
$globalSellers = [System.Collections.Generic.List[string]]::new()
$sourceAttachmentPath = ''
$registryPath = ''
$registryExisted = $false
$registryBackup = $null
try {
    $providerType = $bot.GetType('Bot.ShopScope.ShopScopedPathProvider', $true)
    $defaultProvider = [Activator]::CreateInstance($providerType)
    $registryPath = [string]$defaultProvider.RegistryPath
    $registryExisted = [IO.File]::Exists($registryPath)
    if ($registryExisted) { $registryBackup = [IO.File]::ReadAllBytes($registryPath) }
    $locatorType = $bot.GetType('Bot.ShopScope.ShopContextLocator', $true)
    $profilesField = $locatorType.GetField('Profiles', $flags)
    $originalProfiles = $profilesField.GetValue($null)
    $profileStoreType = $bot.GetType('Bot.ShopScope.ShopProfileStore', $true)

    $shopType = $bot.GetType('Bot.ShopScope.ShopContext', $true)
    $shopCtor = $shopType.GetConstructor(
        [Reflection.BindingFlags]'Instance,Public,NonPublic',
        $null, [type[]]@([string],[string],[string],[string],[bool],[string]), $null)
    $shop = $shopCtor.Invoke([object[]]@($shopKey,'qianniu','stable-seller-id',$seller,$true,$seller))
    $getOrCreateProfile = $profileStoreType.GetMethod('GetOrCreate')
    $null = $getOrCreateProfile.Invoke($originalProfiles,[object[]]@($shop))
    $scopeType = $bot.GetType('Bot.ShopScope.ShopSettingsScope', $true)
    $enterScope = $scopeType.GetMethod('Enter',[type[]]@($shopType,[bool]))
    $scope = $enterScope.Invoke($null,[object[]]@($shop,$false))

    $defaultShopRoot = [string]$defaultProvider.GetShopRoot($shop)
    $defaultKnowledgeRoot = [string]$defaultProvider.GetKnowledgeRoot($shop)
    $sourceDirectory = Join-Path $defaultKnowledgeRoot 'vision-evidence'
    New-Item -ItemType Directory -Path $sourceDirectory -Force | Out-Null

    $imageServiceType = $bot.GetType('Bot.ChromeNs.VisualImageKnowledgeService', $true)
    $tryMatchHitInfoMethod = $imageServiceType.GetMethod('TryMatchHitInfo',$flags)
    if ($null -eq $tryMatchHitInfoMethod) { throw 'Image hit-info matcher was not found.' }
    $orAndRules = "音乐VIP|年卡|158元`n音乐VIP|双端会员|扫码支付`n连续包月|自动续费"
    $matchArgs = [object[]]@("音乐VIP 双端会员 扫码支付", $orAndRules, [double]0, [string]'')
    $matched = $tryMatchHitInfoMethod.Invoke($null,$matchArgs)
    Assert-True ( [bool]$matched ) 'Any one complete OR row matches when every AND term is present'
    Assert-True ( ([string]$matchArgs[3]).Contains('双端会员') ) 'Matched evidence reports terms from the successful row'
    $unorderedRule = "音乐VIP|年卡|158元"
    $matchArgs = [object[]]@("158元 商品介绍 其他说明 年卡 会员服务 音乐VIP", $unorderedRule, [double]0, [string]'')
    $matched = $tryMatchHitInfoMethod.Invoke($null,$matchArgs)
    Assert-True ( [bool]$matched ) 'AND keywords match regardless of OCR order and position'
    $matchedEvidence = [string]$matchArgs[3]
    Assert-True ( $matchedEvidence.IndexOf('158元',[System.StringComparison]::OrdinalIgnoreCase) -ge 0 -and $matchedEvidence.IndexOf('年卡',[System.StringComparison]::OrdinalIgnoreCase) -ge 0 -and $matchedEvidence.IndexOf('音乐VIP',[System.StringComparison]::OrdinalIgnoreCase) -ge 0 ) 'Unordered match reports every required keyword'
    $matchArgs = [object[]]@("158元 商品介绍 年卡 会员服务 音乐VIP", "音乐VIP年卡158元", [double]0, [string]'')
    $matched = $tryMatchHitInfoMethod.Invoke($null,$matchArgs)
    Assert-True ( -not [bool]$matched ) 'A concatenated hit-info phrase without | remains one literal keyword'
    $matchArgs = [object[]]@("音乐VIP 年卡", $orAndRules, [double]0, [string]'')
    $matched = $tryMatchHitInfoMethod.Invoke($null,$matchArgs)
    Assert-True ( -not [bool]$matched ) 'A partial row does not match when one AND term is missing'
    $matchArgs = [object[]]@("音乐VIP 年卡 双端会员", "音乐VIP|年卡|158元`n音乐VIP|双端会员|扫码支付", [double]0, [string]'')
    $matched = $tryMatchHitInfoMethod.Invoke($null,$matchArgs)
    Assert-True ( -not [bool]$matched ) 'Terms from separate OR rows cannot be combined into a false match'
    $matchArgs = [object[]]@("连续包月 自动续费", $orAndRules, [double]0, [string]'')
    $matched = $tryMatchHitInfoMethod.Invoke($null,$matchArgs)
    Assert-True ( [bool]$matched ) 'A later OR row can match independently of earlier rows'
    $matchArgs = [object[]]@("音乐VIP 年卡 158元", "音乐VIP｜年卡｜158元", [double]0, [string]'')
    $matched = $tryMatchHitInfoMethod.Invoke($null,$matchArgs)
    Assert-True ( [bool]$matched ) 'Full-width vertical bars are accepted as AND separators'
    $validHitInfoMethod = $imageServiceType.GetMethod('IsValidHitInfoRules',$flags)
    Assert-True ( -not [bool]$validHitInfoMethod.Invoke($null,[object[]]@("排除：错误页面")) ) 'Legacy exclusion rules fail closed under the new positive rule contract'
    $autoType = $bot.GetType('Bot.ChromeNs.VisualImageKnowledgeAutoImportService', $true)
    $learningType = $bot.GetType('Bot.ChromeNs.VisualKnowledgeLearningService', $true)
    $observationType = $bot.GetType('Bot.ChromeNs.VisualKnowledgeObservationEntity', $true)
    $imageEntryType = $bot.GetType('Bot.ChromeNs.VisualImageKnowledgeEntry', $true)
    $tombstoneType = $bot.GetType('Bot.ChromeNs.VisualImageKnowledgeSyncTombstone', $true)
    $jobType = $bot.GetType('Bot.ChromeNs.VisualImageKnowledgeAutoImportJob', $true)
    $ocrType = $bot.GetType('Bot.ChromeNs.LocalOcrResult', $true)
    $v2RecordType = $bot.GetType('Bot.Knowledge.KnowledgeV2Record', $true)
    $repoType = $bot.GetType('Bot.Knowledge.KnowledgeEngineV2Repository', $true)
    $ensureAutoSchemaMethod = $autoType.GetMethod('EnsureSchema',$flags)
    $buildFallbackMethod = $autoType.GetMethod('BuildOcrFallbackHitInfo',$flags)
    $recoverStaleMethod = $autoType.GetMethod('RecoverStaleProcessing',$flags)
    $tryMarkProcessingMethod = $autoType.GetMethod('TryMarkProcessing',$flags)
    $markRetryMethod = $autoType.GetMethod('MarkRetry',$flags)
    $isLeaseCurrentMethod = $autoType.GetMethod('IsLeaseCurrent',$flags)
    $saveAutomaticMethod = $imageServiceType.GetMethod('SaveAutomatic',$flags)
    $recordSourceAttachmentMethod = $learningType.GetMethod('RecordSourceAttachmentReference',$flags)
    $recordKnowledgeLinkMethod = $autoType.GetMethod('RecordKnowledgeLink',$flags)
    $markTerminalMethod = $autoType.GetMethod('MarkTerminal',$flags)
    $buildCloudSyncMethod = $imageServiceType.GetMethod('BuildCloudSyncRequest',$flags)
    $applyCloudSyncMethod = $imageServiceType.GetMethod('ApplyCloudSyncResponse',$flags)
    $buildMessageReferenceMethod = $learningType.GetMethod('BuildImageMessageEvidenceReference',$flags)
    $replaceAllV2Method = $repoType.GetMethod('ReplaceAll',$flags)
    $markObservationWithdrawnMethod = $learningType.GetMethod('MarkObservationWithdrawn',$flags)
    $isObservationWithdrawnMethod = $learningType.GetMethod('IsObservationWithdrawn',$flags)
    $deleteImageMethod = $imageServiceType.GetMethod('Delete',$flags)
    $reconcileEvidenceMethod = $imageServiceType.GetMethod('ReconcilePendingEvidenceRevocations',$flags)

    $dbHelperType = $bot.GetType('Bot.Common.DbHelper', $true)
    $dbField = $dbHelperType.GetField('Db',[Reflection.BindingFlags]'Public,Static')
    $originalDb = $dbField.GetValue($null)
    $sqliteCtor = $helperType.GetConstructors() | Where-Object { $_.GetParameters().Count -eq 2 } | Select-Object -First 1
    if ($null -eq $sqliteCtor) { throw 'SQLiteHelper two-argument constructor was not found.' }
    $entityTypes = [Activator]::CreateInstance($sqliteCtor.GetParameters()[1].ParameterType)
    foreach ($type in @($imageEntryType,$tombstoneType,
        $bot.GetType('Bot.ChromeNs.VisualImageKnowledgeSyncState',$true),
        $jobType,$observationType,
        $bot.GetType('Bot.ChromeNs.VisualKnowledgeEntryEntity',$true))) {
        $entityTypes.Add($type)
    }
    [string]$imageDbPath = Join-Path $tempRoot 'image-lifecycle.db'
    $sqliteArgs = [object[]]::new(2)
    $sqliteArgs[0] = [string]$imageDbPath
    $sqliteArgs[1] = $entityTypes
    $db = $sqliteCtor.Invoke($sqliteArgs)
    $dbField.SetValue($null,$db)

    # Exercise the repository-level idle connection sweeper, not just SQLiteHelper
    # directly: the shop state remains stable while its native handle is closed/reopened.
    $repoStateGetter = $repoType.GetMethod('GetState',$flags)
    $repoState = $repoStateGetter.Invoke($null,[object[]]@($shop))
    $repoStateFlags = [Reflection.BindingFlags]'Public,NonPublic,Instance'
    $repoDb = $repoState.GetType().GetField('Db',$repoStateFlags).GetValue($repoState)
    $repoDbOpen = $helperType.GetProperty('IsConnectionOpen')
    $closeRepositoryConnections = $repoType.GetMethod('CloseIdleDatabaseConnectionsForTesting',$flags)
    $readRepositoryStatus = $repoType.GetMethod('GetLastPortableImportStatus',$flags)
    Assert-True ([bool]$repoDbOpen.GetValue($repoDb)) 'Knowledge V2 repository opens its shop-scoped SQLite connection'
    $closedRepositoryConnections = [int]$closeRepositoryConnections.Invoke($null,[object[]]@([TimeSpan]::Zero))
    Assert-True ($closedRepositoryConnections -ge 1 -and !$repoDbOpen.GetValue($repoDb)) 'Repository sweeper closes an idle native handle without removing shop state'
    $null = $readRepositoryStatus.Invoke($null,[object[]]@($seller))
    Assert-True ([bool]$repoDbOpen.GetValue($repoDb)) 'Knowledge V2 reopens the same shop database after idle reclamation'

    # Verify the aggregate source-attachment budget across four independent shops.
    # Expired, unreferenced source files may be reclaimed; live evidence remains protected.
    $cacheServiceType = $bot.GetType('Bot.ChromeNs.VisionImageCacheService',$true)
    $trimGlobalSources = $cacheServiceType.GetMethod('TrimGlobalSourceAttachmentsForTesting',$flags)
    Assert-True ($null -ne $trimGlobalSources) 'Global source-attachment budget helper is available'
    [string[]]$globalBudgetPaths = [string[]]::new(8)
    [string[]]$globalBudgetShopKeys = [string[]]::new(8)
    for ($globalShopIndex = 0; $globalShopIndex -lt 4; $globalShopIndex++) {
        $globalShopKey = 'qn_' + [Guid]::NewGuid().ToString('N').Substring(0,12).ToLowerInvariant()
        $globalSeller = 'global-budget-seller-' + $globalShopIndex
        $globalShop = $shopCtor.Invoke([object[]]@(
            $globalShopKey,'qianniu',('stable-global-id-' + $globalShopIndex),
            $globalSeller,$true,$globalSeller))
        $null = $getOrCreateProfile.Invoke($originalProfiles,[object[]]@($globalShop))
        $globalShops.Add($globalShop)
        $globalSellers.Add($globalSeller)
        $globalShopRoot = [string]$defaultProvider.GetShopRoot($globalShop)
        $globalShopRoots.Add($globalShopRoot)
        $globalSourceDirectory = Join-Path ([string]$defaultProvider.GetKnowledgeRoot($globalShop)) 'vision-evidence'
        New-Item -ItemType Directory -Path $globalSourceDirectory -Force | Out-Null
        for ($fileIndex = 0; $fileIndex -lt 2; $fileIndex++) {
            $globalIndex = ($globalShopIndex * 2) + $fileIndex
            $attachmentId = [Guid]::NewGuid().ToString('N') + ('a' * 32)
            $globalPath = Join-Path $globalSourceDirectory ($attachmentId + '.source')
            [IO.File]::WriteAllBytes($globalPath,[byte[]]@(1,2,3,4))
            [IO.File]::SetLastWriteTimeUtc($globalPath,[DateTime]::UtcNow.AddDays(-31).AddMinutes($globalIndex))
            $globalBudgetPaths[$globalIndex] = $globalPath
            $globalBudgetShopKeys[$globalIndex] = $globalShopKey
        }
    }
    $globalTrimArgs = [object[]]::new(5)
    $globalTrimArgs[0] = $globalBudgetPaths
    $globalTrimArgs[1] = $globalBudgetShopKeys
    $globalTrimArgs[2] = [int]4
    $globalTrimArgs[3] = [long]1048576
    $globalTrimArgs[4] = [DateTime]::UtcNow.AddDays(-30)
    $trimGlobalSources.Invoke($null,$globalTrimArgs) | Out-Null
    $globalRemaining = @($globalBudgetPaths | Where-Object { [IO.File]::Exists($_) })
    Assert-True ($globalRemaining.Count -eq 4) 'Global source-attachment count budget applies across four shops'
    Assert-True (!( [IO.File]::Exists($globalBudgetPaths[0]) ) -and [IO.File]::Exists($globalBudgetPaths[7])) 'Global source cleanup evicts oldest expired unreferenced bytes first'

    # Stress the seven-day conversation mirror across four shops. The soft state
    # budget may evict timelines older than the 72-hour active context, but never
    # drops a recently active buyer just to satisfy the count target.
    $contextType = $bot.GetType('Bot.ChromeNs.ConversationContextStore',$true)
    $contextFlags = [Reflection.BindingFlags]'Public,NonPublic,Static'
    $contextStates = $contextType.GetField('States',$contextFlags).GetValue($null)
    $timelineStateType = $contextStates.GetType().GetGenericArguments()[1]
    $timelineFlags = [Reflection.BindingFlags]'Public,NonPublic,Instance'
    $timelineGetState = $contextType.GetMethod('GetState',$contextFlags)
    $timelineTurnType = $bot.GetType('Bot.ChromeNs.ConversationContextTurn',$true)
    $turnsField = $timelineStateType.GetField('Turns',$timelineFlags)
    $lastTouchedField = $timelineStateType.GetField('LastTouchedUtc',$timelineFlags)
    $metricsMethod = $contextType.GetMethod('GetTimelineCacheMetrics',$contextFlags)
    $sweepTimelines = $contextType.GetMethod('SweepInactiveTimelinesForTesting',$contextFlags)
    Assert-True ($null -ne $timelineGetState -and $null -ne $metricsMethod -and $null -ne $sweepTimelines) 'Conversation mirror pressure metrics and sweep are available'
    $contextStates.Clear()
    $timelineStates = [System.Collections.Generic.List[object]]::new()
    $timelineNow = [DateTime]::UtcNow
    for ($timelineShopIndex = 0; $timelineShopIndex -lt 4; $timelineShopIndex++) {
        $timelineScope = $enterScope.Invoke($null,[object[]]@($globalShops[$timelineShopIndex],$false))
        try {
            for ($buyerIndex = 0; $buyerIndex -lt 75; $buyerIndex++) {
                $buyerName = 'mirror-pressure-buyer-' + $timelineShopIndex + '-' + $buyerIndex
                $timeline = $timelineGetState.Invoke($null,[object[]]@($globalSellers[$timelineShopIndex],$buyerName))
                $turns = $turnsField.GetValue($timeline)
                for ($turnIndex = 0; $turnIndex -lt 100; $turnIndex++) {
                    $turn = [Activator]::CreateInstance($timelineTurnType,$true)
                    $turn.Role = 'user'
                    $turn.Text = 'cross-shop mirror pressure sample ' + $timelineShopIndex + '/' + $buyerIndex + '/' + $turnIndex
                    $turn.Timestamp = $timelineNow.AddMinutes(-$turnIndex)
                    $turn.MessageKey = 'mirror-pressure-' + $timelineShopIndex + '-' + $buyerIndex + '-' + $turnIndex
                    $turns.Add($turn)
                }
                $timelineStates.Add($timeline)
            }
        }
        finally {
            if ($null -ne $timelineScope) { $timelineScope.Dispose() }
        }
    }
    for ($timelineIndex = 0; $timelineIndex -lt $timelineStates.Count; $timelineIndex++) {
        if ($timelineIndex -lt 50) {
            $lastTouchedField.SetValue($timelineStates[$timelineIndex],$timelineNow.AddDays(-4))
        } else {
            $lastTouchedField.SetValue($timelineStates[$timelineIndex],$timelineNow)
        }
    }
    $sweepTimelines.Invoke($null,@()) | Out-Null
    $timelineMetricsArgs = [object[]]::new(4)
    $timelineMetricsArgs[0] = [int]0
    $timelineMetricsArgs[1] = [int]0
    $timelineMetricsArgs[2] = [long]0
    $timelineMetricsArgs[3] = [int]0
    $metricsMethod.Invoke($null,$timelineMetricsArgs) | Out-Null
    Assert-True ([int]$timelineMetricsArgs[0] -le 256) 'Conversation mirror soft cache limit applies across all four shops'
    Assert-True ([int]$timelineMetricsArgs[1] -ge 25000) 'Conversation mirror retains the active 72-hour buyer timelines and their turns'
    Assert-True ([long]$timelineMetricsArgs[2] -gt 1048576) 'Conversation mirror metrics account for cross-shop retained turn memory'
    Assert-True ([int]$timelineMetricsArgs[3] -ge 250) 'Conversation mirror never evicts the 72-hour active context to satisfy the soft limit'
    $contextStates.Clear()
    $timelineStates.Clear()

    foreach ($spec in @(
        @{ Type = $imageServiceType; Name = '_schemaReady' },
        @{ Type = $autoType; Name = '_schemaReady' },
        @{ Type = $learningType; Name = '_schemaReady' },
        @{ Type = $learningType; Name = '_initialized' }
    )) {
        $field = $spec.Type.GetField([string]$spec.Name,$flags)
        if ($null -ne $field) { $field.SetValue($null,0) }
    }
    $ensureAutoSchemaMethod.Invoke($null,[object[]]@()) | Out-Null

    # Seed a durable processing job with an expired worker lease, then recover,
    # retry and reclaim it. The stale lease must never publish or link image knowledge.
    $png = [Convert]::FromBase64String('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jKZkAAAAASUVORK5CYII=')
    $imageBytes = [byte[]]::new($png.Length + 1)
    [Array]::Copy($png,$imageBytes,$png.Length)
    $imageBytes[$imageBytes.Length - 1] = 1
    [string]$sourcePath = Join-Path $tempRoot 'buyer-original.png'
    [IO.File]::WriteAllBytes($sourcePath,$imageBytes)
    $imageSha = Get-Sha256 $imageBytes
    $ocrText = "商品A价格10元" + [Environment]::NewLine + "有效期30天" + [Environment]::NewLine + "图片原始证据完整。"
    $fallbackHitInfo = $buildFallbackMethod.Invoke($null,[object[]]@($ocrText))
    $fallbackHitInfo = [string]$fallbackHitInfo
    $expectedFallback = '商品A价格10元|有效期30天|图片原始证据完整。'
    Assert-True ( $fallbackHitInfo -eq $expectedFallback ) 'Each OCR line becomes one AND term joined with vertical bars'
    Assert-True ( [bool]$validHitInfoMethod.Invoke($null,[object[]]@($fallbackHitInfo)) ) 'OCR line terms remain a valid image knowledge AND rule'
    $unsafeOcr = "商品A|商品B" + [Environment]::NewLine + "价格:10元"
    $unsafeFallback = [string]$buildFallbackMethod.Invoke($null,[object[]]@($unsafeOcr))
    Assert-True ( $unsafeFallback -eq '商品A 商品B|价格 10元' ) 'OCR-supplied separators cannot inject extra hit-info terms'
    $normalizeOcrMethod = $imageServiceType.GetMethod('NormalizeOcrForDedup',$flags)
    $fingerprintA = [string]$normalizeOcrMethod.Invoke($null,[object[]]@("音乐会员" + [Environment]::NewLine + "年卡 ￥132"))
    $fingerprintB = [string]$normalizeOcrMethod.Invoke($null,[object[]]@("音乐会员 年卡 ￥132"))
    $fingerprintC = [string]$normalizeOcrMethod.Invoke($null,[object[]]@("音乐会员 年卡 ￥133"))
    Assert-True ( $fingerprintA -eq $fingerprintB ) 'OCR dedup ignores line wrapping and whitespace differences'
    Assert-True ( $fingerprintA -ne $fingerprintC ) 'OCR dedup retains different numeric values'
    $manualAnalyzeMethod = $autoType.GetMethod('AnalyzeForManualAsync',$flags)
    $manualFallbackTask = $manualAnalyzeMethod.Invoke($null,[object[]]@('missing-shop','missing-seller',$sourcePath,$ocrText))
    $manualFallback = $manualFallbackTask.GetAwaiter().GetResult()
    Assert-True ( !$manualFallback.Item1 -and $manualFallback.Item2 -eq $fallbackHitInfo -and [string]::IsNullOrWhiteSpace($manualFallback.Item3) ) 'Manual OCR fallback uses the same OCR-line AND rule and leaves image description empty'

    $jobIdInput = [Text.Encoding]::UTF8.GetBytes($shopKey + '|' + $messageKey)
    $jobId = Get-Sha256 $jobIdInput
    $oldLease = 'expired-worker-token'
    $oldTicks = [DateTime]::Now.AddMinutes(-15).Ticks
    $nowTicks = [DateTime]::Now.Ticks
    $db.Execute(
        "insert into VisualImageKnowledgeAutoImportJob (JobId,ShopKey,Seller,Buyer,MessageKey,OcrText,OcrImageSha256,OcrConfidence,OcrEngine,Status,LeaseToken,Attempts,NextAttemptAtTicks,CreatedAtTicks,UpdatedAtTicks,LastError) values (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
        $jobId,$shopKey,$seller,$buyer,$messageKey,$ocrText,$imageSha,0.98,'runtime-ocr',
        'processing',$oldLease,1,$oldTicks,$oldTicks,$oldTicks,'')
    $recoverStaleMethod.Invoke($null,[object[]]@()) | Out-Null
    $selectJobs = $autoType.GetMethod('SelectJobs',$flags)
    $selectJobArgs = [object[]]::new(2)
    $selectJobArgs[0] = [string]'where JobId = ?'
    $selectJobArgs[1] = [object[]]@([string]$jobId)
    $recoveredRows = $selectJobs.Invoke($null,$selectJobArgs)
    $recovered = $recoveredRows[0]
    Assert-True ( $recovered.Status -eq 'retry' -and [string]::IsNullOrWhiteSpace($recovered.LeaseToken) ) 'Expired image OCR worker lease is recovered into durable retry'
    $claim = $tryMarkProcessingMethod.Invoke($null,[object[]]@($recovered))
    $claim = [bool]$claim
    Assert-True ( $claim ) 'Recovered OCR job can be claimed by a new worker'
    $leaseOne = [string]$recovered.LeaseToken
    Assert-True ( $leaseOne.Length -eq 32 -and $leaseOne -ne $oldLease ) 'New OCR worker receives a fresh lease token'
    $retryOne = $markRetryMethod.Invoke($null,[object[]]@($recovered,'simulated transient OCR evidence storage failure'))
    $retryOne = [bool]$retryOne
    Assert-True ( $retryOne ) 'Current OCR worker can persist a retry after a transient failure'
    $db.Execute('update VisualImageKnowledgeAutoImportJob set NextAttemptAtTicks = ? where JobId = ?',[DateTime]::Now.Ticks,$jobId)
    $selectRetryArgs = [object[]]::new(2)
    $selectRetryArgs[0] = [string]'where JobId = ?'
    $selectRetryArgs[1] = [object[]]@([string]$jobId)
    $retryRows = $selectJobs.Invoke($null,$selectRetryArgs)
    $retryJob = $retryRows[0]
    $retryClaimed = $tryMarkProcessingMethod.Invoke($null,[object[]]@($retryJob))
    Assert-True ( [bool]$retryClaimed ) 'OCR retry can be claimed after its backoff is due'
    $leaseTwo = [string]$retryJob.LeaseToken
    Assert-True ( $leaseTwo.Length -eq 32 -and $leaseTwo -ne $leaseOne ) 'Every OCR retry receives a distinct worker lease'
    $oldLeaseCurrent = $isLeaseCurrentMethod.Invoke($null,[object[]]@($recovered))
    Assert-True ( -not [bool]$oldLeaseCurrent ) 'Old OCR worker loses authority after retry claim'

    $staleEntry = New-ImageEntry 'stale-auto-import-image' $ocrText $fallbackHitInfo $ocrText
    $staleSaveRejected = $false
    try {
        $saveAutomaticMethod.Invoke($null,[object[]]@($shopKey,$seller,$staleEntry,$sourcePath,$jobId,$leaseOne)) | Out-Null
    } catch { $staleSaveRejected = $true }
    Assert-True ( $staleSaveRejected ) 'Expired OCR worker cannot commit an image knowledge row with its old lease'

    $savedEntry = New-ImageEntry 'image-auto-import-lifecycle' $ocrText $fallbackHitInfo $ocrText
    $saved = $saveAutomaticMethod.Invoke($null,[object[]]@($shopKey,$seller,$savedEntry,$sourcePath,$jobId,$leaseTwo))
    Assert-True ( $null -ne $saved -and $saved.Enabled -and $saved.EntityId -eq 'image-auto-import-lifecycle' ) 'Current OCR worker atomically saves and enables image knowledge'

    # A different image file with the same normalized OCR must not create a second
    # automatic image-knowledge record. The second source must have a distinct SHA
    # so this specifically exercises OCR deduplication rather than image-hash dedup.
    [string]$duplicateSourcePath = Join-Path $tempRoot 'buyer-original-duplicate.png'
    $duplicateImageBytes = [byte[]]::new($imageBytes.Length + 1)
    [Array]::Copy($imageBytes,$duplicateImageBytes,$imageBytes.Length)
    $duplicateImageBytes[$duplicateImageBytes.Length - 1] = 2
    [IO.File]::WriteAllBytes($duplicateSourcePath,$duplicateImageBytes)
    $duplicateImageSha = Get-Sha256 $duplicateImageBytes
    Assert-True ( $duplicateImageSha -ne $imageSha ) 'OCR duplicate fixture uses a different source image hash'
    $duplicateOcr = $ocrText.Replace([Environment]::NewLine,' ')
    $duplicateEntry = New-ImageEntry 'image-auto-import-duplicate' $duplicateOcr $fallbackHitInfo $duplicateOcr
    $duplicateSaved = $saveAutomaticMethod.Invoke($null,[object[]]@(
        $shopKey,$seller,$duplicateEntry,$duplicateSourcePath,$jobId,$leaseTwo))
    Assert-True ( $null -ne $duplicateSaved -and $duplicateSaved.EntityId -eq $saved.EntityId ) 'Different source image with identical normalized OCR reuses the existing knowledge and skips auto-add'

    # Archive the exact original buyer attachment, then link OCR to the same message,
    # image digest and newly saved image-knowledge identity under the active lease.
    $attachmentIdInput = [Text.Encoding]::UTF8.GetBytes('vision-source-attachment|' + $shopKey + '|' + $messageKey)
    $attachmentId = Get-Sha256 $attachmentIdInput
    $sourceSha = Get-Sha256 $imageBytes
    $sourceAttachmentPath = Join-Path $sourceDirectory ($attachmentId + '.source')
    [IO.File]::WriteAllBytes($sourceAttachmentPath,$imageBytes)
    $attachmentArgs = [object[]]@(
        $shopKey,$seller,$buyer,$messageKey,$attachmentId,$sourceSha,'image/png',[long]$imageBytes.Length,$imageSha,[DateTime]::Now.Ticks
    )
    $recordSourceAttachmentMethod.Invoke($null,$attachmentArgs) | Out-Null

    $ocr = [Activator]::CreateInstance($ocrType,$true)
    $ocr.Success = $true
    $ocr.Text = $ocrText
    $ocr.Confidence = 0.98
    $ocr.Engine = 'runtime-ocr'
    $ocr.ImageSha256 = $imageSha
    $staleLinkRejected = $false
    try {
        $recordKnowledgeLinkMethod.Invoke($null,[object[]]@($recovered,$saved)) | Out-Null
    } catch { $staleLinkRejected = $true }
    Assert-True ( $staleLinkRejected ) 'Expired OCR worker cannot attach a stale message-to-image knowledge link'
    $linked = $recordKnowledgeLinkMethod.Invoke($null,[object[]]@($retryJob,$saved))
    $linked = [bool]$linked
    Assert-True ( -not $linked ) 'Current OCR worker records a live message-to-image evidence link'
    $terminal = $markTerminalMethod.Invoke($null,[object[]]@($retryJob,'completed','runtime OCR import complete'))
    Assert-True ( [bool]$terminal ) 'OCR job terminal completion is persisted with the current lease'

    $getObservation = $learningType.GetMethod('GetObservationForMessageKeys',$flags)
    $observation = $getObservation.Invoke($null,[object[]]@($shopKey,$seller,$buyer,[string[]]@($messageKey)))
    Assert-True ($null -ne $observation -and $observation.OcrImageSha256 -eq $imageSha -and $observation.MatchedImageKnowledgeId -eq $saved.EntityId -and $observation.SourceAttachmentId -eq $attachmentId -and $observation.SourceAttachmentSha256 -eq $sourceSha) 'Original attachment, OCR result and image knowledge are linked to the exact buyer message'

    # Confirm that the image bytes and OCR metadata survive a real local/cloud
    # acknowledgement round trip before exercising delete and restore semantics.
    $cloudRequest = $buildCloudSyncMethod.Invoke($null,[object[]]@($shopKey,$seller))
    Assert-True ( $cloudRequest['upserts'].Count -eq 1 -and $cloudRequest['deletes'].Count -eq 0 ) 'Image knowledge emits a bounded original-image upsert'
    $firstUpsert = $cloudRequest['upserts'][0].DeepClone()
    $firstUpsert['revision'] = 5
    $firstAck = New-CloudResponse $shopKey 5 $firstUpsert $null
    $applyCloudSyncMethod.Invoke($null,[object[]]@($shopKey,$seller,$firstAck)) | Out-Null
    $acknowledged = Get-ImageEntry $shopKey $seller $saved.EntityId
    Assert-True ( $null -ne $acknowledged -and -not $acknowledged.SyncDirty -and $acknowledged.CloudRevision -eq 5 ) 'Cloud image acknowledgement commits its revision without losing the local original'

    $messageRef = $buildMessageReferenceMethod.Invoke($null,[object[]]@($shopKey,$messageKey))
    $messageRef = [string]$messageRef
    $v2Message = New-V2EvidenceRecord 'v2-image-message-evidence' '图片消息证据' '来自原始图片消息的知识' @() @($messageRef)
    $v2Image = New-V2EvidenceRecord 'v2-image-knowledge-evidence' '图片知识证据' '来自图片知识记录的知识' @($saved.EntityId) @()
    $v2ListType = [System.Collections.Generic.List[object]].GetGenericTypeDefinition().MakeGenericType([type[]]@($v2RecordType))
    $v2Records = [Activator]::CreateInstance($v2ListType)
    $v2Records.Add($v2Message)
    $v2Records.Add($v2Image)
    $replaceAllV2Args = [object[]]::new(2)
    $replaceAllV2Args[0] = [string]$seller
    $replaceAllV2Args[1] = $v2Records
    $replaceAllV2Method.Invoke($null,$replaceAllV2Args) | Out-Null

    $withdrawn = $markObservationWithdrawnMethod.Invoke($null,[object[]]@($shopKey,$seller,$buyer,$messageKey))
    $withdrawn = [bool]$withdrawn
    Assert-True ( $withdrawn ) 'Original image message withdrawal commits its durable observation tombstone and V2 evidence revocation'
    Assert-True ( -not [IO.File]::Exists($sourceAttachmentPath) ) 'Original source attachment bytes are deleted after withdrawal'
    $withdrawnObservation = $getObservation.Invoke($null,[object[]]@($shopKey,$seller,$buyer,[string[]]@($messageKey)))
    Assert-True ( $withdrawnObservation.Status -eq '图片已撤回' -and [string]::IsNullOrWhiteSpace($withdrawnObservation.SourceAttachmentId) ) 'Withdrawal retains an audit digest but removes the original attachment pointer'
    $messageKnowledge = Get-V2Record $seller 'v2-image-message-evidence'
    Assert-True ( $null -ne $messageKnowledge -and !$messageKnowledge.Enabled -and $messageKnowledge.Status -eq 'disabled' ) 'Knowledge V2 fact tied to the withdrawn message is disabled'
    $isWithdrawn = $isObservationWithdrawnMethod.Invoke($null,[object[]]@($shopKey,$seller,$buyer,$messageKey))
    Assert-True ( [bool]$isWithdrawn ) 'Withdrawn message cannot be reintroduced by a later OCR pass'

    $deleted = $deleteImageMethod.Invoke($null,[object[]]@($shopKey,$seller,$saved.EntityId))
    $deleted = [bool]$deleted
    Assert-True ( $deleted ) 'Image knowledge delete commits its local tombstone'
    $deletedEntry = Get-ImageEntry $shopKey $seller $saved.EntityId
    Assert-True ( $null -eq $deletedEntry ) 'Deleted image knowledge is absent from the active corpus'
    $imageKnowledge = Get-V2Record $seller 'v2-image-knowledge-evidence'
    Assert-True ( $null -ne $imageKnowledge -and !$imageKnowledge.Enabled -and $imageKnowledge.Status -eq 'disabled' ) 'Knowledge V2 fact tied to deleted image knowledge is disabled'
    $selectTombstonesMethod = $imageServiceType.GetMethod('SelectTombstones',$flags)
    $tombstoneArgs = [object[]]::new(2)
    $tombstoneArgs[0] = [string]'where EntityId = ? and ShopKey = ? and Seller = ? limit 1'
    $tombstoneArgs[1] = [object[]]@([string]$saved.EntityId,[string]$shopKey,[string]$seller)
    $deletedTombstones = $selectTombstonesMethod.Invoke($null,$tombstoneArgs)
    $deletedTombstone = $deletedTombstones[0]
    $tombstoneState = 'missing'
    if ($null -ne $deletedTombstone) {
        $tombstoneState = 'id=' + $deletedTombstone.EntityId + '; ticks=' + $deletedTombstone.DeletedAtTicks + '; cloudRevision=' + $deletedTombstone.CloudRevision + '; dirty=' + $deletedTombstone.SyncDirty + '; identityRetiredOnly=' + $deletedTombstone.IdentityRetiredOnly + '; dependentRevoked=' + $deletedTombstone.DependentKnowledgeRevoked
        $toUtcIsoMethod = $imageServiceType.GetMethod('ToUtcIso',$flags)
        $timeArgs = [object[]]::new(1)
        $timeArgs[0] = [long]$deletedTombstone.DeletedAtTicks
        try { $tombstoneState += '; iso=' + [string]$toUtcIsoMethod.Invoke($null,$timeArgs) }
        catch { $tombstoneState += '; isoError=' + $_.Exception.ToString() }
    }
    Assert-True ( $null -ne $deletedTombstone -and $deletedTombstone.SyncDirty -and -not $deletedTombstone.IdentityRetiredOnly ) ('Image deletion persists an outgoing cloud tombstone; ' + $tombstoneState)
    $baseTombstoneArgs = [object[]]::new(2)
    $baseTombstoneArgs[0] = [string]'where ShopKey = ? and Seller = ?'
    $baseTombstoneArgs[1] = [object[]]@([string]$shopKey,[string]$seller)
    $dirtyTombstoneArgs = [object[]]::new(2)
    $dirtyTombstoneArgs[0] = [string]'where ShopKey = ? and Seller = ? and SyncDirty = 1'
    $dirtyTombstoneArgs[1] = [object[]]@([string]$shopKey,[string]$seller)
    $identityTombstoneArgs = [object[]]::new(2)
    $identityTombstoneArgs[0] = [string]'where ShopKey = ? and Seller = ? and IdentityRetiredOnly = 0'
    $identityTombstoneArgs[1] = [object[]]@([string]$shopKey,[string]$seller)
    $filteredTombstoneArgs = [object[]]::new(2)
    $filteredTombstoneArgs[0] = [string]'where ShopKey = ? and Seller = ? and SyncDirty = 1 and IdentityRetiredOnly = 0 order by DeletedAtTicks asc, EntityId asc'
    $filteredTombstoneArgs[1] = [object[]]@([string]$shopKey,[string]$seller)
    $baseTombstones = $selectTombstonesMethod.Invoke($null,$baseTombstoneArgs)
    $dirtyTombstones = $selectTombstonesMethod.Invoke($null,$dirtyTombstoneArgs)
    $identityTombstones = $selectTombstonesMethod.Invoke($null,$identityTombstoneArgs)
    $filteredBeforeBuild = $selectTombstonesMethod.Invoke($null,$filteredTombstoneArgs)
    $deleteRequest = $buildCloudSyncMethod.Invoke($null,[object[]]@($shopKey,$seller))
    $filteredAfterBuild = $selectTombstonesMethod.Invoke($null,$filteredTombstoneArgs)
    $deleteIds = @($deleteRequest['deletes'] | ForEach-Object { [string]$_.id })
    Assert-True ( $deleteIds.Count -eq 1 -and $deleteIds[0] -eq $saved.EntityId ) ('Image deletion is retained as a cloud-sync tombstone; deletes=' + $deleteIds.Count + '; base=' + $baseTombstones.Count + '; dirty=' + $dirtyTombstones.Count + '; identity=' + $identityTombstones.Count + '; filteredBefore=' + $filteredBeforeBuild.Count + '; filteredAfter=' + $filteredAfterBuild.Count + '; tombstone=' + $tombstoneState)

    $staleUpsert = $firstUpsert.DeepClone()
    $staleUpsert['revision'] = 5
    $staleResponse = New-CloudResponse $shopKey 5 $staleUpsert $null
    $applyCloudSyncMethod.Invoke($null,[object[]]@($shopKey,$seller,$staleResponse)) | Out-Null
    $staleUpsertEntry = Get-ImageEntry $shopKey $seller $saved.EntityId
    Assert-True ( $null -eq $staleUpsertEntry ) 'Stale cloud upsert cannot resurrect a pending local image delete'

    $restoreEntry = New-ImageEntry $saved.EntityId $ocrText $fallbackHitInfo $ocrText
    $saveMethod = $imageServiceType.GetMethods($flags) | Where-Object {
        $_.Name -eq 'Save' -and $_.GetParameters().Count -eq 4
    } | Select-Object -First 1
    if ($null -eq $saveMethod) { throw 'Public image knowledge Save method was not found.' }
    $restored = $saveMethod.Invoke($null,[object[]]@($shopKey,$seller,$restoreEntry,$sourcePath))
    Assert-True ($null -ne $restored -and $restored.Enabled -and $restored.CloudRevision -eq 5 -and $restored.EvidenceRevocationPending) 'Explicit same-ID restore carries the delete revision and requires dependent evidence review'
    $reconcileEvidenceMethod.Invoke($null,[object[]]@($shopKey,$seller)) | Out-Null
    $restored = Get-ImageEntry $shopKey $seller $saved.EntityId
    Assert-True ( $null -ne $restored -and !$restored.EvidenceRevocationPending ) 'Restore reconciliation durably clears its evidence-revocation outbox'
    $messageKnowledge = Get-V2Record $seller 'v2-image-message-evidence'
    $imageKnowledge = Get-V2Record $seller 'v2-image-knowledge-evidence'
    Assert-True ( !$messageKnowledge.Enabled -and !$imageKnowledge.Enabled ) 'Restoring image bytes never silently re-enables facts revoked by the prior withdrawal/delete'

    $restoreRequest = $buildCloudSyncMethod.Invoke($null,[object[]]@($shopKey,$seller))
    Assert-True ( $restoreRequest['upserts'].Count -eq 1 -and [long]$restoreRequest['upserts'][0]['base_revision'] -eq 5 ) 'Explicit restore is uploaded against the acknowledged delete revision'
    $restoreUpsert = $restoreRequest['upserts'][0].DeepClone()
    $restoreUpsert['revision'] = 6
    $restoreAck = New-CloudResponse $shopKey 6 $restoreUpsert $null
    $applyCloudSyncMethod.Invoke($null,[object[]]@($shopKey,$seller,$restoreAck)) | Out-Null
    $restored = Get-ImageEntry $shopKey $seller $saved.EntityId
    Assert-True ( $null -ne $restored -and $restored.CloudRevision -eq 6 -and !$restored.SyncDirty ) 'Cloud acknowledgement commits the explicit restore at a newer revision'

    $staleDelete = [Activator]::CreateInstance($jObjectType)
    $staleDelete['id'] = [Activator]::CreateInstance($jValueType,[object[]]@([string]$saved.EntityId))
    $staleDelete['revision'] = [Activator]::CreateInstance($jValueType,[object[]]@([long]5))
    $staleDelete['deleted_at'] = [Activator]::CreateInstance($jValueType,[object[]]@([string][DateTime]::UtcNow.ToString('o')))
    $staleDeleteResponse = New-CloudResponse $shopKey 6 $null $staleDelete
    $applyCloudSyncMethod.Invoke($null,[object[]]@($shopKey,$seller,$staleDeleteResponse)) | Out-Null
    $restored = Get-ImageEntry $shopKey $seller $saved.EntityId
    Assert-True ( $null -ne $restored -and $restored.CloudRevision -eq 6 ) 'Out-of-order cloud delete cannot roll back a newer restored image'

    Write-Host 'Image knowledge lifecycle passed: OCR retry leases, original attachment, message withdrawal, V2 revocation, cloud tombstone and explicit restore.'
}
finally {
    if ($null -ne $scope) { try { $scope.Dispose() } catch { } }
    if ($null -ne $dbField -and $null -ne $originalDb) { try { $dbField.SetValue($null,$originalDb) } catch { } }
    if (-not [string]::IsNullOrWhiteSpace($registryPath)) {
        try {
            if ($registryExisted) { [IO.File]::WriteAllBytes($registryPath,$registryBackup) }
            else { Remove-Item -LiteralPath $registryPath -Force -ErrorAction SilentlyContinue }
        } catch { }
    }
    foreach ($globalShopRoot in $globalShopRoots) {
        if (-not [string]::IsNullOrWhiteSpace($globalShopRoot)) {
            Remove-Item -LiteralPath $globalShopRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($defaultShopRoot)) {
        Remove-Item -LiteralPath $defaultShopRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
}
