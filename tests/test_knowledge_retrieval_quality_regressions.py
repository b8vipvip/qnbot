from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")




def test_structured_product_ids_participate_in_full_and_incremental_knowledge_indexes():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    incremental = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Incremental.cs")
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")

    record_entities = index.split("private static IEnumerable<string> RecordEntities", 1)[1].split(
        "private static HashSet<int> Recall", 1
    )[0]
    assert "record.ProductIds" in record_entities
    assert '"product:" + value' in record_entities
    assert "Distinct(StringComparer.OrdinalIgnoreCase)" in record_entities

    full_build = index.split("private static void CollectRecordIndexKeys", 1)[1].split(
        "private static Snapshot TouchSnapshot", 1
    )[0]
    assert "foreach (var entity in RecordEntities(row))" in full_build
    assert "record.ProductIds" in record_entities
    assert "foreach (var entity in entityKeys)" in index
    assert "RecordEntities(record).ToList()" in index
    assert "EntitySimilarity(query.Entities, semanticEntities)" in index
    assert "foreach (var entity in RecordEntities(record))" in incremental
    assert "AddIncremental(snapshot, EntityIndexMask" in incremental
    assert "Remove(snapshot, EntityIndexMask" in incremental
    assert "foreach (var productId in ExtractProductIds(value))" in semantics
    assert "internal static List<string> ExtractProductIds(string text)" in semantics
    extractor = semantics.split("internal static List<string> ExtractProductIds", 1)[1].split(
        "private static string NormalizeEntity", 1
    )[0]
    assert "商品" in extractor and "产品" in extractor and "宝贝" in extractor
    assert "product|item|goods" in extractor
    assert "item\\.taobao\\.com/item\\.htm" in extractor
    assert "item\\.jd\\.com" in extractor
    assert 'Regex.Matches(text ?? string.Empty, @"\\b\\d{8,16}\\b")' not in extractor


def test_explicit_product_id_mismatch_cannot_use_product_bound_knowledge():
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    applicable = semantics[
        semantics.index("public static bool IsApplicable"):
        semantics.index("public static string FactKey")
    ]
    normalize = semantics[
        semantics.index("internal static List<string> NormalizeProductIds"):
        semantics.index("private static List<string> NormalizeScopeTerms")
    ]

    assert "NormalizeProductIds(record.ProductIds)" in applicable
    assert "NormalizeProductIds(" in applicable
    assert "recordProductIds.Count > 0 && queryProductIds.Count > 0" in applicable
    assert "商品ID与当前问题中的商品不匹配" in applicable
    assert "queryProductIds.All(queryId => recordProductIds.Any(id =>" in applicable
    assert "StringComparison.OrdinalIgnoreCase" in normalize
    # No supplied product ID is not a mismatch: buyers can identify a product by name.
    assert "queryProductIds.Count > 0" in applicable


def test_ocr_evidence_enriches_knowledge_recall_without_rewriting_buyer_query_or_memory():
    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    ocr = read("src/Bot/ChromeNs/OcrFirstKnowledgeDecisionService.cs")

    resolve = service[
        service.index("public static KnowledgeV2Decision ResolveWithEvidence"):
        service.index("private static KnowledgeV2Decision ResolveInternal")
    ]
    internal = service[
        service.index("private static KnowledgeV2Decision ResolveInternal"):
        service.index("internal static bool IsEligibleProductionMatch")
    ]

    assert "ResolveInternal(seller, buyer, message, false, evidenceText, evidenceSubject, false," in resolve
    assert "sourceObservedAt, originalBuyerMessage" in resolve
    assert "ExtractEntities(buyerAuthoredMessage)" in internal
    assert "ResolveWithCuratedImageKnowledgeEvidence" in resolve
    assert "【已命中本店人工维护的图片知识】" in resolve
    assert "hasCuratedImageKnowledge" in resolve
    assert "if (message.Length == 0 && !hasEvidence)" in internal
    assert "if (IsMediaPlaceholder(message)) message = string.Empty;" in internal
    assert "if (!sandbox && message.Length > 0)" in internal
    assert internal.index("UpdateWorkingMemory(shop.ShopKey, seller, buyer, query)") < internal.index(
        "ExtractEntities(evidenceText)"
    )
    assert "var buyerMessageHasProductId" in internal
    assert "var evidenceHasProductId" in internal
    assert 'StartsWith("product:", StringComparison.OrdinalIgnoreCase)' in internal
    assert "if (buyerMessageHasProductId)" in internal
    assert "else if (evidenceHasProductId)" in internal
    assert "A single labeled product ID in the current image supersedes an" in internal
    assert "if (actualProducts.Count == 1)" in internal
    assert "ApplyObservedObjectScope(query, buyerAuthoredMessage, observedEvidenceText ?? evidenceText)" in internal
    assert "RestrictQueryContextFactsToCurrentScope(query)" in internal
    assert "OrderByDescending(x => x.StartsWith(\"product:\"" in internal
    assert "query.Entities = (query.Entities ?? new List<string>())" in internal
    assert "query.Subject = string.IsNullOrWhiteSpace(query.Subject)" in internal
    assert "decision.Query = query;" in internal
    assert "curatedImageEvidence && IsSafeCuratedImageFollowUp(query, message)" in internal
    assert "private static bool IsSafeCuratedImageFollowUp" in service
    assert "query.ContextDependent" in service
    assert "KnowledgeEngineV2Semantics.IsHighRisk(buyerMessage)" in service
    assert "你" in service and "看看" in service

    assert "KnowledgeEngineV2Service.ResolveWithEvidence(" in ocr
    assert "KnowledgeEngineV2Service.ResolveWithCuratedImageKnowledgeEvidence(" in ocr
    assert "imageKnowledgeMatch.Description" in ocr
    assert "var evidenceSubject = imageKnowledgeMatch != null" in ocr
    assert "task.CombinedQuestion" in ocr
    assert "var evidenceText = ocr.Text;" in ocr
    assert "if (visualMatch != null && !string.IsNullOrWhiteSpace(visualMatch.ContextText))" in ocr
    assert "visualMatch == null ? string.Empty : visualMatch.AppName" in ocr
    assert "if ((visualMatch == null && imageKnowledgeMatch == null) || decision == null" in ocr
    assert "仍独立执行Knowledge V2证据检索" in ocr
    assert "BuildKnowledgeQuestion" not in ocr
    assert "BuildTimelineText" not in ocr


def test_history_import_uses_v2_evidence_gates_without_legacy_conversion():
    importer = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")

    assert "evidenceValid" in importer
    assert "autoPublish = evidenceValid" in importer
    assert 'record.Status = "active";' in importer
    assert "record.Enabled = true;" in importer
    assert "chat_history_unverified_candidate" not in importer
    assert "result.Rejected++" in importer
    assert "ai_auto_learned_human_evidence" in importer
    assert "FromLegacy" not in semantics
    assert "IsUnapprovedLegacyLearningEntry" not in bridge

def test_v2_repository_has_no_legacy_candidate_mirror_or_dual_write():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")
    props = read("src/Bot/Directory.Build.props")

    assert "MirrorOneToLegacy" not in repository
    assert "BotFeatureStore.GetKnowledgeBase" not in repository
    assert "BotFeatureStore.SaveKnowledgeBase" not in repository
    assert "IsPersistedStateSynchronized" not in bridge
    assert "ApplyImportedLegacyProvenance" not in bridge
    assert "KnowledgeContextualReplyService.cs" not in props
    assert "SemanticEmbeddingService.cs" not in props

def test_verified_human_evidence_is_normalized_before_building_v2_snapshot():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    assert "KnowledgeV2AuthorityPolicy.NormalizeForRead" in index
    assert index.index("Select(KnowledgeV2AuthorityPolicy.NormalizeForRead)") < index.index("BuildSnapshot(shop.ShopKey, records)")


def test_non_direct_v2_matches_are_forwarded_to_ai_as_approved_context():
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    method = runtime[
        runtime.index("internal static async Task<KnowledgeV2RuntimeResult> TryHandleWithContextAsync"):
        runtime.index("internal static string BuildContextPromptAddon")
    ]
    assert "BuildContextPromptAddon(decision)" in method
    assert "KnowledgeV2AuthorityPolicy.IsProductionApproved(match.Record)" in runtime
    assert "decision.HasConflict" in runtime
    assert "KnowledgeV2RuntimeResult.Continue(contextPromptAddon)" in method
    assert "TryHandleWithContextAsync(qn, lease)" in pipeline
    assert "knowledgeV2Result.ContextPromptAddon" in pipeline
    assert "knowledgeV2ContextAddon ?? string.Empty" in pipeline


def test_v2_context_handoff_excludes_conflict_candidate_and_high_risk_records():
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    helper = runtime[
        runtime.index("internal static string BuildContextPromptAddon"):
        runtime.index("private static string SafeContext")
    ]
    assert "decision.HasConflict" in helper
    assert "KnowledgeEngineV2Semantics.IsHighRisk(decision.Query.Original)" in helper
    assert "IsProductionApproved(match.Record)" in helper
    assert "match.Score >= 0.52" in helper
    assert "match.Score >= 0.40" in helper
    assert "KnowledgeV2RecordPolicy.EffectiveMinConfidence(match.Record.Policy, 0.68)" in helper
    assert "KnowledgeEngineV2Service.IsEligibleContextMatch(match, decision.Query)" in helper
    assert "KnowledgeEngineV2Service.IsEligibleAiContextMatch(match, decision.Query)" in helper
    assert "KnowledgeEngineV2Service.HasContextConflict(matches)" in helper


