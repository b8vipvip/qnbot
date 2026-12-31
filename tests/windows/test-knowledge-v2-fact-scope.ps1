param([string]$BotAssembly = 'src\Bot\bin\x64\Release\Bot.exe')
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $BotAssembly).Path)
$flags = [Reflection.BindingFlags]'Public,NonPublic,Static'
$validator = $assembly.GetType('Bot.ChromeNs.PreSendAnswerValidator', $true)
$semantics = $assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Semantics', $true)
$number = $validator.GetMethod('ContainsNumericEvidence', $flags)
$polarity = $validator.GetMethod('DetectPolarity', $flags)
$scope = $semantics.GetMethod('HasAffirmativeTerm', $flags)
$applicable = $semantics.GetMethod('IsApplicable', $flags)
$parse = $semantics.GetMethod('Parse', $flags)
function Assert-Equal($actual, $expected, [string]$label) {
    if ($actual -ne $expected) { throw "$label : expected $expected, actual $actual" }
}
Assert-Equal ($number.Invoke($null, @('价格110元', '10元'))) $false 'numeric suffix'
Assert-Equal ($number.Invoke($null, @('价格1.5元', '15元'))) $false 'decimal point'
Assert-Equal ($number.Invoke($null, @('价格1,100元', '100元'))) $false 'grouped number suffix'
Assert-Equal ($number.Invoke($null, @('价格10 元', '10元'))) $true 'exact numeric token'
Assert-Equal ($number.Invoke($null, @('价格1,100元', '1100元'))) $true 'grouped number equivalence'
Assert-Equal ($number.Invoke($null, @('不是10元', '10元'))) $false 'negated numeric evidence'
Assert-Equal ($polarity.Invoke($null, @('不支持'))) -1 'negative polarity'
Assert-Equal ($polarity.Invoke($null, @('支持'))) 1 'positive polarity'
Assert-Equal ($polarity.Invoke($null, @('A支持，B不支持'))) 0 'mixed polarity'
Assert-Equal ($scope.Invoke($null, @('我没有会员', '会员'))) $false 'negative scope'
Assert-Equal ($scope.Invoke($null, @('我有会员', '会员'))) $true 'affirmative scope'
Assert-Equal ($scope.Invoke($null, @('版本1.5', '版本15'))) $false 'version punctuation'
Assert-Equal ($scope.Invoke($null, @('会员未开通', '会员'))) $false 'suffix-negated condition'
Assert-Equal ($scope.Invoke($null, @('如果有会员', '会员'))) $false 'hypothetical condition'
Assert-Equal ($scope.Invoke($null, @('版本1.50', '版本1.5'))) $false 'numeric prefix'

# Seller catalog parsing must retain only explicit numeric category IDs.
# Category labels and arbitrary descriptive fields are never promoted to IDs.
$catalogReader = $assembly.GetType('Bot.ChromeNs.ShopCatalogMtopReader', $true)
$parseCatalog = $catalogReader.GetMethod('ParseSampleForTest', $flags)
$catalogJson = '{"data":{"items":[{"itemId":"12345678","title":"商品A","categoryId":"98765"},{"itemId":"87654321","title":"商品B","categoryName":"测试类目"},{"itemId":"11223344","title":"商品C","categoryId":"电子产品"},{"itemId":"22334455","title":"商品D","categoryId":"0"}]}}'
$catalogResult = $parseCatalog.Invoke($null, @($catalogJson))
Assert-Equal $catalogResult.Products.Count 4 'catalog parser product count'
Assert-Equal $catalogResult.Products[0].CategoryId '98765' 'explicit numeric category id'
Assert-Equal $catalogResult.Products[1].CategoryId '' 'category display label is not an id'
Assert-Equal $catalogResult.Products[2].CategoryId '' 'non-numeric category value is rejected'
Assert-Equal $catalogResult.Products[3].CategoryId '' 'zero placeholder category id is rejected'

$recordType = $assembly.GetType('Bot.Knowledge.KnowledgeV2Record', $true)
$serviceType = $assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Service', $true)
$aliasScoreMethod = $serviceType.GetMethod('CalculateAliasSimilarity', $flags)
$aliasRecord = [Activator]::CreateInstance($recordType)
$aliasRecord.Title = '账号绑定'
$aliasRecord.Aliases = [System.Collections.Generic.List[string]]@('账号绑定')
$aliasQuery = $parse.Invoke($null,@('账号绑定',$null))
Assert-Equal $aliasScoreMethod.Invoke($null,@($aliasRecord,$aliasQuery)) 0.9 'bare topic alias is capped below exact-match boost'
$aliasRecord.Title = '怎么绑定账号'
$aliasRecord.Aliases = [System.Collections.Generic.List[string]]@('怎么绑定账号')
$aliasQuery = $parse.Invoke($null,@('怎么绑定账号',$null))
Assert-Equal $aliasScoreMethod.Invoke($null,@($aliasRecord,$aliasQuery)) 1.0 'explicit how-to question retains exact alias score'
$aliasRecord.Title = '多少钱'
$aliasRecord.Aliases = [System.Collections.Generic.List[string]]@('多少钱')
$aliasQuery = $parse.Invoke($null,@('多少钱',$null))
Assert-Equal $aliasScoreMethod.Invoke($null,@($aliasRecord,$aliasQuery)) 1.0 'short price question retains exact alias score'
$exactQuestionMethod = $serviceType.GetMethod('ExactQuestionMatches', $flags)
Assert-Equal $exactQuestionMethod.Invoke($null,@('账号绑定','账号绑定')) $false 'bare topic alias is not an exact conflict question'
Assert-Equal $exactQuestionMethod.Invoke($null,@('怎么绑定账号','怎么绑定账号')) $true 'explicit how-to alias can anchor exact conflict'
Assert-Equal $exactQuestionMethod.Invoke($null,@('多少钱','多少钱')) $true 'short price question can anchor exact conflict'
$repositoryType = $assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Repository', $true)
$importIdentity = $repositoryType.GetMethod('HistoryImportIdentityHash', $flags)
$importA = [Activator]::CreateInstance($recordType)
$importB = [Activator]::CreateInstance($recordType)
$importA.Title = '同一问题'
$importA.Answer = '同一答案'
$importB.Title = '同一问题'
$importB.Answer = '同一答案'
$importA.ProductIds = [System.Collections.Generic.List[string]]@('12345678')
$importB.ProductIds = [System.Collections.Generic.List[string]]@('87654321')
Assert-Equal ($importIdentity.Invoke($null,@($importA)) -ne $importIdentity.Invoke($null,@($importB))) $true 'same answer remains distinct across product scopes'
$importA.Conditions = [System.Collections.Generic.List[string]]@('首单','会员')
$importB.ProductIds = [System.Collections.Generic.List[string]]@('12345678')
$importB.Conditions = [System.Collections.Generic.List[string]]@('会员','首单')
Assert-Equal ($importIdentity.Invoke($null,@($importA))) ($importIdentity.Invoke($null,@($importB))) 'same scope identity is stable across list ordering'
$importB.Conditions = [System.Collections.Generic.List[string]]@('续费')
Assert-Equal ($importIdentity.Invoke($null,@($importA)) -ne $importIdentity.Invoke($null,@($importB))) $true 'same answer remains distinct across condition scopes'
$queryType = $assembly.GetType('Bot.Knowledge.KnowledgeV2Query', $true)
$strategyRuleType = $assembly.GetType('Bot.Knowledge.KnowledgeV2StrategyRule', $true)
$strategyListType = [System.Collections.Generic.List``1].MakeGenericType($strategyRuleType)
function Set-TestStrategySnapshot($query) {
    if ($null -eq $query) { return }
    $shopProperty = $query.GetType().GetProperty('StrategyShopId', [Reflection.BindingFlags]'Instance,Public,NonPublic')
    $rulesProperty = $query.GetType().GetProperty('StrategyRules', [Reflection.BindingFlags]'Instance,Public,NonPublic')
    if ([string]::IsNullOrWhiteSpace([string]$shopProperty.GetValue($query, $null))) {
        $shopProperty.SetValue($query, 'test-shop-fixture', $null)
    }
    if ($null -eq $rulesProperty.GetValue($query, $null)) {
        $rulesProperty.SetValue($query, [Activator]::CreateInstance($strategyListType), $null)
    }
}
$matchType = $assembly.GetType('Bot.Knowledge.KnowledgeV2Match', $true)
$learningType = $assembly.GetType('Bot.ChromeNs.ConversationSessionLearningService', $true)
$questionSemanticsEquivalent = $learningType.GetMethod('AreQuestionSemanticsEquivalent', $flags)
$generalQuestionA = [Activator]::CreateInstance($queryType,$true)
$generalQuestionB = [Activator]::CreateInstance($queryType,$true)
$generalQuestionA.Intent = 'general'
$generalQuestionA.Predicate = 'general'
$generalQuestionA.Subject = '会员'
$generalQuestionB.Intent = 'general'
$generalQuestionB.Predicate = 'general'
$generalQuestionB.Subject = '会员'
Assert-Equal ($questionSemanticsEquivalent.Invoke($null,@('会员价格','会员权益',$generalQuestionA,$generalQuestionB))) $false 'unclassified general questions are not auto-aliased'
Assert-Equal ($questionSemanticsEquivalent.Invoke($null,@('这个会员支持吗','会员能用吗',$generalQuestionA,$generalQuestionB))) $true 'bounded capability synonyms may share general parser labels'
$record = [Activator]::CreateInstance($recordType)
$query = [Activator]::CreateInstance($queryType, $true)
Set-TestStrategySnapshot $query
$query.Original = '商品ID:12345678 商品ID:87654321'
$query.Entities = [System.Collections.Generic.List[string]]@('product:12345678', 'product:87654321')
$record.ProductIds = [System.Collections.Generic.List[string]]@('12345678')
$args1 = [object[]]@($record, $query, '')
Assert-Equal ($applicable.Invoke($null, $args1)) $false 'partial product coverage'
$record.ProductIds = [System.Collections.Generic.List[string]]@('12345678', '87654321')
$record.Exclusions = [System.Collections.Generic.List[string]]@(1..20 | ForEach-Object { "unused-condition-$_" })
$record.Exclusions.Add('会员')
$query.Original = '我有会员'
$args2 = [object[]]@($record, $query, '')
Assert-Equal ($applicable.Invoke($null, $args2)) $false 'late exclusion'
$record.Exclusions.Clear()
$record.RequiredContext = [System.Collections.Generic.List[string]]@('会员')
$query.Original = '我没有会员'
$args3 = [object[]]@($record, $query, '')
Assert-Equal ($applicable.Invoke($null, $args3)) $false 'negated required context'
$query.Original = '我有会员'
$args4 = [object[]]@($record, $query, '')
Assert-Equal ($applicable.Invoke($null, $args4)) $true 'valid required context'
$many = (1..11 | ForEach-Object { '商品ID:' + (10000000 + $_) }) -join ' '
$overflow = $parse.Invoke($null, [object[]]@($many, $null))
$conflictProperty = $queryType.GetProperty('ProductEvidenceConflict', [Reflection.BindingFlags]'Instance,Public,NonPublic')
Assert-Equal ($conflictProperty.GetValue($overflow, $null)) $true 'product evidence overflow'
$memoryType = $assembly.GetType('Bot.Knowledge.KnowledgeV2WorkingMemory', $true)
$implicitMemory = [Activator]::CreateInstance($memoryType)
$implicitMemory.UpdatedAt = [DateTime]::Now
$implicitMemory.Entities = [System.Collections.Generic.List[string]]@('product:12345678')
$implicitPrice = $parse.Invoke($null,@('多少钱',$implicitMemory))
Assert-Equal ($implicitPrice.ContextDependent) $true 'short subjectless price follow-up resolves recent product context'
Assert-Equal ($implicitPrice.Entities.Contains('product:12345678')) $true 'short price follow-up inherits only the recent product scope'
$standalonePrice = $parse.Invoke($null,@('多少钱',$null))
Assert-Equal ($standalonePrice.ContextDependent) $false 'subjectless price question remains standalone without memory'
$memoryGreeting = $parse.Invoke($null,@('在吗',$implicitMemory))
Assert-Equal ($memoryGreeting.ContextDependent) $false 'greeting never inherits prior product scope'
$memory = [Activator]::CreateInstance($memoryType)
$memory.UpdatedAt = [DateTime]::Now
$memory.Entities = [System.Collections.Generic.List[string]]@(1..10 | ForEach-Object { 'product:' + (10000000 + $_) })
$follow = $parse.Invoke($null, [object[]]@('这款支持手机吗', $memory))
Assert-Equal ($follow.Entities.Count) 10 'followup preserves every explicit product'
Assert-Equal ($follow.Entities.Contains('product:10000010')) $true 'tenth product not dropped'
Assert-Equal (($follow.Entities | Where-Object { $_ -like 'product:*' }).Count) 10 'all ten inherited IDs retain typed product keys'

# Runtime semantic matrix: one shared frame and context classifier must handle
# every intent family, while a capability target cannot masquerade as the product.
$intentMethod = $semantics.GetMethod('DetectIntent', $flags)
$predicateMethod = $semantics.GetMethod('DetectPredicate', $flags)
$frameMethod = $semantics.GetMethod('HasExplicitSemanticFrame', $flags)
$contextMethod = $semantics.GetMethods($flags) |
    Where-Object { $_.Name -eq 'IsContextDependent' -and $_.GetParameters().Count -eq 1 } |
    Select-Object -First 1
$semanticCases = @(
    @{ Question = '多少钱'; Intent = 'price'; Predicate = 'price' },
    @{ Question = '微信能用吗'; Intent = 'payment_method'; Predicate = 'payment_method' },
    @{ Question = '怎么付款'; Intent = 'payment_method'; Predicate = 'payment_method' },
    @{ Question = '如何使用微信'; Intent = 'payment_method'; Predicate = 'payment_method' },
    @{ Question = '发货多久'; Intent = 'time'; Predicate = 'time' },
    @{ Question = '退款多久'; Intent = 'time'; Predicate = 'time' },
    @{ Question = '会员怎么开通'; Intent = 'how_to'; Predicate = 'activation_method' },
    @{ Question = '怎么充值'; Intent = 'how_to'; Predicate = 'activation_method' },
    @{ Question = '如何绑定账号'; Intent = 'how_to'; Predicate = 'account_binding' },
    @{ Question = '为什么不能用'; Intent = 'troubleshoot'; Predicate = 'troubleshooting' },
    @{ Question = '充值失败'; Intent = 'troubleshoot'; Predicate = 'troubleshooting' },
    @{ Question = '账号绑定失败'; Intent = 'troubleshoot'; Predicate = 'troubleshooting' },
    @{ Question = '需要什么型号'; Intent = 'requirements'; Predicate = 'requirements' },
    @{ Question = '在哪里购买'; Intent = 'purchase'; Predicate = 'purchase_channel' },
    @{ Question = '怎么购买'; Intent = 'purchase'; Predicate = 'purchase_channel' },
    @{ Question = '如何下单'; Intent = 'purchase'; Predicate = 'purchase_channel' },
    @{ Question = '会员有什么权益'; Intent = 'capability'; Predicate = 'feature_support' },
    @{ Question = '电视支持吗'; Intent = 'capability'; Predicate = 'device_support' },
    @{ Question = '能退款吗'; Intent = 'after_sale'; Predicate = 'refund_policy' },
    @{ Question = '退货流程'; Intent = 'after_sale'; Predicate = 'refund_policy' },
    @{ Question = '电视二维码应该拍哪个？'; Intent = 'requirements'; Predicate = 'requirements' },
    @{ Question = '兑换成功后还需要做什么？'; Intent = 'how_to'; Predicate = 'activation_method' },
    @{ Question = '免密直充会开启或关闭自动续费吗？'; Intent = 'capability'; Predicate = 'renewal_policy' },
    @{ Question = '会员时间显示延迟会影响使用吗？'; Intent = 'troubleshoot'; Predicate = 'troubleshooting' },
    @{ Question = '该会员商品是按月计费吗，月费是多少？'; Intent = 'price'; Predicate = 'price'; ContextDependent = $true },
    @{ Question = '会员商品是按月计费吗，月费是多少？'; Intent = 'price'; Predicate = 'price'; ContextDependent = $false },
    @{ Question = '商品或服务是永久有效的吗？'; Intent = 'time'; Predicate = 'validity_period' },
    @{ Question = '今天有货吗？'; Intent = 'capability'; Predicate = 'inventory_status' },
    @{ Question = '这个商品是通过什么方式发货的？'; Intent = 'how_to'; Predicate = 'delivery_method' },
    @{ Question = '会员服务能使用吗？'; Intent = 'capability'; Predicate = 'feature_support' },
    @{ Question = '这个会员是TV电视版的吗？'; Intent = 'capability'; Predicate = 'membership_type' },
    @{ Question = '会员是豪华VIP还是超级VIP？'; Intent = 'capability'; Predicate = 'membership_type' },
    @{ Question = '这是酷狗电视端VIP吗？'; Intent = 'capability'; Predicate = 'membership_type' },
    @{ Question = '投影仪可以使用吗？'; Intent = 'capability'; Predicate = 'device_support' },
    @{ Question = '提交之后需要拍什么照片？'; Intent = 'requirements'; Predicate = 'requirements' },
    @{ Question = '退款失败怎么办？'; Intent = 'after_sale'; Predicate = 'refund_policy' },
    @{ Question = '在吗？'; Intent = 'greeting'; Predicate = 'greeting' },
    @{ Question = '酷狗账号是手机号吗？'; Intent = 'account_binding'; Predicate = 'account_binding' },
    @{ Question = 'TCL电视是否适用于汽车？'; Intent = 'capability'; Predicate = 'device_support' },
    @{ Question = '商品是否有电视版本？'; Intent = 'capability'; Predicate = 'device_support' },
    @{ Question = '电脑端如何刷新当前页面？'; Intent = 'how_to'; Predicate = 'procedure' },
    @{ Question = '电视主界面找不到音乐入口怎么办？'; Intent = 'troubleshoot'; Predicate = 'troubleshooting' },
    @{ Question = '发送表情后客服无法识别怎么办？'; Intent = 'troubleshoot'; Predicate = 'troubleshooting' },
    @{ Question = '人工代充需要提供哪些信息？'; Intent = 'requirements'; Predicate = 'requirements' },
    @{ Question = '购买后怎么操作？'; Intent = 'how_to'; Predicate = 'procedure' },
    @{ Question = '下单后怎么充值？'; Intent = 'how_to'; Predicate = 'activation_method' },
    @{ Question = '在哪里购买？'; Intent = 'purchase'; Predicate = 'purchase_channel' },
    @{ Question = '怎么购买？'; Intent = 'purchase'; Predicate = 'purchase_channel' },
    @{ Question = '直接下单就行吗？'; Intent = 'purchase'; Predicate = 'purchase_channel' },
    @{ Question = '电视端酷狗会员是否等同于影视会员？'; Intent = 'capability'; Predicate = 'membership_type' },
    @{ Question = '电视端和手机端会员如何计算？'; Intent = 'capability'; Predicate = 'membership_type' },
    @{ Question = '酷狗会员每月可以下载多少首歌曲？'; Intent = 'capability'; Predicate = 'usage_quota' },
    @{ Question = '这是电视端的吗？'; Intent = 'capability'; Predicate = 'product_variant' },
    @{ Question = '这个商品是电视端的吗？'; Intent = 'capability'; Predicate = 'product_variant' },
    @{ Question = '这个TCL电视是用于电视端的吗？'; Intent = 'capability'; Predicate = 'device_support' },
    @{ Question = '店里有没有音乐会员？'; Intent = 'capability'; Predicate = 'inventory_status' }
)
foreach ($case in $semanticCases) {
    Assert-Equal ($intentMethod.Invoke($null, @($case.Question))) $case.Intent ($case.Question + ' intent')
    Assert-Equal ($predicateMethod.Invoke($null, @($case.Question))) $case.Predicate ($case.Question + ' predicate')
    Assert-Equal ($frameMethod.Invoke($null, @($case.Question))) $true ($case.Question + ' has explicit semantic frame')
    $expectedContext = if ($case.ContainsKey('ContextDependent')) { [bool]$case.ContextDependent } else { $false }
    Assert-Equal ($contextMethod.Invoke($null, @($case.Question))) $expectedContext ($case.Question + ' context dependency')
}
# Imported/legacy records frequently persisted general semantic fields. Matching
# must infer the same complete frame from their actual title, not require a preset.
$service = $assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Service', $true)
$exactQuestion = $service.GetMethod('ExactQuestionMatches', $flags)
Assert-Equal ($exactQuestion.Invoke($null,@('电视','电视'))) $false 'generic device alias is not a buyer question'
Assert-Equal ($exactQuestion.Invoke($null,@('会员','会员'))) $false 'generic membership alias is not a buyer question'
Assert-Equal ($exactQuestion.Invoke($null,@('会员多少钱','会员多少钱'))) $true 'same complete price question remains an exact conflict key'
Assert-Equal ($exactQuestion.Invoke($null,@('电视是否支持K歌','电视是否支持K歌'))) $true 'same complete device support question remains an exact conflict key'
$recordIntentMethod = $service.GetMethod('RecordIntentForMatching', $flags)
$recordPredicateMethod = $service.GetMethod('RecordPredicateForMatching', $flags)
$legacySemanticCases = @(
    @{ Title = '购买后怎么操作？'; Intent = 'how_to'; Predicate = 'procedure'; Answer = '下单后联系客服，按当前设备情况提供账号界面。' },
    @{ Title = '下单后怎么充值？'; Intent = 'how_to'; Predicate = 'activation_method'; Answer = '下单后联系在线客服，按流程提交兑换。' },
    @{ Title = '电视端酷狗会员是否等同于影视会员？'; Intent = 'capability'; Predicate = 'membership_type'; Answer = '不是，电视端音乐会员和影视会员是不同的服务。' },
    @{ Title = '电视端和手机端会员如何计算？'; Intent = 'capability'; Predicate = 'membership_type'; Answer = '电视端与手机端的会员权益按各自服务规则计算。' },
    @{ Title = '酷狗会员每月可以下载多少首歌曲？'; Intent = 'capability'; Predicate = 'usage_quota'; Answer = '每月可下载300首歌曲。' },
    @{ Title = '这是电视端的吗？'; Intent = 'capability'; Predicate = 'product_variant'; Answer = '这是电视端使用的会员商品。' },
    @{ Title = '这个商品是用于电视端的吗？'; Intent = 'capability'; Predicate = 'device_support'; Answer = '这是电视端使用的会员商品。' },
    @{ Title = '店里有没有音乐会员？'; Intent = 'capability'; Predicate = 'inventory_status'; Answer = '有音乐会员商品，具体以当前商品列表为准。' }
)
foreach ($case in $legacySemanticCases) {
    $legacyRecord = [Activator]::CreateInstance($recordType)
    $legacyRecord.Title = $case.Title
    $legacyRecord.Answer = $case.Answer
    $legacyRecord.Intent = 'general'
    $legacyRecord.Predicate = 'general'
    $legacyRecord.Aliases = [System.Collections.Generic.List[string]]@($case.Title)
    Assert-Equal ($recordIntentMethod.Invoke($null,@($legacyRecord))) $case.Intent ($case.Title + ' legacy intent inference')
    Assert-Equal ($recordPredicateMethod.Invoke($null,@($legacyRecord))) $case.Predicate ($case.Title + ' legacy predicate inference')
}
Assert-Equal ($contextMethod.Invoke($null, @('那价格呢'))) $true 'discourse-leading price followup is contextual without history'
Assert-Equal ($contextMethod.Invoke($null, @('然后微信能用吗'))) $true 'discourse-leading payment followup is contextual without history'
Assert-Equal ($contextMethod.Invoke($null, @('K歌用'))) $true 'elliptical KTV-use fragment requires current product scope'
Assert-Equal ($contextMethod.Invoke($null, @('K歌用吗'))) $true 'elliptical KTV-use question requires current product scope'
Assert-Equal ($contextMethod.Invoke($null, @('手机用'))) $true 'elliptical device-use fragment requires current product scope'
Assert-Equal ($contextMethod.Invoke($null, @('电视支持K歌吗'))) $false 'complete device capability question is standalone'
Assert-Equal ($contextMethod.Invoke($null, @('这个商品是用于电视端的吗'))) $true 'generic product plus target device requires prior product scope'
Assert-Equal ($contextMethod.Invoke($null, @('该商品是否适用于汽车'))) $true 'generic demonstrative product requires prior product scope'
Assert-Equal ($contextMethod.Invoke($null, @('这个会员多少钱'))) $true 'generic member noun does not resolve demonstrative subject'
Assert-Equal ($contextMethod.Invoke($null, @('K歌用'))) $true 'elliptical K-song usage fragment requires product context'
Assert-Equal ($contextMethod.Invoke($null, @('手机用'))) $true 'elliptical device usage fragment requires product context'
Assert-Equal ($contextMethod.Invoke($null, @('这种会员服务能使用吗'))) $true 'demonstrative membership service requires resolved context'
Assert-Equal ($contextMethod.Invoke($null, @('这款支持手机吗'))) $true 'capability target is not the discussed product'
Assert-Equal ($contextMethod.Invoke($null, @('这个TCL电视支持手机吗'))) $false 'explicit concrete product subject is standalone'
$switchedMemory = [Activator]::CreateInstance($memoryType)
$switchedMemory.UpdatedAt = [DateTime]::Now
$switchedMemory.Entities = [System.Collections.Generic.List[string]]@('product:12345678','型号:a')
$switchedMemory.ObjectReferences = [System.Collections.Generic.List[string]]@('型号:a')
$earlyObjectRefs = $queryType.GetProperty('ObjectReferences',[Reflection.BindingFlags]'Instance,Public,NonPublic')
$switchedQuery = $parse.Invoke($null,@('这款商品ID:87654321 呢',$switchedMemory))
Assert-Equal ($switchedQuery.Entities.Contains('product:87654321')) $true 'fresh product ID retained'
Assert-Equal ($switchedQuery.Entities.Contains('型号:a')) $false 'fresh product cannot inherit previous product model'
Assert-Equal ($earlyObjectRefs.GetValue($switchedQuery,$null).Count) 0 'fresh product clears inherited object scope'
$sameProductQuery = $parse.Invoke($null,@('这款商品ID:12345678 呢',$switchedMemory))
Assert-Equal ($earlyObjectRefs.GetValue($sameProductQuery,$null).Contains('型号:a')) $true 'same explicit product retains its model scope'
$memoryConflict = $memoryType.GetProperty('ProductEvidenceConflict', [Reflection.BindingFlags]'Instance,Public,NonPublic')
$memoryConflict.SetValue($memory, $true, $null)
$follow = $parse.Invoke($null, [object[]]@('这个呢', $memory))
Assert-Equal ($conflictProperty.GetValue($follow, $null)) $true 'overflow ambiguity survives followup'
$follow = $parse.Invoke($null, [object[]]@('这款商品ID:12345678 是否支持', $memory))
Assert-Equal ($conflictProperty.GetValue($follow, $null)) $false 'explicit fresh product replaces previous ambiguity'

# A non-overflow ambiguity is recoverable by a later explicit ordinal.
$memory = [Activator]::CreateInstance($memoryType)
$memory.UpdatedAt = [DateTime]::Now
$memory.Entities = [System.Collections.Generic.List[string]]@('product:12345678','product:87654321')
$memoryConflict.SetValue($memory,$true,$null)
$ordinalReferenceProperty = $queryType.GetProperty('IsOrdinalProductReference',[Reflection.BindingFlags]'Instance,Public,NonPublic')
$productOverflow = $memoryType.GetProperty('ProductReferenceOverflow',[Reflection.BindingFlags]'Instance,Public,NonPublic')
$productOverflow.SetValue($memory,$false,$null)
$firstAfterAmbiguity = $parse.Invoke($null,@('第一个呢',$memory))
Assert-Equal ($conflictProperty.GetValue($firstAfterAmbiguity,$null)) $false 'later ordinal resolves previous pronoun ambiguity'
Assert-Equal ($ordinalReferenceProperty.GetValue($firstAfterAmbiguity,$null)) $true 'later ordinal marked as explicit product reference'
Assert-Equal ($firstAfterAmbiguity.Entities.Contains('product:12345678')) $true 'later ordinal selects first retained product'
Assert-Equal ($firstAfterAmbiguity.Entities.Contains('product:87654321')) $false 'later ordinal excludes other product'
$firstAlias = $parse.Invoke($null,@('前一个呢',$memory))
Assert-Equal ($conflictProperty.GetValue($firstAlias,$null)) $false 'front ordinal resolves two-product ambiguity'
$frontProductQuestion = $parse.Invoke($null,@('前一个支持手机吗',$memory))
Assert-Equal ($ordinalReferenceProperty.GetValue($frontProductQuestion,$null)) $true 'long front ordinal question is context-dependent'
Assert-Equal ($frontProductQuestion.Entities.Contains('product:12345678')) $true 'long front ordinal resolves first product'
$lastAlias = $parse.Invoke($null,@('后一个呢',$memory))
Assert-Equal ($conflictProperty.GetValue($lastAlias,$null)) $false 'back ordinal resolves two-product ambiguity'
$productOverflow.SetValue($memory,$true,$null)
$firstAfterOverflow = $parse.Invoke($null,@('第一个呢',$memory))
Assert-Equal ($conflictProperty.GetValue($firstAfterOverflow,$null)) $true 'ordinal cannot resolve truncated product memory'
$queryOverflow = $queryType.GetProperty('ProductReferenceOverflow',[Reflection.BindingFlags]'Instance,Public,NonPublic')
Assert-Equal ($queryOverflow.GetValue($firstAfterOverflow,$null)) $true 'product overflow remains explicit'



$scopedNumbers = $validator.GetMethod('HasUnverifiedScopedNumbers', $flags)
$price = "V2知识1：`n问题：首单多少钱`n答案：首单价格10元`n商品ID：12345678`n适用条件：首单`n"
Assert-Equal ($scopedNumbers.Invoke($null, @('商品ID:12345678 首单多少钱','首单价格10元',$price,''))) $false 'same product and qualifier'
Assert-Equal ($scopedNumbers.Invoke($null, @('商品ID:87654321 首单多少钱','首单价格10元',$price,''))) $true 'price from wrong product'
Assert-Equal ($scopedNumbers.Invoke($null, @('商品ID:12345678 续费多少钱','续费10元',$price,''))) $true 'renewal cannot inherit first order price'
Assert-Equal ($scopedNumbers.Invoke($null, @('商品ID:12345678 多少钱','价格10元',$price,''))) $true 'omitted first order condition'
Assert-Equal ($scopedNumbers.Invoke($null, @('商品ID:12345678 退款多少','退款10元',$price,''))) $true 'sale price cannot authorize refund'
$shipping = "V2知识1：`n问题：发货时效`n答案：发货2天`n商品ID：12345678`n"
Assert-Equal ($scopedNumbers.Invoke($null, @('商品ID:12345678 发货多久','发货2天',$shipping,''))) $false 'shipping time is supported'
Assert-Equal ($scopedNumbers.Invoke($null, @('商品ID:12345678 退款多久','退款2天',$shipping,''))) $true 'shipping time cannot become refund time'
Assert-Equal ($scopedNumbers.Invoke($null, @('商品ID:12345678 首单多少钱','首单不是10元',$price,''))) $true 'positive evidence cannot authorize negative numeric claim'
$unverified = $validator.GetMethod('HasUnverifiedProductConclusion', $flags)
$promise = $validator.GetMethod('HasTransactionalPromise', $flags)
$overlap = $semantics.GetMethod('ProductScopesOverlap', $flags)
$productQuestion = '商品ID:12345678 是否支持'
Assert-Equal ($unverified.Invoke($null, @($productQuestion, '支持', ''))) $true 'unsupported product claim'
Assert-Equal ($unverified.Invoke($null, @($productQuestion, 'A支持，B不支持', ''))) $true 'mixed unsupported product claims'
Assert-Equal ($unverified.Invoke($null, @($productQuestion, '无法确认是否支持，请提供型号', ''))) $false 'clarification without claim'
$scopedPositive = "V2知识1：`n问题：是否支持`n答案：支持`n商品ID：12345678`n"
$unrelated = "V2知识1：`n问题：如何付款`n答案：请查看页面`n商品ID：12345678`n"
Assert-Equal ($unverified.Invoke($null, @($productQuestion, '支持', $scopedPositive))) $false 'approved capability matches exact product'
Assert-Equal ($unverified.Invoke($null, @($productQuestion, '支持', $unrelated))) $true 'unrelated approved answer cannot authorize capability'
Assert-Equal ($unverified.Invoke($null, @($productQuestion, '不支持', $scopedPositive))) $true 'wrong direction blocked'
Assert-Equal ($unverified.Invoke($null, @($productQuestion, '商品ID:87654321 支持', $scopedPositive))) $true 'generated new product not authorized'
Assert-Equal ($unverified.Invoke($null, @('商品ID:12345678 商品ID:87654321 是否支持', '支持', $scopedPositive))) $true 'partial scope not sufficient'
$tvFact = "V2知识1：`n问题：电视是否支持`n答案：电视支持`n商品ID：12345678`n"
Assert-Equal ($unverified.Invoke($null, @('商品ID:12345678 手机是否支持','支持',$tvFact))) $true 'TV evidence cannot authorize phone capability'
Assert-Equal ($unverified.Invoke($null, @('商品ID:12345678 电视是否支持','支持',$tvFact))) $false 'same feature capability'


