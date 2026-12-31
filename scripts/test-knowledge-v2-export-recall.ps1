# Read-only Knowledge V2 export self-recall audit (Windows PowerShell 5.1).
# Uses the compiled production parser and recall index. No live message,
# database import, AI request, order/image evidence or send path is invoked.
# Output contains aggregate counts only; never prints titles, aliases or IDs.
param(
    [Parameter(Mandatory=$true)][string]$ExportFile,
    [string]$BotAssembly = 'src\Bot\bin\x64\Release\Bot.exe',
    [ValidateRange(0,100)][int]$MaxAliasesPerRecord = 20,
    [ValidateRange(1,100000)][int]$MaxQuestions = 20000
)
$ErrorActionPreference = 'Stop'

try {
    $assemblyPath = (Resolve-Path -LiteralPath $BotAssembly).Path
    $jsonPath = (Resolve-Path -LiteralPath $ExportFile).Path
    $jsonDll = Join-Path (Split-Path -Parent $assemblyPath) 'Newtonsoft.Json.dll'
    [void][Reflection.Assembly]::LoadFrom($jsonDll)
    $assembly = [Reflection.Assembly]::LoadFrom($assemblyPath)
    $recordType = $assembly.GetType('Bot.Knowledge.KnowledgeV2Record', $true)
    $service = $assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Service', $true)
    $semantics = $assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Semantics', $true)
    $flags = [Reflection.BindingFlags]'Public,NonPublic,Static'
    $listType = [System.Collections.Generic.List[string]].GetGenericTypeDefinition().MakeGenericType([type[]]@($recordType))
    $root = [Newtonsoft.Json.Linq.JObject]::Parse([IO.File]::ReadAllText($jsonPath))
    $exportRecords = $root['Records']
    if ($null -eq $exportRecords -or $exportRecords.Type -ne [Newtonsoft.Json.Linq.JTokenType]::Array) {
        throw 'Invalid export structure'
    }
    $sourceRecords = $exportRecords.ToObject($listType)
    $records = [Activator]::CreateInstance($listType)
    foreach ($record in $sourceRecords) {
        if ($null -ne $record -and $record.Enabled -and $record.Status -eq 'active') {
            $records.Add($record)
        }
    }
    $queryType = $assembly.GetType('Bot.Knowledge.KnowledgeV2Query', $true)
    $strategyRuleType = $assembly.GetType('Bot.Knowledge.KnowledgeV2StrategyRule', $true)
    $strategyListType = [System.Collections.Generic.List``1].MakeGenericType($strategyRuleType)
    $strategyShop = $queryType.GetProperty('StrategyShopId', [Reflection.BindingFlags]'Instance,Public,NonPublic')
    $strategyRules = $queryType.GetProperty('StrategyRules', [Reflection.BindingFlags]'Instance,Public,NonPublic')
    $ambiguous = $queryType.GetProperty('RecallBudgetAmbiguous', [Reflection.BindingFlags]'Instance,Public,NonPublic')
    $parse = $semantics.GetMethod('Parse', $flags)
    $applicable = $semantics.GetMethod('IsApplicable', $flags)
    $build = $service.GetMethod('BuildSnapshot', $flags)
    $recall = $service.GetMethod('Recall', $flags)
    $score = $service.GetMethod('Score', $flags)
    if ($null -eq $parse -or $null -eq $applicable -or $null -eq $build -or $null -eq $recall -or $null -eq $score) {
        throw 'Unsupported compiled engine'
    }
    $snapshot = $build.Invoke($null,[object[]]@('offline-recall-audit', $records))
    $summary = [ordered]@{
        audit = 'export_self_recall_and_ranking'
        engine_sha256 = (Get-FileHash -LiteralPath $assemblyPath -Algorithm SHA256).Hash.ToLowerInvariant()
        total_records = $sourceRecords.Count
        active_records = $records.Count
        questions = 0
        title_questions = 0
        alias_questions = 0
        parse_failed = 0
        reference_in_recall = 0
        reference_applicable = 0
        reference_recalled_and_applicable = 0
        reference_not_applicable = 0
        scored_questions = 0
        reference_scored = 0
        reference_top1 = 0
        reference_top5 = 0
        reference_top10 = 0
        reciprocal_rank_sum = 0.0
        mean_reciprocal_rank = 0.0
        ambiguous_recall = 0
        no_candidates = 0
        score_filtered_candidates = 0
        alias_limit_per_record = $MaxAliasesPerRecord
        question_limit = $MaxQuestions
        question_limit_reached = $false
    }
    for ($i = 0; $i -lt $records.Count; $i++) {
        $record = $records[$i]
        $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $questions = New-Object 'System.Collections.Generic.List[object]'
        if (-not [string]::IsNullOrWhiteSpace($record.Title)) {
            [void]$seen.Add($record.Title.Trim())
            $questions.Add(@{kind='title'; text=$record.Title.Trim()})
        }
        $aliasCount = 0
        foreach ($alias in $record.Aliases) {
            if ($aliasCount -ge $MaxAliasesPerRecord) { break }
            if (-not [string]::IsNullOrWhiteSpace($alias) -and $seen.Add($alias.Trim())) {
                $questions.Add(@{kind='alias'; text=$alias.Trim()})
                $aliasCount++
            }
        }
        foreach ($entry in $questions) {
            if ($summary.questions -ge $MaxQuestions) {
                $summary.question_limit_reached = $true
                break
            }
            $summary.questions++
            if ($entry.kind -eq 'title') { $summary.title_questions++ } else { $summary.alias_questions++ }
            $query = $parse.Invoke($null,[object[]]@($entry.text,$null))
            if ($null -eq $query) { $summary.parse_failed++; continue }
            # Production parses attach one immutable ShopId-scoped strategy snapshot
            # before recall/applicability. Reproduce that boundary for this offline
            # audit; an empty rule set means inherit the normal shop defaults.
            $strategyShop.SetValue($query, 'offline-recall-audit', $null)
            $strategyRules.SetValue($query, [Activator]::CreateInstance($strategyListType), $null)
            $indices = $recall.Invoke($null,[object[]]@('', $snapshot, $query))
            $isRecalled = $indices.Contains($i)
            if ($isRecalled) { $summary.reference_in_recall++ }
            if ($indices.Count -eq 0) { $summary.no_candidates++ }
            if ($null -ne $ambiguous -and $ambiguous.GetValue($query,$null)) { $summary.ambiguous_recall++ }

            # Recall returns an unordered HashSet. Re-score its candidates with
            # the production Score method and apply a deterministic score/ID sort
            # to measure self-query ranking (title/alias -> source record).
            $ranked = New-Object 'System.Collections.Generic.List[object]'
            foreach ($candidateId in $indices) {
                if ($candidateId -lt 0 -or $candidateId -ge $records.Count) { continue }
                $candidate = $records[$candidateId]
                $match = $score.Invoke($null,[object[]]@('offline-recall-audit', $candidate, $query))
                if ($null -ne $match) {
                    $ranked.Add([pscustomobject]@{ Id=[int]$candidateId; Score=[double]$match.Score })
                } else { $summary.score_filtered_candidates++ }
            }
            $summary.scored_questions++
            $ranked = @($ranked | Sort-Object @{Expression='Score';Descending=$true}, @{Expression='Id';Descending=$false})
            $referenceRank = 0
            for ($rankIndex = 0; $rankIndex -lt $ranked.Count; $rankIndex++) {
                if ($ranked[$rankIndex].Id -eq $i) { $referenceRank = $rankIndex + 1; break }
            }
            if ($referenceRank -gt 0) {
                $summary.reference_scored++
                $summary.reciprocal_rank_sum += (1.0 / $referenceRank)
                if ($referenceRank -eq 1) { $summary.reference_top1++ }
                if ($referenceRank -le 5) { $summary.reference_top5++ }
                if ($referenceRank -le 10) { $summary.reference_top10++ }
            }

            $argsForScope = [object[]]@($record,$query,'')
            $scopeOkay = $applicable.Invoke($null,$argsForScope)
            if ($scopeOkay) {
                $summary.reference_applicable++
                if ($isRecalled) { $summary.reference_recalled_and_applicable++ }
            } else { $summary.reference_not_applicable++ }
        }
        if ($summary.question_limit_reached) { break }
    }
    if ($summary.scored_questions -gt 0) {
        $summary.mean_reciprocal_rank = [Math]::Round($summary.reciprocal_rank_sum / $summary.scored_questions, 6)
    }
    $summary | ConvertTo-Json -Depth 3
} catch {
    # Never print exception messages: reflection/provider errors can include private
    # record content. Type and script line are sufficient to localize a failure.
    $failureType = $_.Exception.GetType().FullName
    $innerType = if ($null -ne $_.Exception.InnerException) { $_.Exception.InnerException.GetType().FullName } else { 'none' }
    $failureLine = $_.InvocationInfo.ScriptLineNumber
    throw ("Offline export recall audit failed at script line {0} (exception={1}; inner={2}). No record content was printed." -f $failureLine,$failureType,$innerType)
}