def test_semantic_classifier_covers_natural_buyer_phrasing():
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    assert '二维码|拍哪个|拍什么|发哪个|上传什么|提供什么' in semantics
    assert '还需要做什么|下一步|接下来|之后怎么|兑换成功后' in semantics
    assert '自动续费|自动扣费|续费|续订' in semantics
    assert '显示延迟|不显示|没显示|没有显示|显示不了' in semantics
    assert '会员时间|会员时长|使用期限|使用时长|有效期' in semantics
    assert 'return "renewal_policy"' in semantics
    assert 'return "delivery_status"' in semantics
    assert 'return "validity_period"' in semantics
    assert '多长时间|多长' in semantics
    assert '支持吗|是否支持|能用吗|可以用吗|可用吗|能不能用' in semantics
    assert '能否使用|能使用吗|可以使用吗|可使用吗' in semantics
    assert '兼容吗|适配吗' in semantics
    assert '流程|步骤|注意什么|需要注意|注意事项|怎么用|咋用|如何使用' in semantics
    assert '豪华(?:VIP|会员)' in semantics
    assert '超级(?:VIP|会员)' in semantics
    assert '哪种会员|哪类会员' in semantics
    assert '有货吗|还有货吗|有库存吗|库存还有|今天有货|现在有货' in semantics
    assert '能买吗|可以买吗|可不可以买|能不能买|能下单吗|可以下单吗' in semantics
    assert '二维码|拍哪个|拍什么|发哪个|上传什么|提供什么|需要什么' in semantics
    assert '哪个页面|什么页面|需要拍.*页面|拍.*页面' in semantics
    assert 'PriceValidityQuestion' in semantics
    assert 'DeliveryMethodQuestion' in semantics
    assert 'DeviceSupportQuestion' in semantics
    assert '永久有效|永久使用|长期有效' in semantics
    assert '电视端会员|电视版会员|手机端会员' in semantics
    assert '月费|按月计费' in semantics
    assert '能使用吗|可以使用吗|可使用吗' in semantics
    assert semantics.index('return "device_support"') < semantics.index('return "feature_support"')
    intent = semantics.split("public static string DetectIntent", 1)[1].split("public static string DetectPredicate", 1)[0]
    # Display-specific troubleshooting is intentionally checked before refund/time
    # routing; match the generic troubleshooting branch exactly to avoid matching
    # the suffix inside DisplayTroubleshootingQuestion.
    assert intent.index("if (DisplayTroubleshootingQuestion.IsMatch(value))") < intent.index('@"退款|退费|退钱|退货|售后|赔偿|投诉"')
    assert intent.index("TimeQuestion.IsMatch(value)") < intent.index('@"退款|退费|退钱|退货|售后|赔偿|投诉"')
    assert intent.index('@"退款|退费|退钱|退货|售后|赔偿|投诉"') < intent.index('if (TroubleshootingQuestion.IsMatch(value)) return "troubleshoot";')
    predicate = semantics.split("public static string DetectPredicate", 1)[1]
    assert predicate.index("PaymentMethodQuestion.IsMatch(value)") < predicate.index("ProcedureQuestion.IsMatch(value)")
    assert predicate.index('Regex.IsMatch(value, @"退款|退费|退钱|退货|赔偿|售后|投诉")') < predicate.index("ProcedureQuestion.IsMatch(value)")
    assert predicate.index("RequirementQuestion.IsMatch(value)") < predicate.index("ProcedureQuestion.IsMatch(value)")
    assert '投影仪|投影|投屏|投播' in semantics
    assert '汽车|车辆|车型|车载' in semantics
    assert 'DeviceVersionQuestion' in semantics
    assert '电视端VIP|电视版VIP|TV版VIP|酷狗电视端VIP' in semantics
    assert '酷狗账号是手机号|账号是不是手机号|账号是否是手机号|账号是手机号' in semantics
    assert '需要提供哪些|需要提供什么|提供哪些|提供什么信息|需要哪些信息' in semantics
    assert '如何刷新|怎么刷新|刷新当前页面|刷新页面|按F5' in semantics
    assert '找不到|查不到|无法找到|无法识别|失效|无效|过期' in semantics
    assert 'if (GreetingQuestion.IsMatch(value)) return "greeting";' in semantics
    assert '购买链接|下单链接|购买渠道|下单入口' in semantics
    purchase = semantics.split("private static readonly Regex PurchaseQuestion", 1)[1].split(
        "private static readonly Regex TimeQuestion", 1
    )[0]
    assert '(?:哪里|在哪(?:里)?|在哪儿)(?:买|购买|下单)' in purchase
    assert '购买|下单|链接' not in purchase
    assert '直接下单(?:就行|即可)?吗|下单就行吗' in semantics
    assert '电视端.{0,8}手机端.{0,8}会员' in semantics
    assert '等同于|通用吗|一样吗' in semantics
    assert 'DownloadQuotaQuestion' in semantics
    assert 'return "usage_quota";' in semantics
    assert '用于).{0,8}(?:电视' in semantics
    assert '有没有.{0,8}(?:音乐会员|会员套餐)' in semantics


def test_legacy_invalid_image_hit_info_cannot_poison_cloud_sync_batch():
    source = read("src/Bot/ChromeNs/VisualImageKnowledgeService.cs")
    builder = source.split("public static JObject BuildCloudSyncRequest", 1)[1]
    assert "TryParseHitInfoRules(hitInfo, out parsedRules)" in builder
    assert "跳过该条云同步以免整批失败" in builder
    assert '["hit_info"] = hitInfo' in builder


def test_account_redemption_and_greeting_phrasing_is_classified_safely():
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    assert '用你们的号还是我的|自己号|自己的号|自己账号|自己的账号' in semantics
    assert '账号.{0,6}扫码|扫码.{0,6}账号|扫码登录' in semantics
    assert '兑换码在哪里|兑换码怎么查看|兑换码如何查看|兑换码' in semantics
    assert 'Regex.IsMatch(text ?? string.Empty, @"\\b(?:hello|hi)\\b"' in semantics
    assert '@"在吗|有人吗|你好|您好|哈喽"' in semantics


def test_legacy_general_metadata_is_inferred_for_full_and_incremental_retrieval():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    incremental = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Incremental.cs")
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    models = read("src/Bot/Knowledge/KnowledgeEngineV2.Models.cs")
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")

    assert "RecordIntentForMatching(record)" in index
    assert "RecordPredicateForMatching(record)" in index
    assert "KnowledgeEngineV2Semantics.DetectIntent" in index
    assert "KnowledgeEngineV2Semantics.DetectPredicate" in index
    semantic_text = index.split("private static string RecordSemanticText", 1)[1].split(
        "private static string InferRecordSemanticValue", 1
    )[0]
    assert "KnowledgeEngineV2Semantics.ExtractEntities(RecordSemanticText(record))" in index
    assert ".Concat(new[] { record.Answer })" not in semantic_text
    assert "InferRecordSemanticValue(record.Title, record.Aliases, record.Answer" in index
    assert "RecordIntentForMatching(record)" in incremental
    assert "RecordPredicateForMatching(record)" in incremental
    assert "RecordIntentForMatching(record)" in public
    assert "SemanticIntent" in models
    assert "SemanticPredicate" in models
    assert "SemanticEntities" in models
    assert "matches[i].SemanticIntent ?? record.Intent" in runtime


def test_knowledge_import_prompts_require_specific_intent_predicate_and_paraphrase_aliases():
    smart = read("src/Bot/Knowledge/KnowledgeV2SmartImportService.cs")
    auto = read("src/Bot/Knowledge/KnowledgeAiService.cs")
    for prompt in (smart, auto):
        assert "不能把普通问答默认标成 general/general" in prompt
        assert "aliases 至少生成3-6条自然买家问法" in prompt
        assert "renewal_policy/validity_period/delivery_status" in prompt
        assert "price_validity" in prompt
        assert "delivery_method/inventory_status" in prompt
        assert "customer_service_contact/procedure" in prompt


def test_ai_context_can_use_safe_semantic_v2_candidates_without_weakening_local_direct_send():
    models = read("src/Bot/Knowledge/KnowledgeEngineV2.Models.cs")
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")

    assert "internal List<KnowledgeV2Match> ContextMatches" in models
    assert "var aiContextCandidates = rankedMatches" in public
    assert "decision.ContextMatches = primaryContext.Concat(relatedPrerequisites)" in public
    assert "IsEligibleAiContextMatch(x, query)" in public
    assert "IsApprovedProductionMatch(match)" in public
    assert "HasCompatibleQuestionNumbers(match.Record, query)" in public
    assert "KnowledgeEngineV2Semantics.IsApplicable(match.Record, query, out reason)" in public
    assert 'match.Record.RiskLevel, "high"' in public
    assert "match.Record.RequiredContext" in public
    assert "decision.ContextMatches" in runtime
    assert "候选上下文，不保证与买家原话完全相同" in runtime
    context_filter = runtime.split("private static System.Collections.Generic.List<KnowledgeV2Match> GetContextMatches", 1)[1].split(
        "internal static bool IsContextKnowledgeCurrent", 1
    )[0]
    assert "KnowledgeEngineV2Service.IsSafeUnscopedSemanticAnswer" in context_filter
    assert "match.PredicateScore >= 0.99" in context_filter
    assert "match.IntentScore >= 0.99" in context_filter
    assert "internal static bool IsSafeUnscopedSemanticAnswer" in public
    unscoped = public.split("internal static bool IsSafeUnscopedSemanticAnswer", 1)[1].split(
        "internal static bool IsSafeStandaloneLocalDirect", 1
    )[0]
    assert "RecordEntities(record).Any(x =>" in unscoped
    assert "KnowledgeEngineV2Semantics.IsGenericReferenceSubject(x)" in unscoped
    # The direct-send threshold and authority path remain separate from AI context.
    direct = public.split("internal static bool IsEligibleProductionMatch", 1)[1].split(
        "internal static bool HasContextConflict", 1
    )[0]
    assert "IsApprovedProductionMatch(match)" in direct