Assert-Equal ($promise.Invoke($null, @('我马上给您退款'))) $true 'unauthorized transactional promise'
Assert-Equal ($promise.Invoke($null, @('请提供订单号核实退款情况'))) $false 'refund clarification'
$left = [Activator]::CreateInstance($recordType)
$right = [Activator]::CreateInstance($recordType)
$left.ProductIds = [System.Collections.Generic.List[string]]@('12345678')
$right.ProductIds = [System.Collections.Generic.List[string]]@('87654321')
Assert-Equal ($overlap.Invoke($null, @($left, $right))) $false 'disjoint product scopes'
$right.ProductIds.Add('12345678')
Assert-Equal ($overlap.Invoke($null, @($left, $right))) $true 'overlapping product scopes'
$ruleService = $assembly.GetType('Bot.ChromeNs.VisualUnderstandingRuleService', $true)
$ruleType = $assembly.GetType('Bot.ChromeNs.VisualUnderstandingRuleEntity', $true)
$fingerprint = $ruleService.GetMethod('RuleFingerprint', $flags)
$rule = [Activator]::CreateInstance($ruleType)
$rule.EntityId = 'rule'
$rule.ShopKey = 'shop-a'
$rule.Seller = 'seller-a'
$rule.Name = 'synthetic'
$rule.RequiredKeywords = '账号中心'
$rule.Enabled = $true
$originalFingerprint = $fingerprint.Invoke($null, @($rule))
$rule.ExcludedKeywords = '登录'
Assert-Equal ($fingerprint.Invoke($null, @($rule)) -ne $originalFingerprint) $true 'changed exclusion invalidates rule evidence'
$rule.ExcludedKeywords = $null
$rule.Enabled = $false
Assert-Equal ($fingerprint.Invoke($null, @($rule)) -ne $originalFingerprint) $true 'disabled rule invalidates evidence'
# Exercise the actual compiled in-memory recall index with a large same-intent bucket.
# This is synthetic index coverage, not a live SQLite/UI or long-duration benchmark.
$safeUnscoped = $service.GetMethod('IsSafeUnscopedSemanticAnswer', $flags)
$unscopedRecord = [Activator]::CreateInstance($recordType)
$unscopedRecord.Id = 'unscoped-price'
$unscopedRecord.Title = '这个会员多少钱'
$unscopedRecord.Answer = '点击下单后可以查看对应规格的有效期和价格说明，请按需选择。'
$unscopedRecord.Intent = 'price'
$unscopedRecord.Predicate = 'price'
$unscopedRecord.Entities = [System.Collections.Generic.List[string]]@('会员')
$unscopedRecord.Status = 'active'
$unscopedRecord.RiskLevel = 'normal'
$unscopedRecord.Type = 'business_fact'
$unscopedRecord.SourceType = 'manual_reviewed_direct'
$unscopedRecord.Enabled = $true
$unscopedRecord.Authority = 0.99
$unscopedRecord.Confidence = 0.99
$unscopedQuery = [Activator]::CreateInstance($queryType, $true)
Set-TestStrategySnapshot $unscopedQuery
$unscopedQuery.Original = '多少钱'
$unscopedQuery.UserOriginal = '多少钱'
$unscopedQuery.Intent = 'price'
$unscopedQuery.Predicate = 'price'
Assert-Equal ($safeUnscoped.Invoke($null,@($unscopedQuery,'多少钱',$unscopedRecord))) $true 'generic membership price navigation remains safe'
$unscopedRecord.Entities = [System.Collections.Generic.List[string]]@('电视','会员')
Assert-Equal ($safeUnscoped.Invoke($null,@($unscopedQuery,'多少钱',$unscopedRecord))) $false 'unscoped price cannot borrow TV-specific answer'
$unscopedQuery.Entities = [System.Collections.Generic.List[string]]@('电视')
Assert-Equal ($safeUnscoped.Invoke($null,@($unscopedQuery,'多少钱',$unscopedRecord))) $true 'inherited TV entity scopes the price answer'
$safeDirect = $service.GetMethod('IsSafeStandaloneLocalDirect', $flags)
$strongAutoSimilar = $service.GetMethod('IsStrongAutoPublishedHumanEvidenceSimilarMatch', $flags)
$strongExplicitHumanSimilar = $service.GetMethod('IsStrongExplicitHumanConfirmationSimilarMatch', $flags)

# An attempted but unresolved working-memory expansion must not suppress
# independently grounded semantic FAQ paraphrases.
$independentSimilar = $service.GetMethod('HasSafeIndependentQuestionForSimilarDirect', $flags)
$unscopedRecord.Entities = [System.Collections.Generic.List[string]]@('会员')
$unscopedQuery.Entities.Clear()
$unscopedQuery.WorkingMemoryReason = 'synthetic unresolved memory'
$unscopedQuery.ContextDependent = $true
Assert-Equal ($independentSimilar.Invoke($null,@($unscopedQuery,$unscopedRecord))) $true 'unresolved memory does not block standalone semantic FAQ'

$manualSemanticMatch = [Activator]::CreateInstance($matchType, $true)
$manualSemanticMatch.Record = $unscopedRecord
$manualSemanticMatch.Score = 0.90
$manualSemanticMatch.AliasScore = 0.85
$manualSemanticMatch.PredicateScore = 1.0
$manualSemanticMatch.IntentScore = 1.0
$manualSemanticMatch.EntityScore = 0.85
$manualSemanticMatch.ConfidenceScore = 0.99
$strongManualSimilar = $service.GetMethod('IsStrongManualReviewedSimilarMatch', $flags)
Assert-Equal ($strongManualSimilar.Invoke($null,@($manualSemanticMatch,$unscopedQuery))) $true 'strong reviewed paraphrase survives unsuccessful memory expansion'
$manualSemanticMatch.AliasScore = 0.4
Assert-Equal ($strongManualSimilar.Invoke($null,@($manualSemanticMatch,$unscopedQuery))) $false 'independent fallback does not lower semantic score floors'
$manualSemanticMatch.AliasScore = 0.85

$unscopedQuery.UserOriginal = '这个呢'
Assert-Equal ($independentSimilar.Invoke($null,@($unscopedQuery,$unscopedRecord))) $false 'ambiguous pronoun cannot masquerade as standalone FAQ'
$unscopedQuery.UserOriginal = '多少钱'
$independentProductConflict = $queryType.GetProperty('ProductEvidenceConflict', [Reflection.BindingFlags]'Instance,Public,NonPublic')
$independentProductConflict.SetValue($unscopedQuery, $true, $null)
Assert-Equal ($independentSimilar.Invoke($null,@($unscopedQuery,$unscopedRecord))) $false 'conflicting product scope never gets independent fallback'
$independentProductConflict.SetValue($unscopedQuery, $false, $null)
$unscopedRecord.ProductIds.Add('12345678')
Assert-Equal ($independentSimilar.Invoke($null,@($unscopedQuery,$unscopedRecord))) $false 'product-bound FAQ cannot borrow an independent unscoped question'
$unscopedRecord.ProductIds.Clear()
$unscopedRecord.Entities = [System.Collections.Generic.List[string]]@('电视','会员')
Assert-Equal ($independentSimilar.Invoke($null,@($unscopedQuery,$unscopedRecord))) $false 'device-specific fact cannot answer a generic standalone question'
$unscopedRecord.Entities = [System.Collections.Generic.List[string]]@('会员')
$unscopedQuery.UserOriginal = ''
Assert-Equal ($independentSimilar.Invoke($null,@($unscopedQuery,$unscopedRecord))) $false 'missing buyer-authored question does not use expanded history'


# The exact active history-scanned price FAQ from the 2026-12-07 export must
# remain eligible for a standalone "多少钱" question, even if retrieval text
# also contains an older order/refund topic.
$historyPriceRecord = [Activator]::CreateInstance($recordType)
$historyPriceRecord.Id = '5e2b5a33fed94ef4b301c64736b649ee'
$historyPriceRecord.Title = '这个会员多少钱？'
$historyPriceRecord.Answer = '点击下单后可以查看对应规格的有效期和价格说明，请按需选择。'
$historyPriceRecord.Intent = 'price'
$historyPriceRecord.Predicate = 'price'
$historyPriceRecord.Subject = '会员'
$historyPriceRecord.Entities = [System.Collections.Generic.List[string]]@('会员')
$historyPriceRecord.Status = 'active'
$historyPriceRecord.RiskLevel = 'normal'
$historyPriceRecord.Type = 'presale'
$historyPriceRecord.SourceType = '历史聊天扫描'
$historyPriceRecord.Enabled = $true
$historyPriceRecord.Authority = 0.90
$historyPriceRecord.Confidence = 0.926
$historyPriceQuery = [Activator]::CreateInstance($queryType, $true)
Set-TestStrategySnapshot $historyPriceQuery
$historyPriceQuery.Original = '历史订单退款话题包含3个月；买家当前追问：多少钱'
$historyPriceQuery.UserOriginal = '多少钱'
$historyPriceQuery.Intent = 'price'
$historyPriceQuery.Predicate = 'price'
$compatibleNumbers = $service.GetMethod('HasCompatibleQuestionNumbers', $flags)
Assert-Equal ($compatibleNumbers.Invoke($null,@($historyPriceRecord,$historyPriceQuery))) $true 'standalone buyer price question ignores stale context numbers'
$historyPriceMatch = [Activator]::CreateInstance($matchType, $true)
$historyPriceMatch.Record = $historyPriceRecord
$eligibleProduction = $service.GetMethod('IsEligibleProductionMatch', $flags)
Assert-Equal ($eligibleProduction.Invoke($null,@($historyPriceMatch,$historyPriceQuery))) $true 'history-scanned exact price FAQ survives production eligibility'
Assert-Equal ($safeDirect.Invoke($null,@($historyPriceQuery,'历史订单退款话题包含3个月；买家当前追问：多少钱',$historyPriceRecord))) $true 'standalone price question ignores stale order topic'
$historyPriceQuery.ContextDependent = $true
$historyPriceQuery.Entities = [System.Collections.Generic.List[string]]@('product:12345678')
$historyPriceQuery.Original = '主问题：商品ID:12345678 3个月有效期；后续片段：多少钱'
Assert-Equal ($compatibleNumbers.Invoke($null,@($historyPriceRecord,$historyPriceQuery))) $false 'resolved contextual plan number remains a meaningful scope constraint'
$historyPriceQuery.ContextDependent = $false
$historyPriceQuery.Entities.Clear()
$historyPriceQuery.Original = '历史订单退款话题包含3个月；买家当前追问：多少钱'
$historyPriceQuery.UserOriginal = '我想申请退款'
Assert-Equal ($safeDirect.Invoke($null,@($historyPriceQuery,'我想申请退款',$historyPriceRecord))) $false 'current buyer refund request still cannot inherit a price FAQ'

# A previous order topic or recharge stage must not hijack a complete price FAQ,
# while an actual order question and a live verification-code step remain guarded.
$faqGateStateType = $assembly.GetType('Bot.ChromeNs.ConversationStateSnapshot', $true)
$faqGateProgressType = $assembly.GetType('Bot.ChromeNs.ConversationProgressSnapshot', $true)
$faqGateCommerceType = $assembly.GetType('Bot.ChromeNs.CommerceContextSnapshot', $true)
$faqGateAuthorityType = $assembly.GetType('Bot.ChromeNs.CommerceReplyAuthorityService', $true)
$faqGateEvaluateAuthority = $faqGateAuthorityType.GetMethod('Evaluate', $flags, $null, [Type[]]@($faqGateStateType), $null)
$faqGateGuardType = $assembly.GetType('Bot.ChromeNs.ConversationProgressGuardService', $true)
$faqGateRequiresContext = $faqGateGuardType.GetMethod('RequiresContextualHandling', $flags, $null, [Type[]]@($faqGateStateType), $null)
$faqGateState = [Activator]::CreateInstance($faqGateStateType)
$faqGateState.CurrentQuestion = '多少钱'
$faqGateState.CurrentTopic = '之前订单状态'
$faqGateState.BuyerGoal = '查询订单'
$faqGateState.PendingQuestion = '订单号是多少'
$faqGateState.CommerceContext = [Activator]::CreateInstance($faqGateCommerceType)
$faqGateState.CommerceContext.PurchasePhase = 'post_order_unverified'
$faqGateState.CommerceContext.HasStructuredOrder = $false
$faqGateDecision = $faqGateEvaluateAuthority.Invoke($null,@($faqGateState))
Assert-Equal ($faqGateDecision.RequiresContextualAgent) $false 'standalone price question ignores stale order topic'
$faqGateProgress = [Activator]::CreateInstance($faqGateProgressType)
$faqGateProgress.ManualRechargeOffered = $true
$faqGateProgress.RechargeSubmitted = $true
$faqGateProgress.CurrentInputKind = 'normal_account_inquiry'
$faqGateState.Progress = $faqGateProgress
Assert-Equal ($faqGateRequiresContext.Invoke($null,@($faqGateState))) $false 'standalone price FAQ is not blocked by stale recharge/account flow'
$faqGateState.CurrentQuestion = '订单什么时候发货'
$faqGateDecision = $faqGateEvaluateAuthority.Invoke($null,@($faqGateState))
Assert-Equal ($faqGateDecision.RequiresContextualAgent) $true 'explicit order fulfillment question still requires commerce context'
$faqGateState.CurrentQuestion = '验证码'
$faqGateProgress.CurrentInputKind = 'verification_code'
Assert-Equal ($faqGateRequiresContext.Invoke($null,@($faqGateState))) $true 'live verification-code input remains contextual'
$autoRecord = [Activator]::CreateInstance($recordType)
$autoRecord.Id = 'auto-semantic-price'
$autoRecord.Title = '会员商品月费说明'
$autoRecord.Answer = '点击下单后可以查看对应规格的有效期和价格说明，请按需选择。'
$autoRecord.Intent = 'price'
$autoRecord.Predicate = 'price'
$autoRecord.Subject = '会员'
$autoRecord.Entities = [System.Collections.Generic.List[string]]@('会员')
$autoRecord.Status = 'active'
$autoRecord.RiskLevel = 'normal'
$autoRecord.Type = 'business_fact'
$autoRecord.SourceType = 'ai_auto_learned_human_evidence'
$autoRecord.Enabled = $true
$autoRecord.Authority = 0.99
$autoRecord.Confidence = 0.99
$autoQuery = [Activator]::CreateInstance($queryType, $true)
$autoQuery.Original = '会员商品是按月计费吗，月费是多少？'
$autoQuery.UserOriginal = $autoQuery.Original
$autoQuery.Intent = 'price'
$autoQuery.Predicate = 'price'
$autoQuery.Subject = '会员'
$autoQuery.Entities = [System.Collections.Generic.List[string]]@('会员')
$autoMatch = [Activator]::CreateInstance($matchType, $true)
$autoMatch.Record = $autoRecord
$autoMatch.Score = 0.88
$autoMatch.AliasScore = 0.58
$autoMatch.EntityScore = 0.85
$autoMatch.PredicateScore = 1.0
$autoMatch.IntentScore = 1.0
$autoMatch.ConfidenceScore = 0.93
Assert-Equal ($strongAutoSimilar.Invoke($null,@($autoMatch,$autoQuery))) $true 'verified human evidence permits strong semantic paraphrase without preset alias'
$autoMatch.AliasScore = 0.40
Assert-Equal ($strongAutoSimilar.Invoke($null,@($autoMatch,$autoQuery))) $false 'weak lexical overlap cannot become a direct reply'
$autoMatch.AliasScore = 0.58

# Explicitly human-confirmed/manual-edited knowledge can answer strong semantic
# paraphrases; unreviewed history scans do not gain this broader authority.
$autoRecord.SourceType = 'manual_confirmed'
Assert-Equal ($strongExplicitHumanSimilar.Invoke($null,@($autoMatch,$autoQuery))) $true 'manual-confirmed knowledge permits strong semantic paraphrase'
$autoRecord.SourceType = '人工修改'
Assert-Equal ($strongExplicitHumanSimilar.Invoke($null,@($autoMatch,$autoQuery))) $true 'human-edited knowledge permits strong semantic paraphrase'
$autoRecord.SourceType = '历史聊天扫描'
Assert-Equal ($strongExplicitHumanSimilar.Invoke($null,@($autoMatch,$autoQuery))) $false 'history-scan provenance alone cannot broaden semantic direct matching'
$autoRecord.SourceType = 'ai_auto_learned_human_evidence'

$autoQuery.ContextDependent = $true
$autoQuery.UserOriginal = '多少钱'
$autoQuery.Original = '多少钱'
$autoQuery.WorkingMemoryReason = 'resolved previous product'
$autoQuery.Entities = [System.Collections.Generic.List[string]]@('product:12345678')
$autoRecord.ProductIds = [System.Collections.Generic.List[string]]@('12345678')
Assert-Equal ($strongAutoSimilar.Invoke($null,@($autoMatch,$autoQuery))) $true 'semantic paraphrase may direct-reply when prior product scope is resolved'
$autoQuery.Entities = [System.Collections.Generic.List[string]]@()
Assert-Equal ($strongAutoSimilar.Invoke($null,@($autoMatch,$autoQuery))) $false 'contextual paraphrase without a resolved product remains blocked'
$implicitResolvedContext = $service.GetMethod('HasImplicitResolvedContextDependency', $flags)
$expandedShortQuery = [Activator]::CreateInstance($queryType, $true)
$expandedShortQuery.Entities = [System.Collections.Generic.List[string]]@('product:12345678','电视')
Assert-Equal ($implicitResolvedContext.Invoke($null,@('多少钱',$expandedShortQuery))) $true 'expanded retrieval scope marks original short price question contextual'
$genericOnlyQuery = [Activator]::CreateInstance($queryType, $true)
$genericOnlyQuery.Entities = [System.Collections.Generic.List[string]]@('会员')
Assert-Equal ($implicitResolvedContext.Invoke($null,@('多少钱',$genericOnlyQuery))) $false 'generic noun alone does not invent inherited product context'
$explicitSubjectQuery = [Activator]::CreateInstance($queryType, $true)
$explicitSubjectQuery.Entities = [System.Collections.Generic.List[string]]@('电视')
Assert-Equal ($implicitResolvedContext.Invoke($null,@('电视多少钱',$explicitSubjectQuery))) $false 'explicit buyer subject remains standalone'
Assert-Equal ($implicitResolvedContext.Invoke($null,@('在吗',$expandedShortQuery))) $false 'greeting never becomes a contextual product question'
$scopedRecord = [Activator]::CreateInstance($recordType)
$scopedRecord.Id = 'scoped-price'
$scopedRecord.Title = '会员价格说明'
$scopedRecord.Answer = '点击下单后查看对应规格的价格说明。'
$scopedRecord.Intent = 'price'
$scopedRecord.Predicate = 'price'
$scopedRecord.Entities = [System.Collections.Generic.List[string]]@('会员')
$scopedRecord.ProductIds = [System.Collections.Generic.List[string]]@('12345678')
$scopedRecord.Status = 'active'
$scopedRecord.RiskLevel = 'normal'
$scopedRecord.Type = 'business_fact'
$scopedRecord.SourceType = 'manual_reviewed_direct'
$scopedRecord.Enabled = $true
$scopedRecord.Authority = 0.99
$scopedRecord.Confidence = 0.99
$scopedQuery = [Activator]::CreateInstance($queryType, $true)
$scopedQuery.Original = '多少钱'
$scopedQuery.UserOriginal = '多少钱'
$scopedQuery.Intent = 'price'
$scopedQuery.Predicate = 'price'
$scopedQuery.ContextDependent = $true
$scopedQuery.Entities = [System.Collections.Generic.List[string]]@('product:12345678')
Assert-Equal ($safeDirect.Invoke($null,@($scopedQuery,'多少钱',$scopedRecord))) $true 'resolved short price follow-up may use exact inherited product'
$unresolvedQuery = [Activator]::CreateInstance($queryType, $true)
$unresolvedQuery.Original = '多少钱'
$unresolvedQuery.UserOriginal = '多少钱'
$unresolvedQuery.Intent = 'price'
$unresolvedQuery.Predicate = 'price'
$unresolvedQuery.ContextDependent = $true
Assert-Equal ($safeDirect.Invoke($null,@($unresolvedQuery,'多少钱',$scopedRecord))) $false 'short price follow-up without resolved scope stays blocked'
$buildSnapshot = $service.GetMethod('BuildSnapshot', $flags)
$recall = $service.GetMethod('Recall', $flags)
$listType = [System.Collections.Generic.List[string]].GetGenericTypeDefinition().MakeGenericType([type[]]@($recordType))
$records = [Activator]::CreateInstance($listType)
$largeQuery = $parse.Invoke($null, [object[]]@('商品ID:12345678 手机怎么使用', $null))
for ($i = 0; $i -le 5000; $i++) {
    $entry = [Activator]::CreateInstance($recordType)
    $entry.Id = 'record-' + $i.ToString('D5')
    $entry.Title = '手机操作说明'
    $entry.Answer = '请查看商品说明'
    $entry.Intent = $largeQuery.Intent
    $entry.Predicate = $largeQuery.Predicate
    $entry.Entities = [System.Collections.Generic.List[string]]@('手机')
    $entry.ProductIds = [System.Collections.Generic.List[string]]@([string](20000000 + $i))
    $entry.Status = 'active'
    $entry.SourceType = 'manual_reviewed_direct'
    $entry.Type = 'business_fact'
    $entry.Enabled = $true
    $entry.Authority = 1
    $entry.Confidence = 1
    if ($i -eq 5000) { $entry.ProductIds = [System.Collections.Generic.List[string]]@('12345678') }
    $records.Add($entry)
}
$beforeBytes = [GC]::GetTotalMemory($true)
$timer = [Diagnostics.Stopwatch]::StartNew()
$snapshot = $buildSnapshot.Invoke($null, [object[]]@('synthetic-benchmark', $records))
$buildMs = $timer.ElapsedMilliseconds
$latencies = @()
for ($i = 0; $i -lt 30; $i++) {
    $timer.Restart()
    $recalled = $recall.Invoke($null, [object[]]@('', $snapshot, $largeQuery))
    $latencies += $timer.Elapsed.TotalMilliseconds
    Assert-Equal ($recalled.Contains(5000)) $true 'large corpus applicable product retained'
    Assert-Equal ($recalled.Count -le 96) $true 'large corpus bounded ranking'
}
$sorted = @($latencies | Sort-Object)
$p95 = $sorted[[Math]::Ceiling($sorted.Count * 0.95) - 1]
$deltaBytes = [GC]::GetTotalMemory($true) - $beforeBytes
Write-Host ("Synthetic V2 recall: records={0}; build_ms={1}; recall_p95_ms={2:N2}; retained_bytes_delta={3}" -f $records.Count, $buildMs, $p95, $deltaBytes)

# Execute the read-only export audit against a synthetic local file. Never
# attach real exports, questions or identifiers to the CI job.
$auditTemp = Join-Path ([IO.Path]::GetTempPath()) ('qnbot-export-audit-' + [Guid]::NewGuid().ToString('N') + '.json')
try {
    $auditFixture = @{ Records = @(
        @{ Id='fixture-active'; Enabled=$true; Status='active'; Title='怎么付款'; Aliases=@('如何付款'); Answer='支持线上付款'; RiskLevel='normal'; Type='business_fact'; SourceType='manual_confirmed'; Confidence=0.99; Authority=0.99 },
        @{ Id='fixture-inactive'; Enabled=$false; Status='disabled'; Title='如何取消'; Aliases=@(); Answer='请查看说明' }
    ) }
    $auditFixture | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $auditTemp -Encoding UTF8
    $auditScript = Join-Path $PSScriptRoot '..\..\scripts\test-knowledge-v2-export-recall.ps1'
    $auditResult = (& $auditScript -ExportFile $auditTemp -BotAssembly $BotAssembly | ConvertFrom-Json)
    Assert-Equal $auditResult.total_records 2 'offline audit reads export'
    Assert-Equal $auditResult.active_records 1 'offline audit excludes disabled records'
    Assert-Equal $auditResult.title_questions 1 'offline audit counts titles'
    Assert-Equal $auditResult.alias_questions 1 'offline audit counts aliases'
    Assert-Equal $auditResult.reference_in_recall 2 'offline audit uses compiled reference recall'
    Assert-Equal $auditResult.reference_recalled_and_applicable 2 'offline audit distinguishes scoped applicability'
    Assert-Equal $auditResult.scored_questions 2 'offline audit scores each title/alias query'
    Assert-Equal $auditResult.reference_scored 2 'offline audit ranks the source record'
    Assert-Equal $auditResult.reference_top1 2 'offline audit top-1 self retrieval'
    Assert-Equal $auditResult.reference_top5 2 'offline audit top-5 self retrieval'
    Assert-Equal $auditResult.reference_top10 2 'offline audit top-10 self retrieval'
    Assert-Equal $auditResult.mean_reciprocal_rank 1.0 'offline audit reciprocal rank'
} finally {
    Remove-Item -LiteralPath $auditTemp -Force -ErrorAction SilentlyContinue
}


# Exercise the actual corpus generation fence before any row is published.
$repoType = $assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Repository', $true)
$stateType = $repoType.GetNestedType('RepositoryState', [Reflection.BindingFlags]'NonPublic')
$state = [Activator]::CreateInstance($stateType, $true)
$version = $stateType.GetField('CorpusVersion')
$mutation = $stateType.GetField('LastMutationId')
$mark = $repoType.GetMethod('MarkCorpusMutation', $flags)
Assert-Equal ($version.GetValue($state)) 0 'initial corpus generation'
$null = $mark.Invoke($null, [object[]]@($state, 'first'))
Assert-Equal ($version.GetValue($state)) 1 'invalidate generation before first write'
Assert-Equal ($mutation.GetValue($state)) 'first' 'single-row identity'
$null = $mark.Invoke($null, [object[]]@($state, $null))
Assert-Equal ($version.GetValue($state)) 2 'bulk commit invalidates prior generation'
Assert-Equal ($mutation.GetValue($state)) $null 'bulk change cannot patch one row'

# A very large exact alias bucket must remain bounded and cannot imply consensus.
$exactRecords = [Activator]::CreateInstance($listType)
$exactQuery = $parse.Invoke($null, [object[]]@('手机操作说明', $null))
Set-TestStrategySnapshot $exactQuery
for ($i = 0; $i -lt 120; $i++) {
    $entry = [Activator]::CreateInstance($recordType)
    $entry.Id = 'same-' + $i.ToString('D3')
    $entry.Title = '手机操作说明'
    $entry.Answer = '支持'
    if ($i -eq 119) { $entry.Answer = '不支持' }
    $entry.Intent = $exactQuery.Intent
    $entry.Predicate = $exactQuery.Predicate
    $entry.Enabled = $true
    $entry.Status = 'active'
    $entry.Type = 'business_fact'
    $entry.SourceType = 'manual_reviewed_direct'
    $entry.Confidence = 1
    $entry.Authority = 1
    $exactRecords.Add($entry)
}
$exactSnapshot = $buildSnapshot.Invoke($null, [object[]]@('exact-overflow', $exactRecords))
$recalled = $recall.Invoke($null, [object[]]@('', $exactSnapshot, $exactQuery))
Assert-Equal ($recalled.Count -le 96) $true 'exact match overflow bounded'
$ambiguous = $queryType.GetProperty('RecallBudgetAmbiguous', [Reflection.BindingFlags]'Instance,Public,NonPublic')
Assert-Equal ($ambiguous.GetValue($exactQuery, $null)) $true 'exact overflow cannot hide conflict'

# A popular exact alias with identical approved answers is not ambiguous merely
# because it exceeds the recall budget.
$exactSameRecords = [Activator]::CreateInstance($listType)
for ($i = 0; $i -lt 120; $i++) {
    $entry = [Activator]::CreateInstance($recordType)
    $entry.Id = 'same-answer-' + $i.ToString('D3')
    $entry.Title = '手机操作说明'
    $entry.Answer = '支持'
    $entry.Intent = $exactQuery.Intent
    $entry.Predicate = $exactQuery.Predicate
    $entry.Enabled = $true
    $entry.Status = 'active'
    $entry.Type = 'business_fact'
    $entry.SourceType = 'manual_reviewed_direct'
    $entry.Confidence = 1
    $entry.Authority = 1
    $exactSameRecords.Add($entry)
}
$exactSameSnapshot = $buildSnapshot.Invoke($null, [object[]]@('exact-same-overflow', $exactSameRecords))
$exactSameQuery = $parse.Invoke($null, [object[]]@('手机操作说明', $null))
Set-TestStrategySnapshot $exactSameQuery
$exactSameRecalled = $recall.Invoke($null, [object[]]@('', $exactSameSnapshot, $exactSameQuery))
Assert-Equal ($exactSameRecalled.Count -le 96) $true 'same-answer exact overflow bounded'
Assert-Equal ($ambiguous.GetValue($exactSameQuery, $null)) $false 'same-answer exact overflow remains safe'

# Compact strips decimal points, but 1.2 and 12 must not compete as
# equally exact records when the posting list exceeds the ranking budget.
$numericExactRecords = [Activator]::CreateInstance($listType)
$numericExactQuery = $parse.Invoke($null, [object[]]@('版本1.2怎么安装？', $null))
Set-TestStrategySnapshot $numericExactQuery
$numericExactQuery.ContextDependent = $false
for ($i = 0; $i -lt 120; $i++) {
    $entry = [Activator]::CreateInstance($recordType)
    $entry.Id = 'numeric-other-' + $i.ToString('D3')
    $entry.Title = '版本12怎么安装？'
    $entry.Answer = '请使用版本12的安装说明。'
    if ($i -eq 119) {
        $entry.Id = 'zz-numeric-reference'
        $entry.Title = '版本1.2怎么安装？'
        $entry.Answer = '请使用版本1.2的安装说明。'
    }
    $entry.Intent = $numericExactQuery.Intent
    $entry.Predicate = $numericExactQuery.Predicate
    $entry.Enabled = $true
    $entry.Status = 'active'
    $entry.Type = 'business_fact'
    $entry.SourceType = 'manual_reviewed_direct'
    $entry.Confidence = 1
    $entry.Authority = 1
    $numericExactRecords.Add($entry)
}
$numericSnapshot = $buildSnapshot.Invoke($null, [object[]]@('numeric-exact-overflow', $numericExactRecords))
$numericRecalled = $recall.Invoke($null, [object[]]@('', $numericSnapshot, $numericExactQuery))
$numericSnapshotRecords = $numericSnapshot.GetType().GetField('Records', [Reflection.BindingFlags]'Instance,Public,NonPublic').GetValue($numericSnapshot)
$numericReferenceIndex = -1
for ($i = 0; $i -lt $numericSnapshotRecords.Count; $i++) {
    if ($numericSnapshotRecords[$i].Id -eq 'zz-numeric-reference') { $numericReferenceIndex = $i; break }
}
Assert-Equal ($numericReferenceIndex -ge 0) $true 'numeric reference is in snapshot'
Assert-Equal ($numericRecalled.Count -le 96) $true 'numeric exact overflow bounded'
Assert-Equal ($numericRecalled.Contains($numericReferenceIndex)) $true 'matching decimal version survives compact exact overflow'
Assert-Equal ($ambiguous.GetValue($numericExactQuery, $null)) $false 'different question numbers are not conflicting claims'

# Generic entity aliases are frequent retrieval tokens, not exact buyer questions.
# More than 96 unrelated facts sharing "电视" must not create a false conflict.
$genericAliasRecords = [Activator]::CreateInstance($listType)
for ($i = 0; $i -lt 120; $i++) {
    $entry = [Activator]::CreateInstance($recordType)
    $entry.Id = 'generic-alias-' + $i.ToString('D3')
    $entry.Title = '知识' + [char](0x4E00 + $i)
    $entry.Answer = '说明' + [char](0x4E00 + $i)
    $entry.Subject = '电视'
    $entry.Entities = [System.Collections.Generic.List[string]]@('电视')
    $entry.Aliases = [System.Collections.Generic.List[string]]@('电视')
    $entry.Intent = 'general'
    $entry.Predicate = 'general'
    $entry.Enabled = $true
    $entry.Status = 'active'
    $entry.Type = 'business_fact'
    $entry.SourceType = 'manual_reviewed_direct'
    $entry.Confidence = 1
    $entry.Authority = 1
    $genericAliasRecords.Add($entry)
}
$genericAliasSnapshot = $buildSnapshot.Invoke($null, [object[]]@('generic-alias-overflow', $genericAliasRecords))
$genericAliasQuery = $parse.Invoke($null, [object[]]@('电视', $null))
$genericAliasRecalled = $recall.Invoke($null, [object[]]@('', $genericAliasSnapshot, $genericAliasQuery))
Assert-Equal ($genericAliasRecalled.Count -le 96) $true 'generic alias overflow bounded'
Assert-Equal ($ambiguous.GetValue($genericAliasQuery, $null)) $false 'generic entity alias overflow does not invent conflict'

# Regression: preserve the buyer's full semantic question while the retrieval key is context-expanded.
# Generic alias-only buckets must leave room for independently recalled
# production facts, even when every exact posting would fill the 96-slot cap.
$genericBroadRecord = [Activator]::CreateInstance($recordType)
$genericBroadRecord.Id = 'zz-generic-broad-reference'
$genericBroadRecord.Title = '电视应用安装步骤'
$genericBroadRecord.Answer = '请按照设备说明查看应用安装步骤。'
$genericBroadRecord.Subject = '电视'
$genericBroadRecord.Entities = [System.Collections.Generic.List[string]]@('电视')
$genericBroadRecord.Intent = 'how_to'
$genericBroadRecord.Predicate = 'installation'
$genericBroadRecord.Enabled = $true
$genericBroadRecord.Status = 'active'
$genericBroadRecord.Type = 'business_fact'
$genericBroadRecord.SourceType = 'manual_reviewed_direct'
$genericBroadRecord.Authority = 1
$genericBroadRecord.Confidence = 1
$genericAliasRecords.Add($genericBroadRecord)
$genericBroadQuery = $parse.Invoke($null, [object[]]@('电视如何安装应用', $null))
Set-TestStrategySnapshot $genericBroadQuery
# Simulate a context-expanded recall key while preserving the complete buyer
# question as the semantic/applicability source. The generic alias bucket is
# exact for the expanded key, not for the buyer-authored question.
$genericBroadQuery.Normalized = '电视'
$genericBroadQuery.ContextDependent = $false
# Keep the independently recalled candidate's typed retrieval signals explicit;
# changing only Normalized must not leave the fixture relying on parser inference.
$genericBroadQuery.Intent = 'how_to'
$genericBroadQuery.Predicate = 'installation'
$genericBroadQuery.Entities = [System.Collections.Generic.List[string]]@('电视')
$genericBroadSnapshot = $buildSnapshot.Invoke($null, [object[]]@('generic-broad-overflow', $genericAliasRecords))
$genericBroadRecalled = $recall.Invoke($null, [object[]]@('', $genericBroadSnapshot, $genericBroadQuery))
$genericBroadSnapshotRecords = $genericBroadSnapshot.GetType().GetField('Records', [Reflection.BindingFlags]'Instance,Public,NonPublic').GetValue($genericBroadSnapshot)
$genericBroadIndex = -1
for ($i = 0; $i -lt $genericBroadSnapshotRecords.Count; $i++) {
    if ($genericBroadSnapshotRecords[$i].Id -eq 'zz-generic-broad-reference') { $genericBroadIndex = $i; break }
}
Assert-Equal ($genericBroadIndex -ge 0) $true 'generic broad reference is in snapshot'
Assert-Equal $genericBroadRecalled.Count 96 'generic aliases backfill spare slots without exceeding budget'
Assert-Equal ($genericBroadRecalled.Contains($genericBroadIndex)) $true 'generic alias-only overflow retains independently recalled approved knowledge'

# A context-expanded model prompt must not hide an exact alias in the actual buyer text.
# Unrelated conflicts in the broad price bucket must not block this exact FAQ.
$buyerPriceRecords = [Activator]::CreateInstance($listType)
$buyerPriceRecord = [Activator]::CreateInstance($recordType)
$buyerPriceRecord.Id = 'buyer-price-exact'
$buyerPriceRecord.Title = '这个会员多少钱？'
$buyerPriceRecord.Subject = '会员'
$buyerPriceRecord.Answer = '点击下单后可以查看对应规格的有效期和价格说明，请按需选择。'
$buyerPriceRecord.ShortAnswer = $buyerPriceRecord.Answer
$buyerPriceRecord.Intent = 'price'
$buyerPriceRecord.Predicate = 'price'
$buyerPriceRecord.Entities = [System.Collections.Generic.List[string]]@('会员')
$buyerPriceRecord.Aliases = [System.Collections.Generic.List[string]]@('这个会员多少钱？','多少钱')
$buyerPriceRecord.Enabled = $true
$buyerPriceRecord.Status = 'active'
$buyerPriceRecord.Type = 'presale'
$buyerPriceRecord.SourceType = 'manual_reviewed_direct'
$buyerPriceRecord.Authority = 0.99
$buyerPriceRecord.Confidence = 0.99
$buyerPriceRecords.Add($buyerPriceRecord)

