# Compiled-engine synthetic semantic paraphrase benchmark.
# This fixture is synthetic and independent of production buyer messages.
param(
    [Parameter(Mandatory=$true)][string]$BenchmarkFile,
    [string]$BotAssembly = 'src\Bot\bin\x64\Release\Bot.exe'
)
$ErrorActionPreference = 'Stop'
try {
    $assemblyPath = (Resolve-Path -LiteralPath $BotAssembly).Path
    $benchmarkPath = (Resolve-Path -LiteralPath $BenchmarkFile).Path
    $jsonDll = Join-Path (Split-Path -Parent $assemblyPath) 'Newtonsoft.Json.dll'
    [void][Reflection.Assembly]::LoadFrom($jsonDll)
    $assembly = [Reflection.Assembly]::LoadFrom($assemblyPath)
    $recordType = $assembly.GetType('Bot.Knowledge.KnowledgeV2Record', $true)
    $policyType = $assembly.GetType('Bot.Knowledge.KnowledgeV2RecordPolicy', $true)
    $service = $assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Service', $true)
    $semantics = $assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Semantics', $true)
    $flags = [Reflection.BindingFlags]'Public,NonPublic,Static'
    $recordsType = [System.Collections.Generic.List``1].MakeGenericType($recordType)
    $strategyRuleType = $assembly.GetType('Bot.Knowledge.KnowledgeV2StrategyRule', $true)
    $strategyListType = [System.Collections.Generic.List``1].MakeGenericType($strategyRuleType)
    $parse = $semantics.GetMethod('Parse', $flags)
    $build = $service.GetMethod('BuildSnapshot', $flags)
    $recall = $service.GetMethod('Recall', $flags)
    $score = $service.GetMethod('Score', $flags)
    $generalDefault = $policyType.GetMethod('GeneralDefault', $flags)
    $queryType = $assembly.GetType('Bot.Knowledge.KnowledgeV2Query', $true)
    $strategyShop = $queryType.GetProperty('StrategyShopId', [Reflection.BindingFlags]'Instance,Public,NonPublic')
    $strategyRules = $queryType.GetProperty('StrategyRules', [Reflection.BindingFlags]'Instance,Public,NonPublic')
    $ambiguous = $queryType.GetProperty('RecallBudgetAmbiguous', [Reflection.BindingFlags]'Instance,Public,NonPublic')
    if ($null -eq $parse -or $null -eq $build -or $null -eq $recall -or $null -eq $score -or $null -eq $generalDefault) {
        throw 'Unsupported compiled engine'
    }
    $root = [Newtonsoft.Json.Linq.JObject]::Parse([IO.File]::ReadAllText($benchmarkPath))
    $cases = $root['Cases']
    if ($null -eq $cases -or $cases.Type -ne [Newtonsoft.Json.Linq.JTokenType]::Array -or $cases.Count -lt 8) {
        throw 'Invalid synthetic benchmark fixture'
    }
    $records = [Activator]::CreateInstance($recordsType)
    $queries = New-Object 'System.Collections.Generic.List[object]'
    foreach ($case in $cases) {
        $record = [Activator]::CreateInstance($recordType)
        $record.Id = [string]$case['Id']
        $record.Title = [string]$case['Title']
        $record.Subject = [string]$case['Subject']
        $record.Intent = 'general'
        $record.Predicate = 'general'
        $record.Answer = [string]$case['Answer']
        $record.ShortAnswer = $record.Answer
        $record.Type = 'business_fact'
        $record.SourceType = 'manual_confirmed'
        $record.Authority = 1.0
        $record.Confidence = 1.0
        $record.RiskLevel = 'normal'
        $record.Enabled = $true
        $record.Status = 'active'
        $record.Policy = $generalDefault.Invoke($null, @())
        $record.CreatedAt = [DateTime]::UtcNow
        $record.UpdatedAt = $record.CreatedAt
        $record.LastVerifiedAt = $record.CreatedAt
        foreach ($alias in $case['Aliases']) {
            if (-not [string]::IsNullOrWhiteSpace([string]$alias)) { $record.Aliases.Add([string]$alias) }
        }
        $targetIndex = $records.Count
        $records.Add($record)
        $queryNumber = 0
        foreach ($queryText in $case['Queries']) {
            $queryNumber++
            if ([string]::IsNullOrWhiteSpace([string]$queryText)) { throw 'Empty synthetic query' }
            $queries.Add([pscustomobject]@{ TargetIndex=$targetIndex; Text=[string]$queryText; CaseId=[string]$case['Id']; QueryIndex=$queryNumber })
        }
    }
    $snapshot = $build.Invoke($null, [object[]]@('synthetic-paraphrase-benchmark', $records))
    $summary = [ordered]@{
        benchmark = [string]$root['Benchmark']
        engine_sha256 = (Get-FileHash -LiteralPath $assemblyPath -Algorithm SHA256).Hash.ToLowerInvariant()
        synthetic_records = $records.Count
        queries = $queries.Count
        parsed_queries = 0
        target_recalled = 0
        target_top1 = 0
        target_top5 = 0
        target_top10 = 0
        reciprocal_rank_sum = 0.0
        mean_reciprocal_rank = 0.0
        no_candidates = 0
        ambiguous_recall = 0
        score_filtered_candidates = 0
        target_not_recalled = 0
        failed_query_ids = @()
        top1_miss_query_ids = @()
    }
    foreach ($item in $queries) {
        $query = $parse.Invoke($null, [object[]]@($item.Text, $null))
        if ($null -eq $query) { continue }
        $summary.parsed_queries++
        $strategyShop.SetValue($query, 'synthetic-paraphrase-benchmark', $null)
        $strategyRules.SetValue($query, [Activator]::CreateInstance($strategyListType), $null)
        $indices = $recall.Invoke($null, [object[]]@('', $snapshot, $query))
        if ($indices.Count -eq 0) { $summary.no_candidates++ }
        if ($null -ne $ambiguous -and $ambiguous.GetValue($query, $null)) { $summary.ambiguous_recall++ }
        $ranked = New-Object 'System.Collections.Generic.List[object]'
        foreach ($candidateId in $indices) {
            if ($candidateId -lt 0 -or $candidateId -ge $records.Count) { continue }
            $match = $score.Invoke($null, [object[]]@('', $records[$candidateId], $query))
            if ($null -ne $match) {
                $ranked.Add([pscustomobject]@{ Id=[int]$candidateId; Score=[double]$match.Score })
            } else { $summary.score_filtered_candidates++ }
        }
        $ranked = @($ranked | Sort-Object @{Expression='Score';Descending=$true}, @{Expression='Id';Descending=$false})
        $rank = 0
        for ($i = 0; $i -lt $ranked.Count; $i++) {
            if ($ranked[$i].Id -eq $item.TargetIndex) { $rank = $i + 1; break }
        }
        if ($rank -gt 0) {
            $summary.target_recalled++
            $summary.reciprocal_rank_sum += (1.0 / $rank)
            if ($rank -eq 1) { $summary.target_top1++ }
            else { $summary.top1_miss_query_ids += ('{0}/q{1}' -f $item.CaseId,$item.QueryIndex) }
            if ($rank -le 5) { $summary.target_top5++ }
            if ($rank -le 10) { $summary.target_top10++ }
        } else {
            $summary.target_not_recalled++
            $summary.failed_query_ids += ('{0}/q{1}' -f $item.CaseId,$item.QueryIndex)
        }
    }
    if ($summary.parsed_queries -gt 0) {
        $summary.mean_reciprocal_rank = [Math]::Round($summary.reciprocal_rank_sum / $summary.parsed_queries, 6)
    }
    $summary | ConvertTo-Json -Depth 4
    $count = [double]$summary.queries
    $targetRecallRate = if ($count -gt 0) { $summary.target_recalled / $count } else { 0.0 }
    $top5Rate = if ($count -gt 0) { $summary.target_top5 / $count } else { 0.0 }
    $top1Rate = if ($count -gt 0) { $summary.target_top1 / $count } else { 0.0 }
    $benchmarkFailed = ($count -le 0) -or
        ($targetRecallRate -lt [double]$root['MinimumTargetRecall']) -or
        ($top5Rate -lt [double]$root['MinimumTop5']) -or
        ($top1Rate -lt [double]$root['MinimumTop1']) -or
        ($summary.mean_reciprocal_rank -lt [double]$root['MinimumMrr'])
    if ($benchmarkFailed) {
        throw 'Synthetic semantic paraphrase benchmark thresholds not met.'
    }
} catch {
    $failureType = $_.Exception.GetType().FullName
    $innerType = if ($null -ne $_.Exception.InnerException) { $_.Exception.InnerException.GetType().FullName } else { 'none' }
    $failureLine = $_.InvocationInfo.ScriptLineNumber
    throw ("Synthetic semantic paraphrase benchmark failed at script line {0} (exception={1}; inner={2}). No query or answer content was printed." -f $failureLine,$failureType,$innerType)
}