def test_no_best_match_diagnostic_only_says_unapproved_candidate_when_all_ranked_rows_are_candidates():
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert "onlyUnapprovedCandidates" in public
    assert "rankedMatches.All(x => x != null && x.Record != null" in public
    assert "KnowledgeV2AuthorityPolicy.IsCandidate(x.Record)" in public
    assert "没有候选通过生产授权、数字一致性或自动适用性校验" in public


def test_ai_general_route_does_not_retrieve_weak_or_unapproved_legacy_candidates():
    router = read("src/Bot/ChromeNs/SmartReplyRouterService.cs")
    state = read("src/Bot/ChromeNs/ConversationStateService.cs")
    build = router[
        router.index("public static Task<SmartReplyPlan> BuildPlanAsync"):
        router.index("public static bool CanUseOfflineKnowledgeFallback")
    ]

    assert "Route = SmartReplyRouteKind.AiGeneral" in build
    assert "Candidates = new List<SmartKnowledgeCandidate>()" in build
    assert "ConversationStateService.Build(" in build
    assert "KnowledgeEngineV2Service.GetProductionContextRecords(seller)" in state
    assert "KnowledgeV2AuthorityPolicy.IsProductionApproved(x)" in state
    assert "BotFeatureStore.GetKnowledgeBase()" not in router

def test_all_runtime_retrieval_and_fallback_paths_are_v2_only():
    files = [
        "src/Bot/ChromeNs/SmartReplyRouterService.cs",
        "src/Bot/ChromeNs/ReplyDeduplicationService.cs",
        "src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs",
        "src/Bot/ChromeNs/ConversationStateService.cs",
        "src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs",
    ]
    for path in files:
        source = read(path)
        assert "BotFeatureStore.GetKnowledgeBase()" not in source
        assert "KnowledgeLearningService.TryFindLocalAnswer" not in source
        assert "KnowledgeMemoryEngine" not in source
    assert not (ROOT / "src/Bot/ChromeNs/KnowledgeMemoryEngine.cs").exists()
    assert not (ROOT / "src/Bot/ChromeNs/KnowledgeContextualReplyService.cs").exists()

def test_ocr_non_direct_v2_context_reaches_multimodal_and_ocr_text_fallback():
    ocr = read("src/Bot/ChromeNs/OcrFirstKnowledgeDecisionService.cs")
    vision = read("src/Bot/ChromeNs/VisionRequestService.cs")
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")

    assert "KnowledgeEngineV2RuntimeBridge.BuildContextPromptAddon(decision)" in ocr
    assert "KnowledgeV2ContextPromptAddon = contextAddon" in ocr
    assert "internal static string BuildContextPromptAddon" in runtime
    assert "localDecision != null && localDecision.Success" in vision
    assert "localDecision.KnowledgeV2ContextPromptAddon" in vision
    assert "knowledgeV2ContextAddon ?? string.Empty" in vision
    assert "TryOcrTextAiFallbackAsync(task, cancellationToken, knowledgeV2ContextAddon, localDecision)" in vision



def test_v2_ngram_recall_uses_deterministic_even_sampling_not_hashset_order():
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    incremental = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Incremental.cs")

    assert "public static List<string> RecallNgrams(string value, int n, int maxCount)" in semantics
    assert "for (var i = 0; i <= value.Length - n; i++)" in semantics
    assert "Math.Round((double)i * (ordered.Count - 1) / (maxCount - 1))" in semantics
    assert "Ngrams(exact, 2).Take(24)" not in index
    assert "Ngrams(query.Normalized, 2).Take(24)" not in index
    assert "Ngrams(exact, 2).Take(24)" not in incremental
    assert "AddRecallNgramsFromCompact(" in index
    assert "exact, 2, 24, ngramKeys, ngramSeen, ngramOrdered)" in index
    assert "RecallNgrams(query.Normalized, 2, 24)" in index
    assert "RecallNgrams(exact, 2, 24)" in incremental



def test_short_standalone_faqs_use_one_semantic_frame_for_all_intents():
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    frame = semantics[
        semantics.index("public static bool HasExplicitSemanticFrame"):
        semantics.index("public static bool HasExplicitSubject")
    ]
    assert "DetectIntent(message)" in frame
    assert "DetectPredicate(message)" in frame
    assert frame.count('"general"') >= 2

    contextual = semantics[
        semantics.index("public static bool IsContextDependent"):
        semantics.index("public static bool IsHighRisk")
    ]
    assert "HasExplicitSemanticFrame(message)" in contextual
    assert "ContextFragmentUsage.IsMatch(compact)" in contextual
    assert "K歌用" in semantics
    assert "HasImplicitContextDependency(message, memory, observationTime)" in semantics
    implicit_context = semantics.split("private static bool HasImplicitContextDependency", 1)[1].split(
        "public static bool IsContextDependent", 1
    )[0]
    assert "memory.ProductReferenceOverflow || memory.ObjectReferenceOverflow" in implicit_context
    assert "return !HasExplicitSemanticFrame(message);" in contextual
    assert "IsStandaloneGenericPriceQuestion" not in semantics
    assert "HasExplicitConcreteSubject(subjectText)" in contextual
    assert "用于|适用于" in contextual
    assert "该商品|此商品|该产品|此产品|该会员|此会员|该套餐|此套餐|该设备|此设备" in semantics
    assert "ExtractProductIds(message).Count > 0" in contextual
    assert "boundary = Regex.Match(compact" in contextual
    assert "public static bool IsContextDependent(string message, bool" not in semantics
    assert 'Regex.IsMatch(compact, @"^(?:那|然后|还)"' in contextual
    assert "hasConversationContext" not in semantics
    concrete = semantics[
        semantics.index("internal static bool HasExplicitConcreteSubject"):
        semantics.index("public static bool IsContextDependent")
    ]
    assert "GenericReferenceSubject.IsMatch(x)" in concrete
    for generic_subject in ["会员", "账号", "订单", "商品", "套餐"]:
        assert generic_subject in semantics

    # The shared frame covers every currently recognized intent family, not just
    # the price intent that exposed the original Working Memory regression.
    for intent in [
        '"after_sale"', '"payment_method"', '"price"', '"time"', '"how_to"',
        '"troubleshoot"', '"requirements"', '"purchase"', '"capability"'
    ]:
        assert intent in semantics
    for predicate in [
        '"purchase_channel"', '"payment_method"', '"price"', '"account_binding"',
        '"activation_method"', '"refund_policy"', '"time"', '"troubleshooting"',
        '"membership_type"', '"feature_support"', '"device_support"', '"requirements"'
    ]:
        assert predicate in semantics
    for matcher in ["PaymentMethodQuestion", "PurchaseQuestion", "TimeQuestion", "TroubleshootingQuestion"]:
        assert matcher in semantics
    for phrase in ["金额", "有效期", "期限", "会员类型", "会员权益", "售后", "什么型号", "绑定失败", "充值失败"]:
        assert phrase in semantics


def test_context_rewrite_and_direct_safety_share_semantic_independence_for_all_intents():
    router = read("src/Bot/ChromeNs/SmartReplyRouterService.cs")
    assert "KnowledgeEngineV2Semantics.IsContextDependent(question)" in router
    assert "turns != null && turns.Count > 0" not in router
    assert "ContextCues.Any" not in router

    state = read("src/Bot/ChromeNs/ConversationStateService.cs")
    assert "KnowledgeEngineV2Semantics.IsContextDependent(original)" in state
    assert "turns != null && turns.Count > 0" not in state
    assert "contextDependencyScore < 0.30" in state
    rewrite = state[state.index("public static ContextualQueryResolution Resolve"):
                    state.index("private static bool SameMeaning")]
    assert "hasStoredContext" in rewrite and "hasTurnContext" in rewrite
    assert rewrite.index("if (!hasStoredContext && !hasTurnContext)") < rewrite.index("var pieces = new List<string>()")
    assert "不伪造上下文" in rewrite

    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    contextual_route = runtime[
        runtime.index("var retrievalQuestion = currentQuestion"):
        runtime.index("var commerceAuthority = CommerceReplyAuthorityService.Evaluate")
    ]
    assert "SmartReplyRouterService.BuildPlanAsync(" in contextual_route
    assert "IsStandaloneGenericPriceQuestion" not in contextual_route

    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert "HasExplicitSemanticFrame(buyerAuthoredMessage)" in service
    assert "query.Intent = KnowledgeEngineV2Semantics.DetectIntent(buyerAuthoredMessage)" in service
    assert "query.Predicate = KnowledgeEngineV2Semantics.DetectPredicate(buyerAuthoredMessage)" in service
    assert "query.UserOriginal = buyerAuthoredMessage ?? string.Empty;" in service
    assert "HasImplicitResolvedContextDependency(buyerAuthoredMessage, query)" in service
    assert "decision.ContextDependent = query.ContextDependent;" in service
    assert "private static bool HasImplicitResolvedContextDependency" in service
    assert "IsContextDependent(buyerMessage, true)" not in service
    gate = service[
        service.index("private static bool IsSafeStandaloneLocalDirect"):
        service.index("private static bool IsSafeCuratedImageFollowUp")
    ]
    for token in [
        "HasExplicitSemanticFrame", "HasExplicitConcreteSubject", "HasResolvedContextScope",
        "IsSafeUnscopedSemanticAnswer", "query.WorkingMemoryReason", "originalEntities",
        "originalObjects", "query.ProductEvidenceConflict",
        "query.ObjectEvidenceConflict", "query.RecallBudgetAmbiguous",
        "record.ProductIds", "record.Conditions", "record.Exclusions",
        "record.RequiredContext", "record.EvidenceOrderRefs",
        "record.EvidenceImageKnowledgeIds", "record.EvidenceImageMessageRefs",
        "record.Status", "record.RiskLevel", "KnowledgeV2AuthorityPolicy.IsProductionApproved(record)"
    ]:
        assert token in gate
    # Resolved context-dependent follow-ups are allowed only after explicit semantic
    # frame and inherited product/object scope checks; no unconditional early reject.
    assert "if (query.ContextDependent) return false;" not in gate
    assert "var dependsOnConversation = query.ContextDependent" in gate
    assert "|| KnowledgeEngineV2Semantics.IsContextDependent(buyerMessage);" in gate
    assert "if (!HasResolvedContextScope(query))" in gate
    assert "处理进度|订单进度|处理好了吗|处理完成了吗|补差价|人工核对|首充|之前充值过|历史充值" in gate
    assert "IsSafeGenericPriceNavigationAnswer" not in service
    assert "IsStandaloneGenericPriceQuestion" not in service
    assert "queryPredicate == \"price\"" in gate

    safety_reason = service.split("private static string GetDirectReplySafetyGateReason", 1)[1].split(
        "private static bool IsSafeCuratedImageFollowUp", 1
    )[0]
    assert "var dependsOnConversation = query.ContextDependent" in safety_reason
    assert "if (!HasResolvedContextScope(query))" in safety_reason
    assert "处理进度|订单进度|处理好了吗|处理完成了吗|补差价|人工核对|首充|之前充值过|历史充值" in safety_reason
    assert 'if (query.ContextDependent) return "检索问题仍包含未解析的上下文指代' not in safety_reason