$unrelatedConflictA = [Activator]::CreateInstance($recordType)
$unrelatedConflictB = [Activator]::CreateInstance($recordType)
foreach ($branch in @($unrelatedConflictA,$unrelatedConflictB)) {
    $branch.Title = '其他商品多少钱'
    $branch.Subject = '其他商品'
    $branch.Intent = 'price'
    $branch.Predicate = 'price'
    $branch.Entities = [System.Collections.Generic.List[string]]@('其他商品')
    $branch.Aliases = [System.Collections.Generic.List[string]]@('其他商品多少钱')
    $branch.Enabled = $true
    $branch.Status = 'active'
    $branch.Type = 'business_fact'
    $branch.SourceType = 'manual_reviewed_direct'
    $branch.Authority = 1
    $branch.Confidence = 1
}
$unrelatedConflictA.Id = 'a-unrelated-conflict'
$unrelatedConflictA.Answer = '其他商品价格为10元。'
$unrelatedConflictB.Id = 'z-unrelated-conflict'
$unrelatedConflictB.Answer = '其他商品价格为20元。'
$unrelatedConflictA.ShortAnswer = $unrelatedConflictA.Answer
$unrelatedConflictB.ShortAnswer = $unrelatedConflictB.Answer
$buyerPriceRecords.Add($unrelatedConflictA)
for ($i = 0; $i -lt 117; $i++) {
    $entry = [Activator]::CreateInstance($recordType)
    $entry.Id = 'm-unrelated-' + $i.ToString('D3')
    $entry.Title = '其他商品说明多少钱版本' + $i.ToString('D3')
    $entry.Subject = '其他商品' + $i.ToString('D3')
    $entry.Answer = '说明' + $i.ToString('D3')
    $entry.ShortAnswer = $entry.Answer
    $entry.Intent = 'price'
    $entry.Predicate = 'price'
    $entry.Entities = [System.Collections.Generic.List[string]]@($entry.Subject)
    $entry.Enabled = $true
    $entry.Status = 'active'
    $entry.Type = 'business_fact'
    $entry.SourceType = 'manual_reviewed_direct'
    $entry.Authority = 1
    $entry.Confidence = 1
    $buyerPriceRecords.Add($entry)
}
$buyerPriceRecords.Add($unrelatedConflictB)
$expandedPriceQuery = $parse.Invoke($null, [object[]]@('【买家当前消息是对上一条未解决问题的省略补充或催问】主问题：人工 后续片段：多少钱', $null))
Set-TestStrategySnapshot $expandedPriceQuery
$expandedPriceQuery.Intent = 'price'
$expandedPriceQuery.Predicate = 'price'
$expandedPriceQuery.UserOriginal = '多少钱'
$expandedPriceQuery.ContextDependent = $false
$expandedPriceQuery.Entities = [System.Collections.Generic.List[string]]::new()
$buyerPriceSnapshot = $buildSnapshot.Invoke($null, [object[]]@('buyer-price-exact-alias', $buyerPriceRecords))
$buyerPriceRecalled = $recall.Invoke($null, [object[]]@('', $buyerPriceSnapshot, $expandedPriceQuery))
$buyerPriceSnapshotRecords = $buyerPriceSnapshot.GetType().GetField('Records', [Reflection.BindingFlags]'Instance,Public,NonPublic').GetValue($buyerPriceSnapshot)
$buyerPriceIndex = -1
for ($i = 0; $i -lt $buyerPriceSnapshotRecords.Count; $i++) {
    if ($buyerPriceSnapshotRecords[$i].Id -eq 'buyer-price-exact') { $buyerPriceIndex = $i; break }
}
Assert-Equal ($buyerPriceRecalled.Contains($buyerPriceIndex)) $true 'context prompt preserves exact buyer-authored price alias'
Assert-Equal ($ambiguous.GetValue($expandedPriceQuery, $null)) $false 'unrelated pruned price conflict does not block exact buyer FAQ'
# Exact buyer-wording scoring is also guarded by repository static tests; this runtime test stays independent of live seller identity.

# A handoff/control message must never become the anchor for a later independent question.
$burstCoordinatorType = $assembly.GetType('Bot.ChromeNs.BuyerMessageBurstCoordinator', $true)
$isControlAnchor = $burstCoordinatorType.GetMethod('IsNonContextualAnchorMessage', $flags)
Assert-Equal ($isControlAnchor.Invoke($null, @('人工'))) $true 'handoff command is not a semantic continuation anchor'
foreach ($handoffText in @('我要转人工','帮我转人工','请帮我转人工','我想找客服','找人工客服','转接客服')) {
    Assert-Equal ($isControlAnchor.Invoke($null, @($handoffText))) $true ($handoffText + ' is not a semantic continuation anchor')
}
$longHandoff = '我对处理结果很不满意，麻烦帮我转接人工客服处理。' + ('请尽快联系我。' * 40)
Assert-Equal ($longHandoff.Length -gt 240) $true 'long handoff fixture exceeds anchor length cap'
Assert-Equal ($isControlAnchor.Invoke($null, @($longHandoff))) $true 'long natural handoff request is not a non-contextual anchor'
Assert-Equal ($isControlAnchor.Invoke($null, @('我想知道怎么转人工，具体入口在哪里？'))) $false 'handoff how-to question remains a normal question'
Assert-Equal ($isControlAnchor.Invoke($null, @('我知道你们处理很差，麻烦帮我转人工，请尽快联系我。'))) $true 'unrelated earlier wording does not hide an explicit handoff command'
Assert-Equal ($isControlAnchor.Invoke($null, @('我需要人工客服'))) $true 'direct request for a human agent is not a semantic anchor'
Assert-Equal ($isControlAnchor.Invoke($null, @('转人工服务收费吗？'))) $false 'handoff service price question remains a normal question'
Assert-Equal ($isControlAnchor.Invoke($null, @('多少钱'))) $false 'standalone price intent is not a non-contextual anchor'
Assert-Equal ($isControlAnchor.Invoke($null, @('在吗'))) $true 'greeting is not a semantic continuation anchor'
Assert-Equal ($isControlAnchor.Invoke($null, @('好的'))) $true 'acknowledgement is not a semantic continuation anchor'
Assert-Equal ($isControlAnchor.Invoke($null, @('会员价格是多少'))) $false 'business question remains eligible as a semantic anchor'

# Independent changes relative to the same cloud baseline must converge without
# keeping an arbitrary contradictory production answer.
$cloudType = $assembly.GetType('Bot.Knowledge.KnowledgeV2CloudSyncService', $true)
$merge = $cloudType.GetMethod('MergeCloudAndLocal', $flags)
$contentFingerprint = $cloudType.GetMethod('RecordContentFingerprint', $flags)
$independentAtomicMerge = $cloudType.GetMethod('TryBuildIndependentAtomicMerge', $flags)
$atomicRepoType = $assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Repository', $true)
$atomicRowBuilder = $atomicRepoType.GetMethod('BuildAtomicFactRows', $flags)
$independentBase = [Activator]::CreateInstance($recordType)
$independentBase.Id = 'independent-atomic'
$independentBase.Title = '商品ID:12345678 价格和有效期'
$independentBase.Answer = '价格10元，有效期30天'
$independentBase.ShortAnswer = $independentBase.Answer
$independentBase.Type = 'business_fact'
$independentBase.Status = 'active'
$independentBase.Enabled = $true
$independentBase.SourceType = 'manual_reviewed_direct'
$independentBase.ProductIds = [System.Collections.Generic.List[string]]@('12345678')
$independentBase.Authority = 1
$independentBase.Confidence = 1
$independentAtoms = $atomicRowBuilder.Invoke($null,@($independentBase,'',''))
Assert-Equal ($independentAtoms.Count -ge 2) $true 'baseline exposes multiple independently editable facts'
$priceAtom = @($independentAtoms | Where-Object { $_.FactKey -like '*price*' })[0]
$otherAtom = @($independentAtoms | Where-Object { $_.FactKey -ne $priceAtom.FactKey })[0]
Assert-Equal ($null -ne $priceAtom -and $null -ne $otherAtom) $true 'independent atom identities resolved'
$independentLeft = [Activator]::CreateInstance($recordType)
$independentRight = [Activator]::CreateInstance($recordType)
foreach ($branch in @($independentLeft,$independentRight)) {
    $branch.Id = $independentBase.Id
    $branch.Title = $independentBase.Title
    $branch.Type = $independentBase.Type
    $branch.Status = 'active'
    $branch.Enabled = $true
    $branch.SourceType = 'manual_reviewed_direct'
    $branch.ProductIds = [System.Collections.Generic.List[string]]@('12345678')
    $branch.Authority = 1
    $branch.Confidence = 1
}
$independentLeft.Answer = '价格20元，有效期30天'
$independentLeft.ShortAnswer = $independentLeft.Answer
$independentRight.Answer = '价格10元，有效期60天'
$independentRight.ShortAnswer = $independentRight.Answer
$commuted = $independentAtomicMerge.Invoke($null,@($independentBase,$independentLeft,$independentRight,$priceAtom.Id,$otherAtom.Id))
Assert-Equal ($null -ne $commuted) $true 'different atomic facts merge from the same baseline'
Assert-Equal ($commuted.Answer) '价格20元，有效期60天' 'three-way atomic merge applies both edits'
$sameFactConflict = $independentAtomicMerge.Invoke($null,@($independentBase,$independentLeft,$independentRight,$priceAtom.Id,$priceAtom.Id))
Assert-Equal ($null -eq $sameFactConflict) $true 'same atomic fact cannot be auto-merged'
function New-CloudRecord([string]$answer) {
    $r = [Activator]::CreateInstance($recordType)
    $r.Id = 'stable-cloud-id'
    $r.Title = '商品是否支持'
    $r.Answer = $answer
    $r.ShortAnswer = $answer
    $r.Type = 'business_fact'
    $r.Status = 'active'
    $r.Enabled = $true
    $r.SourceType = 'manual_reviewed_direct'
    $r.Authority = 1
    $r.Confidence = 1
    return $r
}
$relevantConflict = $service.GetMethod('HasPrunedQueryRelevantConflict', $flags)
$tvQuestion = $parse.Invoke($null, @('支持电视么', $null))
function Set-TvSupportRecord($record, [string]$id, [string]$title, [string]$answer) {
    $record.Id = $id
    $record.Title = $title
    $record.Answer = $answer
    $record.ShortAnswer = $answer
    $record.Intent = 'capability'
    $record.Predicate = 'device_support'
    $record.Subject = '电视'
    $record.Entities = [System.Collections.Generic.List[string]]@('电视')
    $record.Aliases = [System.Collections.Generic.List[string]]@($title)
    $record.ProductIds = [System.Collections.Generic.List[string]]::new()
    $record.Conditions = [System.Collections.Generic.List[string]]::new()
    $record.Exclusions = [System.Collections.Generic.List[string]]::new()
    $record.RequiredContext = [System.Collections.Generic.List[string]]::new()
}
$unrelatedRecords = [Activator]::CreateInstance($listType)
$unrelatedLeft = New-CloudRecord '可以绑定手机号。'
Set-TvSupportRecord $unrelatedLeft 'tv-binding-left' '电视端酷狗会员账号如何绑定手机号？' '可以绑定手机号。'
$unrelatedRight = New-CloudRecord '不能绑定手机号。'
Set-TvSupportRecord $unrelatedRight 'tv-binding-right' '电视端酷狗会员账号如何绑定手机号？' '不能绑定手机号。'
$unrelatedRecords.Add($unrelatedLeft)
$unrelatedRecords.Add($unrelatedRight)
$unrelatedSnapshot = $buildSnapshot.Invoke($null, [object[]]@('tv-recall-unrelated', $unrelatedRecords))
$oneRetained = [System.Collections.Generic.List[int]]::new()
$oneRetained.Add(0)
$onePruned = [System.Collections.Generic.List[int]]::new()
$onePruned.Add(1)
$unrelatedArgs = [object[]]::new(5)
$unrelatedArgs[0] = ''
$unrelatedArgs[1] = $unrelatedSnapshot
$unrelatedArgs[2] = $oneRetained
$unrelatedArgs[3] = $onePruned
$unrelatedArgs[4] = $tvQuestion
Assert-Equal ($relevantConflict.Invoke($null, $unrelatedArgs)) $false 'unrelated TV account-binding conflict does not block TV-support question'

$relevantRecords = [Activator]::CreateInstance($listType)
$relevantLeft = New-CloudRecord '支持电视端酷狗音乐会员。'
Set-TvSupportRecord $relevantLeft 'tv-support-left' '支持电视端酷狗音乐会员吗？' '支持电视端酷狗音乐会员。'
$relevantRight = New-CloudRecord '不支持电视端酷狗音乐会员。'
Set-TvSupportRecord $relevantRight 'tv-support-right' '支持电视端酷狗音乐会员吗？' '不支持电视端酷狗音乐会员。'
$relevantRecords.Add($relevantLeft)
$relevantRecords.Add($relevantRight)
$relevantSnapshot = $buildSnapshot.Invoke($null, [object[]]@('tv-recall-relevant', $relevantRecords))
$relevantArgs = [object[]]::new(5)
$relevantArgs[0] = ''
$relevantArgs[1] = $relevantSnapshot
$relevantArgs[2] = $oneRetained
$relevantArgs[3] = $onePruned
$relevantArgs[4] = $tvQuestion
Assert-Equal ($relevantConflict.Invoke($null, $relevantArgs)) $true 'directly relevant conflicting TV-support facts remain blocked'

$relevanceMethod = $service.GetMethod('IsQueryRelevantConflictMatch', $flags)
$contextQuery = $parse.Invoke($null, @('这个呢', $null))
$contextQuery.ContextDependent = $true
$contextQuery.Intent = 'capability'
$contextQuery.Predicate = 'device_support'
$contextQuery.Entities = [System.Collections.Generic.List[string]]@('电视')
$contextMatch = [Activator]::CreateInstance($matchType)
$contextMatch.Record = $relevantLeft
$contextMatch.Score = 0.90
$contextMatch.AliasScore = 0.10
$contextMatch.IntentScore = 1.0
$contextMatch.PredicateScore = 1.0
$contextMatch.EntityScore = 1.0
Assert-Equal ($relevanceMethod.Invoke($null, @($contextMatch, $contextQuery, 0.78))) $true 'contextual follow-up preserves conflict gate when semantic scope matches'
$contextQuery.ContextDependent = $false
Assert-Equal ($relevanceMethod.Invoke($null, @($contextMatch, $contextQuery, 0.78))) $false 'unrelated short alias does not block a standalone question'

$conversationStateService = $assembly.GetType('Bot.ChromeNs.ConversationStateService', $true)
$resolveBuyerGoal = $conversationStateService.GetMethod('ResolveBuyerGoal', $flags)
Assert-Equal ($resolveBuyerGoal.Invoke($null, @('支持电视么', '点击下单后可以查看对应规格的有效期和价格说明，请按需选择。'))) '确认是否支持' 'explicit TV-support question overrides prior price answer topic'
Assert-Equal ($resolveBuyerGoal.Invoke($null, @('多少钱', '支持电视么'))) '询问价格' 'explicit price question overrides prior TV-support topic'
Assert-Equal ($resolveBuyerGoal.Invoke($null, @('这个呢', '点击下单后可以查看对应规格的有效期和价格说明，请按需选择。'))) '询问价格' 'elliptical follow-up inherits prior price intent'
$contextTurnType = $assembly.GetType('Bot.ChromeNs.ConversationContextTurn', $true)
$genericListType = [type]::GetType('System.Collections.Generic.List' + [char]96 + '1')
$contextTurnListType = $genericListType.MakeGenericType($contextTurnType)
$priorPriceTurns = [Activator]::CreateInstance($contextTurnListType)
$priorPriceTurn = [Activator]::CreateInstance($contextTurnType)
$priorPriceTurn.Role = 'user'
$priorPriceTurn.Text = '多少钱'
$priorPriceTurn.Timestamp = [DateTime]::UtcNow.AddMinutes(-1)
$priorPriceTurns.Add($priorPriceTurn)
$priorPriceAnswer = [Activator]::CreateInstance($contextTurnType)
$priorPriceAnswer.Role = 'assistant'
$priorPriceAnswer.Text = '点击下单后可以查看对应规格的有效期和价格说明，请按需选择。'
$priorPriceAnswer.Timestamp = [DateTime]::UtcNow.AddSeconds(-30)
$priorPriceTurns.Add($priorPriceAnswer)
$findCurrentTopic = $conversationStateService.GetMethod('FindCurrentTopic', $flags)
Assert-Equal ($findCurrentTopic.Invoke($null, [object[]]@($priorPriceTurns, '支持电视么'))) '支持电视么' 'explicit current question replaces previous price answer topic'
Assert-Equal ($findCurrentTopic.Invoke($null, [object[]]@($priorPriceTurns, '这个呢'))) '点击下单后可以查看对应规格的有效期和价格说明，请按需选择。' 'elliptical follow-up retains previous answer topic'

$baseRecord = New-CloudRecord '旧答案'
$baselineEntryType = $assembly.GetType('Bot.Knowledge.KnowledgeV2CloudSyncService+BaselineEntry', $true)
$genericDictionaryType = [type]::GetType('System.Collections.Generic.Dictionary' + [char]96 + '2')
$baselineDictionaryType = $genericDictionaryType.MakeGenericType([type[]]@([string], $baselineEntryType))
$baseline = [Activator]::CreateInstance($baselineDictionaryType)
$baseHash = $contentFingerprint.Invoke($null, [object[]]@($baseRecord))
Assert-Equal ($baseHash.Length) 32 'three-way record baseline uses compact 128-bit fingerprint'
$baseEntry = [Activator]::CreateInstance($baselineEntryType)
$baselineEntryType.GetField('CombinedHash').SetValue($baseEntry, $baseHash)
$baseline.Add($baseRecord.Id, $baseEntry)
$cloud = [Activator]::CreateInstance($listType)
$local = [Activator]::CreateInstance($listType)
$cloud.Add((New-CloudRecord '支持'))
$local.Add((New-CloudRecord '不支持'))
$mergeArgs = [object[]]::new(4)
$mergeArgs[0] = $cloud
$mergeArgs[1] = $local
$mergeArgs[2] = $true
$mergeArgs[3] = $baseline
$merged = $merge.Invoke($null, $mergeArgs)
Assert-Equal ($merged.Count) 2 'both conflicting variants retained'
Assert-Equal (@($merged | Where-Object { $_.Enabled }).Count) 0 'no arbitrary active cloud winner'
Assert-Equal (@($merged | Where-Object { $_.Id -eq 'stable-cloud-id' }).Count) 1 'stable ID retained'

# Concurrent typed edits use the existing cloud CAS/conflict variants. A
# disabled conflict variant cannot resurrect itself as an active atomic fact.
$atomCloudBase = New-CloudRecord '价格10元，有效期30天'
$atomCloudBase.Title = '商品ID:12345678 价格和有效期'
$atomCloudBase.ProductIds = [System.Collections.Generic.List[string]]@('12345678')
$atomBaseline = [Activator]::CreateInstance($baselineDictionaryType)
$atomEntry = [Activator]::CreateInstance($baselineEntryType)
$baselineEntryType.GetField('CombinedHash').SetValue($atomEntry, $contentFingerprint.Invoke($null,@($atomCloudBase)))
$atomBaseline.Add($atomCloudBase.Id,$atomEntry)
$atomCloud = [Activator]::CreateInstance($listType)
$atomLocal = [Activator]::CreateInstance($listType)
$cloudEdit = New-CloudRecord '价格20元，有效期30天'
$cloudEdit.Title = $atomCloudBase.Title
$cloudEdit.ProductIds = $atomCloudBase.ProductIds
$localEdit = New-CloudRecord '价格30元，有效期30天'
$localEdit.Title = $atomCloudBase.Title
$localEdit.ProductIds = $atomCloudBase.ProductIds
$atomCloud.Add($cloudEdit)
$atomLocal.Add($localEdit)
$atomMergeArgs = [object[]]::new(4)
$atomMergeArgs[0] = $atomCloud
$atomMergeArgs[1] = $atomLocal
$atomMergeArgs[2] = $true
$atomMergeArgs[3] = $atomBaseline
$atomMerged = $merge.Invoke($null,$atomMergeArgs)
Assert-Equal ($atomMerged.Count) 2 'concurrent price edits preserve both variants'
Assert-Equal (@($atomMerged | Where-Object { $_.Enabled }).Count) 0 'concurrent conflicting atom values cannot become active winner'
$atomicRepoType = $assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Repository',$true)
$atomRowBuilder = $atomicRepoType.GetMethod('BuildAtomicFactRows',$flags)
foreach ($variant in $atomMerged) {
    Assert-Equal (($atomRowBuilder.Invoke($null,@($variant,'',''))).Count) 0 'disabled cloud conflict has no active atomic projection'
}


# Three-valued conditions: lack of evidence cannot satisfy explicit negation.
$record = [Activator]::CreateInstance($recordType)
$record.RequiredContext = [System.Collections.Generic.List[string]]@('expr: (会员 || VIP资格) && !限时活动')
$query = $parse.Invoke($null, [object[]]@('我有会员，没有限时活动', $null))
Set-TestStrategySnapshot $query
Assert-Equal ($applicable.Invoke($null, [object[]]@($record,$query,''))) $true 'AND OR explicit negative'
$query = $parse.Invoke($null, [object[]]@('我有会员', $null))
Set-TestStrategySnapshot $query
Assert-Equal ($applicable.Invoke($null, [object[]]@($record,$query,''))) $false 'unknown is not negative'
$query = $parse.Invoke($null, [object[]]@('我有VIP资格，没有限时活动', $null))
Set-TestStrategySnapshot $query
Assert-Equal ($applicable.Invoke($null, [object[]]@($record,$query,''))) $true 'configured synonym alternative'
$query = $parse.Invoke($null, [object[]]@('我有会员，限时活动已开启', $null))
Set-TestStrategySnapshot $query
Assert-Equal ($applicable.Invoke($null, [object[]]@($record,$query,''))) $false 'positive negated condition'
$record.RequiredContext = [System.Collections.Generic.List[string]]@('expr: 会员 && (VIP资格')
Assert-Equal ($applicable.Invoke($null, [object[]]@($record,$query,''))) $false 'malformed expression fails closed'
$record.RequiredContext.Clear()
$record.Exclusions = [System.Collections.Generic.List[string]]@('expr: 限时活动')
$query = $parse.Invoke($null, [object[]]@('我有会员', $null))
Set-TestStrategySnapshot $query
Assert-Equal ($applicable.Invoke($null, [object[]]@($record,$query,''))) $false 'unknown exclusion fails closed'

# Exercise the actual synchronous dispatch critical section on independent threads.
Add-Type -TypeDefinition @'
using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
public static class QnBotCorpusFenceRaceTest
{
    public static void Run(object state, FieldInfo syncField, FieldInfo versionField, MethodInfo mark, MethodInfo dispatch)
    {
        var sync = syncField.GetValue(state);
        long version = (long)versionField.GetValue(state);
        int invoked = 0;
        Action action = () => Interlocked.Increment(ref invoked);
        mark.Invoke(null, new object[] { state, "newer" });
        if ((bool)dispatch.Invoke(null, new object[] { state, version, action }) || invoked != 0)
            throw new Exception("stale version reached physical dispatch");
        version = (long)versionField.GetValue(state);
        using (var entered = new ManualResetEventSlim())
        using (var release = new ManualResetEventSlim())
        {
            var writer = Task.Run(() => {
                lock (sync) {
                    mark.Invoke(null, new object[] { state, "concurrent" });
                    entered.Set();
                    if (!release.Wait(5000)) throw new Exception("writer wait timed out");
                }
            });
            try {
                if (!entered.Wait(5000)) throw new Exception("writer did not enter");
                if ((bool)dispatch.Invoke(null, new object[] { state, version, action }) || invoked != 0)
                    throw new Exception("active mutation allowed physical dispatch");
            } finally { release.Set(); writer.GetAwaiter().GetResult(); }
        }
        version = (long)versionField.GetValue(state);
        using (var attempted = new ManualResetEventSlim())
        using (var acquired = new ManualResetEventSlim())
        {
            Task writer = null;
            Action send = () => {
                Interlocked.Increment(ref invoked);
                writer = Task.Run(() => {
                    attempted.Set();
                    lock (sync) { acquired.Set(); mark.Invoke(null, new object[] { state, "after-dispatch" }); }
                });
                if (!attempted.Wait(5000) || acquired.Wait(50))
                    throw new Exception("writer entered during synchronous dispatch");
            };
            try {
                if (!(bool)dispatch.Invoke(null, new object[] { state, version, send }) || invoked != 1)
                    throw new Exception("current version did not dispatch exactly once");
            } finally { if (writer != null) writer.GetAwaiter().GetResult(); }
            if (!acquired.IsSet) throw new Exception("writer not released after dispatch");
        }
    }
}
'@
[QnBotCorpusFenceRaceTest]::Run($state, $stateType.GetField('Sync'), $version, $mark, $repoType.GetMethod('TryDispatchAtVersion',$flags))
Write-Host 'Concurrent corpus mutation / synchronous physical dispatch fence passed.'

# Governance workload: 10,000 distinct product scopes with identical questions,
# alternating answers. Only the extra overlapping record may create a conflict.
$govern = $service.GetMethod('GetConflictsForRecords', $flags)
$governRecords = [Activator]::CreateInstance($listType)
for ($i = 0; $i -lt 10000; $i++) {
    $entry = New-CloudRecord $(if ($i % 2 -eq 0) {'支持'} else {'不支持'})
    $entry.Id = 'gov-' + $i.ToString('D5')
    $entry.Title = '是否支持此功能'
    $entry.ProductIds = [System.Collections.Generic.List[string]]@([string](30000000 + $i))
    $governRecords.Add($entry)
}
$governArgs = [object[]]::new(1)
$governArgs[0] = $governRecords
$watch = [Diagnostics.Stopwatch]::StartNew()
$result = $govern.Invoke($null, $governArgs)
Assert-Equal ($result.Count) 0 'disjoint scopes never conflict'
$disjointMs = $watch.Elapsed.TotalMilliseconds
$entry = New-CloudRecord '不支持'
$entry.Id = 'gov-overlap'
$entry.Title = '是否支持此功能'
$entry.ProductIds = [System.Collections.Generic.List[string]]@('30000000','40000000')
$governRecords.Add($entry)
$watch.Restart()
$result = $govern.Invoke($null, $governArgs)
Assert-Equal (@($result | Where-Object {$_.RequiresScopeReview}).Count) 1 'overlapping contradictory scope retained'
Write-Host ("Knowledge V2 conflict benchmark: records={0}; disjoint_ms={1:N1}; overlap_ms={2:N1}" -f $governRecords.Count,$disjointMs,$watch.Elapsed.TotalMilliseconds)
Assert-Equal ($disjointMs -lt 10000) $true '10k disjoint governance budget'
$atomRecords = [Activator]::CreateInstance($listType)
$atomLeft = New-CloudRecord '价格10元，退款5元'
$atomLeft.Id = 'atom-left'
$atomLeft.Title = '这个商品的售价是多少'
$atomLeft.ProductIds = [System.Collections.Generic.List[string]]@('12345678')
$atomLeft.Conditions = [System.Collections.Generic.List[string]]@('新用户')
$atomRight = New-CloudRecord '价格20元'
$atomRight.Id = 'atom-right'
$atomRight.Title = '买一件需要支付多少钱'
$atomRight.ProductIds = [System.Collections.Generic.List[string]]@('12345678')
$atomRight.Conditions = [System.Collections.Generic.List[string]]@('数量>=1件')
$atomRecords.Add($atomLeft)
$atomRecords.Add($atomRight)
$atomArgs = [object[]]::new(1)
$atomArgs[0] = $atomRecords
$atomReview = $govern.Invoke($null,$atomArgs)
Assert-Equal (@($atomReview | Where-Object { $_.FactKey -like 'atomic-scope-review:*' -and $_.RequiresScopeReview }).Count) 1 'different titles and conditions with contradictory product price atoms require scope review'
$disjointScope = $semantics.GetMethod('AreConditionScopesProvablyDisjoint',$flags)
$atomLeft.Conditions = [System.Collections.Generic.List[string]]@('年龄至少18岁')
$atomRight.Conditions = [System.Collections.Generic.List[string]]@('年龄小于18岁')
Assert-Equal ($disjointScope.Invoke($null,@($atomLeft,$atomRight))) $true 'non-overlapping numerical ranges are disjoint'
$atomReview = $govern.Invoke($null,$atomArgs)
Assert-Equal (@($atomReview | Where-Object { $_.FactKey -like 'atomic-scope-review:*' }).Count) 0 'provably disjoint condition ranges do not conflict'
$atomRight.Conditions = [System.Collections.Generic.List[string]]@('年龄不超过18岁')
Assert-Equal ($disjointScope.Invoke($null,@($atomLeft,$atomRight))) $false 'inclusive bounds overlap at 18'
$atomLeft.Conditions = [System.Collections.Generic.List[string]]@('expr: 余额<-10元')
$atomRight.Conditions = [System.Collections.Generic.List[string]]@('expr: 余额>=-10元')
Assert-Equal ($disjointScope.Invoke($null,@($atomLeft,$atomRight))) $true 'signed numeric ranges can be proved disjoint'
$atomLeft.Conditions = [System.Collections.Generic.List[string]]@('expr: 余额<=-10元')
Assert-Equal ($disjointScope.Invoke($null,@($atomLeft,$atomRight))) $false 'signed inclusive boundary overlaps'
$atomLeft.Conditions = [System.Collections.Generic.List[string]]@('余额至少50元')
$atomRight.Conditions = [System.Collections.Generic.List[string]]@('金额小于50元')
Assert-Equal ($disjointScope.Invoke($null,@($atomLeft,$atomRight))) $false 'balance and transaction amount are independent scalar subjects'
$equivalentScope = $semantics.GetMethod('AreConditionScopesProvablyEquivalent',$flags)
$eqLeft = New-CloudRecord '价格10元'
$eqRight = New-CloudRecord '价格20元'
$eqLeft.RequiredContext = [System.Collections.Generic.List[string]]@('年龄至少18岁','会员')
$eqRight.RequiredContext = [System.Collections.Generic.List[string]]@('expr: syn:会员/会员用户 && 年龄>=18岁')
Assert-Equal ($equivalentScope.Invoke($null,@($eqLeft,$eqRight))) $true 'conjunctive scopes equivalent with different ordering'
$eqLeft.RequiredContext = [System.Collections.Generic.List[string]]@('expr: !(年龄>=18岁 || syn:会员/会员用户)')
$eqRight.RequiredContext = [System.Collections.Generic.List[string]]@('expr: !年龄>=18岁 && !syn:会员/会员用户')
Assert-Equal ($equivalentScope.Invoke($null,@($eqLeft,$eqRight))) $true 'De Morgan equivalence includes unknown observations'
$eqLeft.RequiredContext = [System.Collections.Generic.List[string]]@('expr: 年龄>=18岁 || !年龄>=18岁')
$eqRight.RequiredContext.Clear()
Assert-Equal ($equivalentScope.Invoke($null,@($eqLeft,$eqRight))) $false 'excluded middle is not universally true with unknown evidence'
$eqLeft.RequiredContext = [System.Collections.Generic.List[string]]@('无法识别的自定义条件')
Assert-Equal ($equivalentScope.Invoke($null,@($eqLeft,$eqRight))) $false 'unknown condition never proves equivalence'
$eqLeft.RequiredContext = [System.Collections.Generic.List[string]]@('expr: 年龄>=18岁 && 年龄>=16岁')
$eqRight.RequiredContext = [System.Collections.Generic.List[string]]@('expr: 年龄>=18岁')
Assert-Equal ($equivalentScope.Invoke($null,@($eqLeft,$eqRight))) $true 'redundant threshold shares known or unknown scalar state'
$eqLeft.RequiredContext = [System.Collections.Generic.List[string]]@('expr: 年龄>=18岁 && 年龄<65岁')
$eqRight.RequiredContext = [System.Collections.Generic.List[string]]@('expr: !(年龄<18岁 || 年龄>=65岁)')
Assert-Equal ($equivalentScope.Invoke($null,@($eqLeft,$eqRight))) $true 'closed-open interval equivalent to negated complementary union'
$eqRight.RequiredContext = [System.Collections.Generic.List[string]]@('expr: 年龄>=18岁 && 年龄<=65岁')
Assert-Equal ($equivalentScope.Invoke($null,@($eqLeft,$eqRight))) $false 'inclusive endpoint changes applicability'
$eqLeft.RequiredContext = [System.Collections.Generic.List[string]]@('expr: on:12345678:数量>=3件 && on:87654321:数量>=2件')
$eqRight.RequiredContext = [System.Collections.Generic.List[string]]@('expr: on:12345678:数量>=3件')
Assert-Equal ($equivalentScope.Invoke($null,@($eqLeft,$eqRight))) $false 'unknownness is not correlated across product owners'


$atomLeft.Conditions = [System.Collections.Generic.List[string]]@('会员')
$atomRight.Conditions = [System.Collections.Generic.List[string]]@('非会员')
Assert-Equal ($disjointScope.Invoke($null,@($atomLeft,$atomRight))) $true 'explicit positive and negative membership are disjoint'
$atomLeft.Conditions = [System.Collections.Generic.List[string]]@('会员','年龄至少18岁')
Assert-Equal ($disjointScope.Invoke($null,@($atomLeft,$atomRight))) $false 'OR alternatives can overlap despite one disjoint branch'
$atomRight.Conditions = [System.Collections.Generic.List[string]]@('数量>=1件')
$atomRight.ProductIds = [System.Collections.Generic.List[string]]@('87654321')
$atomReview = $govern.Invoke($null,$atomArgs)
Assert-Equal (@($atomReview | Where-Object { $_.FactKey -like 'atomic-scope-review:*' }).Count) 0 'different product atoms never conflict'
$atomLeft.Conditions.Clear()
$atomRight.Conditions.Clear()
$atomRight.ProductIds = [System.Collections.Generic.List[string]]@('12345678')
$runtimeConflict = $service.GetMethod('HasApplicableAtomicConflict',$flags)
$atomSnapshot = $service.GetMethod('BuildSnapshot',$flags).Invoke($null,@('atomic-test-shop',$atomRecords))
$atomicQuery = $parse.Invoke($null,@('商品ID:12345678 价格多少',$null))
Assert-Equal ($runtimeConflict.Invoke($null,@($atomSnapshot,$atomicQuery,'价格10元',$atomLeft,'',$null))) $true 'full snapshot conflict blocks selected record despite unrelated title'
Assert-Equal ($runtimeConflict.Invoke($null,@($atomSnapshot,$atomicQuery,'价格10元',$null,'',$null))) $true 'final AI claim checks complete applicable atom bucket'
$atomRight.ProductIds = [System.Collections.Generic.List[string]]@('87654321')
$atomSnapshot = $service.GetMethod('BuildSnapshot',$flags).Invoke($null,@('atomic-test-shop',$atomRecords))
Assert-Equal ($runtimeConflict.Invoke($null,@($atomSnapshot,$atomicQuery,'价格10元',$atomLeft,'',$null))) $false 'foreign product not a runtime atomic conflict'
$genericRecords = [Activator]::CreateInstance($listType)
$genericA = New-CloudRecord '价格10元'
$genericA.Id = 'generic-a'
$genericA.Title = '礼品包装多少钱'
$genericA.Aliases = [System.Collections.Generic.List[string]]@('礼品包装收费多少')
$genericB = New-CloudRecord '价格20元'
$genericB.Id = 'generic-b'
$genericB.Title = '礼品包装收费多少'
$genericC = New-CloudRecord '价格30元'
$genericC.Id = 'generic-c'
$genericC.Title = '加急配送多少钱'
$genericRecords.Add($genericA)
$genericRecords.Add($genericB)
$genericRecords.Add($genericC)
$genericQuery = $parse.Invoke($null,@('礼品包装收费多少',$null))
$genericSnapshot = $service.GetMethod('BuildSnapshot',$flags).Invoke($null,@('generic-shop',$genericRecords))
Assert-Equal ($runtimeConflict.Invoke($null,@($genericSnapshot,$genericQuery,'价格10元',$genericA,'',$null))) $true 'unbound verified alias catches contradiction'
Assert-Equal ($runtimeConflict.Invoke($null,@($genericSnapshot,$genericQuery,'价格10元',$null,'',$null))) $true 'unbound AI claim checks all matching topic records'
$genericRecords.Remove($genericB) | Out-Null
$genericSnapshot = $service.GetMethod('BuildSnapshot',$flags).Invoke($null,@('generic-shop',$genericRecords))
Assert-Equal ($runtimeConflict.Invoke($null,@($genericSnapshot,$genericQuery,'价格10元',$genericA,'',$null))) $false 'unrelated unbound service price must not conflict'
$bound = New-CloudRecord '价格20元'
$bound.Id = 'bound-service'
$bound.Title = '商品ID:12345678 礼品包装收费多少'
$bound.ProductIds = [System.Collections.Generic.List[string]]@('12345678')
$genericRecords.Add($bound)
$crossQuery = $parse.Invoke($null,@('商品ID:12345678 礼品包装收费多少',$null))
$genericSnapshot = $service.GetMethod('BuildSnapshot',$flags).Invoke($null,@('generic-shop',$genericRecords))
Assert-Equal ($runtimeConflict.Invoke($null,@($genericSnapshot,$crossQuery,'价格10元',$genericA,'',$null))) $true 'general selected answer checks applicable product-specific atom'
Assert-Equal ($runtimeConflict.Invoke($null,@($genericSnapshot,$crossQuery,'价格20元',$bound,'',$null))) $true 'product selected answer checks general atom'
Assert-Equal ($runtimeConflict.Invoke($null,@($genericSnapshot,$crossQuery,'价格20元',$null,'',$null))) $true 'generated product answer checks generic atom'
Assert-Equal ($runtimeConflict.Invoke($null,@($genericSnapshot,$genericQuery,'价格10元',$genericA,'',$null))) $false 'unknown product does not borrow product-specific conflict'
$otherProduct = $parse.Invoke($null,@('商品ID:87654321 礼品包装收费多少',$null))
Assert-Equal ($runtimeConflict.Invoke($null,@($genericSnapshot,$otherProduct,'价格10元',$genericA,'',$null))) $false 'unrelated product is isolated'
$crossReviews = $govern.Invoke($null,@(,$genericRecords))
Assert-Equal (@($crossReviews | Where-Object { $_.FactKey -like 'atomic-scope-review:*' }).Count -gt 0) $true 'cross-scope price contradiction requires review'
$buildConflictPreview = $service.GetMethod('BuildAtomicConflictPreview',$flags)
$crossGroup = @($crossReviews | Where-Object { $_.AtomicIndexKey -like 'cross-g:*' })[0]
$crossPreviewArgs = [object[]]::new(2)
$crossPreviewArgs[0]=$genericRecords
$crossPreviewArgs[1]=$crossGroup.FactKey
$crossPreview = $buildConflictPreview.Invoke($null,$crossPreviewArgs)
Assert-Equal $crossPreview.CanBatch $false 'different applicability cannot batch rewrite'
Assert-Equal $crossPreview.Items.Count 2 'cross scope preview retains both exact atoms'
$batchRecords = [Activator]::CreateInstance($listType)
$batchA = New-CloudRecord '价格10元，有效期30天'
$batchA.Id = 'batch-a'
$batchA.Title = '礼品包装收费多少'
$batchA.ProductIds = [System.Collections.Generic.List[string]]@('12345678')
$batchB = New-CloudRecord '价格20元，有效期30天'
$batchB.Id = 'batch-b'
$batchB.Title = '礼品包装多少钱'
$batchB.ProductIds = $batchA.ProductIds
$batchRecords.Add($batchA)
$batchRecords.Add($batchB)
$batchReview = $govern.Invoke($null,@(,$batchRecords))
$batchGroup = @($batchReview | Where-Object { $_.AtomicIndexKey -like '*numeric:price:*' })[0]
$batchPreviewArgs = [object[]]::new(2)
$batchPreviewArgs[0]=$batchRecords
$batchPreviewArgs[1]=$batchGroup.FactKey
$batchPreview = $buildConflictPreview.Invoke($null,$batchPreviewArgs)
Assert-Equal $batchPreview.CanBatch $true 'equal-scope independent prices can batch correct'
Assert-Equal $batchPreview.Items.Count 2 'batch preview includes both exact targets'
$batchB.Entities = [System.Collections.Generic.List[string]]@('型号:other')
$batchPreview = $buildConflictPreview.Invoke($null,$batchPreviewArgs)
Assert-Equal $batchPreview.CanBatch $false 'different entity scopes cannot batch rewrite'


# Current facts and numeric comparisons: past, third-party and hypothetical
# statements must not become evidence for a current buyer condition.
$record = [Activator]::CreateInstance($recordType)
$record.RequiredContext = [System.Collections.Generic.List[string]]@('会员 并且 数量不少于3件')
function Test-Applicable([string]$text, [bool]$expected, [string]$label) {
    $parsed = $parse.Invoke($null, [object[]]@($text,$null))
    Set-TestStrategySnapshot $parsed
    Assert-Equal ($applicable.Invoke($null,[object[]]@($record,$parsed,''))) $expected $label
}
Test-Applicable '我有会员，数量3件' $true 'membership and quantity threshold'
Test-Applicable '我有会员，数量2件' $false 'quantity below threshold'
Test-Applicable '我有会员，数量3台' $false 'different quantity units'
Test-Applicable '以前有会员，数量3件' $false 'historic membership'
Test-Applicable '朋友有会员，数量3件' $false 'third-party membership'
Test-Applicable '如果买了，会员已开通，数量3件' $false 'hypothetical spans commas'
Test-Applicable '我有会员，数量3件，数量2件' $false 'conflicting quantities'
Test-Applicable '我有会员，数量3件？' $false 'quantity question'
$record.RequiredContext = [System.Collections.Generic.List[string]]@('expr: !会员')
Test-Applicable '以前有会员，现在没有会员' $true 'current negative supersedes history'
Test-Applicable '以前有会员' $false 'past not proof of current absence'
Test-Applicable '不是没有会员' $false 'double negation unknown'
Test-Applicable '我有会员，我没有会员' $false 'contradiction unknown'
$record.RequiredContext = [System.Collections.Generic.List[string]]@('expr: 数量!=3件')
Test-Applicable '数量4件' $true 'typed inequality'
Test-Applicable '数量3件' $false 'inequality rejects exact value'

$bound = @('V2知识1：','问题：价格多少','答案：价格不超过10元','商品ID：12345678','') -join [char]10
Assert-Equal ($scopedNumbers.Invoke($null,@('商品ID:12345678 多少钱','价格最多10元',$bound,''))) $false 'equivalent upper bound'
Assert-Equal ($scopedNumbers.Invoke($null,@('商品ID:12345678 多少钱','价格10元',$bound,''))) $true 'upper bound not exact'
Assert-Equal ($scopedNumbers.Invoke($null,@('商品ID:12345678 多少钱','价格至少10元',$bound,''))) $true 'upper bound not lower bound'
$range = @('V2知识1：','问题：发货时效','答案：发货3天到5天','商品ID：12345678','') -join [char]10
Assert-Equal ($scopedNumbers.Invoke($null,@('商品ID:12345678 发货多久','发货3天到5天',$range,''))) $false 'identical interval supported'
Assert-Equal ($scopedNumbers.Invoke($null,@('商品ID:12345678 发货多久','发货3天',$range,''))) $true 'lower endpoint not exact'
Assert-Equal ($scopedNumbers.Invoke($null,@('商品ID:12345678 发货多久','发货5天',$range,''))) $true 'upper endpoint not exact'
Assert-Equal ($scopedNumbers.Invoke($null,@('商品ID:12345678 发货多久','发货4天到5天',$range,''))) $true 'different lower endpoint'
Assert-Equal ($number.Invoke($null,@('价格10元','十元'))) $true 'Chinese numeral equivalent'
Assert-Equal ($number.Invoke($null,@('价格110元','十元'))) $false 'Chinese numeral wrong amount'
Assert-Equal ($number.Invoke($null,@('发货2天','两天'))) $true 'Chinese quantity synonym'
Assert-Equal ($scopedNumbers.Invoke($null,@('商品ID:12345678 多少钱','价格二十元',$bound,''))) $true 'Chinese unsupported price'

# Dense same-product conflict: membership witness should retain every record.
$dense = [Activator]::CreateInstance($listType)
for ($i = 0; $i -lt 10000; $i++) {
    $entry = New-CloudRecord $(if ($i % 2 -eq 0) {'支持'} else {'不支持'})
    $entry.Id = 'dense-' + $i.ToString('D5')
    $entry.Title = '是否支持此功能'
    $entry.ProductIds = [System.Collections.Generic.List[string]]@('30000000')
    $dense.Add($entry)
}
$denseArgs = [object[]]::new(1)
$denseArgs[0] = $dense
$watch.Restart()
$denseResult = $govern.Invoke($null,$denseArgs)
$denseMs = $watch.Elapsed.TotalMilliseconds
Assert-Equal ($denseResult.Count) 1 'one dense fact group'
Assert-Equal ($denseResult[0].Records.Count) 10000 'all contradictory members retained'
Assert-Equal ($denseResult[0].ReviewIncomplete) $false 'complete dense membership'
# Distinct applicability signatures: truncated review must not be destructive.
for ($i = 0; $i -lt $dense.Count; $i++) {
    $dense[$i].Conditions = [System.Collections.Generic.List[string]]@('scope-' + $i)
}
$watch.Restart()
$denseResult = $govern.Invoke($null,$denseArgs)
$scopedMs = $watch.Elapsed.TotalMilliseconds
Assert-Equal (@($denseResult | Where-Object {$_.ReviewIncomplete}).Count) 1 'truncation reported'
Assert-Equal (@($denseResult | Where-Object {-not $_.RequiresScopeReview}).Count) 0 'partial never destructive'
Assert-Equal ($denseResult.Count -le 201) $true 'bounded scoped output'
# Distinct compatible answer variants: no silent claim of completeness.
for ($i = 0; $i -lt $dense.Count; $i++) {
    $dense[$i].Conditions.Clear()
    $dense[$i].Answer = '支持使用该功能请参考商品页面说明' + [char](0x4e00 + $i)
    $dense[$i].ShortAnswer = $dense[$i].Answer
}
$watch.Restart()
$denseResult = $govern.Invoke($null,$denseArgs)
$budgetMs = $watch.Elapsed.TotalMilliseconds
Assert-Equal (@($denseResult | Where-Object {$_.ReviewIncomplete}).Count) 1 'budget exhaustion explicit'
Assert-Equal (@($denseResult | Where-Object {-not $_.RequiresScopeReview}).Count) 0 'incomplete never destructive'
Write-Host ("Knowledge V2 dense governance benchmark: records=10000; complete_dense_ms={0:N1}; scoped_dense_ms={1:N1}; budget_dense_ms={2:N1}" -f $denseMs,$scopedMs,$budgetMs)
Assert-Equal ($denseMs -lt 10000 -and $scopedMs -lt 10000 -and $budgetMs -lt 30000) $true 'dense time budget'


# Explicit record-local synonyms and nested subject-bound conditions.
$record = [Activator]::CreateInstance($recordType)
$record.RequiredContext = [System.Collections.Generic.List[string]]@('expr: (syn:激活/启用 && 数量>=3件) 或者 syn:已注册/已登记')
Test-Applicable '已启用，数量3件' $true 'explicit configured synonym and count'
Test-Applicable '已启用，数量2件' $false 'missing conjunct'
Test-Applicable '已经登记' $false 'unconfigured paraphrase is not inferred'
Test-Applicable '已登记' $true 'alternative configured branch'
$record.RequiredContext = [System.Collections.Generic.List[string]]@('syn:激活/启用')
Test-Applicable '未激活，已启用' $false 'contradictory synonyms fail closed'
Test-Applicable '已激活，未激活，已启用' $false 'conflict within one synonym cannot be hidden by another'
Test-Applicable '如果购买了就激活' $false 'hypothetical is not activation'
Test-Applicable '因为付款成功，所以已激活' $false 'causal inference is not activation evidence'
$record.ProductIds = [System.Collections.Generic.List[string]]@('12345678','87654321')
$record.RequiredContext = [System.Collections.Generic.List[string]]@('expr: on:12345678:syn:激活/启用 && on:87654321:数量>=3件')
Test-Applicable '商品ID:12345678 已启用，商品ID:87654321 数量3件' $true 'separate product facts'
Test-Applicable '商品ID:87654321 已启用，商品ID:12345678 数量3件' $false 'cross-product premise transfer'
Test-Applicable '商品ID:12345678 已启用，数量3件' $false 'unlabelled quantity cannot satisfy other product'

# Explicit decomposition never invents the scope of an unlabeled clause.
$split = $service.GetMethod('SplitIndependentProductQuestions',$flags)
$parsed = $parse.Invoke($null,[object[]]@('商品ID:12345678 是否支持防水，商品ID:87654321 是否支持耐热',$null))
$parts = $split.Invoke($null,[object[]]@($parsed))
Assert-Equal ($parts.Count) 2 'two independently labelled questions'
$independent = $queryType.GetProperty('IndependentProductId',[Reflection.BindingFlags]'Instance,NonPublic')
Assert-Equal ($independent.GetValue($parts[0],$null)) 'product:12345678' 'first product ownership'
$parsed = $parse.Invoke($null,[object[]]@('商品ID:12345678和商品ID:87654321 是否支持防水',$null))
Assert-Equal (($split.Invoke($null,[object[]]@($parsed))).Count) 0 'joint ambiguous query not decomposed'

$multiQuestion = '商品ID:12345678 是否支持防水，商品ID:87654321 是否支持耐热'
$multiFact = @('V2知识1：','问题：分别支持哪些功能','答案：商品ID:12345678 支持防水，商品ID:87654321 支持耐热','商品ID：12345678；87654321','') -join [char]10
Assert-Equal ($unverified.Invoke($null,@($multiQuestion,'商品ID:12345678 支持防水，商品ID:87654321 支持耐热',$multiFact))) $false 'per-clause feature and product evidence'
Assert-Equal ($unverified.Invoke($null,@($multiQuestion,'商品ID:87654321 支持防水',$multiFact))) $true 'feature cannot move to another product'
Assert-Equal ($unverified.Invoke($null,@($multiQuestion,'商品ID:12345678 支持耐热',$multiFact))) $true 'unlisted feature rejected'
$multiPrice = @('V2知识1：','问题：价格多少','答案：商品ID:12345678 价格10元，商品ID:87654321 价格20元','商品ID：12345678；87654321','') -join [char]10
$multiPriceQuestion = '商品ID:12345678 多少钱，商品ID:87654321 多少钱'
Assert-Equal ($scopedNumbers.Invoke($null,@($multiPriceQuestion,'商品ID:12345678 价格10元，商品ID:87654321 价格20元',$multiPrice,''))) $false 'independent product amounts'
Assert-Equal ($scopedNumbers.Invoke($null,@($multiPriceQuestion,'商品ID:87654321 价格10元',$multiPrice,''))) $true 'cross-product amount blocked'
$objectPrice = @('V2知识1：','问题：不同规格价格','答案：规格:A 价格10元，规格:B 价格20元','商品ID：12345678','') -join [char]10
Assert-Equal ($scopedNumbers.Invoke($null,@('商品ID:12345678 规格:A 多少钱','规格:A 价格10元',$objectPrice,''))) $false 'exact model value'
Assert-Equal ($scopedNumbers.Invoke($null,@('商品ID:12345678 规格:B 多少钱','规格:B 价格10元',$objectPrice,''))) $true 'cross-specification amount'
$twoKinds = @('V2知识1：','问题：售价和退款金额','答案：价格10元退款5元','商品ID：12345678','') -join [char]10
Assert-Equal ($scopedNumbers.Invoke($null,@('商品ID:12345678 售价和退款金额','价格10元退款5元',$twoKinds,''))) $false 'separate local money categories'
Assert-Equal ($scopedNumbers.Invoke($null,@('商品ID:12345678 售价和退款金额','价格5元退款10元',$twoKinds,''))) $true 'swapped local monetary categories'


# AI-generated causal/status conclusions must be directly stated in approved evidence.
$derived = $validator.GetMethod('HasUnverifiedDerivedConclusions', $flags)
$paymentOnly = @(
    '【Knowledge Center V2已批准知识：仅作为上下文证据】',
    'V2知识1：',
    '问题：付款是否成功',
    '答案：付款成功',
    'Subject：账号；Intent：general；Predicate：general',
    'Entities：账号',
    'Aliases：付款状态',
    '商品ID：',
    '适用条件：',
    '必要上下文：',
    '排除条件：',
    ''
) -join [char]10
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','付款成功，因此会员已开通',$paymentOnly,'付款成功'))) $true 'payment premise cannot imply activation'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','所以会员已经开通',$paymentOnly,'付款成功'))) $true 'implicit state conclusion rejected'
$activationEvidence = $paymentOnly.Replace('问题：付款是否成功','问题：会员是否开通').Replace('答案：付款成功','答案：会员已开通')
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','会员已经开通',$activationEvidence,'会员已开通'))) $false 'direct approved conclusion accepted'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','因此会员已经开通',$activationEvidence,'会员已开通'))) $true 'dangling causal link is not a direct assertion'
$bothApprovedEvidence = $paymentOnly + [char]10 + $activationEvidence
Assert-Equal ($derived.Invoke($null,@('会员和付款状态','付款成功并且会员已开通',$bothApprovedEvidence,'付款成功'))) $false 'separate conjunctive conclusions may use separate approved facts'
Assert-Equal ($derived.Invoke($null,@('会员和付款状态','付款成功并且会员已开通',$paymentOnly,'付款成功'))) $true 'one approved premise cannot prove a second conjunctive conclusion'
$negativeActivation = $activationEvidence.Replace('答案：会员已开通','答案：会员未开通')
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','会员已开通',$negativeActivation,'会员未开通'))) $true 'opposite status polarity rejected'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','会员开通了',$paymentOnly,'付款成功'))) $true 'subject-first activation cannot be inferred from payment'
$colloquialActivation = $activationEvidence.Replace('答案：会员已开通','答案：会员开通了')
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','会员开通了',$colloquialActivation,'会员开通了'))) $false 'direct colloquial state evidence accepted'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','目前无法确认是否已开通',$paymentOnly,'付款成功'))) $false 'clarification is not an assertion'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','如果付款成功就会开通',$paymentOnly,'付款成功'))) $true 'unsupported conditional result rejected'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','会员已开通因为付款成功',$paymentOnly,'付款成功'))) $true 'reverse causal result cannot borrow a supported payment premise'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','会员已开通是因为付款成功',$paymentOnly,'付款成功'))) $true 'copular causal result cannot hide unsupported activation'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','会员已开通的原因是付款成功',$paymentOnly,'付款成功'))) $true 'reason-clause result must be independently grounded'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','付款成功所以会员已开通',$paymentOnly,'付款成功'))) $true 'unpunctuated causal result must be independently grounded'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','会员已开通因为付款成功',$bothApprovedEvidence,'付款成功；会员已开通'))) $true 'independent facts do not prove a causal relationship'
$explicitCauseEvidence = $paymentOnly.Replace('答案：付款成功','答案：付款成功，因此会员已开通')
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','付款成功，因此会员已开通',$explicitCauseEvidence,''))) $false 'explicit directed relation in one approved answer is accepted'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','会员已开通，因此付款成功',$explicitCauseEvidence,''))) $true 'reverse causal direction not inferred'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','付款成功，因此会员已开通',$bothApprovedEvidence,''))) $true 'comma does not hide unsupported causal link'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','会员已开通因为付款成功',$activationEvidence,'会员已开通'))) $true 'approved outcome cannot authorize an unsupported causal premise'
foreach ($causalVariant in @('会员已开通源于付款成功','付款成功引起会员已开通','付款成功促成会员已开通','会员因付款成功而已开通','请确认付款成功，会员已开通是因为付款成功')) {
    Assert-Equal ($derived.Invoke($null,@('会员状态是什么',$causalVariant,$bothApprovedEvidence,''))) $true ('independent records cannot authorize causal wording: ' + $causalVariant)
}
$variantCause = $paymentOnly.Replace('答案：付款成功','答案：会员已开通源于付款成功')
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','会员已开通源于付款成功',$variantCause,''))) $false 'exact approved causal edge accepted'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','请问是否因为付款成功而开通会员',$paymentOnly,''))) $false 'pure clarification is not a causal assertion'
$chainText = '付款成功，因此会员已开通，从而服务已生效'
$chainEvidence = $paymentOnly.Replace('答案：付款成功','答案：' + $chainText)
Assert-Equal ($derived.Invoke($null,@('会员状态是什么',$chainText,$chainEvidence,''))) $false 'exact approved multi-step chain accepted'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么',$chainText,($chainEvidence + [char]10 + $negativeActivation),''))) $true 'opposite intermediate state invalidates otherwise approved chain'
$edgeTwo = $activationEvidence.Replace('答案：会员已开通','答案：会员已开通，从而服务已生效')
Assert-Equal ($derived.Invoke($null,@('会员状态是什么',$chainText,($explicitCauseEvidence + [char]10 + $edgeTwo),''))) $true 'two independent causal edges cannot authorize an unstated chain'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','付款成功，所以会员已开通，因而服务已生效',$chainEvidence,''))) $false 'same explicit directed edges allow connector paraphrase'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','付款成功，因此服务已生效',$chainEvidence,''))) $true 'chain cannot invent transitive shortcut'
Assert-Equal ($derived.Invoke($null,@('会员状态是什么','服务已生效，所以会员已开通，因此付款成功',$chainEvidence,''))) $true 'chain direction cannot reverse'




$productActivation = @(
    '【Knowledge Center V2已批准知识：仅作为上下文证据】',
    '结构化解析：subject=会员；intent=general；predicate=general；entities=product:12345678',
    'V2知识1：',
    '问题：商品会员状态',
    '答案：会员已开通',
    'Subject：会员；Intent：general；Predicate：general',
    'Entities：会员',
    'Aliases：会员状态',
    '商品ID：12345678',
    '适用条件：',
    '必要上下文：',
    '排除条件：',
    ''
) -join [char]10
Assert-Equal ($derived.Invoke($null,@('商品ID:12345678 会员状态','会员已开通',$productActivation,'会员已开通'))) $false 'same product status evidence'
Assert-Equal ($derived.Invoke($null,@('商品ID:87654321 会员状态','会员已开通',$productActivation,'会员已开通'))) $true 'product A cannot prove product B status'
$scopedContradiction = $validator.GetMethod('HasContradictoryScopedEvidence', $flags)
$oppositeProduct = $productActivation.Replace('V2知识1：','V2知识2：').Replace('答案：会员已开通','答案：会员未开通')
Assert-Equal ($scopedContradiction.Invoke($null,@('商品ID:12345678 会员状态','会员已开通',($productActivation + [char]10 + $oppositeProduct),$false))) $true 'positive evidence cannot hide opposing applicable state'
$otherProductOpposite = $oppositeProduct.Replace('12345678','87654321')
Assert-Equal ($scopedContradiction.Invoke($null,@('商品ID:12345678 会员状态','会员已开通',($productActivation + [char]10 + $otherProductOpposite),$false))) $false 'different product state is not a contradiction'
$priceA = $productActivation.Replace('答案：会员已开通','答案：价格10元').Replace('问题：商品会员状态','问题：商品价格')
$priceB = $priceA.Replace('V2知识1：','V2知识2：').Replace('价格10元','价格20元')
Assert-Equal ($scopedContradiction.Invoke($null,@('商品ID:12345678 价格','价格10元',($priceA + [char]10 + $priceB),$false))) $true 'conflicting exact prices block supported claim'
$refundB = $priceB.Replace('价格20元','退款20元')
Assert-Equal ($scopedContradiction.Invoke($null,@('商品ID:12345678 价格','价格10元',($priceA + [char]10 + $refundB),$false))) $false 'different numeric categories are independent'
$renewalPrice = $priceB.Replace('价格20元','续费价格20元')
Assert-Equal ($scopedContradiction.Invoke($null,@('商品ID:12345678 首单价格','首单价格10元',($priceA + [char]10 + $renewalPrice),$false))) $false 'different explicit pricing conditions do not conflict'
Assert-Equal ($derived.Invoke($null,@('商品ID:12345678 会员状态','商品ID:87654321 会员已开通',$productActivation,'会员已开通'))) $true 'explicit foreign product claim must not be relabelled'
Assert-Equal ($derived.Invoke($null,@('商品ID:12345678 会员状态','商品ID:12345678 会员已开通',$productActivation,'会员已开通'))) $false 'explicit matching product state is allowed'
$conditionalActivation = $productActivation.Replace('答案：会员已开通','答案：如果付款成功，会员已开通')
Assert-Equal ($derived.Invoke($null,@('商品ID:12345678 会员状态','会员已开通',$conditionalActivation,''))) $true 'hypothetical evidence is not actual activation'
$questionActivation = $productActivation.Replace('答案：会员已开通','答案：会员已开通？')
Assert-Equal ($derived.Invoke($null,@('商品ID:12345678 会员状态','会员已开通',$questionActivation,''))) $true 'question evidence is not actual activation'
$deniedActivation = $productActivation.Replace('答案：会员已开通','答案：并非会员已开通')
Assert-Equal ($derived.Invoke($null,@('商品ID:12345678 会员状态','会员已开通',$deniedActivation,''))) $true 'negated proposition is not affirmative activation'
$twoProductActivation = $productActivation.Replace('商品ID：12345678','商品ID：12345678；87654321').Replace('商品ID=product:12345678','商品ID=product:12345678')
$twoProductActivation = $twoProductActivation.Replace('答案：会员已开通','答案：商品ID:12345678 会员已开通，商品ID:87654321 会员已开通')
$twoProductQuestion = '商品ID:12345678 会员状态，商品ID:87654321 会员状态'
Assert-Equal ($derived.Invoke($null,@($twoProductQuestion,'都已开通',$twoProductActivation,'都已开通'))) $false 'collective conclusion needs proof for each product'
Assert-Equal ($derived.Invoke($null,@($twoProductQuestion,'都已开通',$productActivation,'都已开通'))) $true 'one product fact cannot prove collective status'
Assert-Equal ($derived.Invoke($null,@($twoProductQuestion,'商品ID:12345678 会员已开通',$productActivation,''))) $false 'separately labelled claim checks only its own product'
Assert-Equal ($derived.Invoke($null,@($twoProductQuestion,'商品ID:12345678 商品ID:87654321 会员已开通',$twoProductActivation,''))) $true 'multiple explicit IDs require collective scope'