def test_verified_learning_accepts_short_standalone_procedures_but_blocks_volatile_facts():
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    learning = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")

    assert "question.Length < 4 || question.Length > 400" in repository
    assert "answer.Length < 2 || answer.Length > 1200" in repository
    assert "支付方式|付款方式" in semantics
    assert 'category = "usage_guide";' in learning
    assert 'ContainsVolatileCommerceFact(question + " " + answer)' in learning
    assert "支付成功|付款成功|充值成功|支付状态|付款状态|充值状态" in repository
    assert "支付成功|付款成功|充值成功|支付状态|付款状态|充值状态" in learning



def test_v2_startup_has_no_memory_v1_wrapper_or_reflection_patch():
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    app = read("src/Bot/App.xaml.cs")
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")

    assert not (ROOT / "src/Bot/ChromeNs/KnowledgeMemoryEngine.cs").exists()
    assert not (ROOT / "src/Bot/Knowledge/KnowledgeMemoryEngineUi.cs").exists()
    assert "KnowledgeMemoryRuntimeBridge" not in runtime
    assert "KnowledgeMemoryEngine" not in app
    assert "MemoryHandlerWrapper" not in pipeline
    assert "V2HandlerWrapper" not in runtime

def test_conversation_entities_only_use_production_approved_v2_records():
    state = read("src/Bot/ChromeNs/ConversationStateService.cs")
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")

    entity = state[
        state.index("private static List<string> ExtractKnownEntities"):
        state.index("private static IEnumerable<string> CandidateEntityTerms")
    ]
    assert "KnowledgeEngineV2Service.GetProductionContextRecords(seller)" in entity
    assert "KnowledgeV2AuthorityPolicy.IsProductionApproved(x)" in entity
    assert "BotFeatureStore.GetKnowledgeBase()" not in entity
    assert "KnowledgeMemoryEngine" not in state
    assert "public static bool IsProductionApproved(KnowledgeV2Record record)" in bridge

def test_existing_v2_learning_candidates_are_normalized_without_disabling_v2_editor_state():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    helper = repository[
        repository.index("private static void EnsureV2CandidateStatesNormalized"):
        repository.index("private static KnowledgeV2Record CloneAndNormalize")
    ]

    assert "candidateRecords" in helper or "candidatesToNormalize" in helper or "recordsToNormalize" in helper
    assert "KnowledgeV2AuthorityPolicy.IsCandidate(record)" in helper
    assert 'record.Status = "candidate";' in helper
    assert "state.Db.SaveRecordsInTransaction(" in helper

def test_v2_authority_uses_v2_source_types_not_legacy_ai_flags():
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    importer = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")

    assert "IsUnapprovedLegacyLearningEntry" not in bridge
    assert "FromLegacy" not in semantics
    assert "KnowledgeBaseEntry" not in importer
    assert "chat_history_unverified_candidate" not in importer
    assert "result.Rejected++" in importer
    assert "ai_auto_learned_human_evidence" in importer

def test_manual_and_ai_auto_published_v2_provenance_are_distinct():
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")
    explicit = bridge[
        bridge.index("public static bool IsExplicitHumanConfirmationSource"):
        bridge.index("public static bool IsAutoPublishedHumanEvidenceSource")
    ]
    automatic = bridge[
        bridge.index("public static bool IsAutoPublishedHumanEvidenceSource"):
        bridge.index("private static bool IsTrustedProductionSource")
    ]

    assert "manual_reviewed_direct" in explicit
    assert "human_evidence_auto_reviewed" in explicit
    assert "ai_auto_learned_human_evidence" not in explicit
    assert "ai_auto_learned_human_evidence" in automatic
    assert "human_evidence_auto_learned" in automatic

def test_unverified_history_is_skipped_and_verified_history_is_published_without_approval():
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")
    importer = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")
    candidate = bridge[
        bridge.index("public static bool IsCandidate(KnowledgeV2Record record)"):
        bridge.index("public static bool IsProductionApproved")
    ]

    assert "IsTrustedProductionSource(record.SourceType)" not in candidate
    assert 'string.Equals(record.Status, "candidate"' in candidate
    assert 'string.Equals(record.Type, "learning_candidate"' in candidate
    assert "ai_auto_learned_human_evidence" in bridge
    assert "chat_history_unverified_candidate" not in importer
    assert "var autoPublish = evidenceValid && !risk && !modelCandidate" in importer
    assert "confidence >= 0.90" in importer
    assert "authority >= 0.90" in importer
    assert "if (!autoPublish)" in importer
    assert "result.Rejected++" in importer
    assert 'record.SourceType = "ai_auto_learned_human_evidence";' in importer
    assert "record.Enabled = true;" in importer
    assert 'record.Status = "active";' in importer

def test_old_ai_source_records_are_normalized_to_candidate_status_without_disabling_them():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    helper = repository[
        repository.index("private static void EnsureV2CandidateStatesNormalized"):
        repository.index("private static KnowledgeV2Record CloneAndNormalize")
    ]
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")

    assert "KnowledgeV2AuthorityPolicy.IsCandidate(record)" in helper
    assert '!string.Equals(record.Type, "learning_candidate"' in helper
    assert 'record.Type = "learning_candidate";' in helper
    assert 'record.Status = "candidate";' in helper
    assert "if (!record.Enabled" not in helper
    assert "record.Enabled = false" not in helper
    assert "public static bool IsCandidate(KnowledgeV2Record record)" in bridge

def test_current_image_product_id_is_not_dropped_by_the_ten_entity_retrieval_bound():
    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    internal = service[
        service.index("private static KnowledgeV2Decision ResolveInternal"):
        service.index("internal static bool IsEligibleProductionMatch")
    ]

    assert "if (!buyerMessageHasProductId && evidenceHasProductId)" in internal
    assert "var evidenceProductIds = evidenceEntities" in internal
    assert "var evidenceNonProductEntities = evidenceEntities" in internal
    assert "var queryEntities = (query.Entities ?? new List<string>())" in internal
    assert "query.Entities = evidenceProductIds" in internal
    assert internal.index("evidenceProductIds") < internal.index(".Concat(evidenceNonProductEntities)")
    assert ".Concat(queryEntities)" in internal
    assert ".Take(10)" in internal

def test_v2_direct_send_rechecks_shop_scoped_relevance_at_last_mile():
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    method = runtime[
        runtime.index("internal static async Task<KnowledgeV2RuntimeResult> TryHandleWithContextAsync"):
        runtime.index("internal static string BuildContextPromptAddon")
    ]

    assert "burst.ShopKey" in method
    assert "Func<bool> preSendGuard = () =>" in method
    assert "lease.CancellationToken.IsCancellationRequested" in method
    assert "Params.Robot.CanUseRobotReal" in method
    assert "Params.Robot.GetIsAutoReply()" in method
    assert "ParallelReplyRelevanceGate.ShouldSend(" in method
    assert "SendTextWithRetryAsync(" in method
    assert "KnowledgeMemoryEngine" not in runtime

def test_recent_turns_can_resolve_exact_shop_scope_without_treating_shop_key_as_question_text():
    context = read("src/Bot/ChromeNs/ConversationContextStore.cs")
    method = context[
        context.index("public static List<ConversationContextTurn> GetRecentTurns"):
        context.index("public static List<ConversationMirrorSnapshot> GetMirrorConversationSnapshots")
    ]
    key = context[
        context.index("private static string Key("):
        context.index("private static ShopContext ResolveShop(")
    ]

    assert "int maxTurns,\n            string shopKey = null" in method
    assert "Key(seller, buyer, shopKey)" in method
    assert "ScopeKey(seller, shopKey)" in key
    assert "ResolveShop(seller, shopKey)" in key
    assert '"unresolved:" + Guid.NewGuid().ToString("N")' in key


def test_relevance_order_and_recharge_queries_use_explicit_shop_scoped_timelines():
    streaming = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    order = read("src/Bot/ChromeNs/OrderGuidanceDeliveryGuard.cs")
    recharge = read("src/Bot/ChromeNs/RechargeStatusAutoQueryService.cs")
    gate = streaming[
        streaming.index("class ParallelReplyRelevanceGate"):
        streaming.index("internal static class ShopScopedReplyCircuitBreaker")
    ]

    assert "GetRecentTurns(seller, buyer, string.Empty, 24, shopKey)" in gate
    assert "GetRecentTurns(seller, buyer, string.Empty, 24, shopKey)" in order
    assert "GetRecentTurns(seller, buyer, currentQuestion, 24, shopKey)" in recharge



def test_legacy_fuzzy_local_answer_cannot_bypass_the_v2_runtime():
    learning = read("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")

    assert "TryFindLocalAnswer" not in learning
    runtime_call = pipeline.index("KnowledgeEngineV2RuntimeBridge.TryHandleWithContextAsync(qn, lease)")
    ai_call = pipeline.index("StreamingBuyerAnswerService.GetAnswerAsync(")
    assert runtime_call < ai_call
    assert "knowledgeV2Result.ContextPromptAddon" in pipeline
    assert "knowledgeV2Result.OfflineFallbackDecision" in pipeline
    assert "BotFeatureStore.GetKnowledgeBase()" not in learning

def test_removed_legacy_local_answer_has_no_unscoped_fallback():
    learning = read("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    method = runtime[
        runtime.index("internal static async Task<KnowledgeV2RuntimeResult> TryHandleWithContextAsync"):
        runtime.index("internal static string BuildContextPromptAddon")
    ]

    assert "TryFindLocalAnswer" not in learning
    assert "shopScope == null" in method
    assert "shopScope.ShopKey, burst.ShopKey, StringComparison.Ordinal" in method
    assert "return KnowledgeV2RuntimeResult.Continue();" in method
    assert "BotFeatureStore.GetKnowledgeBase()" not in runtime

def test_smart_reply_router_uses_v2_conversation_state_without_legacy_retrieval():
    smart = read("src/Bot/ChromeNs/SmartReplyRouterService.cs")
    state = read("src/Bot/ChromeNs/ConversationStateService.cs")
    build = smart[
        smart.index("public static Task<SmartReplyPlan> BuildPlanAsync"):
        smart.index("public static bool CanUseOfflineKnowledgeFallback")
    ]

    assert "ConversationStateService.Build(" in build
    assert "ContextualQueryRewriteService.Resolve(" in build
    assert "Candidates = new List<SmartKnowledgeCandidate>()" in build
    assert "CanUseLegacyKnowledgeAuthority" not in smart
    assert "RetrieveCandidates" not in smart
    assert "KnowledgeEngineV2Service.GetProductionContextRecords(seller)" in state
    assert "KnowledgeV2AuthorityPolicy.IsProductionApproved(x)" in state
    assert "BotFeatureStore.GetKnowledgeBase()" not in smart

def test_v2_runtime_yields_to_silence_and_manual_rules_before_local_knowledge():
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    method = runtime[
        runtime.index("internal static async Task<KnowledgeV2RuntimeResult> TryHandleWithContextAsync"):
        runtime.index("internal static string BuildContextPromptAddon")
    ]

    resolve = method.index("KnowledgeEngineV2Service.Resolve(")
    assert method.index("ReceptionFlowPolicy.TryChooseSilence") < resolve
    assert method.index("BotFeatureStore.EvaluateAutoReplyRule(originalBuyerMessage)") < resolve
    assert "return KnowledgeV2RuntimeResult.Continue();" in method


def test_ai_failure_fallback_uses_only_a_freshly_revalidated_v2_record():
    source = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    fallback = source[
        source.index("private static string TryResolveV2OfflineFallback"):
        source.index("private static bool IsRetryableStreamError")
    ]

    assert "KnowledgeEngineV2Service.Resolve(seller, buyer, v2Question)" in fallback
    assert "KnowledgeV2AuthorityPolicy.IsProductionApproved" in fallback
    assert "KnowledgeEngineV2Repository.LoadCommittedRecord(seller, latestMatch.Record.Id)" in fallback
    assert "KnowledgeV2AuthorityPolicy.IsProductionApproved(persisted)" in fallback
    assert "persisted.Answer, latest.Answer, StringComparison.Ordinal" in fallback
    assert "latestMatch.Record.Id, priorMatch.Record.Id, StringComparison.Ordinal" in fallback
    assert "ConversationContextStore.IsWithdrawnAnswer(seller, buyer, answer)" in fallback
    assert "ShopReceptionPolicy.IsQuarantined" not in fallback
    assert "BotFeatureStore.GetKnowledgeBase()" not in fallback

def test_approved_v2_context_reaches_pre_send_validation_and_one_time_regeneration():
    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    dedup = read("src/Bot/ChromeNs/ReplyDeduplicationService.cs")
    validator = read("src/Bot/ChromeNs/PreSendAnswerValidator.cs")

    assert "knowledgeV2Result == null ? null : knowledgeV2Result.ContextPromptAddon" in pipeline
    assert "string approvedV2ContextEvidence = null" in dedup
    assert "PreSendAnswerValidator.Validate(" in dedup
    assert "approvedV2ContextEvidence" in dedup
    assert "RegenerateInvalidAnswer(" in dedup
    assert "BuildAuthoritativeEvidence(state, approvedV2ContextEvidence)" in validator
    assert "HasKnowledgeContradiction(answer, approvedV2ContextEvidence)" in validator

def test_image_v2_approved_evidence_reaches_pre_send_validation_and_direct_answers_keep_fastpath():
    ocr = read("src/Bot/ChromeNs/OcrFirstKnowledgeDecisionService.cs")
    vision = read("src/Bot/ChromeNs/VisionRequestService.cs")
    pipeline = read("src/Bot/ChromeNs/VisionWithdrawalAwarePipeline.cs")
    qn = read("src/Bot/ChromeNs/QN.cs")

    assert "var approvedV2KnowledgeEvidence = KnowledgeEngineV2RuntimeBridge.BuildContextPromptAddon(decision)" in ocr
    assert "ApprovedV2KnowledgeEvidence = approvedV2KnowledgeEvidence" in ocr
    assert "IsKnowledgeV2DirectAnswer = true" in ocr
    assert "public string ApprovedV2KnowledgeEvidence { get; set; }" in vision
    assert "public bool IsKnowledgeV2DirectAnswer { get; set; }" in vision
    assert "result.ApprovedV2KnowledgeEvidence = localDecision.ApprovedV2KnowledgeEvidence" in vision
    assert "result.ApprovedV2KnowledgeEvidence" in pipeline
    assert "result.IsKnowledgeV2DirectAnswer" in pipeline
    assert "result.ApprovedV2KnowledgeEvidence" in qn


def test_image_route_honors_silence_and_manual_rules_before_ocr_or_vision_knowledge():
    pipeline = read("src/Bot/ChromeNs/VisionWithdrawalAwarePipeline.cs")
    method = pipeline[
        pipeline.index("private static async Task ProcessVisionAsync"):
        pipeline.index("private static void ApplyOcrTextToQuestionCard")
    ]

    vision = method.index("Vision.ExecuteAsync(task, CancellationToken.None)")
    assert method.index("ReceptionFlowPolicy.TryChooseSilence") < vision
    assert method.index("BotFeatureStore.EvaluateAutoReplyRule(policyQuestion)") < vision
    assert "StreamingBuyerAnswerService.GetAnswerAsync(" in method



def test_v2_direct_reply_uses_shop_outgoing_guard_before_ready_and_at_transport():
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    method = runtime[
        runtime.index("internal static async Task<KnowledgeV2RuntimeResult> TryHandleWithContextAsync"):
        runtime.index("internal static string BuildContextPromptAddon")
    ]

    first_guard = method.index("ShopReceptionPolicy.BlockOutgoing(")
    assert first_guard < method.index("lease.MarkReady(")
    assert "out outgoingPolicyReason, burst.ShopKey, false" in method
    pre_send = method[
        method.index("Func<bool> preSendGuard = () =>"):
        method.index("bool sendOk;")
    ]
    assert "ShopReceptionPolicy.BlockOutgoing(" in pre_send
    assert "outgoingPolicySuppressed = true" in pre_send
    assert "knowledge_v2_business_guard_suppressed" in method



def test_v2_direct_reply_runs_transcript_sanitizer_and_store_output_policy_before_send():
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    method = runtime[
        runtime.index("internal static async Task<KnowledgeV2RuntimeResult> TryHandleWithContextAsync"):
        runtime.index("internal static string BuildContextPromptAddon")
    ]

    sanitize = method.index("ReplyTranscriptSanitizer.Sanitize(decision.Answer)")
    output_policy = method.index("BotFeatureStore.ApplyOutputPolicy(answer)")
    suffix = method.index("BotMessageSuffixService.Apply(burst.SellerNick, answer)")
    dedup = method.index("ReplyDeduplicationService.EnsureDistinct(")
    assert sanitize < output_policy < suffix < dedup
    assert "knowledge_v2_output_policy_empty" in method



def test_prompt_addon_contains_style_and_safety_only_not_legacy_knowledge():
    options = read("src/Bot/Options/CtlRobotOptions.xaml.cs")
    method = options[
        options.index("public static string BuildPromptAddon(string question)"):
        options.index("public static string ApplyOutputPolicy")
    ]

    assert "知识检索由 Knowledge V2 独立负责" in method
    assert "不读取旧知识库" in method
    assert "GetKnowledgeBase" not in method
    assert "knowledgeV2Result == null ? string.Empty : knowledgeV2Result.ContextPromptAddon" in read(
        "src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs"
    )

def test_streaming_and_legacy_openai_prompt_paths_do_not_inject_v1_knowledge():
    streaming = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    openai = read("src/Bot/ChromeNs/MyOpenAI.cs")
    options = read("src/Bot/Options/CtlRobotOptions.xaml.cs")

    assert "BuildPromptAddon(" in streaming
    assert "BuildPromptAddon(" in openai
    assert "知识检索由 Knowledge V2 独立负责" in options
    assert "不读取旧知识库" in options
    assert "BotFeatureStore.GetKnowledgeBase()" not in streaming
    assert "BotFeatureStore.GetKnowledgeBase()" not in openai

def test_default_prompt_addon_fails_closed_without_legacy_knowledge_store():
    options = read("src/Bot/Options/CtlRobotOptions.xaml.cs")
    default_overload = options[
        options.index("public static string BuildPromptAddon(string question)"):
        options.index("public static void ApplyOutputPolicy") if "public static void ApplyOutputPolicy" in options
        else options.index("public static string ApplyOutputPolicy")
    ]

    assert "店铺回复策略" in default_overload
    assert "不读取旧知识库" in default_overload
    assert "GetKnowledgeBase" not in default_overload