# Capability paraphrases and supported prerequisites are validated by structured
# Intent/Predicate/Entities, not exact answer-string equality. A narrower negative
# fact (for example a built-in app variant) can coexist with a separately supported
# conditional path; an unqualified negative fact still blocks.
$conditionalCapability = $validator.GetMethod('HasConditionallyQualifiedCapabilityAnswer', $flags)
$capabilityQuestion = '支持电视使用么？'
$conditionalCapabilityAnswer = '支持电视使用，电视端需能登录或绑定自己的酷狗音乐账号。'
$capabilityEvidence = @(
    '【Knowledge Center V2已批准知识：仅作为上下文证据】',
    '结构化解析：subject=电视；intent=capability；predicate=device_support；entities=电视',
    'V2知识1：',
    '问题：酷狗音乐的电视能用么',
    '答案：可以的',
    'Subject：酷狗音乐/电视；Intent：capability；Predicate：device_support',
    'Entities：酷狗音乐、电视',
    'Aliases：酷狗音乐的电视能用么、电视端',
    '商品ID：',
    '适用条件：',
    '必要上下文：',
    '排除条件：',
    'V2知识2：',
    '问题：这款设备可以连接电视使用酷狗音乐吗？',
    '答案：亲，电视自带的酷狗目前不支持，具体请发电视上酷狗会员开通界面照片确认。',
    'Subject：酷狗音乐/电视/会员；Intent：capability；Predicate：device_support',
    'Entities：电视、酷狗音乐、会员',
    'Aliases：这款设备可以连接电视使用酷狗音乐吗？、电视、酷狗音乐',
    '商品ID：',
    '适用条件：',
    '必要上下文：',
    '排除条件：',
    'V2知识3：',
    '问题：这个大屏VIP电视可以用吗？',
    '答案：亲，可以的，电视端支持使用。',
    'Subject：电视；Intent：capability；Predicate：device_support',
    'Entities：大屏、电视、酷狗音乐',
    'Aliases：大屏VIP电视、电视端支持使用',
    '商品ID：',
    '适用条件：',
    '必要上下文：',
    '排除条件：',
    'V2知识4：',
    '问题：电视端能否登录或绑定自己的酷狗账号？',
    '答案：可以先确认电视当前音乐软件是否支持绑定您自己的酷狗账号。请打开账号登录、账号绑定或会员开通页面；能选择酷狗账号并绑定本人账号时可继续确认，若显示QQ音乐等其他账号体系则不支持。',
    'Subject：酷狗音乐/电视/账号；Intent：how_to；Predicate：account_binding',
    'Entities：电视、酷狗音乐、账号、软件、会员',
    'Aliases：电视端能否登录或绑定自己的酷狗账号、能登录吗、能绑定吗、酷狗账号',
    '商品ID：',
    '适用条件：',
    '必要上下文：',
    '排除条件：',
    ''
) -join [char]10
$unverifiedProduct = $validator.GetMethod('HasUnverifiedProductConclusion', $flags)
Assert-Equal ($unverifiedProduct.Invoke($null,@($capabilityQuestion,$conditionalCapabilityAnswer,$capabilityEvidence))) $false 'productless capability is supported by matching unscoped V2 evidence'
$approvedFactsMethod = $validator.GetMethod('ApprovedFacts', $flags)
$approvedFacts = $approvedFactsMethod.Invoke($null,@($capabilityEvidence))
$directConclusion = $validator.GetMethod('HasDirectConclusionEvidence', $flags)
$semanticType = $validator.Assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Semantics')
$parseMethod = $semanticType.GetMethods($flags) | Where-Object { $_.Name -eq 'Parse' -and $_.GetParameters().Count -eq 2 } | Select-Object -First 1
$prerequisiteClaim = '电视端需能登录或绑定自己的酷狗音乐账号'
$parsedPrerequisite = $parseMethod.Invoke($null,@($prerequisiteClaim,$null))
Write-Host ("DEBUG prerequisite claim predicate=" + $parsedPrerequisite.Predicate + " intent=" + $parsedPrerequisite.Intent)
foreach ($fact in $approvedFacts) { Write-Host ("DEBUG fact predicate=" + $fact.Predicate + " intent=" + $fact.Intent + " question=" + $fact.Question) }
$accessActions = $validator.GetMethod('AccountAccessActions',$flags)
$positiveAccess = $validator.GetMethod('HasPositiveAccountAccessEvidence',$flags)
$qualifierCheck = $validator.GetMethod('QualifiersCompatible',$flags)
$namedScopeCheck = $validator.GetMethod('NamedObjectScopeCompatible',$flags)
$semanticCheck = $validator.GetMethod('HasSemanticConclusionEvidence',$flags)
$accountCandidate = '亲，电视端需要登录或绑定您自己的酷狗音乐账号。'
$claimActions = [string]::Join(',', [string[]]$accessActions.Invoke($null,@($prerequisiteClaim)))
$candidateActions = [string]::Join(',', [string[]]$accessActions.Invoke($null,@($accountCandidate)))
Write-Host ("DEBUG actions claim=" + $claimActions + " candidate=" + $candidateActions)
Write-Host ("DEBUG positiveAccess=" + $positiveAccess.Invoke($null,@($accountCandidate)))
Write-Host ("DEBUG qualifiers=" + $qualifierCheck.Invoke($null,@($prerequisiteClaim,$accountCandidate,$capabilityQuestion)))
Write-Host ("DEBUG namedScope=" + $namedScopeCheck.Invoke($null,@($conditionalCapabilityAnswer,$accountCandidate,$capabilityQuestion,'')))
Write-Host ("DEBUG semantic=" + $semanticCheck.Invoke($null,@($prerequisiteClaim,$accountCandidate,$approvedFacts[3],$capabilityQuestion,$conditionalCapabilityAnswer)))
Assert-Equal ($directConclusion.Invoke($null,@('支持电视使用',$null,$capabilityQuestion,$approvedFacts,$capabilityEvidence,$conditionalCapabilityAnswer))) $true 'direct capability conclusion is supported by unscoped TV evidence'
Assert-Equal ($directConclusion.Invoke($null,@('电视端需能登录或绑定自己的酷狗音乐账号',$null,$capabilityQuestion,$approvedFacts,$capabilityEvidence,$conditionalCapabilityAnswer))) $true 'account login or binding prerequisite is supported by matching account evidence'
Assert-Equal ($semanticCheck.Invoke($null,@('登录后查看会员状态','电视端需要登录或绑定您自己的酷狗音乐账号。',$approvedFacts[3],$capabilityQuestion,'登录后查看会员状态'))) $false 'verified login prerequisite cannot authorize an additional unsupported view action'
Assert-Equal ($derived.Invoke($null,@($capabilityQuestion,$conditionalCapabilityAnswer,$capabilityEvidence,''))) $false 'semantic capability and account prerequisite paraphrases are accepted'
$naturalCapabilityParaphrase = '电视上可以播放，电视端需能登录或绑定自己的酷狗音乐账号。'
Assert-Equal ($derived.Invoke($null,@($capabilityQuestion,$naturalCapabilityParaphrase,$capabilityEvidence,''))) $false 'natural language capability paraphrase uses the same semantic evidence'
$verificationOnlyBinding = '具体需确认是否支持绑定自己的酷狗音乐账号。'
Assert-Equal ($unverifiedProduct.Invoke($null,@($capabilityQuestion,$verificationOnlyBinding,$capabilityEvidence))) $false 'verification request is not an affirmative product capability claim'
$verifiedCapabilityWithClarification = '支持电视使用，具体需确认是否支持绑定自己的酷狗音乐账号。'
Assert-Equal ($unverifiedProduct.Invoke($null,@($capabilityQuestion,$verifiedCapabilityWithClarification,$capabilityEvidence))) $false 'verified TV capability is not blocked by a separate binding verification question'
Assert-Equal ($derived.Invoke($null,@($capabilityQuestion,$verifiedCapabilityWithClarification,$capabilityEvidence,''))) $false 'binding verification question is not an unsupported derived business conclusion'
$clarificationFallback = '我先帮您核对具体型号，您把商品规格和设备型号发我，我再确认是否支持。'
Assert-Equal ($unverifiedProduct.Invoke($null,@($capabilityQuestion,$clarificationFallback,$capabilityEvidence))) $false 'safe clarification fallback is not a positive capability claim'
Assert-Equal ($derived.Invoke($null,@($capabilityQuestion,$clarificationFallback,$capabilityEvidence,''))) $false 'safe clarification fallback is not a derived business conclusion'
$decisionType = $assembly.GetType('Bot.Knowledge.KnowledgeV2Decision')
$conflictDecision = [Activator]::CreateInstance($decisionType, $true)
$conflictDecision.HasConflict = $true
$allowsUnresolved = $validator.GetMethod('AllowsUnresolvedKnowledgeReply', $flags)
Assert-Equal ($allowsUnresolved.Invoke($null,@($conflictDecision,$verificationOnlyBinding))) $true 'verification-only answer is allowed through unresolved-conflict clarification gate'
Assert-Equal ($allowsUnresolved.Invoke($null,@($conflictDecision,$verifiedCapabilityWithClarification))) $false 'unresolved conflict still blocks a positive capability assertion'
Assert-Equal ($conditionalCapability.Invoke($null,@($capabilityQuestion,$conditionalCapabilityAnswer,$capabilityEvidence))) $true 'supported prerequisite resolves only a narrower capability conflict'
$scopedConflict = $validator.GetMethod('HasContradictoryScopedEvidence', $flags)
Assert-Equal ($scopedConflict.Invoke($null,@($capabilityQuestion,$conditionalCapabilityAnswer,$capabilityEvidence,$true))) $false 'resolved capability conflict is skipped without suppressing other conflict classes'
$statusConflictEvidence = @(
    '【Knowledge Center V2已批准知识：仅作为上下文证据】',
    'V2知识1：',
    '问题：会员是否已开通？',
    '答案：会员未开通。',
    'Subject：会员；Intent：status；Predicate：membership_status',
    'Entities：会员、账号',
    'Aliases：会员开通状态',
    '商品ID：',
    '适用条件：',
    '必要上下文：',
    '排除条件：',
    ''
) -join [char]10
Assert-Equal ($scopedConflict.Invoke($null,@('会员是否已开通？','会员已经开通。',$statusConflictEvidence,$true))) $true 'conditional capability exception does not bypass contradictory membership status'
$conditionalAtomic = $validator.GetMethod('IsConditionallyResolvedCapabilityConflict', $flags)
$atomicConflictRecord = [Activator]::CreateInstance($recordType)
$atomicConflictRecord.Title = '这款设备可以连接电视使用酷狗音乐吗？'
$atomicConflictRecord.Answer = '亲，电视自带的酷狗目前不支持。'
$atomicConflictRecord.Subject = '酷狗音乐/电视/会员'
$atomicConflictRecord.Intent = 'capability'
$atomicConflictRecord.Predicate = 'device_support'
$atomicConflictRecord.Entities = [System.Collections.Generic.List[string]]@('电视','酷狗音乐','会员')
$atomicConflictRecord.Aliases = [System.Collections.Generic.List[string]]@('电视自带的酷狗')
$atomicConflictRecord.ProductIds = [System.Collections.Generic.List[string]]@()
$atomicConflictRecord.Conditions = [System.Collections.Generic.List[string]]@()
$atomicConflictRecord.RequiredContext = [System.Collections.Generic.List[string]]@()
$atomicConflictRecord.Exclusions = [System.Collections.Generic.List[string]]@()
Assert-Equal ($conditionalAtomic.Invoke($null,@($capabilityQuestion,$conditionalCapabilityAnswer,$capabilityEvidence,$atomicConflictRecord))) $true 'specific narrower atomic capability conflict is resolved by matching prerequisite evidence'
$unqualifiedAtomicRecord = [Activator]::CreateInstance($recordType)
$unqualifiedAtomicRecord.Title = '电视端是否支持酷狗音乐？'
$unqualifiedAtomicRecord.Answer = '电视端目前不支持。'
$unqualifiedAtomicRecord.Subject = '酷狗音乐/电视'
$unqualifiedAtomicRecord.Intent = 'capability'
$unqualifiedAtomicRecord.Predicate = 'device_support'
$unqualifiedAtomicRecord.Entities = [System.Collections.Generic.List[string]]@('电视','酷狗音乐')
$unqualifiedAtomicRecord.Aliases = [System.Collections.Generic.List[string]]@()
$unqualifiedAtomicRecord.ProductIds = [System.Collections.Generic.List[string]]@()
$unqualifiedAtomicRecord.Conditions = [System.Collections.Generic.List[string]]@()
$unqualifiedAtomicRecord.RequiredContext = [System.Collections.Generic.List[string]]@()
$unqualifiedAtomicRecord.Exclusions = [System.Collections.Generic.List[string]]@()
Assert-Equal ($conditionalAtomic.Invoke($null,@($capabilityQuestion,$conditionalCapabilityAnswer,$capabilityEvidence,$unqualifiedAtomicRecord))) $false 'unqualified atomic conflict cannot be bypassed'
$conciseYesEvidence = [regex]::Replace($capabilityEvidence,'(?ms)^V2知识3：.*?(?=^V2知识\d+：|\z)','')
Assert-Equal ($unverifiedProduct.Invoke($null,@($capabilityQuestion,$conditionalCapabilityAnswer,$conciseYesEvidence))) $false 'concise approved yes answer still proves the capability predicate'
Assert-Equal ($derived.Invoke($null,@($capabilityQuestion,$conditionalCapabilityAnswer,$conciseYesEvidence,''))) $false 'concise capability evidence supports semantic paraphrase'
Assert-Equal ($conditionalCapability.Invoke($null,@($capabilityQuestion,'支持电视使用',$capabilityEvidence))) $false 'unconditional capability cannot borrow a narrower prerequisite'
$withoutAccountBinding = [regex]::Replace($capabilityEvidence,'(?ms)^V2知识4：.*?(?=^V2知识\d+：|\z)','')
Assert-Equal ($derived.Invoke($null,@($capabilityQuestion,$conditionalCapabilityAnswer,$withoutAccountBinding,''))) $true 'unsupported account prerequisite remains blocked'
Assert-Equal ($conditionalCapability.Invoke($null,@($capabilityQuestion,$conditionalCapabilityAnswer,$withoutAccountBinding))) $false 'unverified prerequisite cannot resolve conflict'
$unqualifiedNegative = $capabilityEvidence.Replace('电视自带的酷狗目前不支持','电视端目前不支持')
Assert-Equal ($conditionalCapability.Invoke($null,@($capabilityQuestion,$conditionalCapabilityAnswer,$unqualifiedNegative))) $false 'unqualified opposite capability fact still fails closed'
$membershipNarrowConflict = $capabilityEvidence.Replace('电视自带的酷狗目前不支持','电视端会员版目前不支持')
Assert-Equal ($conditionalCapability.Invoke($null,@($capabilityQuestion,$conditionalCapabilityAnswer,$membershipNarrowConflict))) $false 'account login prerequisite cannot resolve a membership-tier conflict'
$unrelatedPrerequisite = $capabilityEvidence.Replace('电视端能否登录或绑定自己的酷狗账号？','手机端能否登录或绑定自己的QQ音乐账号？').Replace('电视当前音乐软件是否支持绑定您自己的酷狗账号','手机当前音乐软件是否支持绑定您自己的QQ音乐账号').Replace('电视上的酷狗账号','手机上的QQ音乐账号').Replace('酷狗账号并绑定本人账号','QQ音乐账号并绑定本人账号').Replace('Subject：酷狗音乐/电视/账号','Subject：QQ音乐/手机/账号').Replace('Entities：电视、酷狗音乐、账号、软件、会员','Entities：手机、QQ音乐、账号、软件、会员').Replace('Aliases：电视端能否登录或绑定自己的酷狗账号、能登录吗、能绑定吗、酷狗账号','Aliases：手机端能否登录或绑定自己的QQ音乐账号、能登录吗、能绑定吗、QQ音乐账号')
Assert-Equal ($conditionalCapability.Invoke($null,@($capabilityQuestion,$conditionalCapabilityAnswer,$unrelatedPrerequisite))) $false 'prerequisite from a different device/app cannot resolve capability conflict'
$productScopedOnly = $capabilityEvidence.Replace('商品ID：','商品ID：12345678')
Assert-Equal ($conditionalCapability.Invoke($null,@($capabilityQuestion,$conditionalCapabilityAnswer,$productScopedOnly))) $false 'unscoped question cannot borrow product-scoped capability evidence'
Assert-Equal ($unverifiedProduct.Invoke($null,@($capabilityQuestion,'支持电视使用',''))) $true 'missing productless capability evidence is no longer silently accepted'

# Predicate-aware semantic evidence must generalize beyond device capability.
# Payment channels are exact entities and must preserve positive/negative polarity.
$paymentEvidence = @(
    '【Knowledge Center V2已批准知识：仅作为上下文证据】',
    'V2知识1：',
    '问题：支持微信支付吗？',
    '答案：支持微信付款。',
    'Subject：微信支付；Intent：payment；Predicate：payment_method',
    'Entities：微信、支付',
    'Aliases：支持微信支付吗、微信付款',
    '商品ID：',
    '适用条件：',
    '必要上下文：',
    '排除条件：',
    ''
) -join [char]10
$paymentApproved = $approvedFactsMethod.Invoke($null,@($paymentEvidence))
Assert-Equal ($directConclusion.Invoke($null,@('可以使用微信支付',$null,'支持微信支付吗',$paymentApproved,$paymentEvidence,'可以使用微信支付'))) $true 'payment method paraphrase preserves the supported channel'
Assert-Equal ($directConclusion.Invoke($null,@('可以使用支付宝支付',$null,'支持微信支付吗',$paymentApproved,$paymentEvidence,'可以使用支付宝支付'))) $false 'payment method cannot borrow a different channel'
Assert-Equal ($directConclusion.Invoke($null,@('不支持微信支付',$null,'支持微信支付吗',$paymentApproved,$paymentEvidence,'不支持微信支付'))) $false 'payment method polarity cannot be inverted'

# Inventory claims are state facts: synonyms may match, but opposite stock state may not.
$stockEvidence = @(
    '【Knowledge Center V2已批准知识：仅作为上下文证据】',
    'V2知识1：',
    '问题：现在有货吗？',
    '答案：当前库存充足。',
    'Subject：商品库存；Intent：status；Predicate：inventory_status',
    'Entities：商品、库存',
    'Aliases：现在有货吗、当前库存充足',
    '商品ID：',
    '适用条件：',
    '必要上下文：',
    '排除条件：',
    ''
) -join [char]10
$stockApproved = $approvedFactsMethod.Invoke($null,@($stockEvidence))
Assert-Equal ($directConclusion.Invoke($null,@('目前有货',$null,'现在有货吗',$stockApproved,$stockEvidence,'目前有货'))) $true 'inventory synonym keeps the same available state'
Assert-Equal ($directConclusion.Invoke($null,@('目前缺货',$null,'现在有货吗',$stockApproved,$stockEvidence,'目前缺货'))) $false 'inventory state cannot be inverted'

# Procedures must preserve all required steps and their order.
$procedureEvidence = @(
    '【Knowledge Center V2已批准知识：仅作为上下文证据】',
    'V2知识1：',
    '问题：购买后如何查看有效期？',
    '答案：购买后可以在订单页面查看有效期。',
    'Subject：订单/有效期；Intent：how_to；Predicate：validity_period',
    'Entities：订单、有效期',
    'Aliases：购买后如何查看有效期、订单页面查看有效期',
    '商品ID：',
    '适用条件：',
    '必要上下文：',
    '排除条件：',
    ''
) -join [char]10
$procedureApproved = $approvedFactsMethod.Invoke($null,@($procedureEvidence))
Assert-Equal ($directConclusion.Invoke($null,@('下单后可以查看有效期',$null,'购买后如何查看有效期',$procedureApproved,$procedureEvidence,'下单后可以查看有效期'))) $true 'procedure synonym preserves the same ordered steps'
Assert-Equal ($directConclusion.Invoke($null,@('付款后会开通会员',$null,'购买后如何查看有效期',$procedureApproved,$procedureEvidence,'付款后自动开通会员'))) $false 'a supported purchase/view workflow cannot authorize an unsupported pay/activation claim'
Assert-Equal ($derived.Invoke($null,@('购买后如何查看有效期？','下单后可以查看有效期',$procedureEvidence,''))) $false 'supported procedure paraphrase passes the final derived-claim gate'
Assert-Equal ($derived.Invoke($null,@('购买后如何查看有效期？','付款后会开通会员',$procedureEvidence,''))) $true 'unsupported procedure outcome remains blocked'



$derivedRegex = $validator.GetField('DerivedStateClaim', $flags).GetValue($null)
$standaloneStateRegex = $validator.GetField('StandaloneBusinessStateClaim', $flags).GetValue($null)
Assert-Equal ($derivedRegex.IsMatch('会员已开通')) $true 'noun-first membership activation claim detected'
Assert-Equal ($derivedRegex.IsMatch('订单已退款')) $true 'noun-first order refund claim detected'
Assert-Equal ($derivedRegex.IsMatch('设备不兼容')) $true 'noun-first compatibility claim detected'
Assert-Equal ($derivedRegex.IsMatch('如果付款成功就会开通会员')) $true 'conditional future outcome detected'
Assert-Equal ($derivedRegex.IsMatch('可能已经绑定账号')) $true 'hedged state inference detected'
Assert-Equal ($derivedRegex.IsMatch('下单后可以查看有效期')) $true 'procedure conclusion with a business object is subject to evidence validation'
Assert-Equal ($derivedRegex.IsMatch('可以查看')) $false 'generic conversational wording without a business object is not overblocked'
Assert-Equal ($standaloneStateRegex.IsMatch('不支持')) $true 'standalone compatibility assertion detected'
Assert-Equal ($standaloneStateRegex.IsMatch('会员开通了')) $true 'subject-first implicit activation assertion detected'
Assert-Equal ($standaloneStateRegex.IsMatch('会员开通教程')) $false 'procedure title is not treated as a current state assertion'
Assert-Equal ($standaloneStateRegex.IsMatch('账号绑定成功')) $true 'subject-first binding success assertion detected'
Assert-Equal ($standaloneStateRegex.IsMatch('订单关闭了')) $true 'subject-first order closure assertion detected'