def test_exact_aliases_survive_broad_recall_budget_for_conflict_detection():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    recall = index.split("private static HashSet<int> Recall", 1)[1].split("private static KnowledgeV2Match Score", 1)[0]
    assert "var exactReserve = exactQuestionPriority ? 96 : 48;" in recall
    assert "var exactIds = new HashSet<int>(applicableExact.Take(exactReserve))" in recall
    assert "result.Where(i => !applicableExactIds.Contains(i))" in recall
    assert "var broadCount = Math.Min(ordered.Count, 96 - exactIds.Count)" in recall
    assert ".Take(96 - exactIds.Count - broadCount)" in recall
    assert "new HashSet<int>(exactIds)" in recall
    assert "selected.UnionWith(ordered.Take(broadCount))" in recall
    assert "HasPrunedMeaningfulConflict(" in recall
    assert "var omittedExact = applicableExact.Where(i => !exactIds.Contains(i)).ToList()" in recall
    assert "snapshot, exactIds, omittedExact" in recall
    assert "ordered.Skip(broadCount).Concat(omittedExact)" in recall
    assert "var conflictAnchors = exactQuestionPriority && exactIds.Count > 0 ? exactIds : selected;" in recall
    assert "seller, snapshot, conflictAnchors, overflow, query" in recall
    assert "HasPrunedQueryRelevantConflict(" in recall
    assert "private static bool HasPrunedMeaningfulConflict" in index
    assert "private static bool HasPrunedQueryRelevantConflict" in index
    assert "IsMeaningfulConflictPair(snapshot.Records[retainedId], pruned)" in index
    meaningful = index.split("private static bool HasPrunedMeaningfulConflict", 1)[1].split(
        "private static bool HasPrunedQueryRelevantConflict", 1
    )[0]
    assert "retainedAnswersByPredicate" in meaningful
    assert "retainedAnswers.Count == 1 && retainedAnswers.Contains(pruned.Answer ?? string.Empty)" in meaningful
    assert meaningful.index("retainedAnswersByPredicate") < meaningful.index("var byFactKey")
    assert meaningful.index("retainedAnswers.Count == 1") < meaningful.index("var possibleConflicts")
    relevant = index.split("private static bool HasPrunedQueryRelevantConflict", 1)[1].split(
        "private static void AddConflictIndexEntry", 1
    )[0]
    assert "retainedAnswersByPredicate" in relevant
    assert "retainedAnswers.Count == 1 && retainedAnswers.Contains(pruned.Answer ?? string.Empty)" in relevant
    assert relevant.index("retainedAnswers.Count == 1") < relevant.index("var possibleConflicts")
    assert "IsQueryRelevantConflictRecord(seller, snapshot.Records[id], query, 0.78)" in relevant
    assert "IsQueryRelevantConflictRecord(seller, pruned, query, 0.74)" in relevant
    assert relevant.index("IsMeaningfulConflictPair(") < relevant.index("IsQueryRelevantConflictRecord(seller, pruned, query, 0.74)")
    assert "TextSimilarity(query.Original, alias) >= 0.90" not in recall


def test_context_entity_extraction_reuses_production_snapshot_not_full_database():
    source = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    method = source.split("internal static IEnumerable<KnowledgeV2Record> GetProductionContextRecords", 1)[1].split("public static List<KnowledgeV2Record> GetRecords", 1)[0]
    assert "GetSnapshot(seller).Records" in method
    assert "KnowledgeV2AuthorityPolicy.IsProductionApproved" in method
    assert "ShopReceptionPolicy.IsQuarantined" in method
    assert "KnowledgeEngineV2Repository.LoadAll" not in method


def test_ai_outage_rechecks_the_actual_selected_match_not_the_top_ranked_row():
    source = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    assert "var priorMatch = approvedDecision.SelectedMatch;" in source
    assert "var latestMatch = latest.SelectedMatch;" in source
    assert "KnowledgeEngineV2RuntimeBridge.IsSelectedKnowledgeCurrent(seller, shopKey, latest)" in source

def test_conflicting_knowledge_is_not_equivalent_by_text_similarity_alone():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    equivalent = index.split("private static bool AnswersEquivalent(", 1)[1].split("private static double EntitySimilarity", 1)[0]
    assert "!HasAnswerPolarityConflict(left, right)" in equivalent
    assert "SameAnswerNumbers(left, right)" in equivalent
    assert "NumericTokens(left).SequenceEqual(NumericTokens(right), StringComparer.Ordinal)" in equivalent
    assert "if (exactQuestion) return true;" in index
    exact_question = index.split("private static bool ExactQuestionMatches(", 1)[1].split("private static", 1)[0]
    assert "HasExplicitSemanticFrame(left)" in exact_question
    assert "HasExplicitSemanticFrame(right)" in exact_question
    assert "allProductionMatches.Any(x => !ReferenceEquals(x, best) && HasConflict(best, x, query))" in public
    assert "if (!AnswersEquivalent(best.Record.Answer, candidate.Record.Answer)) return false;" in public
    assert "HasSafeResolvedScopeForSimilarDirect(query)" in public
    assert "private static bool HasSafeResolvedScopeForSimilarDirect" in public

def test_zero_confidence_and_authority_are_never_promoted_by_normalization_or_exact_match():
    models = read("src/Bot/Knowledge/KnowledgeEngineV2.Models.cs")
    repo = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")
    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    resolve = models.split("public static double Resolve(KnowledgeV2Record record, double stored)", 1)[1].split("public static double Estimate", 1)[0]
    assert "return Clamp(stored);" in resolve and "return Estimate(record)" not in resolve
    assert "record.Authority = Clamp(record.Authority);" in repo
    assert "record.Confidence = Clamp(record.Confidence);" in repo
    assert "record.Authority > 0" in bridge and "record.Confidence > 0" in bridge
    assert "&& best.ConfidenceScore >= minConfidence" in service
    assert "var manualExactMatches = allProductionMatches" in service

def test_context_and_conditional_advice_share_production_applicability_and_numeric_guards():
    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    conditional = read("src/Bot/ChromeNs/ConditionalBusinessAdviceService.cs")
    assert "KnowledgeEngineV2Semantics.IsApplicable(match.Record, query, out reason)" in service
    assert "IsEligibleProductionMatch(match, query)" in service
    assert 'match.Record.RiskLevel, "critical"' in service
    assert "Any(ConditionalBusinessAdviceService.IsEvidenceRequirement)" in service
    assert "IsEligibleContextMatch(match, decision.Query)" in runtime
    assert "IsEligibleProductionMatch(match, decision.Query)" in conditional
    assert "record.ProductIds" in runtime


def test_cross_scope_governance_indexes_only_overlapping_products():
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert "var productIndex = new Dictionary<string, Dictionary<Tuple<string, int>, List<int>>>" in public
    assert "products[i].Select(product => productIndex[product])" in public
    assert "ProductScopesOverlap(left, right)" in public
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    assert "private sealed class ScopeExpressionParser" in semantics
    assert "inner.HasValue ? (bool?)!inner.Value : null" in semantics
    assert "return requireAffirmative ? value == true : value != false" in semantics


def test_dense_governance_budget_is_explicit_and_cannot_resolve_partial_review():
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert "var exactBudget = 12000" in public
    assert "var scopedBudget = 100000" in public
    assert "ReviewIncomplete = true" in public
    assert "if (conflicting.Contains(left[0])) continue;" in public
    assert "bucket.Value.BinarySearch(i + 1)" in public
    assert "conflict != null && conflict.RequiresScopeReview" in public
    model = read("src/Bot/Knowledge/KnowledgeEngineV2.Models.cs")
    assert "ReviewIncomplete" in model and "检测预算已达上限" in model
    web = read("services/api-control-plane/static/bot-web-v2-operations.js")
    assert "x.ReviewIncomplete?" in web
    assert 'x.RequiresScopeReview?(x.AtomicIndexKey?' in web
    assert '"atomic_conflict_preview"' in web
    assert 'data.CanBatch?' in web


def test_product_scoped_recall_prunes_common_postings_and_preserves_unscoped_knowledge():
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    incremental = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Incremental.cs")
    assert "UnscopedProductRecords" in public
    assert "BuildProductScopeCandidates(snapshot, query)" in index
    assert "AddFromIndexScoped(snapshot.Predicate" in index
    assert "AddFromIndexScoped(snapshot.Intent" in index
    assert "IntersectCandidates(indexedExact, productScope)" in index
    assert "productScope.Count <= ids.Count ? productScope : ids" in index
    assert "snapshot.UnscopedProductRecords" in index
    assert "UnscopedProductRecords = source.UnscopedProductRecords" in incremental
    assert "UnscopedProductRecordsIndexMask" in incremental
    assert "UpdateUnscopedProductIndex(snapshot, previous, replacement, ordinal)" in incremental
    assert "AddUnscopedProductRecord(snapshot, id)" in incremental
    assert "RemoveUnscopedProductRecord(snapshot, id)" in incremental


def test_numeric_condition_and_claim_relation_guards():
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    assert "TryEvaluateNumericCondition" in semantics
    assert "observed.Count != 1" in semantics
    assert "TryEvaluateNumericFactCondition" in semantics
    assert "subjectFacts.Count > 0" in semantics
    assert "!IsProductScopedConversationFact(fact.Subject, fact.Predicate)" in semantics
    assert "requestedProducts.Count == 0" in semantics
    assert "requestedProducts.Count == 0 && !query.ProductEvidenceConflict" in semantics
    assert "originalAtom" in semantics
    assert "fact.NumericValue" in semantics
    assert "matchingFacts.Any(x => x.IsConflicted || !x.NumericValue.HasValue" in semantics
    assert '!string.Equals(x.Unit ?? string.Empty, unit, StringComparison.OrdinalIgnoreCase)' in semantics
    assert "scopeSensitiveNumeric && requestedProducts.Count > 1" in semantics
    assert "numericUnits.Count > 1" in semantics
    assert "UncertainCondition" in semantics
    assert "EvaluateConditionAtom(query, term)" in semantics
    validator = read("src/Bot/ChromeNs/PreSendAnswerValidator.cs")
    assert "SameNumericClaim(candidate, clause, number)" in validator
    assert "NumericRelation(source, candidate) == relation" in validator
    assert '"range-to:"' in validator
    assert "NormalizeNumericClaim" in validator