# Cross-turn facts are buyer-authored, scoped, conflict-aware and expire independently.
$extractFacts = $semantics.GetMethod('ExtractConversationFacts', $flags)
$factType = $assembly.GetType('Bot.Knowledge.KnowledgeV2ConversationFact', $true)
$instanceFlags = [System.Reflection.BindingFlags]'Instance,Public,NonPublic'
$currentConditionEvidenceProperty = $queryType.GetProperty('CurrentConditionEvidence', $instanceFlags)
$factProductIdProperty = $factType.GetProperty('ProductId', $instanceFlags)
$contextFactsProperty = $queryType.GetProperty('ContextFacts', $instanceFlags)
$objectReferencesProperty = $queryType.GetProperty('ObjectReferences', $instanceFlags)
$conditionEvidenceProperty = $queryType.GetProperty('ConditionEvidence', $instanceFlags)
$productConflictProperty = $queryType.GetProperty('ProductEvidenceConflict', $instanceFlags)
$ordinalReferenceProperty = $queryType.GetProperty('IsOrdinalProductReference', $instanceFlags)
$listDefinition = [System.Collections.Generic.List[object]].GetGenericTypeDefinition()
$factListType = $listDefinition.MakeGenericType(@($factType))
$factQuery = [Activator]::CreateInstance($queryType, $true)
$factQuery.Original = '我已经开通会员'
$factQuery.Subject = '会员'
$factQuery.Predicate = 'general'
$factQuery.Intent = 'general'
$factQuery.ContextDependent = $false
$factQuery.Entities = [System.Collections.Generic.List[string]]::new()
$openedFacts = $extractFacts.Invoke($null,@('我已经开通会员',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($openedFacts.Count) 1 'explicit membership fact extracted'
Assert-Equal ($openedFacts[0].Subject) '会员' 'membership fact subject'
Assert-Equal ($openedFacts[0].Predicate) 'activation' 'membership activation predicate'
Assert-Equal ($openedFacts[0].Value) $true 'membership activation polarity'
$closedFacts = $extractFacts.Invoke($null,@('会员未开通',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($closedFacts[0].Value) $false 'membership negative polarity'
$unpaidFacts = $extractFacts.Invoke($null,@('订单未付款',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($unpaidFacts[0].Value) $false 'order payment negative polarity'
$unsupportedFacts = $extractFacts.Invoke($null,@('设备不兼容',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($unsupportedFacts[0].Value) $false 'device compatibility negative polarity'
$boundFacts = $extractFacts.Invoke($null,@('账号已绑定',$factQuery,$null,[DateTime]::Now))
$unboundFacts = $extractFacts.Invoke($null,@('账号已解绑',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($boundFacts[0].Predicate) 'binding' 'binding lifecycle predicate'
Assert-Equal ($boundFacts[0].Value) $true 'bound account state'
Assert-Equal ($unboundFacts[0].Value) $false 'unbind invalidates prior binding state'
$loginFacts = $extractFacts.Invoke($null,@('账号已登录',$factQuery,$null,[DateTime]::Now))
$logoutFacts = $extractFacts.Invoke($null,@('账号已登出',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($loginFacts[0].Value) $true 'login state'
Assert-Equal ($logoutFacts[0].Value) $false 'logout invalidates login state'
$disabledFacts = $extractFacts.Invoke($null,@('会员已停用',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($disabledFacts[0].Value) $false 'disabled membership invalidates activation state'
$conflictingFacts = $extractFacts.Invoke($null,@('会员已开通，但会员未开通',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($conflictingFacts.Count) 1 'same-turn fact key coalesced'
Assert-Equal ($conflictingFacts[0].IsConflicted) $true 'contradictory same-turn facts fail closed'
Assert-Equal ($conflictingFacts[0].Value) $null 'conflicted fact has no boolean value'
$singleProductMemory = [Activator]::CreateInstance($memoryType)
$singleProductMemory.Entities = [System.Collections.Generic.List[string]]@('product:12345678')
$standaloneFactQuery = [Activator]::CreateInstance($queryType,$true)
$standaloneFactQuery.ContextDependent = $false
$standaloneFactQuery.Entities = [System.Collections.Generic.List[string]]::new()
$standaloneFacts = $extractFacts.Invoke($null,@('会员已开通',$standaloneFactQuery,$singleProductMemory,[DateTime]::Now))
Assert-Equal ([string]$factProductIdProperty.GetValue($standaloneFacts[0],$null)) '' 'standalone fact does not inherit previous product scope'
$ageFacts = $extractFacts.Invoke($null,@('我今年20岁',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($ageFacts[0].Subject) '年龄' 'natural age condition subject'
Assert-Equal ($ageFacts[0].NumericValue) ([decimal]20) 'natural age numeric value'
Assert-Equal ($ageFacts[0].Unit) '岁' 'natural age unit'
$quantityFacts = $extractFacts.Invoke($null,@('我买了3件商品',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($quantityFacts[0].Subject) '数量' 'natural quantity condition subject'
Assert-Equal ($quantityFacts[0].NumericValue) ([decimal]3) 'natural quantity numeric value'
Assert-Equal ($quantityFacts[0].Unit) '件' 'natural quantity unit'
$pointsFacts = $extractFacts.Invoke($null,@('我有100积分',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($pointsFacts[0].Subject) '积分' 'natural points condition subject'
Assert-Equal ($pointsFacts[0].NumericValue) ([decimal]100) 'natural points numeric value'
$balanceFacts = $extractFacts.Invoke($null,@('余额还有50元',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($balanceFacts[0].Subject) '余额' 'natural balance condition subject'
Assert-Equal ($balanceFacts[0].NumericValue) ([decimal]50) 'natural balance numeric value'
$untrustedFacts = $extractFacts.Invoke($null,@('如果我开通会员就能使用',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($untrustedFacts.Count) 0 'hypothetical is not a stored fact'
$questionFacts = $extractFacts.Invoke($null,@('会员开通了吗？',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($questionFacts.Count) 0 'question is not a stored fact'
$genericPositive = $extractFacts.Invoke($null,@('我目前是学生',$factQuery,$null,[DateTime]::Now))
$genericNegative = $extractFacts.Invoke($null,@('我不是学生',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($genericPositive[0].Subject) '自述:学生' 'generic identity condition normalized'
Assert-Equal ($genericPositive[0].Value) $true 'generic positive self fact'
Assert-Equal ($genericNegative[0].Value) $false 'generic negative self fact'
$memberFact = $extractFacts.Invoke($null,@('我有会员',$factQuery,$null,[DateTime]::Now))
Assert-Equal ($memberFact[0].Subject) '会员' 'known business subject takes precedence over generic identity'


$factMemory = [Activator]::CreateInstance($memoryType)
$factMemory.Seller = 'fact-seller'
$factMemory.Buyer = 'fact-buyer'
$factMemory.UpdatedAt = [DateTime]::Now
$factMemory.Entities = [System.Collections.Generic.List[string]]@('product:12345678')
$factList = [Activator]::CreateInstance($factListType)
$factList.Add($openedFacts[0])
$factMemory.FactStates = $factList
$parseFact = $semantics.GetMethod('Parse', $flags)
$followFact = $parseFact.Invoke($null,@('这个会员呢',$factMemory))
Assert-Equal ($followFact.Entities.Contains('product:12345678')) $true 'single-product pronoun preserves product scope'
Assert-Equal ($contextFactsProperty.GetValue($followFact,$null).Count) 1 'live fact copied into follow-up query'
Assert-Equal ($currentConditionEvidenceProperty.GetValue($followFact,$null)) '' 'follow-up question particle is not current fact evidence'
Assert-Equal ($conditionEvidenceProperty.GetValue($followFact,$null).Contains('商品ID:12345678')) $true 'fact evidence keeps exact product scope'
$scopeTerm = $semantics.GetMethod('ScopeTermMatches', $flags)
$quantityMemory = [Activator]::CreateInstance($memoryType)
$quantityMemory.UpdatedAt = [DateTime]::Now
$quantityMemory.Entities = [System.Collections.Generic.List[string]]@('product:12345678')
$quantityMemory.FactStates = [Activator]::CreateInstance($factListType)
$quantityMemory.FactStates.Add($quantityFacts[0])
$quantityOtherProduct = $parseFact.Invoke($null,@('商品ID:87654321 数量条件',$quantityMemory))
Assert-Equal ($scopeTerm.Invoke($null,@('数量>=3件',$quantityOtherProduct,$true))) $false 'unlabelled quantity cannot satisfy another product'
$quantitySameProduct = $parseFact.Invoke($null,@('这个呢',$quantityMemory))
Assert-Equal ($scopeTerm.Invoke($null,@('数量>=3件',$quantitySameProduct,$true))) $true 'contextual quantity remains scoped to its own product'
$serviceType = $assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Service', $true)
$restrictQueryFacts = $serviceType.GetMethod('RestrictQueryContextFactsToCurrentScope', $flags)
Assert-Equal ($scopeTerm.Invoke($null,@('on:12345678:会员',$followFact,$true))) $true 'cross-turn scoped fact satisfies required condition'
$genericMemory = [Activator]::CreateInstance($memoryType)
$genericMemory.Entities = [System.Collections.Generic.List[string]]@('product:12345678')
$genericMemory.UpdatedAt = [DateTime]::Now
$genericFactList = [Activator]::CreateInstance($factListType)
$genericFactList.Add($genericPositive[0])
$genericMemory.FactStates = $genericFactList
$genericFollow = $parseFact.Invoke($null,@('这个呢',$genericMemory))
$genericFollowFacts = $contextFactsProperty.GetValue($genericFollow,$null)
Assert-Equal ($genericFollowFacts.Count) 1 'buyer-level identity fact remains available in context'
Assert-Equal ([string]$factProductIdProperty.GetValue($genericFollowFacts[0],$null)) '' 'buyer-level identity fact is not rebound to a product'
$correctedFact = $parseFact.Invoke($null,@('这个会员未开通',$factMemory))
Assert-Equal ($conditionEvidenceProperty.GetValue($correctedFact,$null).Contains('会员未开通')) $true 'latest buyer correction enters condition evidence'
Assert-Equal ($conditionEvidenceProperty.GetValue($correctedFact,$null).Contains('会员已开通')) $false 'superseded positive state removed from same-turn evidence'
Assert-Equal ($scopeTerm.Invoke($null,@('on:12345678:会员',$correctedFact,$true))) $false 'latest negative state overrides old positive state'
$questionOnlyMembership = $parseFact.Invoke($null,@('有会员吗',$null))
Assert-Equal ($currentConditionEvidenceProperty.GetValue($questionOnlyMembership,$null)) '' 'membership question is not affirmative condition evidence'
Assert-Equal ($scopeTerm.Invoke($null,@('会员',$questionOnlyMembership,$true))) $false 'question cannot satisfy a positive membership condition'
$currentAge = $parseFact.Invoke($null,@('我今年20岁',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('年龄>=18岁',$currentAge,$true))) $true 'current natural numeric fact normalized before condition evaluation'
$ageMemory = [Activator]::CreateInstance($memoryType)
$ageMemory.UpdatedAt = [DateTime]::Now
$ageMemory.FactStates = [Activator]::CreateInstance($factListType)
$ageMemory.FactStates.Add($ageFacts[0])
$ageFollow = $parseFact.Invoke($null,@('年龄条件',$ageMemory))
$ageFollowFacts = $contextFactsProperty.GetValue($ageFollow,$null)
Assert-Equal ($ageFollowFacts.Count) 1 'cross-turn age fact hydrated into query context'
Assert-Equal ([string]$ageFollowFacts[0].Subject) '年龄' 'cross-turn age fact subject preserved'
Assert-Equal ($ageFollowFacts[0].NumericValue) ([decimal]20) 'cross-turn age fact numeric value preserved'
Assert-Equal (($extractFacts.Invoke($null,@('年龄条件',$factQuery,$null,[DateTime]::Now))).Count) 0 'topic-only age mention is not a new numeric fact'
Assert-Equal (($extractFacts.Invoke($null,@('数量要求',$factQuery,$null,[DateTime]::Now))).Count) 0 'topic-only quantity mention is not a new numeric fact'
Assert-Equal (($extractFacts.Invoke($null,@('我不是20岁',$factQuery,$null,[DateTime]::Now))).Count) 0 'negated age is not an exact numeric fact'
Assert-Equal (($extractFacts.Invoke($null,@('我朋友20岁',$factQuery,$null,[DateTime]::Now))).Count) 0 'third-party age cannot become buyer fact'
Assert-Equal (($extractFacts.Invoke($null,@('年龄要求18岁',$factQuery,$null,[DateTime]::Now))).Count) 0 'required age is not actual buyer age'
Assert-Equal (($extractFacts.Invoke($null,@('年龄18岁以上',$factQuery,$null,[DateTime]::Now))).Count) 0 'age lower bound is not an exact value'
foreach ($nonExact in @('我朋友年龄20岁','最低年龄20岁','年龄20岁以上','年龄大于20岁','年龄20岁到30岁')) {
    $nonExactQuery = $parseFact.Invoke($null,@($nonExact,$null))
    Assert-Equal ($scopeTerm.Invoke($null,@('年龄>=18岁',$nonExactQuery,$true))) $false ('non-exact observation cannot satisfy numeric condition: ' + $nonExact)
    Assert-Equal ($scopeTerm.Invoke($null,@('年龄>=18岁',$nonExactQuery,$false))) $true ('unknown numeric evidence fails closed for exclusion: ' + $nonExact)
}
$exactNumericQuery = $parseFact.Invoke($null,@('年龄20岁',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('年龄>=18岁',$exactNumericQuery,$true))) $true 'exact buyer age still satisfies numeric condition'
$decimalAgeQuery = $parseFact.Invoke($null,@('我20.5岁',$null))
Assert-Equal (($contextFactsProperty.GetValue($decimalAgeQuery,$null))[0].NumericValue) ([decimal]20.5) 'fractional age is never truncated to suffix'
$decimalQuantityQuery = $parseFact.Invoke($null,@('数量2.5件',$null))
Assert-Equal (($contextFactsProperty.GetValue($decimalQuantityQuery,$null))[0].NumericValue) ([decimal]2.5) 'fractional quantity keeps the full value'
Assert-Equal ($scopeTerm.Invoke($null,@('数量>=3件',$decimalQuantityQuery,$true))) $false 'fractional quantity cannot incorrectly satisfy higher threshold'
$groupedQuantityQuery = $parseFact.Invoke($null,@('数量1,200件',$null))
Assert-Equal (($contextFactsProperty.GetValue($groupedQuantityQuery,$null))[0].NumericValue) ([decimal]1200) 'grouped quantity preserves thousands'
$negativeBalanceQuery = $parseFact.Invoke($null,@('余额-20元',$null))
Assert-Equal (($contextFactsProperty.GetValue($negativeBalanceQuery,$null))[0].NumericValue) ([decimal]-20) 'signed balance is not converted to positive'
$negativeAgeQuery = $parseFact.Invoke($null,@('年龄-20岁',$null))
Assert-Equal ($contextFactsProperty.GetValue($negativeAgeQuery,$null).Count) 0 'negative age is not an observed age'
Assert-Equal ($scopeTerm.Invoke($null,@('年龄<0岁',$negativeAgeQuery,$true))) $false 'negative age does not satisfy fallback condition'
$compoundNumeric = $parseFact.Invoke($null,@('年龄20岁且数量3件且余额50元',$null))
$compoundFacts = $contextFactsProperty.GetValue($compoundNumeric,$null)
Assert-Equal $compoundFacts.Count 3 'one clause retains three independent numeric observations'
Assert-Equal (@($compoundFacts | Where-Object { $_.Subject -eq '年龄' })[0].NumericValue) ([decimal]20) 'compound age value is exact'
Assert-Equal (@($compoundFacts | Where-Object { $_.Subject -eq '数量' })[0].NumericValue) ([decimal]3) 'compound quantity value is exact'
Assert-Equal (@($compoundFacts | Where-Object { $_.Subject -eq '余额' })[0].NumericValue) ([decimal]50) 'compound balance value is exact'
Assert-Equal ($scopeTerm.Invoke($null,@('expr: 年龄>=18岁 && 数量>=3件 && 余额>=50元',$compoundNumeric,$true))) $true 'joint numeric rule checks all independent facts'
Assert-Equal ($scopeTerm.Invoke($null,@('expr: 年龄>=18岁 && 数量>=4件',$compoundNumeric,$true))) $false 'joint rule rejects an unsatisfied independent fact'
$conflictingNumeric = $parseFact.Invoke($null,@('数量3件且数量5件',$null))
Assert-Equal ($contextFactsProperty.GetValue($conflictingNumeric,$null)[0].IsConflicted) $true 'same-clause conflicting numbers are not silently dropped'
Assert-Equal ($scopeTerm.Invoke($null,@('数量>=3件',$conflictingNumeric,$true))) $false 'conflicting typed fact prevents fallback to text'
$conflictingUnits = $parseFact.Invoke($null,@('数量3件且数量3台',$null))
Assert-Equal ($contextFactsProperty.GetValue($conflictingUnits,$null)[0].IsConflicted) $true 'different units of same subject require disambiguation'
Assert-Equal ($scopeTerm.Invoke($null,@('数量>=3件',$conflictingUnits,$true))) $false 'unit conflict cannot authorize condition'
$priceAndBalance = $parseFact.Invoke($null,@('价格10元且余额50元',$null))
Assert-Equal (@($contextFactsProperty.GetValue($priceAndBalance,$null) | Where-Object { $_.Subject -eq '价格' })[0].NumericValue) ([decimal]10) 'explicit price is not generic amount'
Assert-Equal ($scopeTerm.Invoke($null,@('价格>=50元',$priceAndBalance,$true))) $false 'balance cannot satisfy price condition'
$balanceAndAmount = $parseFact.Invoke($null,@('余额20元且金额100元',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('余额至少50元',$balanceAndAmount,$true))) $false 'natural balance threshold cannot borrow amount'
Assert-Equal ($scopeTerm.Invoke($null,@('余额至少20元',$balanceAndAmount,$true))) $true 'natural balance threshold uses exact balance'
Assert-Equal ($scopeTerm.Invoke($null,@('价格至少20元',$priceAndBalance,$true))) $false 'natural price threshold cannot borrow balance'
Assert-Equal ($scopeTerm.Invoke($null,@('售价至少10元',$priceAndBalance,$true))) $true 'natural selling price uses explicit price'
Assert-Equal ($scopeTerm.Invoke($null,@('余额小于-10元',$negativeBalanceQuery,$true))) $true 'natural signed numeric threshold uses actual balance'

$ambiguousNumbers = $parseFact.Invoke($null,@('商品ID:12345678和商品ID:87654321分别数量3件和5件',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('on:12345678:数量>=3件',$ambiguousNumbers,$true))) $false 'ambiguous positional numbers cannot authorize one product'
Assert-Equal ($scopeTerm.Invoke($null,@('on:87654321:数量>=3件',$ambiguousNumbers,$true))) $false 'ambiguous positional numbers cannot authorize other product'



Assert-Equal ([string]$ageFollowFacts[0].Unit) '岁' 'cross-turn age fact unit preserved'
$numericFactMethod = $semantics.GetMethod('TryEvaluateNumericFactCondition', $flags)
$numericFactArgs = @($ageFollow,'年龄>=18岁','',$null)
$numericFactHandled = $numericFactMethod.Invoke($null,$numericFactArgs)
Assert-Equal ($numericFactHandled) $true 'typed numeric fact evaluator recognizes cross-turn condition'
Assert-Equal ($numericFactArgs[3]) $true 'typed numeric fact evaluator compares the persisted value'
Assert-Equal ($scopeTerm.Invoke($null,@('年龄>=18岁',$ageFollow,$true))) $true 'cross-turn natural numeric condition evaluated'
$scopedAgeFact = ($extractFacts.Invoke($null,@('我今年20岁',$factQuery,$null,[DateTime]::Now)))[0]
$scopedAgeFact.ProductId = '12345678'
$scopedAgeQuery = [Activator]::CreateInstance($queryType)
$scopedAgeQuery.Entities = [System.Collections.Generic.List[string]]@('product:12345678')
$scopedAgeFacts = [Activator]::CreateInstance($factListType)
$scopedAgeFacts.Add($scopedAgeFact)
$contextFactsProperty.SetValue($scopedAgeQuery,$scopedAgeFacts,$null)
$conditionEvidenceProperty.SetValue($scopedAgeQuery,'商品ID:12345678 年龄20岁',$null)
$currentConditionEvidenceProperty.SetValue($scopedAgeQuery,'',$null)
Assert-Equal ($scopeTerm.Invoke($null,@('on:12345678:年龄>=18岁',$scopedAgeQuery,$true))) $true 'numeric condition accepts exact product-scoped fact'
Assert-Equal ($scopeTerm.Invoke($null,@('on:87654321:年龄>=18岁',$scopedAgeQuery,$true))) $false 'numeric condition cannot borrow another product fact'
$finalScopeQuery = [Activator]::CreateInstance($queryType,$true)
$finalScopeQuery.Entities = [System.Collections.Generic.List[string]]@('product:87654321')
$finalScopeFacts = [Activator]::CreateInstance($factListType)
$oldProductFact = [Activator]::CreateInstance($factType)
$oldProductFact.ProductId = '12345678'
$oldProductFact.Subject = '会员'
$oldProductFact.Predicate = 'activation'
$oldProductFact.Value = $true
$oldProductFact.Evidence = '会员已开通'
$oldProductFact.ObservedAt = [DateTime]::Now
$newProductFact = [Activator]::CreateInstance($factType)
$newProductFact.ProductId = '87654321'
$newProductFact.Subject = '会员'
$newProductFact.Predicate = 'activation'
$newProductFact.Value = $true
$newProductFact.Evidence = '会员已开通'
$newProductFact.ObservedAt = [DateTime]::Now
$buyerAgeFact = [Activator]::CreateInstance($factType)
$buyerAgeFact.Subject = '年龄'
$buyerAgeFact.Predicate = 'age'
$buyerAgeFact.NumericValue = [decimal]20
$buyerAgeFact.Unit = '岁'
$buyerAgeFact.Evidence = '年龄20岁'
$buyerAgeFact.ObservedAt = [DateTime]::Now
$finalScopeFacts.Add($oldProductFact)
$finalScopeFacts.Add($newProductFact)
$finalScopeFacts.Add($buyerAgeFact)
$contextFactsProperty.SetValue($finalScopeQuery,$finalScopeFacts,$null)
$conditionEvidenceProperty.SetValue($finalScopeQuery,'商品ID:12345678 会员已开通；商品ID:87654321 会员已开通；年龄20岁',$null)
$restrictQueryFacts.Invoke($null,@($finalScopeQuery)) | Out-Null
$objectScopeQuery = [Activator]::CreateInstance($queryType,$true)
$objectScopeQuery.Entities = [System.Collections.Generic.List[string]]@('型号:a')
$objectReferencesProperty.SetValue($objectScopeQuery,[System.Collections.Generic.List[string]]@('型号:a'),$null)
$clearObservedScope = $serviceType.GetMethod('ClearInheritedScopeForObservedProductChange', $flags)
$changedProductQuery = [Activator]::CreateInstance($queryType,$true)
$changedProductQuery.Entities = [System.Collections.Generic.List[string]]@('product:12345678','型号:a')
$objectReferencesProperty.SetValue($changedProductQuery,[System.Collections.Generic.List[string]]@('型号:a'),$null)
$clearObservedScope.Invoke($null,@($changedProductQuery,'这个呢','product:87654321')) | Out-Null
Assert-Equal ($objectReferencesProperty.GetValue($changedProductQuery,$null).Count) 0 'OCR product switch without model clears inherited object'
Assert-Equal ($changedProductQuery.Entities.Contains('型号:a')) $false 'OCR product switch removes stale model entity'
$applyObservedObjectScope = $serviceType.GetMethod('ApplyObservedObjectScope', $flags)
$applyObservedObjectScope.Invoke($null,@($objectScopeQuery,'这个呢','型号:B')) | Out-Null
Assert-Equal ($objectReferencesProperty.GetValue($objectScopeQuery,$null).Contains('型号:b')) $true 'OCR object replaces inherited model reference'
Assert-Equal ($objectScopeQuery.Entities.Contains('型号:a')) $false 'OCR object removes stale model entity'
$objectScopeConflictQuery = [Activator]::CreateInstance($queryType,$true)
$objectScopeConflictQuery.Entities = [System.Collections.Generic.List[string]]@('型号:a')
$objectReferencesProperty.SetValue($objectScopeConflictQuery,[System.Collections.Generic.List[string]]@('型号:a'),$null)
$applyObservedObjectScope.Invoke($null,@($objectScopeConflictQuery,'型号:A','型号:B')) | Out-Null
Assert-Equal ($productConflictProperty.GetValue($objectScopeConflictQuery,$null)) $false 'object conflict is separate from product conflict'
$objectConflictProperty = $queryType.GetProperty('ObjectEvidenceConflict',$instanceFlags)
Assert-Equal ($objectConflictProperty.GetValue($objectScopeConflictQuery,$null)) $true 'buyer object and OCR object mismatch fails closed'
$objectScopeFacts = [Activator]::CreateInstance($factListType)
$oldObjectFact = [Activator]::CreateInstance($factType)
$oldObjectFact.ObjectId = '型号:a'
$oldObjectFact.Subject = '会员'
$oldObjectFact.Predicate = 'activation'
$oldObjectFact.Value = $true
$oldObjectFact.Evidence = '会员已开通'
$oldObjectFact.ObservedAt = [DateTime]::Now
$newObjectFact = [Activator]::CreateInstance($factType)
$newObjectFact.ObjectId = '型号:b'
$newObjectFact.Subject = '会员'
$newObjectFact.Predicate = 'activation'
$newObjectFact.Value = $true
$newObjectFact.Evidence = '会员已开通'
$newObjectFact.ObservedAt = [DateTime]::Now
$objectScopeFacts.Add($oldObjectFact)
$objectScopeFacts.Add($newObjectFact)
$contextFactsProperty.SetValue($objectScopeQuery,$objectScopeFacts,$null)
$objectReferencesProperty.SetValue($objectScopeQuery,[System.Collections.Generic.List[string]]@('型号:b'),$null)
$restrictQueryFacts.Invoke($null,@($objectScopeQuery)) | Out-Null
$objectFinalFacts = $contextFactsProperty.GetValue($objectScopeQuery,$null)
Assert-Equal ($objectFinalFacts.Count) 1 'final object scope retains only OCR-selected object fact'
Assert-Equal ([string]$objectFinalFacts[0].ObjectId) '型号:b' 'final object fact matches OCR-selected object'
$finalFacts = $contextFactsProperty.GetValue($finalScopeQuery,$null)
Assert-Equal ($finalFacts.Count) 2 'final OCR product scope retains only current product and buyer facts'
$finalProductIds = @($finalFacts | ForEach-Object { [string]$factProductIdProperty.GetValue($_,$null) })
Assert-Equal ($finalProductIds -contains '87654321') $true 'final OCR product scope retains current product facts'
Assert-Equal ($finalProductIds -contains '12345678') $false 'final OCR product scope removes stale product facts'
Assert-Equal ($conditionEvidenceProperty.GetValue($finalScopeQuery,$null).Contains('商品ID:12345678')) $false 'final condition evidence drops stale product identifier'
Assert-Equal ($conditionEvidenceProperty.GetValue($finalScopeQuery,$null).Contains('年龄20岁')) $true 'final condition evidence retains buyer-level facts'
Assert-Equal ($scopeTerm.Invoke($null,@('on:87654321:年龄>=18岁',$finalScopeQuery,$true))) $true 'product-scoped numeric condition may use buyer-level age evidence'
Assert-Equal ($scopeTerm.Invoke($null,@('on:12345678:年龄>=18岁',$finalScopeQuery,$true))) $false 'buyer age cannot establish condition for absent product'
Assert-Equal ($scopeTerm.Invoke($null,@('on:12345678:年龄>=18岁',$finalScopeQuery,$false))) $true 'absent product condition remains unknown for exclusion'
Assert-Equal ($scopeTerm.Invoke($null,@('expr: on:12345678:年龄>=18岁',$finalScopeQuery,$true))) $false 'expression cannot borrow buyer age for absent product'
$ageOnlyQuery = $parseFact.Invoke($null,@('我今年20岁',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('on:87654321:年龄>=18岁',$ageOnlyQuery,$true))) $false 'buyer age alone does not establish product identity'
$productConflictProperty.SetValue($finalScopeQuery,$true,$null)
Assert-Equal ($scopeTerm.Invoke($null,@('on:87654321:年龄>=18岁',$finalScopeQuery,$true))) $false 'conflicting product identity cannot authorize scoped age condition'
$productConflictProperty.SetValue($finalScopeQuery,$false,$null)
$expired = $openedFacts[0]
$expired.ObservedAt = [DateTime]::Now.AddMinutes(-46)
$expiredMemory = [Activator]::CreateInstance($memoryType)
$expiredMemory.UpdatedAt = [DateTime]::Now
$expiredMemory.Entities = [System.Collections.Generic.List[string]]@('product:12345678')
$expiredMemory.FactStates = [Activator]::CreateInstance($factListType)
$expiredMemory.FactStates.Add($expired)
$expiredFollow = $parseFact.Invoke($null,@('这个会员呢',$expiredMemory))
Assert-Equal ($contextFactsProperty.GetValue($expiredFollow,$null).Count) 0 'expired fact not restored into context'
Assert-Equal ($conditionEvidenceProperty.GetValue($expiredFollow,$null)) '' 'expired fact cannot satisfy a condition'
$multiMemory = [Activator]::CreateInstance($memoryType)
$multiMemory.UpdatedAt = [DateTime]::Now
$multiMemory.Entities = [System.Collections.Generic.List[string]]@('product:12345678','product:87654321')
$multiMemory.FactStates = [Activator]::CreateInstance($factListType)
$multiMemory.FactStates.Add($openedFacts[0])
$ambiguousFollow = $parseFact.Invoke($null,@('这个呢',$multiMemory))
Assert-Equal ($productConflictProperty.GetValue($ambiguousFollow,$null)) $true 'ambiguous multi-product pronoun fails closed'
Assert-Equal ($conditionEvidenceProperty.GetValue($ambiguousFollow,$null)) '' 'ambiguous pronoun cannot borrow product facts'
$secondProductFact = [Activator]::CreateInstance($factType)
$secondProductFact.ProductId = '87654321'
$secondProductFact.Subject = '会员'
$secondProductFact.Predicate = 'activation'
$secondProductFact.Value = $true
$secondProductFact.Evidence = '会员已开通'
$secondProductFact.ObservedAt = [DateTime]::Now
$multiMemory.FactStates.Add($secondProductFact)
$ordinalFollow = $parseFact.Invoke($null,@('第二个呢',$multiMemory))
Assert-Equal ($ordinalReferenceProperty.GetValue($ordinalFollow,$null)) $true 'explicit ordinal pronoun resolved'
Assert-Equal ($productConflictProperty.GetValue($ordinalFollow,$null)) $false 'explicit ordinal resolves ambiguity'
Assert-Equal (($ordinalFollow.Entities | Where-Object { $_ -like 'product:*' }).Count) 1 'ordinal maps to exactly one product'
Assert-Equal ($ordinalFollow.Entities.Contains('product:87654321')) $true 'second ordinal maps to second product'
Assert-Equal ($conditionEvidenceProperty.GetValue($ordinalFollow,$null).Contains('商品ID:87654321')) $true 'ordinal follow-up gets only second product facts'
$ordinalNumeric = $parseFact.Invoke($null,@('第二个的年龄是20岁',$multiMemory))
Assert-Equal ($ordinalReferenceProperty.GetValue($ordinalNumeric,$null)) $true 'ordinal numeric statement keeps explicit object reference'
Assert-Equal ($conditionEvidenceProperty.GetValue($ordinalNumeric,$null).Contains('商品ID:87654321')) $true 'ordinal numeric condition is scoped to the second product'

$serviceType = $assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Service', $true)
$updateMemory = $serviceType.GetMethod('UpdateWorkingMemory', $flags)
$getMemory = $serviceType.GetMethod('GetWorkingMemory', $flags)
$quarantineProductFacts = $serviceType.GetMethod('QuarantineUnscopedProductFactsForScopeChange', $flags)
$quarantineObjectFacts = $serviceType.GetMethod('QuarantineUnscopedObjectFactsForScopeChange', $flags)
$objectFactMemory = [Activator]::CreateInstance($memoryType)
$objectFactMemory.FactStates = [Activator]::CreateInstance($factListType)
$unscopedModelFact = [Activator]::CreateInstance($factType)
$unscopedModelFact.Subject = '型号'
$unscopedModelFact.Predicate = 'model'
$unscopedModelFact.Value = $true
$unscopedModelFact.Evidence = '型号A'
$unscopedModelFact.ObservedAt = [DateTime]::Now
$objectFactMemory.FactStates.Add($unscopedModelFact)
$objectFactMemory.FactStates.Add($ageFacts[0])
$priorObjectScope = [System.Collections.Generic.List[string]]@('型号:a')
$requestedObjectScope = [System.Collections.Generic.List[string]]@('型号:b')
$quarantineObjectFacts.Invoke($null,@($objectFactMemory,$false,$false,$priorObjectScope,$requestedObjectScope)) | Out-Null
Assert-Equal ($objectFactMemory.FactStates[0].IsConflicted) $true 'object switch quarantines unlabelled model facts'
Assert-Equal ($objectFactMemory.FactStates[1].IsConflicted) $false 'object switch preserves buyer-level age facts'

$priorProductScope = [System.Collections.Generic.List[string]]@('12345678')
$requestedProductScope = [System.Collections.Generic.List[string]]@('87654321')
$quarantineMemory = [Activator]::CreateInstance($memoryType)
$quarantineMemory.FactStates = [Activator]::CreateInstance($factListType)
$quarantineMemory.FactStates.Add(($extractFacts.Invoke($null,@('我买了3件商品',$factQuery,$null,[DateTime]::Now)))[0])
$quarantineMemory.FactStates.Add($ageFacts[0])
$quarantineProductFacts.Invoke($null,@($quarantineMemory,$false,$false,$priorProductScope,$requestedProductScope)) | Out-Null
$quarantinedQuantity = @($quarantineMemory.FactStates | Where-Object { $_.Subject -eq '数量' })[0]
$buyerAgeAfterSwitch = @($quarantineMemory.FactStates | Where-Object { $_.Subject -eq '年龄' })[0]
Assert-Equal ($quarantinedQuantity.IsConflicted) $true 'product switch quarantines unlabelled quantity facts'
Assert-Equal ($buyerAgeAfterSwitch.IsConflicted) $false 'product switch preserves buyer-level age facts'
$sameProductMemory = [Activator]::CreateInstance($memoryType)
$sameProductMemory.FactStates = [Activator]::CreateInstance($factListType)
$sameProductMemory.FactStates.Add(($extractFacts.Invoke($null,@('我买了3件商品',$factQuery,$null,[DateTime]::Now)))[0])
$quarantineProductFacts.Invoke($null,@($sameProductMemory,$false,$false,$priorProductScope,$priorProductScope)) | Out-Null
Assert-Equal ($sameProductMemory.FactStates[0].IsConflicted) $false 'same product context does not quarantine its facts'
$clearedProductMemory = [Activator]::CreateInstance($memoryType)
$clearedProductMemory.FactStates = [Activator]::CreateInstance($factListType)
$clearedProductMemory.FactStates.Add(($extractFacts.Invoke($null,@('我买了3件商品',$factQuery,$null,[DateTime]::Now)))[0])
$quarantineProductFacts.Invoke($null,@($clearedProductMemory,$false,$false,$priorProductScope,[System.Collections.Generic.List[string]]::new())) | Out-Null
Assert-Equal ($clearedProductMemory.FactStates[0].IsConflicted) $true 'clearing product scope quarantines prior product facts'
$initialMemoryQuery = [Activator]::CreateInstance($queryType, $true)
$initialMemoryQuery.Original = '商品ID:12345678 商品ID:87654321'
$initialMemoryQuery.Entities = [System.Collections.Generic.List[string]]@('product:12345678','product:87654321')
$initialMemoryQuery.ContextDependent = $false
$initialMemoryQuery.Subject = '商品'
$initialMemoryQuery.Predicate = 'general'
$initialMemoryQuery.Intent = 'general'
$updateMemory.Invoke($null,@('fact-order-shop','fact-order-seller','fact-order-buyer',$initialMemoryQuery)) | Out-Null
$storedMemory = $getMemory.Invoke($null,@('fact-order-shop','fact-order-seller','fact-order-buyer'))
$storedOrdinal = $parseFact.Invoke($null,@('第二个呢',$storedMemory))
$updateMemory.Invoke($null,@('fact-order-shop','fact-order-seller','fact-order-buyer',$storedOrdinal)) | Out-Null
$storedAfterOrdinal = $getMemory.Invoke($null,@('fact-order-shop','fact-order-seller','fact-order-buyer'))
Assert-Equal (($storedAfterOrdinal.Entities | Where-Object { $_ -like 'product:*' }).Count) 2 'ordinal follow-up preserves original multi-product order'
# An unresolved "this one" must not make a later explicit ordinal permanently unusable.
$ambiguousTurn = $parseFact.Invoke($null,@('这个呢',$storedAfterOrdinal))
Assert-Equal ($productConflictProperty.GetValue($ambiguousTurn,$null)) $true 'ambiguous product pronoun is blocked'
$updateMemory.Invoke($null,@('fact-order-shop','fact-order-seller','fact-order-buyer',$ambiguousTurn)) | Out-Null
$ambiguousMemory = $getMemory.Invoke($null,@('fact-order-shop','fact-order-seller','fact-order-buyer'))
Assert-Equal ($memoryConflict.GetValue($ambiguousMemory,$null)) $true 'ambiguous pronoun state is retained'
$recoveredOrdinal = $parseFact.Invoke($null,@('第一个呢',$ambiguousMemory))
Assert-Equal ($productConflictProperty.GetValue($recoveredOrdinal,$null)) $false 'later explicit ordinal clears recoverable ambiguity'
Assert-Equal ($recoveredOrdinal.Entities.Contains('product:12345678')) $true 'first product restored after ambiguity'
$updateMemory.Invoke($null,@('fact-order-shop','fact-order-seller','fact-order-buyer',$recoveredOrdinal)) | Out-Null
$recoveredMemory = $getMemory.Invoke($null,@('fact-order-shop','fact-order-seller','fact-order-buyer'))
Assert-Equal ($memoryConflict.GetValue($recoveredMemory,$null)) $false 'resolved product scope is written back'
Assert-Equal (($recoveredMemory.Entities | Where-Object { $_ -like 'product:*' }).Count) 2 'resolved ordinal retains complete original product list'
$secondAfterRecovery = $parseFact.Invoke($null,@('第二个呢',$recoveredMemory))
Assert-Equal ($secondAfterRecovery.Entities.Contains('product:87654321')) $true 'second product remains addressable after recovery'
$identityQuery = [Activator]::CreateInstance($queryType, $true)
$identityQuery.Original = '我不是学生'
$identityObserved = $queryType.GetProperty('ObservedAt',[Reflection.BindingFlags]'Instance,Public,NonPublic')
$identityTime = [DateTime]::Now.AddSeconds(-1)
$identityObserved.SetValue($identityQuery,$identityTime,$null)
$identityQuery.Entities = [System.Collections.Generic.List[string]]::new()
$identityQuery.ContextDependent = $false
$identityQuery.Subject = ''
$identityQuery.Predicate = 'general'
$identityQuery.Intent = 'general'
$updateMemory.Invoke($null,@('fact-identity-shop','fact-identity-seller','fact-identity-buyer',$identityQuery)) | Out-Null
$identityQuery.Original = '我是学生'
$identityObserved.SetValue($identityQuery,$identityTime.AddMilliseconds(500),$null)
$updateMemory.Invoke($null,@('fact-identity-shop','fact-identity-seller','fact-identity-buyer',$identityQuery)) | Out-Null
$identityMemory = $getMemory.Invoke($null,@('fact-identity-shop','fact-identity-seller','fact-identity-buyer'))
Assert-Equal ($identityMemory.FactStates.Count) 1 'new explicit identity supersedes old state'
Assert-Equal ($identityMemory.FactStates[0].Value) $true 'latest identity state replaces prior negative'



# Source event time, not asynchronous processing order, controls cross-turn fact state.
$parseObserved = $semantics.GetMethod('ParseWithObservationTime', $flags)
$eventNow = [DateTime]::Now
$eventSeller = 'fact-event-seller'
$eventBuyer = 'fact-event-buyer'
$eventShop = 'fact-event-shop'
$rewrittenOnly = $parseObserved.Invoke($null,@('我已开通会员',$null,$eventNow.AddSeconds(2)))
$rewrittenOnly.UserOriginal = '有会员吗'
$updateMemory.Invoke($null,@($eventShop,$eventSeller,'rewritten-only-buyer',$rewrittenOnly)) | Out-Null
$rewrittenOnlyMemory = $getMemory.Invoke($null,@($eventShop,$eventSeller,'rewritten-only-buyer'))
Assert-Equal ($rewrittenOnlyMemory.FactStates.Count) 0 'contextual rewrite cannot create a buyer fact absent from the original message'
Assert-Equal ($currentConditionEvidenceProperty.GetValue($rewrittenOnly,$null)) '' 'condition evidence is sourced from the original buyer message'
$tooOldEvent = $parseObserved.Invoke($null,@('我已开通会员',$null,$eventNow.AddHours(-1)))
$updateMemory.Invoke($null,@($eventShop,$eventSeller,'too-old-buyer',$tooOldEvent)) | Out-Null
$tooOldMemory = $getMemory.Invoke($null,@($eventShop,$eventSeller,'too-old-buyer'))
Assert-Equal ($null -eq $tooOldMemory) $true 'too-old event cannot create a falsely fresh working-memory entry'
Assert-Equal ($currentConditionEvidenceProperty.GetValue($tooOldEvent,$null)) '' 'too-old event contributes no current condition evidence'
$newer = $parseObserved.Invoke($null,@('我已开通会员',$null,$eventNow))
$updateMemory.Invoke($null,@($eventShop,$eventSeller,$eventBuyer,$newer)) | Out-Null
$eventMemory = $getMemory.Invoke($null,@($eventShop,$eventSeller,$eventBuyer))
$stale = $parseObserved.Invoke($null,@('我未开通会员',$eventMemory,$eventNow.AddMinutes(-1)))
$updateMemory.Invoke($null,@($eventShop,$eventSeller,$eventBuyer,$stale)) | Out-Null
$eventMemory = $getMemory.Invoke($null,@($eventShop,$eventSeller,$eventBuyer))
Assert-Equal ($eventMemory.FactStates.Count) 1 'stale event does not add a second fact state'
Assert-Equal ($eventMemory.FactStates[0].Value) $true 'out-of-order old negative cannot overwrite newer positive'
Assert-Equal ($eventMemory.LastObservedAt) $eventNow 'last observed event time remains monotonic'
Assert-Equal (($contextFactsProperty.GetValue($stale,$null)).Count) 0 'late stale event cannot leak its fact into the current answer context'
Assert-Equal (($conditionEvidenceProperty.GetValue($stale,$null))) '' 'late stale event clears current condition evidence'
Assert-Equal ($currentConditionEvidenceProperty.GetValue($stale,$null)) '' 'late stale event cannot use raw buyer text as condition evidence'
$combinedConditionEvidence = $semantics.GetMethod('CombinedConditionEvidence', $flags)
Assert-Equal ($combinedConditionEvidence.Invoke($null,@($stale)).Contains('会员未开通')) $false 'stale raw message is excluded from combined condition evidence'

$equalTimeNegative = $parseObserved.Invoke($null,@('我未开通会员',$eventMemory,$eventNow))
$updateMemory.Invoke($null,@($eventShop,$eventSeller,$eventBuyer,$equalTimeNegative)) | Out-Null
$eventMemory = $getMemory.Invoke($null,@($eventShop,$eventSeller,$eventBuyer))
Assert-Equal ($eventMemory.FactStates[0].IsConflicted) $true 'same-time contradictory events fail closed'
Assert-Equal ($eventMemory.FactStates[0].Value) $null 'same-time conflict has no selected polarity'
Assert-Equal (($contextFactsProperty.GetValue($equalTimeNegative,$null)).Count) 1 'same-time event refreshes query from merged memory'
Assert-Equal (($contextFactsProperty.GetValue($equalTimeNegative,$null))[0].IsConflicted) $true 'same-time query snapshot carries persisted conflict'
Assert-Equal (($contextFactsProperty.GetValue($equalTimeNegative,$null))[0].Value) $null 'same-time query snapshot has no selected polarity'
Assert-Equal (($conditionEvidenceProperty.GetValue($equalTimeNegative,$null))) '' 'conflicted fact is excluded from answer condition evidence'
Assert-Equal ($currentConditionEvidenceProperty.GetValue($equalTimeNegative,$null)) '' 'same-time conflict disables current raw fact wording'
Assert-Equal ($combinedConditionEvidence.Invoke($null,@($equalTimeNegative)).Contains('会员未开通')) $false 'same-time raw message cannot bypass the conflict gate'

$laterNegative = $parseObserved.Invoke($null,@('我未开通会员',$eventMemory,$eventNow.AddSeconds(1)))
$updateMemory.Invoke($null,@($eventShop,$eventSeller,$eventBuyer,$laterNegative)) | Out-Null
$eventMemory = $getMemory.Invoke($null,@($eventShop,$eventSeller,$eventBuyer))
Assert-Equal ($eventMemory.FactStates[0].IsConflicted) $false 'later explicit event resolves same-time conflict'
Assert-Equal ($eventMemory.FactStates[0].Value) $false 'later negative state supersedes conflicted state'
Assert-Equal ($eventMemory.LastObservedAt) $eventNow.AddSeconds(1) 'latest source event time persisted'
$unitSeller = 'fact-unit-seller'
$unitBuyer = 'fact-unit-buyer'
$unitShop = 'fact-unit-shop'
$unitFirst = $parseObserved.Invoke($null,@('数量3件',$null,$eventNow))
$updateMemory.Invoke($null,@($unitShop,$unitSeller,$unitBuyer,$unitFirst)) | Out-Null
$unitMemory = $getMemory.Invoke($null,@($unitShop,$unitSeller,$unitBuyer))
$unitSecond = $parseObserved.Invoke($null,@('数量3台',$unitMemory,$eventNow))
$updateMemory.Invoke($null,@($unitShop,$unitSeller,$unitBuyer,$unitSecond)) | Out-Null
$unitMemory = $getMemory.Invoke($null,@($unitShop,$unitSeller,$unitBuyer))
Assert-Equal ($unitMemory.FactStates[0].IsConflicted) $true 'same-time different units cannot silently merge'
Assert-Equal ($scopeTerm.Invoke($null,@('数量>=3件',$unitSecond,$true))) $false 'query refresh cannot reuse old conflicting unit'
$unitLater = $parseObserved.Invoke($null,@('数量4件',$unitMemory,$eventNow.AddSeconds(1)))
$updateMemory.Invoke($null,@($unitShop,$unitSeller,$unitBuyer,$unitLater)) | Out-Null
Assert-Equal ($scopeTerm.Invoke($null,@('数量>=4件',$unitLater,$true))) $true 'later exact numeric observation resolves unit conflict'

Assert-Equal (($contextFactsProperty.GetValue($laterNegative,$null))[0].IsConflicted) $false 'later query snapshot observes resolved fact state'
Assert-Equal (($contextFactsProperty.GetValue($laterNegative,$null))[0].Value) $false 'later query snapshot uses the explicit correction'
Assert-Equal (($currentConditionEvidenceProperty.GetValue($laterNegative,$null)).Contains('我未开通会员')) $true 'later explicit correction restores current condition evidence'
Assert-Equal ($combinedConditionEvidence.Invoke($null,@($laterNegative)).Contains('我未开通会员')) $true 'later correction is visible to condition evaluation'

$expiredEvent = $parseObserved.Invoke($null,@('我已开通会员',$null,[DateTime]::Now.AddMinutes(-46)))
Assert-Equal (($contextFactsProperty.GetValue($expiredEvent,$null)).Count) 0 'historical event outside live window is not current evidence'
$updateMemory.Invoke($null,@('fact-expired-shop','fact-expired-seller','fact-expired-buyer',$expiredEvent)) | Out-Null
$expiredEventMemory = $getMemory.Invoke($null,@('fact-expired-shop','fact-expired-seller','fact-expired-buyer'))
Assert-Equal ($expiredEventMemory.FactStates.Count) 0 'historical event cannot repopulate live working memory'


# Bounded natural-language eligibility conditions compile into explicit V2 atoms.
$naturalCompiler = $semantics.GetMethod('TryExtractNaturalConditionExpression', $flags)
$ageExpression = $naturalCompiler.Invoke($null,@('年龄至少18岁'))
Assert-Equal $ageExpression '年龄>=18岁' 'natural age threshold compiles to numeric expression'
$peopleExpression = $naturalCompiler.Invoke($null,@('人数至少3人'))
Assert-Equal $peopleExpression '人数>=3人' 'natural people-count threshold retains the correct subject'
$registrationExpression = $naturalCompiler.Invoke($null,@('注册超过30天'))
Assert-Equal $registrationExpression '注册时长>30天' 'registration duration threshold compiles'
$registrationTimeExpression = $naturalCompiler.Invoke($null,@('注册时间超过30天'))
Assert-Equal $registrationTimeExpression '注册时长>30天' 'registration time phrasing compiles to the same duration fact'
$uncertainDuration = $naturalCompiler.Invoke($null,@('或许注册超过30天'))
Assert-Equal $uncertainDuration $null 'uncertain duration claim is not compiled'
$membershipDurationExpression = $naturalCompiler.Invoke($null,@('会员时长不少于1年'))
Assert-Equal $membershipDurationExpression '会员时长>=1年' 'membership duration threshold compiles'
$registered35 = $parse.Invoke($null,@('我已经注册35天',$null))
Assert-Equal ((($contextFactsProperty.GetValue($registered35,$null)) | Where-Object { $_.Subject -eq '注册时长' }).Count) 1 'buyer registration duration is extracted as a structured fact'
Assert-Equal ($scopeTerm.Invoke($null,@('注册超过30天',$registered35,$true))) $true 'registration duration threshold evaluates against buyer fact'
$registered20 = $parse.Invoke($null,@('我已经注册20天',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('注册超过30天',$registered20,$true))) $false 'registration duration threshold rejects insufficient duration'
$memberTwoYears = $parse.Invoke($null,@('我成为会员已经2年了',$null))
Assert-Equal ((($contextFactsProperty.GetValue($memberTwoYears,$null)) | Where-Object { $_.Subject -eq '会员时长' }).Count) 1 'buyer membership duration is extracted'
Assert-Equal ($scopeTerm.Invoke($null,@('会员时长不少于1年',$memberTwoYears,$true))) $true 'membership duration threshold evaluates against buyer fact'
$peopleQuery = $parse.Invoke($null,@('我们人数5人',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('人数至少3人',$peopleQuery,$true))) $true 'people-count threshold uses people count, not frequency'
$combinedExpression = $naturalCompiler.Invoke($null,@('已付款且已开通会员'))
Assert-Equal $combinedExpression 'syn:付款成功/已付款/已支付/已付/支付成功/付款/支付 && syn:已开通/已激活/已启用/开通成功/激活成功/开通/激活/启用' 'payment and activation conjunction compiles'
$commaExpression = $naturalCompiler.Invoke($null,@('新用户，购买数量至少3件'))
Assert-Equal $commaExpression '新用户 && 数量>=3件' 'comma-separated natural conditions compile as conjunction'
$semicolonExpression = $naturalCompiler.Invoke($null,@('新用户；购买数量至少3件'))
Assert-Equal $semicolonExpression '新用户 && 数量>=3件' 'semicolon-separated natural conditions compile as conjunction'
$simultaneousExpression = $naturalCompiler.Invoke($null,@('新用户，同时购买数量至少3件'))
Assert-Equal $simultaneousExpression '新用户 && 数量>=3件' 'simultaneous natural conditions compile as conjunction'
$commaBuyer = $parse.Invoke($null,@('我是新用户，购买了3件商品',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('新用户，购买数量至少3件',$commaBuyer,$true))) $true 'comma condition requires and matches both buyer facts'
$commaBuyerMismatch = $parse.Invoke($null,@('我是老用户，购买了2件商品',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('新用户，购买数量至少3件',$commaBuyerMismatch,$true))) $false 'comma condition rejects if either conjunct is false'
$groupedAge = $parse.Invoke($null,@('我是会员，我今年20岁，我未付款',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('（年龄至少18岁且会员）或者已付款',$groupedAge,$true))) $true 'nested natural group preserves numeric threshold and conjunction'
Assert-Equal ($scopeTerm.Invoke($null,@('（年龄至少21岁且会员）或者已付款',$groupedAge,$true))) $false 'nested natural group rejects unmet alternatives'
Assert-Equal ($scopeTerm.Invoke($null,@('年龄至少18岁，除非已付款',$groupedAge,$true))) $true 'explicit false exception permits qualifying rule'
Assert-Equal ($scopeTerm.Invoke($null,@('年龄至少18岁，除非会员',$groupedAge,$true))) $false 'exception overrides eligible base condition'
$unknownException = $parse.Invoke($null,@('我今年20岁',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('年龄至少18岁，除非会员',$unknownException,$true))) $false 'unknown exception does not authorize the rule'
Assert-Equal ($naturalCompiler.Invoke($null,@('（年龄至少18岁且会员'))) $null 'unbalanced condition rejected'
$comparisonQuery = $parse.Invoke($null,@('商品ID:12345678 数量3件，商品ID:87654321 数量2件',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('cmp:12345678:数量:件:>:87654321',$comparisonQuery,$true))) $true 'comparison reads distinct product-owned numeric facts'
Assert-Equal ($scopeTerm.Invoke($null,@('cmp:87654321:数量:件:>:12345678',$comparisonQuery,$true))) $false 'comparison direction is not symmetric'
Assert-Equal ($scopeTerm.Invoke($null,@('cmp:12345678:数量:台:>:87654321',$comparisonQuery,$true))) $false 'comparison cannot infer unit conversions'
Assert-Equal ($scopeTerm.Invoke($null,@('cmp:12345678:数量:件:>:99999999',$comparisonQuery,$true))) $false 'comparison cannot use unobserved product'
$modelCompare = $parse.Invoke($null,@('型号:A 数量3件，型号:B 数量2件',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('ocmp:型号=a:数量:件:>:型号=b',$modelCompare,$true))) $true 'explicit model comparison uses independent typed facts'
Assert-Equal ($scopeTerm.Invoke($null,@('ocmp:型号=b:数量:件:>:型号=a',$modelCompare,$true))) $false 'model comparison is directional'
$variantCompare = $parse.Invoke($null,@('型号:A 颜色:红色 数量3件，型号:A 颜色:蓝色 数量2件',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('ocmp:型号=a+颜色=红色:数量:件:>:型号=a+颜色=蓝色',$variantCompare,$true))) $true 'full composite identities compare distinct variants'
Assert-Equal ($scopeTerm.Invoke($null,@('ocmp:颜色=红色:数量:件:>:颜色=蓝色',$variantCompare,$true))) $false 'partial identity cannot compare composite facts'
$jointModels = $parse.Invoke($null,@('型号:A 数量3件，型号:B 数量5件',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('expr: of:型号=a:数量>=3件 && of:型号=b:数量>=5件',$jointModels,$true))) $true 'joint thresholds evaluate independent model facts'
Assert-Equal ($scopeTerm.Invoke($null,@('expr: of:型号=a:数量>=5件 && of:型号=b:数量>=3件',$jointModels,$true))) $false 'joint thresholds cannot swap object facts'
Assert-Equal ($scopeTerm.Invoke($null,@('of:型号=c:数量>=3件',$jointModels,$true))) $false 'unobserved object is unknown'
Assert-Equal ($scopeTerm.Invoke($null,@('of:型号=c:数量>=3件',$jointModels,$false))) $true 'unknown object exclusion fails closed'
Assert-Equal ($scopeTerm.Invoke($null,@('of:颜色=红色:数量>=1件',$variantCompare,$true))) $false 'partial composite identity cannot authorize threshold'

$propertyCompare = $parse.Invoke($null,@('型号:A 属性:材质=棉，型号:B 属性:材质=棉',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('oprop:型号=a:材质:==:型号=b',$propertyCompare,$true))) $true 'same explicit categorical property'
Assert-Equal ($scopeTerm.Invoke($null,@('oprop:型号=a:材质:!=:型号=b',$propertyCompare,$true))) $false 'equal properties are not unequal'
Assert-Equal ($scopeTerm.Invoke($null,@('oprop:型号=a:产地:==:型号=b',$propertyCompare,$true))) $false 'unknown property cannot be inferred'
$jointPropertyPath = $parse.Invoke($null,@('型号:A 属性:材质=棉，型号:B 属性:材质=麻，型号:A 依赖 型号:B，型号:B 依赖 型号:C',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('expr: of:型号=a:prop:材质==棉 && of:型号=b:prop:材质==麻 && opath:型号=a:型号=c',$jointPropertyPath,$true))) $true 'independent properties and directed path support joint rule'
Assert-Equal ($scopeTerm.Invoke($null,@('expr: of:型号=a:prop:材质==麻 && opath:型号=a:型号=c',$jointPropertyPath,$true))) $false 'path cannot transfer another object property'
Assert-Equal ($scopeTerm.Invoke($null,@('of:型号=c:prop:材质!=棉',$jointPropertyPath,$true))) $false 'unknown property does not prove inequality'
Assert-Equal ($scopeTerm.Invoke($null,@('of:型号=c:prop:材质!=棉',$jointPropertyPath,$false))) $true 'unknown object property blocks exclusion'
$naturalObjectRule = '型号:A 属性:材质为棉且型号:B 属性:材质等于麻且型号:A 依赖 型号:B'
Assert-Equal ($scopeTerm.Invoke($null,@($naturalObjectRule,$jointPropertyPath,$true))) $true 'natural property and dependency conditions compile with exact owners'
Assert-Equal ($scopeTerm.Invoke($null,@('型号:A 属性:材质为麻且型号:A 依赖 型号:B',$jointPropertyPath,$true))) $false 'natural object compiler does not transfer material'
Assert-Equal ($scopeTerm.Invoke($null,@('型号:C 属性:材质不等于棉',$jointPropertyPath,$true))) $false 'natural unknown property does not prove inequality'
Assert-Equal ($scopeTerm.Invoke($null,@('型号:B 不依赖 型号:A',$jointPropertyPath,$true))) $false 'absence of reverse edge is not negative dependency'

$conflictingProperty = $parse.Invoke($null,@('型号:A 属性:材质=棉，型号:A 属性:材质=麻',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('of:型号=a:prop:材质==棉',$conflictingProperty,$true))) $false 'conflicting property cannot satisfy exact selector'

$dependency = $parse.Invoke($null,@('型号:A 依赖 型号:B',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('orel:型号=a:depends:型号=b',$dependency,$true))) $true 'explicit directed dependency'
Assert-Equal ($scopeTerm.Invoke($null,@('orel:型号=b:depends:型号=a',$dependency,$true))) $false 'reverse dependency cannot be inferred'
$noDependency = $parse.Invoke($null,@('型号:A 不依赖 型号:B',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('expr:!orel:型号=a:depends:型号=b',$noDependency,$true))) $true 'explicit negative dependency is known'
$questionDependency = $parse.Invoke($null,@('型号:A 依赖 型号:B吗？',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('orel:型号=a:depends:型号=b',$questionDependency,$true))) $false 'question cannot establish dependency'
$dependencyPath = $parse.Invoke($null,@('型号:A 依赖 型号:B，型号:B 依赖 型号:C',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('opath:型号=a:型号=c',$dependencyPath,$true))) $true 'explicit edges prove directed reachability'
$traceDependency = $semantics.GetMethod('TraceExplicitDependencyPath',$flags)
$proof = $traceDependency.Invoke($null,@($dependencyPath,'opath:型号=a:型号=c'))
Assert-Equal $proof.Steps.Count 2 'dependency path retains two actual edges'
Assert-Equal $proof.Steps[0].From '型号=a' 'proof starts at requested object'
Assert-Equal $proof.Steps[0].To '型号=b' 'proof shows intermediate object'
Assert-Equal $proof.Steps[1].To '型号=c' 'proof ends at requested object'
Assert-Equal ([string]::IsNullOrWhiteSpace($proof.Steps[0].Evidence)) $false 'proof retains original buyer clause'
Assert-Equal ($scopeTerm.Invoke($null,@('orel:型号=a:depends:型号=c',$dependencyPath,$true))) $false 'indirect reachability does not establish direct dependency'
Assert-Equal ($scopeTerm.Invoke($null,@('opath:型号=c:型号=a',$dependencyPath,$true))) $false 'path does not reverse edges'
$brokenPath = $parse.Invoke($null,@('型号:A 依赖 型号:B，型号:B 不依赖 型号:C',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('opath:型号=a:型号=c',$brokenPath,$true))) $false 'negative edge cannot establish path'
$contradictoryPath = $parse.Invoke($null,@('型号:A 依赖 型号:B，型号:B 依赖 型号:C，型号:B 不依赖 型号:C',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('opath:型号=a:型号=c',$contradictoryPath,$true))) $false 'contradictory edge cannot establish path'
$unsafeExpression = $naturalCompiler.Invoke($null,@('如果付款成功就会开通'))
Assert-Equal $unsafeExpression $null 'causal hypothetical is not compiled'
$paidAndOpened = $parse.Invoke($null,@('我已付款，会员已开通',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('已付款且已开通会员',$paidAndOpened,$true))) $true 'natural conjunction matches explicit facts'
$unpaidAndClosed = $parse.Invoke($null,@('我未付款，会员未开通',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('已付款且已开通会员',$unpaidAndClosed,$true))) $false 'natural conjunction rejects opposite states'
$notMember = $parse.Invoke($null,@('我不是会员',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('非会员',$notMember,$true))) $true 'natural negative membership condition'
$member = $parse.Invoke($null,@('我是会员',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('非会员',$member,$true))) $false 'natural negative membership rejects member'
$paidProduct = $parse.Invoke($null,@('商品ID:12345678 已付款',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('商品ID:12345678已付款',$paidProduct,$true))) $true 'natural condition preserves explicit product ownership'
Assert-Equal ($scopeTerm.Invoke($null,@('商品ID:87654321已付款',$paidProduct,$true))) $false 'natural condition cannot cross product ownership'
Assert-Equal ($scopeTerm.Invoke($null,@('如果付款成功就会开通',$paidAndOpened,$true))) $false 'unsupported causal requirement fails closed'
Assert-Equal ($scopeTerm.Invoke($null,@('如果付款成功就会开通',$paidAndOpened,$false))) $true 'unsupported exclusion fails closed'
foreach ($causalObservation in @('因为付款成功，会员已开通','据说付款成功，会员已开通','付款成功引起会员已开通','付款成功，从而会员已开通')) {
    $causalQuery = $parse.Invoke($null,@($causalObservation,$null))
    Assert-Equal ($scopeTerm.Invoke($null,@('已开通会员',$causalQuery,$true))) $false ('inferred outcome cannot become current observation: ' + $causalObservation)
}



# Multi-object references are explicit, ordered, and never guessed from "it".
$objectExtractor = $semantics.GetMethod('ExtractNamedObjectReferences', $flags)
$objectRefs = $objectExtractor.Invoke($null,@('型号:A 颜色:红色'))
Assert-Equal $objectRefs.Count 2 'extract model and color object references'
Assert-Equal $objectRefs[0] '型号:a' 'normalize first object reference'
$objectConflictProperty = $queryType.GetProperty('ObjectEvidenceConflict',[Reflection.BindingFlags]'Instance,Public,NonPublic')
$objectRefsProperty = $queryType.GetProperty('ObjectReferences',[Reflection.BindingFlags]'Instance,Public,NonPublic')
$ordinalObjectProperty = $queryType.GetProperty('IsOrdinalObjectReference',[Reflection.BindingFlags]'Instance,Public,NonPublic')
$resolvedObjectProperty = $queryType.GetProperty('ResolvedObjectReference',[Reflection.BindingFlags]'Instance,Public,NonPublic')
$objectMemory = [Activator]::CreateInstance($memoryType)
$objectMemory.UpdatedAt = [DateTime]::Now
$objectMemory.ObjectReferences = [System.Collections.Generic.List[string]]@('型号:a','型号:b')
$ambiguousObject = $parse.Invoke($null,@('它呢',$objectMemory))
Assert-Equal ($objectConflictProperty.GetValue($ambiguousObject,$null)) $true 'ambiguous it across two models fails closed'
$firstObject = $parse.Invoke($null,@('前者呢',$objectMemory))
Assert-Equal ($objectConflictProperty.GetValue($firstObject,$null)) $false 'explicit first object resolves ambiguity'
$frontObjectQuestion = $parse.Invoke($null,@('前一个支持防水吗',$objectMemory))
Assert-Equal ($ordinalObjectProperty.GetValue($frontObjectQuestion,$null)) $true 'long front ordinal object question is context-dependent'
Assert-Equal (($objectRefsProperty.GetValue($frontObjectQuestion,$null)).Contains('型号:a')) $true 'long front ordinal resolves first model'
Assert-Equal ($ordinalObjectProperty.GetValue($firstObject,$null)) $true 'first object resolution is marked ordinal'
Assert-Equal ($resolvedObjectProperty.GetValue($firstObject,$null)) '型号:a' 'first object reference resolved'
$secondObject = $parse.Invoke($null,@('第二个多少钱',$objectMemory))
Assert-Equal ($resolvedObjectProperty.GetValue($secondObject,$null)) '型号:b' 'second object reference resolved'
$singleObjectMemory = [Activator]::CreateInstance($memoryType)
$singleObjectMemory.UpdatedAt = [DateTime]::Now
$singleObjectMemory.ObjectReferences = [System.Collections.Generic.List[string]]@('型号:a')
$singleObject = $parse.Invoke($null,@('它呢',$singleObjectMemory))
Assert-Equal ($objectConflictProperty.GetValue($singleObject,$null)) $false 'single object pronoun resolves safely'
Assert-Equal ($objectRefsProperty.GetValue($singleObject,$null)[0]) '型号:a' 'single object scope inherited'
$compositeMemory = [Activator]::CreateInstance($memoryType)
$compositeMemory.UpdatedAt = [DateTime]::Now
$compositeMemory.ObjectReferences = [System.Collections.Generic.List[string]]@('型号:a','颜色:红色','尺寸:55英寸')
$compositeFollow = $parse.Invoke($null,@('它呢',$compositeMemory))
Assert-Equal ($objectConflictProperty.GetValue($compositeFollow,$null)) $false 'unique model attributes form one composite object'
Assert-Equal ($objectRefsProperty.GetValue($compositeFollow,$null).Count) 3 'all composite object attributes are inherited'
$compositeFactFollow = $parse.Invoke($null,@('这个数量是3件',$compositeMemory))
Assert-Equal ((($contextFactsProperty.GetValue($compositeFactFollow,$null)) | Where-Object { $_.ObjectId -eq '型号:a' }).Count) 1 'followup fact inherits composite model identity'
Assert-Equal ((($contextFactsProperty.GetValue($compositeFactFollow,$null)) | Where-Object { $_.ObjectId -eq '颜色:红色' }).Count) 1 'followup fact retains composite color attribute'
$compositeMemory.FactStates = $contextFactsProperty.GetValue($compositeFactFollow,$null)
$changedColor = $parse.Invoke($null,@('型号:A 颜色:蓝色 尺寸:55英寸 数量条件',$compositeMemory))
Assert-Equal ($contextFactsProperty.GetValue($changedColor,$null).Count) 0 'matching model and size cannot borrow red variant facts for blue'
$missingColor = $parse.Invoke($null,@('型号:A 尺寸:55英寸 数量条件',$compositeMemory))
Assert-Equal ($contextFactsProperty.GetValue($missingColor,$null).Count) 0 'partial composite identity cannot borrow fully scoped facts'
$sameComposite = $parse.Invoke($null,@('型号:A 颜色:红色 尺寸:55英寸 数量条件',$compositeMemory))
Assert-Equal ($contextFactsProperty.GetValue($sameComposite,$null).Count) 3 'complete composite identity preserves its facts'
$crossDimensionMemory = [Activator]::CreateInstance($memoryType)
$crossDimensionMemory.UpdatedAt = [DateTime]::Now
$crossDimensionMemory.Entities = [System.Collections.Generic.List[string]]@('product:12345678','product:87654321')
$crossDimensionMemory.ObjectReferences = [System.Collections.Generic.List[string]]@('型号:a','型号:b')
$genericCrossOrdinal = $parse.Invoke($null,@('第一个呢',$crossDimensionMemory))
Assert-Equal ($conflictProperty.GetValue($genericCrossOrdinal,$null)) $true 'unqualified ordinal is ambiguous across product and model dimensions'
Assert-Equal ($objectConflictProperty.GetValue($genericCrossOrdinal,$null)) $true 'model ambiguity also remains unresolved'
$productCrossOrdinal = $parse.Invoke($null,@('第一个商品呢',$crossDimensionMemory))
Assert-Equal ($conflictProperty.GetValue($productCrossOrdinal,$null)) $false 'explicit product ordinal resolves product dimension'
Assert-Equal ($objectConflictProperty.GetValue($productCrossOrdinal,$null)) $true 'explicit product ordinal does not guess model dimension'
$modelCrossOrdinal = $parse.Invoke($null,@('第一个型号呢',$crossDimensionMemory))
Assert-Equal ($conflictProperty.GetValue($modelCrossOrdinal,$null)) $true 'explicit model ordinal does not guess product dimension'
Assert-Equal ($objectConflictProperty.GetValue($modelCrossOrdinal,$null)) $false 'explicit model ordinal resolves model dimension'
Assert-Equal (($objectRefsProperty.GetValue($modelCrossOrdinal,$null)).Contains('型号:a')) $true 'explicit model ordinal selects first model'

$objectFactQuery = $parse.Invoke($null,@('型号:A 价格10元',$null))
Assert-Equal (($contextFactsProperty.GetValue($objectFactQuery,$null)).Count) 1 'numeric fact extracted for named model'
Assert-Equal (($contextFactsProperty.GetValue($objectFactQuery,$null))[0].ObjectId) '型号:a' 'numeric fact stores exact model ownership'
Assert-Equal (($conditionEvidenceProperty.GetValue($objectFactQuery,$null)).Contains('型号:a')) $true 'model ownership is retained in condition evidence'
$twoObjectFacts = $parse.Invoke($null,@('型号:A 价格10元，型号:B 价格20元',$null))
Assert-Equal (($contextFactsProperty.GetValue($twoObjectFacts,$null)).Count) 2 'two model facts remain separate'
Assert-Equal ((($contextFactsProperty.GetValue($twoObjectFacts,$null)) | Where-Object { $_.ObjectId -eq '型号:a' }).Count) 1 'first model has its own fact'
Assert-Equal ((($contextFactsProperty.GetValue($twoObjectFacts,$null)) | Where-Object { $_.ObjectId -eq '型号:b' }).Count) 1 'second model has its own fact'
Assert-Equal ($scopeTerm.Invoke($null,@('价格>=10元',$objectFactQuery,$true))) $true 'single model exact price can satisfy scalar condition'
Assert-Equal ($scopeTerm.Invoke($null,@('价格>=10元',$twoObjectFacts,$true))) $false 'unqualified scalar cannot combine distinct models'
$oneNumericObject = $parse.Invoke($null,@('型号:A 价格10元，型号:B 支持防水',$null))
Assert-Equal ($scopeTerm.Invoke($null,@('价格>=10元',$oneNumericObject,$true))) $false 'one model numeric fact cannot authorize two model scope'
Assert-Equal ($scopeTerm.Invoke($null,@('价格>=10元',$oneNumericObject,$false))) $true 'missing model numeric evidence leaves exclusion unknown'

$objectSeller = 'object-memory-seller'
$objectBuyer = 'object-memory-buyer'
$objectShop = 'object-memory-shop'
$objectSeed = $parse.Invoke($null,@('型号:A 型号:B',$null))
$updateMemory.Invoke($null,@($objectShop,$objectSeller,$objectBuyer,$objectSeed)) | Out-Null
$storedObjectMemory = $getMemory.Invoke($null,@($objectShop,$objectSeller,$objectBuyer))
$ordinalObjectTurn = $parse.Invoke($null,@('前者呢',$storedObjectMemory))
$updateMemory.Invoke($null,@($objectShop,$objectSeller,$objectBuyer,$ordinalObjectTurn)) | Out-Null
$objectMemoryAfterOrdinal = $getMemory.Invoke($null,@($objectShop,$objectSeller,$objectBuyer))
Assert-Equal ($objectMemoryAfterOrdinal.ObjectReferences.Count) 2 'ordinal followup preserves original object order'


# Human-evidence synonym discovery may bridge only bounded capability wording variants.
$learningType = $assembly.GetType('Bot.ChromeNs.ConversationSessionLearningService', $true)
$equivalentQuestions = $learningType.GetMethod('AreQuestionSemanticsEquivalent', $flags)
$canUseQuestion = $parse.Invoke($null,@('电视能不能用吗',$null))
$supportQuestion = $parse.Invoke($null,@('电视支持吗',$null))
Assert-Equal ($equivalentQuestions.Invoke($null,@('电视能不能用吗','电视支持吗',$canUseQuestion,$supportQuestion))) $true 'verified capability paraphrases can share an alias family'
$canUseWithoutMark = $parse.Invoke($null,@('电视可以用',$null))
Assert-Equal ($equivalentQuestions.Invoke($null,@('电视能不能用吗','电视可以用',$canUseQuestion,$canUseWithoutMark))) $true 'explicit capability statements without punctuation remain equivalent'
$priceQuestion = $parse.Invoke($null,@('电视多少钱',$null))
Assert-Equal ($equivalentQuestions.Invoke($null,@('电视能不能用吗','电视多少钱',$canUseQuestion,$priceQuestion))) $false 'capability wording cannot alias a price question'
$diagnosticQuestion = $parse.Invoke($null,@('为什么电视不能用',$null))
Assert-Equal ($equivalentQuestions.Invoke($null,@('电视能不能用吗','为什么电视不能用',$canUseQuestion,$diagnosticQuestion))) $false 'capability wording cannot alias troubleshooting'
Assert-Equal ($equivalentQuestions.Invoke($null,@('为什么电视不能用','电视能不能用吗',$diagnosticQuestion,$canUseQuestion))) $false 'diagnostic alias rejection is symmetric'

# Automatic learning refuses mixed product/object facts and contradictory clauses.
$repoType = $assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Repository', $true)
$bundleValidator = $repoType.GetMethod('TryValidateAutomaticFactBundle', $flags)
$oneProduct = [System.Collections.Generic.List[string]]@('12345678')
$noObjects = [System.Collections.Generic.List[string]]::new()
$bundleArgs = [object[]]@('商品ID:12345678 是否支持电视','商品ID:12345678 支持电视',$oneProduct,$noObjects,'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $true 'single product fact bundle accepted'
$bundleArgs = [object[]]@('商品ID:12345678 是否支持电视','商品ID:87654321 支持电视',$oneProduct,$noObjects,'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $false 'answer cannot introduce another product'
$twoProducts = [System.Collections.Generic.List[string]]@('12345678','87654321')
$bundleArgs = [object[]]@('两个商品是否支持电视','商品ID:12345678 支持电视，商品ID:87654321 不支持电视',$twoProducts,$noObjects,'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $false 'combined multi-product auto-learn requires splitting'

$twoModels = [System.Collections.Generic.List[string]]@('型号:a','型号:b')
$oneModel = [System.Collections.Generic.List[string]]@('型号:a')
$bundleArgs = [object[]]@('型号:A是否支持防水','型号:A支持防水',$noObjects,$oneModel,'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $true 'single object fact candidate accepted'
$bundleArgs = [object[]]@('是否支持防水','型号:B支持防水',$noObjects,$noObjects,'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $false 'human answer cannot invent an unasked model scope'
$bundleArgs = [object[]]@('型号:A是否支持防水','型号:B支持防水',$noObjects,$oneModel,'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $false 'human answer cannot transfer fact to another model'
$compositeObject = [System.Collections.Generic.List[string]]@('型号:a','颜色:红色')
$bundleArgs = [object[]]@('型号:A 颜色:红色价格多少','价格10元',$noObjects,$compositeObject,'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $true 'multiple attributes can describe one composite object'
$bundleArgs = [object[]]@('型号:A和型号:B是否支持防水','型号:A支持防水，型号:B不支持防水',$noObjects,$twoModels,'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $false 'multi-object bundle must be split into independent evidence pairs'
$bundleArgs = [object[]]@('型号:A和型号:B是否支持防水','型号:A支持防水',$noObjects,$twoModels,'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $false 'every requested object must be covered'
$bundleArgs = [object[]]@('型号:A是否支持防水','型号:A支持防水，型号:A不支持防水',$noObjects,[System.Collections.Generic.List[string]]@('型号:a'),'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $false 'same object opposite capability clauses rejected'
$bundleArgs = [object[]]@('型号:A价格多少','型号:A价格10元，型号:A价格20元',$noObjects,[System.Collections.Generic.List[string]]@('型号:a'),'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $false 'same object conflicting prices rejected'
$oneModelB = [System.Collections.Generic.List[string]]@('型号:b')
$bundleArgs = [object[]]@('型号:B价格多少','型号:B价格20元',$noObjects,$oneModelB,'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $true 'second object can be learned from its own evidence pair'
$bundleArgs = [object[]]@('售价和退款金额','售价10元退款5元',$noObjects,[System.Collections.Generic.List[string]]::new(),'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $false 'mixed sale and refund amounts require splitting'
$bundleArgs = [object[]]@('商品价格和有效期','价格10元有效期30天',$noObjects,$noObjects,'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $false 'mixed price and validity values require splitting'
$bundleArgs = [object[]]@('型号:A和型号:B是否支持防水','都支持防水',$noObjects,$twoModels,'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $false 'unlabeled collective answer cannot be auto-learned'
$bundleArgs = [object[]]@('商品ID:12345678 价格多少','价格10元，并且价格20元',$oneProduct,$noObjects,'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $false 'independent price atoms detect conflicting conjunction'
$bundleArgs = [object[]]@('商品ID:12345678 是否支持电视','如果是会员，支持电视',$oneProduct,$noObjects,'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $false 'conditional human reply cannot become unconditional fact'
$conditionalCompiler = $semantics.GetMethod('TryCompileVerifiedConditionalReply',$flags)
$conditionalArgs = [object[]]@('仅当会员时，支持电视','','')
Assert-Equal ($conditionalCompiler.Invoke($null,$conditionalArgs)) $true 'explicit known eligibility can be preserved'
Assert-Equal $conditionalArgs[1] 'expr:syn:会员/会员用户' 'condition becomes required context'
Assert-Equal $conditionalArgs[2] '支持电视' 'consequent is exact human source text'
$bundleArgs = [object[]]@('商品ID:12345678 是否支持电视','仅当会员时，支持电视',$oneProduct,$noObjects,'')
Assert-Equal ($bundleValidator.Invoke($null,$bundleArgs)) $true 'explicit conditional candidate validates consequent only'
$conditionalArgs = [object[]]@('仅当会员时，支持电视，否则不支持','','')
Assert-Equal ($conditionalCompiler.Invoke($null,$conditionalArgs)) $false 'unmodeled else branch rejected'
$compoundConditional = [object[]]@('仅当（会员或年龄至少18岁）且数量至少2件时，支持电视','','')
Assert-Equal ($conditionalCompiler.Invoke($null,$compoundConditional)) $true 'bounded grouped conditional reply compiles'
$exceptionConditional = [object[]]@('仅当年龄至少18岁，但排除会员时，支持电视','','')
Assert-Equal ($conditionalCompiler.Invoke($null,$exceptionConditional)) $true 'explicit exclusion compiles'
$sameBranches = [object[]]@('仅当会员时，支持电视；仅当年龄至少18岁时，支持电视','','')
Assert-Equal ($conditionalCompiler.Invoke($null,$sameBranches)) $true 'identical consequences combine by OR'
Assert-Equal ($sameBranches[1] -like '*||*') $true 'same consequent retains alternative eligibility'
$differentBranches = [object[]]@('仅当会员时，支持电视；仅当非会员时，不支持电视','','')
Assert-Equal ($conditionalCompiler.Invoke($null,$differentBranches)) $false 'different consequences never collapse into one rule'
$splitOutcomes = $semantics.GetMethod('SplitVerifiedConditionalOutcomes',$flags)
$split = $splitOutcomes.Invoke($null,@('仅当会员时，支持电视；仅当非会员时，不支持电视'))
Assert-Equal $split.Count 2 'mutually exclusive outcomes split'
Assert-Equal $split[0].Item3 '支持电视' 'first outcome exact human clause'
Assert-Equal $split[1].Item3 '不支持电视' 'second outcome exact human clause'
Assert-Equal ($splitOutcomes.Invoke($null,@('仅当会员时，支持电视；仅当年龄至少18岁时，不支持电视'))) $null 'overlapping opposite branches rejected'
$badNumericCondition = [object[]]@('仅当年龄至少18岁且未知限制时，支持电视','','')
Assert-Equal ($conditionalCompiler.Invoke($null,$badNumericCondition)) $false 'unknown conjunct cannot be discarded'
$ambiguousException = [object[]]@('仅当会员，除非年龄至少18岁时，支持电视','','')
Assert-Equal ($conditionalCompiler.Invoke($null,$ambiguousException)) $false 'ambiguous unless does not auto publish'
$conditionalRecord = New-CloudRecord '仅当会员时，支持电视'
$conditionalRecord.ProductIds = $oneProduct
$conditionalRecord.Title = '商品ID:12345678 是否支持电视'
$conditionalRecord.RequiredContext = [System.Collections.Generic.List[string]]@('expr:syn:会员/会员用户')
$conditionalBuyer = $parse.Invoke($null,@('商品ID:12345678 我有会员',$null))
$missingConditionBuyer = $parse.Invoke($null,@('商品ID:12345678 是否支持电视',$null))
Set-TestStrategySnapshot $conditionalBuyer
Set-TestStrategySnapshot $missingConditionBuyer
Assert-Equal ($applicable.Invoke($null,@($conditionalRecord,$conditionalBuyer,''))) $true 'conditional record applies to proven buyer status'
Assert-Equal ($applicable.Invoke($null,@($conditionalRecord,$missingConditionBuyer,''))) $false 'conditional record does not authorize unknown status'
$conditionalRecordAtoms = $validator.GetMethod('ComparableRecordFactAtoms',$flags)
Assert-Equal (($conditionalRecordAtoms.Invoke($null,@($conditionalRecord,$true,$null))).Count) 1 'structured conditional consequence becomes scoped atom'
$conditionalRecord.RequiredContext.Clear()
Assert-Equal (($conditionalRecordAtoms.Invoke($null,@($conditionalRecord,$true,$null))).Count) 0 'unscoped conditional reply cannot yield production atom'
$atomExtractor = $validator.GetMethod('ComparableFactAtoms',$flags)
$plainAtoms = $atomExtractor.Invoke($null,@('商品ID:12345678 商品操作说明','普通商品说明文本',$oneProduct,$true))
Assert-Equal ($plainAtoms.Count) 0 'ordinary prose without numeric, capability or state claims produces no atomic facts'
$prefilter = $validator.GetMethod('MayContainComparableFact',$flags)
Assert-Equal ($prefilter.Invoke($null,@('价格１２元'))) $true 'full-width Unicode digits remain eligible for numeric fact extraction'
Assert-Equal ($prefilter.Invoke($null,@('有效期十天'))) $true 'Chinese numeral facts remain eligible for numeric fact extraction'
$stateAtoms = $atomExtractor.Invoke($null,@('商品ID:12345678 会员状态','会员已开通',$oneProduct,$true))
Assert-Equal ($stateAtoms.Count) 1 'explicit membership state still produces a scoped atomic fact'
$capabilityAtoms = $atomExtractor.Invoke($null,@('商品ID:12345678 电视支持情况','不支持电视',$oneProduct,$true))
Assert-Equal ($capabilityAtoms.Count) 1 'negative capability still produces a scoped atomic fact'
$atomicMap = $atomExtractor.Invoke($null,@('商品ID:12345678 价格和退款','价格10元，退款5元',$oneProduct,$true))
Assert-Equal ($atomicMap.Count) 2 'different numeric business categories become separate atoms'
$atomicMap = $atomExtractor.Invoke($null,@('商品ID:12345678 价格','价格10元，价格20元',$oneProduct,$true))
Assert-Equal ($atomicMap.Count) 1 'same factual scope has one atom key'
Assert-Equal (@($atomicMap.Values)[0].Count) 2 'same factual scope records both contradictory values'
$buildAtomRows = $repoType.GetMethod('BuildAtomicFactRows',$flags)
$atomRecord = New-CloudRecord '价格10元，退款5元'
$atomRecord.Id = 'atomic-row-test'
$atomRecord.Title = '商品ID:12345678 价格和退款'
$atomRecord.ProductIds = $oneProduct
$atomRecord.SourceId = 'verified-source'
$atomRows = $buildAtomRows.Invoke($null,@($atomRecord,'revision-1','question-1,reply-1'))
Assert-Equal ($atomRows.Count) 2 'each independent atom has a durable row'
Assert-Equal (@($atomRows | Where-Object { $_.EvidenceReference -eq 'question-1,reply-1' -and $_.RevisionId -eq 'revision-1' }).Count) 2 'every atom retains revision and exact evidence references'
Assert-Equal (@($atomRows | Where-Object { $_.EvidenceClause -eq '价格10元' }).Count) 1 'atom retains exact source clause'
$priorVersion = $atomRows[0].ParentVersion
$atomRecord.Answer = '价格20元，退款5元'
$atomRows = $buildAtomRows.Invoke($null,@($atomRecord,'revision-2','operator-edit'))
Assert-Equal ($atomRows[0].ParentVersion -eq $priorVersion) $false 'changed parent creates a new atom version'
$buildAtomCorrection = $repoType.GetMethod('TryBuildAtomicFactCorrection',$flags)
# High-risk refund bundles are intentionally not eligible for isolated edits.
$highRiskAtom = @($atomRows | Where-Object { $_.EvidenceClause -eq '价格20元' })[0]
$highRiskArgs = [object[]]@($atomRecord,$highRiskAtom.Id,'30元','')
Assert-Equal ($buildAtomCorrection.Invoke($null,$highRiskArgs)) $false 'high risk parent requires full review'
$atomRecord.Title = '商品ID:12345678 价格和有效期'
$atomRecord.Answer = '价格20元，有效期30天'
$atomRows = $buildAtomRows.Invoke($null,@($atomRecord,'revision-2','operator-edit'))
$priceAtom = @($atomRows | Where-Object { $_.EvidenceClause -eq '价格20元' })[0]
$editAtomArgs = [object[]]@($atomRecord,$priceAtom.Id,'30元','')
Assert-Equal ($buildAtomCorrection.Invoke($null,$editAtomArgs)) $true 'typed price correction preserves independent validity atom'
Assert-Equal $editAtomArgs[3] '价格30元，有效期30天' 'only targeted price token changes'
$rollbackAtomBuilder = $repoType.GetMethod('TryBuildAtomicFactRollback',$flags)
$priorAtomRecord = New-CloudRecord '价格20元，有效期30天'
$priorAtomRecord.Id = $atomRecord.Id
$priorAtomRecord.Title = $atomRecord.Title
$priorAtomRecord.ProductIds = $oneProduct
$priorAtomRecord.SourceId = $atomRecord.SourceId
$atomRecord.Answer = '价格30元，有效期30天'
$revisedAtomRows = $buildAtomRows.Invoke($null,@($atomRecord,'revision-3','operator-edit'))
$revisedPriceAtom = @($revisedAtomRows | Where-Object { $_.EvidenceClause -eq '价格30元' })[0]
$rollbackAtomArgs = [object[]]@($atomRecord,$priorAtomRecord,$revisedPriceAtom.Id,'')
Assert-Equal ($rollbackAtomBuilder.Invoke($null,$rollbackAtomArgs)) $true 'single fact rollback validates original answer'
Assert-Equal $rollbackAtomArgs[3] '20元' 'rollback restores prior typed value'
$priorAtomRecord.Answer = '价格20元，有效期15天'
Assert-Equal ($rollbackAtomBuilder.Invoke($null,$rollbackAtomArgs)) $false 'rollback cannot silently change unrelated facts'
$restoreHistory = $repoType.GetMethod('TryBuildHistoricalAtomRestore',$flags)
$priorAtomRecord.Answer = '价格20元，有效期15天'
$historyRows = $buildAtomRows.Invoke($null,@($priorAtomRecord,'old-revision',''))
$historyPrice = @($historyRows | Where-Object { $_.EvidenceClause -eq '价格20元' })[0]
$historyArgs = [object[]]@($atomRecord,$priorAtomRecord,$historyPrice.Id,'','')
Assert-Equal ($restoreHistory.Invoke($null,$historyArgs)) $true 'restore historical single fact while retaining unrelated recent edit'
Assert-Equal $historyArgs[4] '20元' 'historical value preserved'
$restoreCorrectionArgs = [object[]]@($atomRecord,$historyArgs[3],$historyArgs[4],'')
Assert-Equal ($buildAtomCorrection.Invoke($null,$restoreCorrectionArgs)) $true 'historical restoration has valid independent correction'
Assert-Equal $restoreCorrectionArgs[3] '价格20元，有效期30天' 'historical restoration keeps newer validity'
$priorAtomRecord.Conditions = [System.Collections.Generic.List[string]]@('会员')
Assert-Equal ($restoreHistory.Invoke($null,$historyArgs)) $false 'historical scope changes forbid isolated restoration'
$priorAtomRecord.Conditions.Clear()
$priorAtomRecord.EvidenceImageMessageRefs = [System.Collections.Generic.List[string]]@('image-message:historical')
Assert-Equal ($restoreHistory.Invoke($null,$historyArgs)) $false 'historical image message evidence changes forbid isolated restoration'
$priorAtomRecord.EvidenceImageMessageRefs.Clear()
$priorAtomRecord.EvidenceOrderRefs = [System.Collections.Generic.List[string]]@('order-ref:historical')
Assert-Equal ($restoreHistory.Invoke($null,$historyArgs)) $false 'historical order evidence changes forbid isolated restoration'
$priorAtomRecord.EvidenceOrderRefs.Clear()
$priorAtomRecord.SourceType = 'ai_auto_learned_human_evidence'
Assert-Equal ($restoreHistory.Invoke($null,$historyArgs)) $false 'historical source type changes forbid isolated restoration'
$priorAtomRecord.SourceType = $atomRecord.SourceType
$priorAtomRecord.Answer = $priorAtomRecord.ShortAnswer = '价格20元，有效期15天'
$baseAtoms = $buildAtomRows.Invoke($null,@($priorAtomRecord,'base-revision',''))
$basePrice = @($baseAtoms | Where-Object { $_.EvidenceClause -eq '价格20元' })[0]
$baseValidity = @($baseAtoms | Where-Object { $_.EvidenceClause -eq '有效期15天' })[0]
$mergeLeft = New-CloudRecord '价格30元，有效期15天'
$mergeRight = New-CloudRecord '价格20元，有效期30天'
foreach ($branchRecord in @($mergeLeft,$mergeRight)) {
    $branchRecord.Id = $priorAtomRecord.Id
    $branchRecord.Title = $priorAtomRecord.Title
    $branchRecord.ProductIds = $priorAtomRecord.ProductIds
    $branchRecord.SourceId = $priorAtomRecord.SourceId
}
$combine = $cloudType.GetMethod('TryBuildIndependentAtomicMerge',$flags)
$combined = $combine.Invoke($null,@($priorAtomRecord,$mergeLeft,$mergeRight,$basePrice.Id,$baseValidity.Id))
Assert-Equal $combined.Answer '价格30元，有效期30天' 'two independently verified clauses commute'
Assert-Equal ($combine.Invoke($null,@($priorAtomRecord,$mergeLeft,$mergeRight,$basePrice.Id,$basePrice.Id))) $null 'same atomic edit cannot merge'
$mergeRight.Conditions = [System.Collections.Generic.List[string]]@('会员')
Assert-Equal ($combine.Invoke($null,@($priorAtomRecord,$mergeLeft,$mergeRight,$basePrice.Id,$baseValidity.Id))) $null 'scope edits cannot auto-merge'
$mergeRight.Conditions.Clear()
$chainStepType = $cloudType.GetNestedType('AtomicEditStep',[Reflection.BindingFlags]'NonPublic')
$chainType = [System.Type]::GetType('System.Collections.Generic.List'+[char]96+'1').MakeGenericType($chainStepType)
$leftChain = [Activator]::CreateInstance($chainType)
$rightChain = [Activator]::CreateInstance($chainType)
function Add-AtomicChainStep($chain,$before,$after,$atomId) {
    $step = [Activator]::CreateInstance($chainStepType,$true)
    $chainStepType.GetField('RevisionId').SetValue($step,[guid]::NewGuid().ToString('N'))
    $chainStepType.GetField('Before').SetValue($step,$before)
    $chainStepType.GetField('After').SetValue($step,$after)
    $chainStepType.GetField('AtomId').SetValue($step,$atomId)
    $chain.Add($step)
}
Add-AtomicChainStep $leftChain $priorAtomRecord $mergeLeft $basePrice.Id
$leftAgain = New-CloudRecord '价格40元，有效期15天'
$leftAgain.Id = $priorAtomRecord.Id
$leftAgain.Title = $priorAtomRecord.Title
$leftAgain.ProductIds = $priorAtomRecord.ProductIds
$leftAgain.SourceId = $priorAtomRecord.SourceId
$leftAgainAtom = @($buildAtomRows.Invoke($null,@($mergeLeft,'left','')) | Where-Object {$_.EvidenceClause -eq '价格30元'})[0]
Add-AtomicChainStep $leftChain $mergeLeft $leftAgain $leftAgainAtom.Id
Add-AtomicChainStep $rightChain $priorAtomRecord $mergeRight $baseValidity.Id
$chainMerge = $cloudType.GetMethod('TryBuildAtomicChainMerge',$flags)
$chainArgs = [object[]]::new(3)
$chainArgs[0]=$priorAtomRecord
$chainArgs[1]=$leftChain
$chainArgs[2]=$rightChain
Assert-Equal ($chainMerge.Invoke($null,$chainArgs)).Answer '价格40元，有效期30天' 'multiple same-branch revisions and independent remote edit commute'
# A previous merge is itself a composite transition and can be merged again.
$nestedBase = New-CloudRecord '价格10元，有效期30天'
$nestedMerged = New-CloudRecord '价格20元，有效期30天'
$nestedValidity = New-CloudRecord '价格10元，有效期60天'
# New-CloudRecord already supplies identical scope and a production-approved source.
$mergedStep = [Activator]::CreateInstance($chainStepType,$true)
$chainStepType.GetField('RevisionId').SetValue($mergedStep,[guid]::NewGuid().ToString('N'))
$chainStepType.GetField('Before').SetValue($mergedStep,$nestedBase)
$chainStepType.GetField('After').SetValue($mergedStep,$nestedMerged)
$chainStepType.GetField('SourceRevisionIds').SetValue($mergedStep,[System.Collections.Generic.List[string]]@(
    ([guid]::NewGuid().ToString('N')),([guid]::NewGuid().ToString('N'))))
$nestedLeft = [Activator]::CreateInstance($chainType)
$nestedRight = [Activator]::CreateInstance($chainType)
$nestedLeft.Add($mergedStep)
$validityAtom = @($buildAtomRows.Invoke($null,@($nestedBase,'validity','')) | Where-Object {$_.EvidenceClause -eq '有效期30天'})[0]
Add-AtomicChainStep $nestedRight $nestedBase $nestedValidity $validityAtom.Id
$nestedArgs = [object[]]::new(3)
$nestedArgs[0]=$nestedBase
$nestedArgs[1]=$nestedLeft
$nestedArgs[2]=$nestedRight
$nestedMerge = $chainMerge.Invoke($null,$nestedArgs)
Assert-Equal $nestedMerge.Answer '价格20元，有效期60天' 'second-generation merge expands prior atomic-merge facts'
$agreeingRight = New-CloudRecord '价格40元，有效期30天'
$divergingRight = New-CloudRecord '价格50元，有效期30天'
foreach ($branchRecord in @($agreeingRight,$divergingRight)) {
    $branchRecord.Id = $priorAtomRecord.Id
    $branchRecord.Title = $priorAtomRecord.Title
    $branchRecord.ProductIds = $priorAtomRecord.ProductIds
    $branchRecord.SourceId = $priorAtomRecord.SourceId
}
$rightPrice = @($buildAtomRows.Invoke($null,@($mergeRight,'right','')) | Where-Object {$_.EvidenceClause -eq '价格20元'})[0]
$agreeChain = [Activator]::CreateInstance($chainType)
Add-AtomicChainStep $agreeChain $priorAtomRecord $mergeRight $baseValidity.Id
Add-AtomicChainStep $agreeChain $mergeRight $agreeingRight $rightPrice.Id
$agreeArgs = [object[]]@($priorAtomRecord,$leftChain,$agreeChain)
Assert-Equal ($chainMerge.Invoke($null,$agreeArgs)).Answer '价格40元，有效期30天' 'shared identical final value converges alongside independent change'
$divergeChain = [Activator]::CreateInstance($chainType)
Add-AtomicChainStep $divergeChain $priorAtomRecord $mergeRight $baseValidity.Id
Add-AtomicChainStep $divergeChain $mergeRight $divergingRight $rightPrice.Id
$divergeArgs = [object[]]@($priorAtomRecord,$leftChain,$divergeChain)
Assert-Equal ($chainMerge.Invoke($null,$divergeArgs)) $null 'different final values for shared atom still conflict'
$chooseWitnesses = $cloudType.GetMethod('ChooseDistinctMergeWitnesses',$flags)
$leftWitnessIds = [System.Collections.Generic.List[string]]@(('a' * 32),('b' * 32),('d' * 32))
$rightWitnessIds = [System.Collections.Generic.List[string]]@(('a' * 32),('b' * 32),('c' * 32))
$witnessArgs = [object[]]@($leftWitnessIds,$rightWitnessIds)
$witnesses = $chooseWitnesses.Invoke($null,$witnessArgs)
Assert-Equal $witnesses.Item1 ('d' * 32) 'left merge witness must be exclusive to the left branch'
Assert-Equal $witnesses.Item2 ('c' * 32) 'right merge witness must be exclusive to the right branch'
$witnessArgs[0] = [System.Collections.Generic.List[string]]@(('a' * 32),('b' * 32))
$witnessArgs[1] = [System.Collections.Generic.List[string]]@(('a' * 32),('b' * 32))
Assert-Equal ($chooseWitnesses.Invoke($null,$witnessArgs)) $null 'shared ancestors alone cannot prove independent branch edits'

$chooseEquivalent = $cloudType.GetMethod('ChooseEquivalentAtomicStep',$flags)
$duplicateSteps = [Activator]::CreateInstance($chainType)
Add-AtomicChainStep $duplicateSteps $priorAtomRecord $mergeLeft $basePrice.Id
Add-AtomicChainStep $duplicateSteps $priorAtomRecord $mergeLeft $basePrice.Id
$chainStepType.GetField('RevisionId').SetValue($duplicateSteps[0],('f' * 32))
$chainStepType.GetField('RevisionId').SetValue($duplicateSteps[1],('a' * 32))
$chooseArgs = [object[]]::new(1)
$chooseArgs[0] = $duplicateSteps
$chosenStep = $chooseEquivalent.Invoke($null,$chooseArgs)
Assert-Equal ($chainStepType.GetField('RevisionId').GetValue($chosenStep)) ('a' * 32) 'duplicate device transitions select deterministic witness'
Add-AtomicChainStep $duplicateSteps $priorAtomRecord $mergeLeft $baseValidity.Id
Assert-Equal ($chooseEquivalent.Invoke($null,$chooseArgs)) $null 'ambiguous same endpoint with different atom witness remains conflict'


$leftAgain.Conditions = [System.Collections.Generic.List[string]]@('会员')
Assert-Equal ($chainMerge.Invoke($null,$chainArgs)) $null 'changed scope inside revision chain prevents merge'
$compactCheck = $repoType.GetMethod('CanCompactAtomicVersion',$flags)
$revRowType = $assembly.GetType('Bot.Knowledge.KnowledgeV2ManualEditRevisionRow',$true)
$compactRevision = [Activator]::CreateInstance($revRowType)
$compactRevision.Id = 'compact-revision'
$compactRevision.KnowledgeId = $priorAtomRecord.Id
$compactRevision.MessageRecordId = 'verified-source'
$oldProjection = $buildAtomRows.Invoke($null,@($priorAtomRecord,$compactRevision.Id,$compactRevision.MessageRecordId))
$compactArgs = [object[]]::new(4)
$compactArgs[0]=$priorAtomRecord
$compactArgs[1]=$mergeLeft
$compactArgs[2]=$compactRevision
$compactArgs[3]=$oldProjection
Assert-Equal ($compactCheck.Invoke($null,$compactArgs)) $true 'exact reproducible noncurrent projection can compact'
$compactArgs[1]=$priorAtomRecord
Assert-Equal ($compactCheck.Invoke($null,$compactArgs)) $false 'current atom projection cannot compact'
$compactArgs[1]=$mergeLeft
$oldProjection[0].EvidenceReference='different-source'
Assert-Equal ($compactCheck.Invoke($null,$compactArgs)) $false 'unique provenance prevents compaction'

$atomRecord.Answer = '价格20元，有效期30天'
$wrongUnitArgs = [object[]]@($atomRecord,$priceAtom.Id,'30天','')
Assert-Equal ($buildAtomCorrection.Invoke($null,$wrongUnitArgs)) $false 'fact revision cannot change units'
$staleAtom = $priceAtom.Id
$atomRecord.Answer = '价格25元，有效期30天'
$staleAtomArgs = [object[]]@($atomRecord,$staleAtom,'30元','')
Assert-Equal ($buildAtomCorrection.Invoke($null,$staleAtomArgs)) $false 'stale atom id cannot edit newer parent'
$atomRecord.Enabled = $false
Assert-Equal (($buildAtomRows.Invoke($null,@($atomRecord,'revision-3','disable'))).Count) 0 'disabled parent has no current atoms'


# Categorical buyer facts (region/platform) conflict on value, not only boolean polarity.
$regionSeller = 'fact-region-seller'
$regionBuyer = 'fact-region-buyer'
$regionShop = 'fact-region-shop'
$regionUs = $parseObserved.Invoke($null,@('我在美国',$null,$eventNow))
$updateMemory.Invoke($null,@($regionShop,$regionSeller,$regionBuyer,$regionUs)) | Out-Null
$regionCanadaSameTime = $parseObserved.Invoke($null,@('我在加拿大',$null,$eventNow))
$updateMemory.Invoke($null,@($regionShop,$regionSeller,$regionBuyer,$regionCanadaSameTime)) | Out-Null
$regionMemory = $getMemory.Invoke($null,@($regionShop,$regionSeller,$regionBuyer))
Assert-Equal ($regionMemory.FactStates[0].IsConflicted) $true 'same-time region disagreement is unknown'
Assert-Equal ($regionMemory.FactStates[0].TextValue) $null 'conflicted categorical value is cleared'
$regionCanadaLater = $parseObserved.Invoke($null,@('我在加拿大',$regionMemory,$eventNow.AddSeconds(10)))
$updateMemory.Invoke($null,@($regionShop,$regionSeller,$regionBuyer,$regionCanadaLater)) | Out-Null
$regionMemory = $getMemory.Invoke($null,@($regionShop,$regionSeller,$regionBuyer))
Assert-Equal ($regionMemory.FactStates[0].IsConflicted) $false 'later region evidence resolves conflict'
Assert-Equal ($regionMemory.FactStates[0].TextValue) '加拿大' 'latest categorical region value retained'


# A multi-product natural condition must prove each product independently.
$bothPaid = $parse.Invoke($null,@('商品ID:12345678和商品ID:87654321都已付款',$null))
$bothPaidCondition = '商品ID:12345678和商品ID:87654321都已付款'
Assert-Equal ($scopeTerm.Invoke($null,@($bothPaidCondition,$bothPaid,$true))) $true 'collective natural condition proves both explicitly named products'
$onePaid = $parse.Invoke($null,@('商品ID:12345678已付款',$null))
Assert-Equal ($scopeTerm.Invoke($null,@($bothPaidCondition,$onePaid,$true))) $false 'one product cannot satisfy collective condition'
$ambiguousCondition = '商品ID:12345678和商品ID:87654321已付款'
$ambiguousQuestion = $parse.Invoke($null,@($ambiguousCondition,$null))
Assert-Equal ($scopeTerm.Invoke($null,@($ambiguousCondition,$ambiguousQuestion,$true))) $false 'unscoped multi-product natural condition fails closed'


$overflowMemory = [Activator]::CreateInstance($memoryType)
$overflowMemory.UpdatedAt = [DateTime]::Now
$overflowProperty = $memoryType.GetProperty('ObjectReferenceOverflow',[Reflection.BindingFlags]'Instance,Public,NonPublic')
$overflowProperty.SetValue($overflowMemory,$true,$null)
$overflowMemory.ObjectReferences = [System.Collections.Generic.List[string]]@('型号:a','型号:b','型号:c','型号:d','型号:e','型号:f','型号:g','型号:h','型号:i','型号:j')
$overflowOrdinal = $parse.Invoke($null,@('第一个多少钱',$overflowMemory))
Assert-Equal ($objectConflictProperty.GetValue($overflowOrdinal,$null)) $true 'ordinal cannot resolve against truncated object memory'

$objectScopeValidator = $validator.GetMethod('NamedObjectScopeCompatible',$flags)
Assert-Equal ($objectScopeValidator.Invoke($null,@('型号:A支持防水','支持防水','型号:A 颜色:红色','型号:A 颜色:红色'))) $true 'composite object attributes can ground a scoped capability claim'
Assert-Equal ($objectScopeValidator.Invoke($null,@('型号:B支持防水','支持防水','型号:A 颜色:红色','型号:A 颜色:红色'))) $false 'a different model cannot borrow composite object evidence'
# Opt-in record policy is independent of shop identity and legacy general knowledge.
$policyType = $assembly.GetType('Bot.Knowledge.KnowledgeV2RecordPolicy', $true)
$policyJsonType = $assembly.GetType('Bot.Knowledge.KnowledgeV2PolicyJson', $true)
$policyDefault = $policyType.GetMethod('GeneralDefault', $flags)
$generalDefaultFixture = $policyDefault.Invoke($null,@())
Assert-Equal ($null -eq $generalDefaultFixture.AllowSemanticMatch) $true 'general default leaves semantic restriction unset for shop inheritance'
Assert-Equal ($null -eq $generalDefaultFixture.AllowContextInheritance) $true 'general default leaves context restriction unset for shop inheritance'
$policyDeserialize = $policyJsonType.GetMethod('Deserialize', $flags)
$policySerialize = $policyJsonType.GetMethod('Serialize', $flags)
$scorePolicyReject = $policyType.GetMethod('ScoreRejectionReason', $flags)

$configurationWarnings = $policyType.GetMethod('GetConfigurationWarnings', $flags)
$configurationRecord = [Activator]::CreateInstance($recordType)
$configurationPolicy = $policyDefault.Invoke($null,@())
Assert-Equal (($configurationWarnings.Invoke($null,@($configurationRecord,$configurationPolicy))).Count) 0 'general policy has no mandatory configuration'
$configurationPolicy.RequireProductMatch = $true
$configurationPolicy.RequireConditions = $true
$configurationPolicy.RequireImageEvidence = $true
$configurationPolicy.RequireOrderMatch = $true
Assert-Equal (($configurationWarnings.Invoke($null,@($configurationRecord,$configurationPolicy))).Count) 3 'preflight counts each missing configuration but does not require order product binding'
$configurationRecord.ProductIds.Add('12345678')
$configurationRecord.Conditions.Add('synthetic condition')
$configurationRecord.EvidenceImageKnowledgeIds.Add('synthetic-image')
Assert-Equal (($configurationWarnings.Invoke($null,@($configurationRecord,$configurationPolicy))).Count) 0 'configured dependencies satisfy administrative preflight'
$configurationRecord.EvidenceImageKnowledgeIds.Clear()
$configurationPolicy.RequiredImageKnowledgeIds = [System.Collections.Generic.List[string]]@('explicit-image')
Assert-Equal (($configurationWarnings.Invoke($null,@($configurationRecord,$configurationPolicy))).Count) 0 'explicit policy image ID satisfies administrative preflight'

$scorePolicyFixture = $policyDefault.Invoke($null,@())
Assert-Equal ($scorePolicyReject.Invoke($null,@($scorePolicyFixture, [double]0.5, [double]0.5))) '' 'default policy does not impose extra score floors'
$scorePolicyFixture.MinSemanticScore = [double]0.8
$scorePolicyFixture.MinConfidence = [double]0.9
Assert-Equal ($scorePolicyReject.Invoke($null,@($scorePolicyFixture, [double]0.7, [double]0.95))) '知识策略语义匹配分数不足' 'semantic floor rejection reason'
Assert-Equal ($scorePolicyReject.Invoke($null,@($scorePolicyFixture, [double]0.85, [double]0.89))) '知识策略候选置信度不足' 'confidence floor rejection reason'
Assert-Equal ($scorePolicyReject.Invoke($null,@($scorePolicyFixture, [double]0.8, [double]0.9))) '' 'configured floors are inclusive'
$effectiveSemantic = $policyType.GetMethod('EffectiveMinSemanticScore', $flags)
$effectiveConfidence = $policyType.GetMethod('EffectiveMinConfidence', $flags)
Assert-Equal ($effectiveSemantic.Invoke($null,@($null,[double]0.82))) ([double]0.82) 'absent record semantic floor inherits shop default'
Assert-Equal ($effectiveConfidence.Invoke($null,@($null,[double]0.68))) ([double]0.68) 'absent record confidence floor inherits shop default'
$scorePolicyFixture.MinSemanticScore = [double]0.73
$scorePolicyFixture.MinConfidence = [double]0.61
Assert-Equal ($effectiveSemantic.Invoke($null,@($scorePolicyFixture,[double]0.82))) ([double]0.73) 'explicit record semantic floor overrides shop default'
Assert-Equal ($effectiveConfidence.Invoke($null,@($scorePolicyFixture,[double]0.68))) ([double]0.61) 'explicit record confidence floor overrides shop default'

$policyFingerprint = $repositoryType.GetMethod('EditorRecordFingerprint', $flags)
$policyRecord = [Activator]::CreateInstance($recordType)
$policyRecord.Id = 'policy-fixture'
$policyRecord.Title = '支持哪些付款方式'
$policyRecord.Answer = '支持线上付款'
$policyQuery = $parse.Invoke($null, [object[]]@('怎么付款', $null))
$instanceFlags = [Reflection.BindingFlags]'Public,NonPublic,Instance'
# Production decisions attach a stable shop identity and one loaded strategy snapshot.
$strategyRuleType = $assembly.GetType('Bot.Knowledge.KnowledgeV2StrategyRule', $true)
$strategyListType = [System.Collections.Generic.List``1].MakeGenericType($strategyRuleType)
$strategyRules = [Activator]::CreateInstance($strategyListType)
$policyQuery.GetType().GetProperty('StrategyShopId',$instanceFlags).SetValue($policyQuery,'shop-fixture',$null)
$policyQuery.GetType().GetProperty('StrategyRules',$instanceFlags).SetValue($policyQuery,$strategyRules,$null)
$policyArgs = [object[]]@($policyRecord, $policyQuery, '')
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $true 'legacy general knowledge has no extra policy gate'
$legacyFingerprint = $policyFingerprint.Invoke($null,@($policyRecord))
$policyRecord.Policy = $policyDefault.Invoke($null,@())
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $true 'explicit general knowledge permits paraphrases'
$policyRecord.Policy.RequireManualReview = $true
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $false 'operator manual review excludes automatic evidence use'
$conflictApplicable = $semantics.GetMethod('IsApplicableForConflict', $flags)
Assert-Equal ($conflictApplicable.Invoke($null,$policyArgs)) $true 'manual-only policy preserves conflicting fact witness'
$policyRecord.Policy.AllowAutoDirectReply = $false
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $false 'direct-reply prohibition denies automated evidence use'
Assert-Equal ($conflictApplicable.Invoke($null,$policyArgs)) $true 'direct-reply prohibition does not erase conflict witness'
$policyRecord.Policy.AllowAutoDirectReply = $null
Assert-Equal ($policyFingerprint.Invoke($null,@($policyRecord)) -ne $legacyFingerprint) $true 'policy-only changes participate in CAS'
$roundtripPolicy = $policyDeserialize.Invoke($null,@($policySerialize.Invoke($null,@($policyRecord.Policy))))
Assert-Equal $roundtripPolicy.RequireManualReview $true 'policy survives JSON transport'
$policyRecord.Policy.RequireManualReview = $false
$policyRecord.Policy.AllowSemanticMatch = $false
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $false 'exact-only policy excludes paraphrases'
$policyRecord.Aliases.Add('怎么付款')
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $true 'exact-only policy permits configured aliases'
$policyRecord.Policy.AllowSemanticMatch = $true
$policyRecord.Policy.RequireProductMatch = $true
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $false 'configured product requirement rejects missing binding'
$policyRecord.ProductIds.Add('12345678')
$policyQuery.Entities.Add('product:12345678')
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $true 'configured product requirement accepts matching product'
$policyRecord.Policy.RequireProductMatch = $false
$policyRecord.Policy.RequireConditions = $true
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $false 'configured condition requirement rejects absent conditions'
$policyRecord.Policy.RequireConditions = $false
$policyRecord.Policy.RequireImageEvidence = $true
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $false 'unverified image requirement cannot authorize automated evidence'
$policyQueryFlags = [Reflection.BindingFlags]'Instance,Public,NonPublic'
$verifiedImageProp = $queryType.GetProperty('PolicyVerifiedImageId', $policyQueryFlags)
$verifiedImageProp.SetValue($policyQuery, 'image-fixture-a', $null)
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $false 'verified but unbound image is not an applicable image'
$policyRecord.Policy.RequiredImageKnowledgeIds = [System.Collections.Generic.List[string]]@('image-fixture-b')
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $false 'different curated image cannot satisfy record scope'
$policyRecord.Policy.RequiredImageKnowledgeIds = [System.Collections.Generic.List[string]]@('image-fixture-a')
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $true 'explicit matching verified image satisfies image-only requirement'
$policyRecord.Policy.RequireOrderMatch = $true
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $false 'image cannot satisfy separately configured order requirement'
$orderVerifiedProp = $queryType.GetProperty('PolicyOrderVerified', $policyQueryFlags)
$orderProductProp = $queryType.GetProperty('PolicyOrderItemId', $policyQueryFlags)
$orderVerifiedProp.SetValue($policyQuery, $true, $null)
$orderProductProp.SetValue($policyQuery, '87654321', $null)
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $false 'verified order for another product cannot satisfy scope'
$orderProductProp.SetValue($policyQuery, '12345678', $null)
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $true 'verified matching order and image satisfy combined requirements'
$verifiedImageProp.SetValue($policyQuery, $null, $null)
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $false 'order cannot substitute missing image'
$policyRecord.Policy = $policyDeserialize.Invoke($null,@('not-json'))
Assert-Equal ($applicable.Invoke($null,$policyArgs)) $false 'malformed persisted policy never becomes general'


# Strategy inheritance is deterministic and strictly ShopId-scoped.
$strategyRuleType = $assembly.GetType('Bot.Knowledge.KnowledgeV2StrategyRule', $true)
$strategyRepositoryType = $assembly.GetType('Bot.Knowledge.KnowledgeEngineV2Repository', $true)
$bulkToggle = $strategyRepositoryType.GetMethod('TrySetStrategyRulesEnabledBatch', $flags)
Assert-Equal ($null -ne $bulkToggle) $true 'atomic bulk strategy toggle entrypoint is present'
$emptyStrategyListType = [System.Collections.Generic.List``1].MakeGenericType($strategyRuleType)
$emptyStrategyList = [Activator]::CreateInstance($emptyStrategyListType)
$bulkArgs = [object[]]@('shop-A',$emptyStrategyList,$true,'operator-fixture',0,'')
$bulkOk = $bulkToggle.Invoke($null,$bulkArgs)
Assert-Equal $bulkOk $false 'bulk strategy toggle rejects an empty selection'
Assert-Equal $bulkArgs[4] 0 'empty bulk selection does not report writes'
Assert-Equal $bulkArgs[5] '请至少选择一条策略' 'empty bulk selection returns actionable validation'
$oneStrategy = [Activator]::CreateInstance($strategyRuleType, $true)
$oneStrategy.ShopId = 'shop-A'
$oneStrategy.Scope = 'shop_default'
$oneStrategy.TargetId = ''
$oneStrategy.Revision = 1
$oneStrategyList = [Activator]::CreateInstance($emptyStrategyListType)
$oneStrategyList.Add($oneStrategy)
$bulkArgs = [object[]]@('shop-A',$oneStrategyList,$true,' ',0,'')
$bulkOk = $bulkToggle.Invoke($null,$bulkArgs)
Assert-Equal $bulkOk $false 'bulk strategy toggle rejects a missing operator audit reference'
Assert-Equal $bulkArgs[4] 0 'missing operator does not report writes'
Assert-Equal $bulkArgs[5] '缺少有效的操作审计标识' 'missing operator returns actionable validation'
$bulkArgs = [object[]]@('shop-A',$oneStrategyList,$true,(('x' * 161)),0,'')
$bulkOk = $bulkToggle.Invoke($null,$bulkArgs)
Assert-Equal $bulkOk $false 'bulk strategy toggle rejects an oversized operator audit reference'
Assert-Equal $bulkArgs[4] 0 'oversized operator does not report writes'
$oneStrategy.Scope = 'unknown_scope'
$bulkArgs = [object[]]@('shop-A',$oneStrategyList,$true,'operator-fixture',0,'')
$bulkOk = $bulkToggle.Invoke($null,$bulkArgs)
Assert-Equal $bulkOk $false 'bulk strategy toggle rejects an unsupported scope before resolving the shop'
Assert-Equal $bulkArgs[4] 0 'unsupported scope does not report writes'
$oneStrategy.Scope = 'product'
$oneStrategy.TargetId = ''
$bulkArgs = [object[]]@('shop-A',$oneStrategyList,$true,'operator-fixture',0,'')
$bulkOk = $bulkToggle.Invoke($null,$bulkArgs)
Assert-Equal $bulkOk $false 'bulk strategy toggle rejects a product rule without a target'
Assert-Equal $bulkArgs[4] 0 'invalid product target does not report writes'
$oneStrategy.TargetId = 'product-fixture'
$oneStrategy.Revision = 0
$bulkArgs = [object[]]@('shop-A',$oneStrategyList,$true,'operator-fixture',0,'')
$bulkOk = $bulkToggle.Invoke($null,$bulkArgs)
Assert-Equal $bulkOk $false 'bulk strategy toggle rejects a non-positive expected revision'
Assert-Equal $bulkArgs[4] 0 'invalid expected revision does not report writes'
$oneStrategy.Revision = 1
$strategyResolverType = $assembly.GetType('Bot.Knowledge.KnowledgeV2StrategyResolver', $true)
$strategyResolvedType = $assembly.GetType('Bot.Knowledge.KnowledgeV2ResolvedStrategy', $true)
$strategyResolve = $strategyResolverType.GetMethod('Resolve', $flags)
function New-StrategyRule([string]$shop,[string]$scope,[string]$target,[long]$revision,[bool]$allowSemantic) {
    $rule = [Activator]::CreateInstance($strategyRuleType, $true)
    $rule.ShopId = $shop
    $rule.Enabled = $true
    $rule.Scope = $scope
    $rule.TargetId = $target
    $rule.Revision = $revision
    $rule.Policy = $policyDefault.Invoke($null,@())
    $rule.Policy.StrategyScope = $scope
    $rule.Policy.StrategyTargetId = $target
    $rule.Policy.AllowSemanticMatch = $allowSemantic
    return $rule
}
$rules = [Array]::CreateInstance($strategyRuleType, 3)
$rules.SetValue((New-StrategyRule 'shop-A' 'shop_default' '' 1 $false),0)
$rules.SetValue((New-StrategyRule 'shop-A' 'category' 'cat-1' 2 $true),1)
$rules.SetValue((New-StrategyRule 'shop-A' 'product' 'prod-1' 3 $false),2)
$productIds = [string[]]@('prod-1')
$categoryIds = [string[]]@('cat-1')
$resolved = $strategyResolve.Invoke($null,[object[]]@('shop-A',$null,$productIds,$categoryIds,$rules))
Assert-Equal $resolved.IsValid $true 'valid layered strategy resolves'
Assert-Equal $resolved.Policy.AllowSemanticMatch $false 'product policy overrides category and shop policy'
Assert-Equal $resolved.SourceScope 'product' 'resolved strategy records winning scope'
$resolvedOtherShop = $strategyResolve.Invoke($null,[object[]]@('shop-B',$null,$productIds,$categoryIds,$rules))
Assert-Equal $resolvedOtherShop.IsValid $true 'other shop does not inherit foreign rules'
Assert-Equal $resolvedOtherShop.Policy.AllowSemanticMatch $null 'foreign shop rules are ignored; general default leaves semantic restriction unset'
# Exercise the same merged policy entrypoint used by recall and ranking.
$resolveEffectivePolicy = $policyType.GetMethod('TryResolveEffectivePolicy', $flags)
$runtimeRecord = [Activator]::CreateInstance($recordType)
$runtimeRecord.Policy = $policyDefault.Invoke($null,@())
$runtimeRecord.Entities.Add('category:cat-1')
$runtimeQuery = $parse.Invoke($null,@('是否支持',$null))
$runtimeQuery.GetType().GetProperty('StrategyShopId',$instanceFlags).SetValue($runtimeQuery,'shop-A',$null)
$runtimeRulesType = [System.Collections.Generic.List``1].MakeGenericType($strategyRuleType)
$runtimeRules = [Activator]::CreateInstance($runtimeRulesType)
$runtimeRules.Add((New-StrategyRule 'shop-A' 'shop_default' '' 1 $false))
$runtimeRules.Add((New-StrategyRule 'shop-A' 'category' 'cat-1' 2 $true))
$runtimeRules.Add((New-StrategyRule 'shop-A' 'product' 'prod-1' 3 $false))
$runtimeQuery.GetType().GetProperty('StrategyRules',$instanceFlags).SetValue($runtimeQuery,$runtimeRules,$null)
$effectiveArgs = [object[]]@($runtimeRecord,$runtimeQuery,$null,$null)
$effectiveOk = $resolveEffectivePolicy.Invoke($null,$effectiveArgs)
Assert-Equal $effectiveOk $true 'effective policy resolves from loaded shop snapshot'
Assert-Equal $effectiveArgs[2].AllowSemanticMatch $true 'category policy reaches automatic-use gate when no product identity is supplied'
$categoryRules = [Activator]::CreateInstance($runtimeRulesType)
$categoryRules.Add((New-StrategyRule 'shop-A' 'shop_default' '' 1 $false))
$categoryRules.Add((New-StrategyRule 'shop-A' 'category' 'cat-1' 2 $true))
$runtimeQuery.GetType().GetProperty('StrategyRules',$instanceFlags).SetValue($runtimeQuery,$categoryRules,$null)
$effectiveArgs = [object[]]@($runtimeRecord,$runtimeQuery,$null,$null)
$effectiveOk = $resolveEffectivePolicy.Invoke($null,$effectiveArgs)
Assert-Equal $effectiveOk $true 'category policy resolves when product rule is absent'
Assert-Equal $effectiveArgs[2].AllowSemanticMatch $true 'category policy overrides shop default'
$runtimeRecord.ProductIds.Add('prod-1')
$effectiveArgs = [object[]]@($runtimeRecord,$runtimeQuery,$null,$null)
$effectiveOk = $resolveEffectivePolicy.Invoke($null,$effectiveArgs)
Assert-Equal $effectiveOk $false 'malformed product identity fails closed when category policy exists'
$runtimeRecord.ProductIds.Clear()
$recordOverride = $policyDefault.Invoke($null,@())
$recordOverride.AllowSemanticMatch = $true
$resolvedRecord = $strategyResolve.Invoke($null,[object[]]@('shop-A',$recordOverride,$productIds,$categoryIds,$rules))
Assert-Equal $resolvedRecord.Policy.AllowSemanticMatch $true 'record override has highest priority'
Assert-Equal $resolvedRecord.SourceScope 'record' 'record override source is recorded'
$ambiguousRules = [Array]::CreateInstance($strategyRuleType, 2)
$ambiguousRules.SetValue((New-StrategyRule 'shop-A' 'product' 'prod-1' 3 $false),0)
$ambiguousRules.SetValue((New-StrategyRule 'shop-A' 'product' 'prod-2' 4 $true),1)
$ambiguousProducts = [string[]]@('prod-1','prod-2')
$ambiguous = $strategyResolve.Invoke($null,[object[]]@('shop-A',$null,$ambiguousProducts,[string[]]@(),$ambiguousRules))
Assert-Equal $ambiguous.IsValid $false 'multiple matching product policies fail closed'
$missingShop = $strategyResolve.Invoke($null,[object[]]@('', $null, $productIds, $categoryIds, $rules))
Assert-Equal $missingShop.IsValid $false 'strategy resolution requires stable ShopId'
$disabledRule = New-StrategyRule 'shop-A' 'category' 'cat-1' 9 $false
$disabledRule.Enabled = $false
$disabledRules = [Array]::CreateInstance($strategyRuleType, 1)
$disabledRules.SetValue($disabledRule, 0)
$disabledResult = $strategyResolve.Invoke($null,[object[]]@('shop-A',$null,[string[]]@(),$categoryIds,$disabledRules))
Assert-Equal $disabledResult.IsValid $true 'disabled strategy tombstone does not invalidate runtime policy'
Assert-Equal $disabledResult.Policy.AllowSemanticMatch $null 'disabled category policy is ignored'

Write-Host 'Knowledge V2 compiled fact and scope regression cases passed.'