def test_legacy_product_variant_predicate_is_cached_and_regex_is_lexically_gated():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    semantics = read("src/Bot/Knowledge/KnowledgeEngineV2.Semantics.cs")
    assert "ConditionalWeakTable<KnowledgeV2Record, RecordPredicateCacheEntry>" in index
    assert "RecordPredicateCache.GetValue(record, ComputeRecordPredicateForMatching).Value" in index
    compute = index.split("private static RecordPredicateCacheEntry ComputeRecordPredicateForMatching", 1)[1].split(
        "private static IEnumerable<string> RecordEntities", 1
    )[0]
    assert 'string.Equals(stored, "device_support"' in compute
    assert "IsProductVariantQuestion(record.Title)" in compute
    assert "HasProductVariantToken(value) && ProductVariantQuestion.IsMatch(value)" in semantics


def test_conflict_detection_short_circuits_identical_answers_before_product_scope_normalization():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    pair = index.split("private static bool IsMeaningfulConflictPair", 1)[1].split(
        "internal static bool AnswerFactsCompatible", 1
    )[0]
    assert "string.Equals(left.Answer, right.Answer, StringComparison.Ordinal)" in pair
    assert pair.index("string.Equals(left.Answer, right.Answer, StringComparison.Ordinal)") < pair.index(
        "KnowledgeEngineV2Semantics.ProductScopesOverlap(left, right)"
    )
    # Keep the semantic contradiction checks after the fast path.
    assert "AnswersEquivalent(left.Answer, right.Answer)" in pair
    assert "if (exactQuestion) return true;" in pair


def test_safe_direct_matching_uses_current_buyer_text_and_human_confirmed_provenance():
    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    selection = service[
        service.index("var manualSimilar ="):
        service.index("var best = manualExact")
    ]
    assert "IsStrongExplicitHumanConfirmationSimilarMatch(x, query)" in selection

    helper = service[
        service.index("private static bool IsStrongExplicitHumanConfirmationSimilarMatch"):
        service.index("private static bool IsStrongAutoPublishedHumanEvidenceSimilarMatch")
    ]
    assert "KnowledgeV2AuthorityPolicy.IsExplicitHumanConfirmationSource(sourceType)" in helper
    assert "match.Score < 0.84" in helper
    assert "match.AliasScore < 0.55" in helper
    assert "match.PredicateScore < 0.99" in helper
    assert "match.IntentScore < 0.99" in helper
    assert "match.ConfidenceScore < 0.82" in helper
    assert "HasSafeResolvedScopeForSimilarDirect(query)" in helper

    direct = service[
        service.index("private static bool IsSafeStandaloneLocalDirect"):
        service.index("private static bool HasResolvedContextScope")
    ]
    assert "GetBuyerAuthoredQuestion(query, message)" in direct
    assert "var compact = KnowledgeEngineV2Semantics.Compact(buyerMessage);" in direct
    assert "IsSafeUnscopedSemanticAnswer(query, buyerMessage, record)" in direct

    safety_reason = service[
        service.index("private static string GetDirectReplySafetyGateReason"):
        service.index("private static bool IsSafeCuratedImageFollowUp")
    ]
    assert "GetBuyerAuthoredMessage(query, message)" in safety_reason
    assert "var compact = KnowledgeEngineV2Semantics.Compact(buyerMessage);" in safety_reason
    assert "KnowledgeEngineV2Semantics.IsHighRisk(\n                    GetBuyerAuthoredMessage(query, message))" in service

def test_context_expansion_preserves_the_exact_alias_from_the_current_buyer_message():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    recall = index.split("private static HashSet<int> Recall", 1)[1].split(
        "private static bool HasPrunedMeaningfulConflict", 1
    )[0]
    assert "GetBuyerAuthoredQuestion(query, query.Original)" in recall
    assert "HasExplicitSemanticFrame(buyerOriginal)" in recall
    assert "snapshot.Exact.TryGetValue(buyerExactKey, out indexedExact)" in recall
    assert "var conflictAnchors = exactQuestionPriority && exactIds.Count > 0 ? exactIds : selected;" in recall
    assert "seller, snapshot, conflictAnchors, overflow, query" in recall

    alias_score = index.split("private static double CalculateAliasSimilarity", 1)[1].split(
        "private static bool IsQuestionLikeBuyerText", 1
    )[0]
    assert "var aliasQuestion = buyerOriginal.Length > 0" in alias_score
    assert "HasExplicitSemanticFrame(buyerOriginal)" in alias_score
    assert "TextSimilarity(aliasQuestion, x)" in alias_score
    assert "alias = Math.Min(alias, 0.90)" in alias_score
    score = index.split("private static KnowledgeV2Match Score", 1)[1].split(
        "private static double PreliminaryScore", 1
    )[0]
    assert "CalculateAliasSimilarity(record, query)" in score


def test_handoff_messages_are_not_saved_as_semantic_continuation_anchors():
    coordinator = read("src/Bot/ChromeNs/BuyerMessageBurstCoordinator.cs")
    remember = coordinator.split("private void RememberRecentBuyerText", 1)[1].split(
        "private void SweepRecentBuyerTextsIfDue", 1
    )[0]
    assert "IsNonContextualAnchorMessage(text)" in remember
    assert "_recentBuyerTexts.TryRemove(key, out removed)" in remember
    assert remember.index("IsNonContextualAnchorMessage(text)") < remember.index("text.Length > 240")
    assert "text.Length > 240" in remember

    attach = coordinator.split("private void AttachSemanticContinuation", 1)[1].split(
        "private void RememberRecentBuyerText", 1
    )[0]
    assert "IsNonContextualAnchorMessage(item.DisplayText)" in attach
    assert attach.index("IsNonContextualAnchorMessage(item.DisplayText)") < attach.index("LooksLikeSemanticContinuation")

    helper = coordinator.split("private static bool IsNonContextualAnchorMessage", 1)[1].split(
        "private static bool LooksLikeSemanticContinuation", 1
    )[0]
    assert "人工" in helper and "转人工" in helper and "投诉" in helper
    assert "在吗" in helper and "好的" in helper
    for phrase in ["我要转人工", "帮我转人工", "请帮我转人工", "我想找客服", "找人工客服"]:
        assert phrase in helper
    assert "command = Regex.Match(compact" in helper
    assert "var commandText = command.Value;" in helper
    assert "text.Length > 240" in remember

def test_context_expansion_does_not_leak_into_exact_authority_or_numeric_gates():
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    assert "GetBuyerAuthoredQuestion(query, query.Original)" in public
    assert "ExactQuestionMatches(alias, GetBuyerAuthoredQuestion(query, query.Original))" in public
    assert "ExactQuestionMatches(alias, query.IndependentQuestion)" in public
    assert "GetBuyerAuthoredQuestion(query, query.Original)" in index
    assert "query.ContextDependent && HasResolvedContextScope(query)" in index
    assert "NumericTokens(query.Original)" not in index.split(
        "private static bool HasCompatibleQuestionNumbers", 1
    )[1].split("private static double EntitySimilarity", 1)[0]


def test_v2_conflict_relevance_preserves_contextual_followup_safety():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    helper = index.split("private static bool IsQueryRelevantConflictScore", 1)[1].split(
        "private static bool IsQueryRelevantConflictRecord", 1
    )[0]
    assert "query.ContextDependent" in helper
    assert "intentScore >= 0.99" in helper
    assert "predicateScore >= 0.99" in helper
    assert "entityScore >= 0.66" in helper
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert "HasConflict(best, x, query)" in public



def test_conflicted_approved_knowledge_is_contextualized_without_becoming_direct_reply_authority():
    runtime = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    build = runtime.split("internal static string BuildContextPromptAddon", 1)[1].split(
        "private static List<KnowledgeV2Match> GetContextMatches", 1
    )[0]
    assert "decision.Query.ProductEvidenceConflict || decision.Query.ObjectEvidenceConflict" in build
    assert "decision.HasConflict || KnowledgeEngineV2Service.HasContextConflict(matches)" in build
    assert "【本轮知识候选存在生产事实冲突】" in build
    assert "不得按最高分、最新记录或单条答案自行选边" in build
    assert "若冲突仍覆盖同一对象和同一条件" in build
    assert "if (KnowledgeEngineV2Service.HasContextConflict(matches)) return string.Empty;" not in build

    matches = runtime.split("private static System.Collections.Generic.List<KnowledgeV2Match> GetContextMatches", 1)[1].split(
        "private static string SafeContext", 1
    )[0]
    assert ".Take(8)" in matches

    current = runtime.split("internal static bool IsContextKnowledgeCurrent", 1)[1].split(
        "private static ", 1
    )[0]
    assert "if (matches.Count == 0) return false;" in current
    assert "HasContextConflict(matches)" not in current
    assert "KnowledgeEngineV2Service.IsRelatedPrerequisiteContextMatch(match, decision.Query)" in matches

    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    selection = public.split("var aiContextCandidates = rankedMatches", 1)[1].split(
        "var allProductionMatches", 1
    )[0]
    assert "var relatedPrerequisites" in selection
    assert ".Take(2)" in selection
    assert "Math.Max(0, 8 - relatedPrerequisites.Count)" in selection
    related = public.split("internal static bool IsRelatedPrerequisiteContextMatch", 1)[1].split(
        "internal static bool IsEligibleAiContextMatch", 1
    )[0]
    assert "device_support" in related and "feature_support" in related
    assert "account_binding" in related and "requirements" in related
    assert "sharedDeviceScope" in related
    assert "recordEntities.Any" in related


def test_exact_knowledge_decision_flows_into_initial_and_repair_validation():
    dedup = read("src/Bot/ChromeNs/ReplyDeduplicationService.cs")
    ensure = dedup.split("public static ReplyDeduplicationResult EnsureDistinct(", 1)[1].split(
        "internal static ReplyDeduplicationResult ValidateConfiguredOutageFallback", 1
    )[0]
    assert "KnowledgeV2Decision decision = null" in ensure
    assert "candidateAnswer, false, approvedV2ContextEvidence, decision" in ensure
    assert "repaired, true, approvedV2ContextEvidence, decision" in ensure
    assert "regenerated, true, approvedV2ContextEvidence, decision" in ensure
    assert "cancellationToken, decision, out fallbackReason" in ensure

    pipeline = read("src/Bot/ChromeNs/BuyerStreamingReplyPipeline.cs")
    call = pipeline.split(": ReplyDeduplicationService.EnsureDistinct(", 1)[1].split(
        "answer = deduplication.Answer", 1
    )[0]
    assert "knowledgeV2Result == null ? null : knowledgeV2Result.ContextDecision" in call




def test_v2_context_builder_reports_why_ranked_candidates_were_filtered():
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    build = bridge[
        bridge.index("internal static string BuildContextPromptAddon"):
        bridge.index("private static System.Collections.Generic.List<KnowledgeV2Match> GetContextMatches")
    ]
    assert "rawCandidates" in build
    assert "LogContextMatchDiagnostics(decision, rawCandidates, matches)" in build
    diagnostics = bridge[
        bridge.index("private static void LogContextMatchDiagnostics"):
        bridge.index("private static string ContextMatchRejectionReason")
    ]
    assert "ContextMatchRejectionReason(match, decision)" in diagnostics
    assert "confidence=" in diagnostics
    assert "sourceCandidates=" in diagnostics and "selected=" in diagnostics and "filtered=" in diagnostics
    assert "top_8_rank_limit" in diagnostics
    assert "为避免把低可信或不适用知识作为事实" in diagnostics
    reasons = bridge[
        bridge.index("private static string ContextMatchRejectionReason"):
        bridge.index("private static System.Collections.Generic.List<KnowledgeV2Match> GetContextMatches")
    ]
    for reason in [
        "recall_budget_ambiguous", "product_scope_conflict", "object_scope_conflict",
        "not_production_approved", "high_risk_record", "typed_evidence_requirement_unmet",
        "confidence_below_0.68", "insufficient_semantic_relevance_components"
    ]:
        assert reason in reasons


def test_record_policy_thresholds_override_shop_defaults_across_decision_paths():
    policy = read("src/Bot/Knowledge/KnowledgeV2RecordPolicy.cs")
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2RuntimeBridge.cs")
    assert "EffectiveMinSemanticScore" in policy
    assert "EffectiveMinConfidence" in policy
    assert "effectivePolicy, settings.DirectThreshold" in public
    assert "effectivePolicy, settings.MinConfidence" in public
    assert "match.Record.Policy, 0.68" in public
    assert "match.Record.Policy, 0.68" in bridge
    assert "decision.CanDirectReply = strategyValid" in public
    assert "&& !highRisk" in public
    assert "&& standaloneSafe" in public
    assert "ResolveStrategyForRecord(" in public
    assert "effectivePolicy.AllowAutoDirectReply != false" in public
    assert "effectivePolicy.RequireManualReview != true" in public
    assert "resolvedStrategy.SourceScope" in public
    assert "resolvedStrategy.Revision" in public


def test_general_default_leaves_nullable_flags_unset_for_inheritance():
    policy = read("src/Bot/Knowledge/KnowledgeV2RecordPolicy.cs")
    resolver = read("src/Bot/Knowledge/KnowledgeV2StrategyResolver.cs")
    general_default = policy.split("public static KnowledgeV2RecordPolicy GeneralDefault()", 1)[1]
    general_default = general_default.split("internal static class KnowledgeV2PolicyJson", 1)[0]
    assert "AllowSemanticMatch = true" not in general_default
    assert "AllowContextInheritance = true" not in general_default
    assert "if (source.AllowSemanticMatch.HasValue)" in resolver
    assert "if (source.AllowContextInheritance.HasValue)" in resolver


def test_shop_and_scoped_policies_gate_recall_and_candidate_scoring():
    models = read("src/Bot/Knowledge/KnowledgeEngineV2.Models.cs")
    policy = read("src/Bot/Knowledge/KnowledgeV2RecordPolicy.cs")
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert "List<KnowledgeV2StrategyRule> StrategyRules" in models
    assert "TryResolveEffectivePolicy(" in policy
    assert "KnowledgeV2StrategyResolver.Resolve(" in policy
    assert "TryResolveEffectivePolicy(record, query, out policy, out reason)" in policy
    assert "ScoreRejectionReason(effectivePolicy, score, confidence)" in index
    assert "query.StrategyRulesLoadError = \"策略配置读取失败\"" in public
    assert "店铺策略快照不可用，拒绝使用宽松默认值" in policy


def test_strategy_policy_scope_identity_is_validated_before_inheritance():
    policy = read("src/Bot/Knowledge/KnowledgeV2RecordPolicy.cs")
    resolver = read("src/Bot/Knowledge/KnowledgeV2StrategyResolver.cs")
    assert 'strategyScope == "product" || strategyScope == "category"' in policy
    assert "validStrategyTarget" in policy
    assert "candidate.Policy.StrategyTargetId" in resolver
    assert "单条知识覆盖策略必须使用记录自身范围" in resolver
    assert "范围标识不一致" in resolver
    assert "candidate.Policy.IsValid()" in resolver


def test_strategy_rules_are_shop_scoped_durable_and_cas_protected():
    models = read("src/Bot/Knowledge/KnowledgeEngineV2.Models.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    assert "DatabaseSchemaVersion = 4" in models
    assert "class KnowledgeV2StrategyRuleRow" in models
    assert "[Indexed]\n        public string ShopId" in models
    assert "typeof(KnowledgeV2StrategyRuleRow)" in repository
    assert "IX_KnowledgeV2StrategyRule_ShopScope" in repository
    assert "LoadStrategyRules(string seller)" in repository
    assert "TrySaveStrategyRule(" in repository
    assert "actualRevision != expectedRevision" in repository
    assert "PolicyHash" in repository
    assert "shop.HasStableSellerId" in repository
    assert "string.Equals(x.ShopId, shop.ShopId, StringComparison.Ordinal)" in repository


def test_shop_product_strategy_is_resolved_at_runtime_and_fails_closed():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert "ResolveStrategyForRecord(" in repository
    assert "KnowledgeV2StrategyResolver.Resolve(" in repository
    assert "shop.ShopId, record.Policy, productIds" in repository
    assert "LoadStrategyRules(seller)" in public
    assert "query.StrategyRules = KnowledgeEngineV2Repository.LoadStrategyRules(seller)" in public
    assert "query.StrategyShopId = shop.ShopId" in public
    assert "resolvedStrategy.IsValid" in public
    assert '"invalid:"' in public
    assert "effectivePolicy.AllowAutoDirectReply != false" in public
    assert "effectivePolicy.RequireManualReview != true" in public
    assert "resolvedStrategy.SourceScope" in public
    assert "resolvedStrategy.Revision" in public


def test_export_self_recall_audit_reports_deterministic_production_score_ranking():
    script = read("scripts/test-knowledge-v2-export-recall.ps1")
    assert "$service.GetMethod('Score', $flags)" in script
    assert "$score.Invoke($null" in script
    assert "Sort-Object @{Expression='Score';Descending=$true}" in script
    assert "reference_top1" in script
    assert "reference_top5" in script
    assert "reference_top10" in script
    assert "mean_reciprocal_rank" in script
    assert "score_filtered_candidates" in script
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    assert "string.IsNullOrWhiteSpace(seller)" in index
    assert "KnowledgeEngineV2FeedbackService.GetQualityAdjustment(seller, record.Id, record.Answer)" in index
    assert "Output contains aggregate counts only" in script

def test_generic_topic_aliases_cannot_monopolize_approved_semantic_recall():
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    recall = index.split("private static HashSet<int> Recall", 1)[1].split(
        "private static bool HasPrunedMeaningfulConflict", 1
    )[0]
    assert "KnowledgeEngineV2Semantics.HasExplicitSemanticFrame(buyerOriginal)" in recall
    assert "&& IsQuestionLikeBuyerText(buyerOriginal)" in recall
    assert "var exactReserve = exactQuestionPriority ? 96 : 48;" in recall
    assert "var approvedBroadCount = ordered.TakeWhile" in recall
    assert "KnowledgeV2AuthorityPolicy.IsProductionApproved(snapshot.Records[i])" in recall
    assert "Math.Max(approvedBroadCount, 96 - applicableExact.Count)" in recall
    assert "exactIds.UnionWith(applicableExact.Skip(exactIds.Count)" in recall
    assert "var overflow = ordered.Skip(broadCount).Concat(omittedExact)" in recall


def test_ai_context_candidates_must_obey_resolved_record_and_shop_policy():
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    ai_context = public.split(
        "internal static bool IsEligibleAiContextMatch",
        1
    )[1].split(
        "private static string GetBuyerAuthoredMessage",
        1
    )[0]
    assert "KnowledgeV2RecordPolicy.AllowsAutomaticUse(match.Record, query, out reason)" in ai_context
    assert ai_context.index("KnowledgeEngineV2Semantics.IsApplicable") < ai_context.index(
        "KnowledgeV2RecordPolicy.AllowsAutomaticUse"
    )
    assert ai_context.index("KnowledgeV2RecordPolicy.AllowsAutomaticUse") < ai_context.index(
        'string.Equals(match.Record.RiskLevel, "high"'
    )
