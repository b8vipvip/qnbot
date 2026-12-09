from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_ai_generates_complete_knowledge_content_and_requests_direct_production_publish():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    prompt = service[
        service.index("private static JArray BuildKnowledgeNewCandidateMessages"):
        service.index("private static bool TryParseKnowledgeNewCandidates")
    ]

    assert "knowledge_question" in prompt
    assert "knowledge_answer" in prompt
    assert "aliases" in prompt and "keywords" in prompt
    assert "category" in prompt and "product_feature" in prompt and "usage_guide" in prompt
    assert "AI必须主动整理" in prompt
    assert "不经过人工审批或灰度发布" in prompt
    assert '\\"aliases\\":[\\"同义问法\\"],\\"keywords\\"' in prompt
    assert "只返回消息ID" not in prompt
    assert "不得补充推测、承诺、未验证规格或外部常识" in prompt
    assert "如果答案被拆分为多条客服消息" in prompt


def test_new_knowledge_still_requires_exact_real_buyer_and_non_bot_human_message_ids():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    parser = service[
        service.index("private static bool TryParseKnowledgeNewCandidates"):
        service.index("private static bool TryCreateAiGeneratedKnowledgeCandidate")
    ]
    evidence = service[
        service.index("private static bool TryCreateVerifiedNewKnowledgeCandidate"):
        service.index("private static ConversationContextTurn FindUniqueTurnByMessageId")
    ]

    assert 'evidenceType != "manual_reply"' in parser
    assert "promptBuyerMessageIds.Contains(questionPromptId)" in parser
    assert "promptHumanMessageIds.Contains(answerPromptId)" in parser
    assert "promptIdentifiers.PromptToSource.TryGetValue(questionPromptId, out questionMessageId)" in parser
    assert "promptIdentifiers.PromptToSource.TryGetValue(answerPromptId, out answerMessageId)" in parser
    assert "buyerMessageIds.Contains(questionMessageId)" in parser
    assert "humanMessageIds.Contains(answerMessageId)" in parser
    assert 'questionTurn.Role, "user"' in evidence
    assert 'answerTurn.Role, "assistant"' in evidence
    assert "IsBotTurn(answerTurn, cards)" in evidence
    assert "questionTurn.Withdrawn || answerTurn.Withdrawn" in evidence
    assert "TimeSpan.FromMinutes(30)" in evidence
    assert "another_buyer_message_interrupted_the_evidence_pair" in evidence
    assert "humanReplyTurns.Count == 0 || humanReplyTurns.Count > 4" in evidence
    assert "ReferenceEquals(x, answerTurn)" in evidence
    assert "Func<ConversationContextTurn, bool> isHumanReply" in evidence
    assert "bundleStart" in evidence
    assert "bundleEnd" in evidence
    assert "nativeHumanReplyIds" in evidence
    assert "human_reply_bundle_is_not_a_contiguous_verified_seller_sequence" in evidence
    assert "EvidenceMessageIds = new List<string> { questionMessageId }.Concat(nativeHumanReplyIds).ToList()" in evidence


def test_ai_generated_question_answer_are_automatically_checked_against_source_evidence():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    parser = service[
        service.index("private static bool TryParseKnowledgeNewCandidates"):
        service.index("private static bool TryCreateAiGeneratedKnowledgeCandidate")
    ]
    generated = service[
        service.index("private static bool ApplyAiGeneratedKnowledgeContent"):
        service.index("private static bool TryCreateVerifiedNewKnowledgeCandidate")
    ]

    assert "token[\"knowledge_question\"]" in parser
    assert "token[\"knowledge_answer\"]" in parser
    assert "TryCreateAiGeneratedKnowledgeCandidate(" in parser
    assert "TextSimilarity(sourceQuestion, candidateQuestion) >= 0.45" in generated
    assert "TextSimilarity(sourceAnswer, candidateAnswer) >= 0.45" in generated
    assert "HasKnowledgePolarityMismatch(sourceAnswer, candidateAnswer)" in generated
    assert "HasKnowledgeQualifierMismatch(sourceAnswer, candidateAnswer)" in generated
    assert "private static bool HasKnowledgeQualifierMismatch(" in generated
    assert '"免费", "收费", "付费", "订阅", "会员"' in generated
    assert '"工作日", "周末", "每天", "每日", "每周", "按周"' in generated
    assert "HasKnowledgeEntityPolarityMismatch(sourceAnswer, candidateAnswer)" in generated
    assert "NormalizeKnowledgeAnchor(source.Value)" in generated
    assert 'case "大屏":' in generated
    assert 'case "android":' in generated
    assert "HasUnverifiedKnowledgeAnchors(sourceQuestion, candidateQuestion)" in generated
    assert "HasUnverifiedKnowledgeAnchors(sourceAnswer, candidateAnswer)" in generated
    assert "HasMissingKnowledgeAnchors(sourceQuestion, candidateQuestion)" in generated
    assert "HasMissingKnowledgeAnchors(sourceAnswer, candidateAnswer)" in generated
    assert "HasDifferentKnowledgeNumbers(sourceQuestion, candidateQuestion)" in generated
    assert "HasKnowledgeQualifierMismatch(sourceQuestion, candidateQuestion)" in generated
    assert "HasDifferentKnowledgeNumbers(sourceQuestion, value)" in generated
    assert "HasKnowledgeQualifierMismatch(sourceQuestion, value)" in generated
    assert "private static bool HasDifferentKnowledgeNumbers(" in generated
    assert "sourceNumbers.Any(x => !generatedNumbers.Contains(x))" in generated
    assert "generatedNumbers.Any(x => !sourceNumbers.Contains(x))" in generated
    assert "answerGrounded ? candidateAnswer : sourceAnswer;" in generated
    assert 'Regex.IsMatch(sourceAnswer, @"仅当|如果' in generated
    assert "var question = questionGrounded ? candidateQuestion : sourceQuestion;" in generated
    assert "Always preserve the exact buyer wording as a searchable alias" in generated
    assert "aliases.Add(sourceQuestion);" in generated
    assert "private static bool HasKnowledgePolarityMismatch(" in generated
    assert "private static bool HasKnowledgeEntityPolarityMismatch(" in generated
    assert "private static bool HasMissingKnowledgeAnchors(" in generated
    assert "private static bool HasUnverifiedKnowledgeAnchors(" in generated
    assert "|| !appearsInSource" in generated
    assert "ExtractKnowledgeNumericFacts(sourceAnswer)" in generated
    assert "ExtractKnowledgeNumericFacts(candidateAnswer)" in generated
    assert "private static HashSet<string> ExtractKnowledgeNumericFacts(" in generated
    assert "个月|分钟|小时|天|日|周|月|年|秒|元|块|美元" in generated
    assert r"Pro\s*Max|Pro|Plus|Ultra|Max" in generated
    assert "candidateAnswer.Length <= Math.Max(64, sourceAnswer.Length + 24)" in generated
    assert "var sourceQuestion = Redact(Clean(evidenceCandidate.Question, 400));" in generated
    assert "var sourceAnswer = StripAi(Redact(Clean(evidenceCandidate.Answer, 1200)));" in generated
    assert "evidenceCandidate.Question = question;" in generated
    assert "evidenceCandidate.Answer = answer;" in generated
    assert "evidenceCandidate.Category = category;" in generated


def test_ai_generated_alias_validation_uses_the_existing_knowledge_semantics_type():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    generated = service.split("private static bool ApplyAiGeneratedKnowledgeContent(", 1)[1].split(
        "private static bool TryCreateVerifiedNewKnowledgeCandidate(", 1
    )[0]

    assert "KnowledgeEngineV2Semantics.Compact(sourceQuestion)" in generated
    assert "KnowledgeEngineV2Semantics.Compact(question)" in generated
    assert "KnowledgeEngineV2Semantics.TextSimilarity(question, sourceQuestion)" in generated
    assert "KnowledgeV2Semantics." not in generated


def test_no_human_review_gate_for_safe_faq_auto_add_and_eight_candidates_can_publish():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    evidence = service[
        service.index("private static bool TryCreateVerifiedNewKnowledgeCandidate"):
        service.index("private static ConversationContextTurn FindUniqueTurnByMessageId")
    ]
    apply = service[
        service.index("private static int ApplyVerifiedCorpusNewKnowledge"):
        service.index("private static bool CanAutoApplyVerifiedNewKnowledge")
    ]

    assert "private const bool EnableVerifiedCorpusNewKnowledgeWrites = true;" in service
    assert "private const int MaxVerifiedNewKnowledgePerSession = 8;" in service
    assert "store_workflow_requires_human_review" not in evidence
    assert "RequiresWorkflowReview(policyCandidate)" not in evidence
    assert "KnowledgeEngineV2Repository.TryCreateVerifiedSessionKnowledge(" in apply
    assert "ApplyAiGeneratedKnowledgeContent(" in service
    assert "Status = \"active\"" in read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")


def test_repository_directly_publishes_ai_knowledge_with_aliases_and_reversible_transaction():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    method = repository[
        repository.index("public static bool TryCreateVerifiedSessionKnowledge("):
        repository.index("private static bool IsSafeAutomaticNewKnowledge")
    ]

    assert "string category" in method
    assert "IEnumerable<string> aliases" in method
    assert "IEnumerable<string> keywords" in method
    assert "normalizedKeywords" in method
    assert "var normalizedKeywords" in method
    assert "Concat(normalizedKeywords)" in method
    assert "ResolveShopRequired(seller)" in method
    assert "shop.ShopKey, expectedShopKey" in method
    assert "KnowledgeEngineV2Service.IsEnabled(seller)" in method
    assert "lock (state.Sync)" in method
    assert "ComputeRepositoryCorpusFingerprint(currentRecords)" in method
    assert "currentFingerprint, expectedCorpusFingerprint" in method
    assert "priorEvidence != null" in method
    assert "questionVariants.Any(compact" in method
    assert "var exactMatches = currentRecords" in method
    assert "var exactMatches = currentRecords\n                    .Where(BlocksVerifiedAutoAddRecreation)" in method
    assert "var similar = currentRecords\n                    .Where(BlocksVerifiedAutoAddRecreation)" in method
    assert "HasExplicitlyRemovedKnowledge(state, deletionScope)" in method
    assert "Enabled dry-run candidates are not production answers" in method
    assert "disabled candidate" in method
    assert "private static bool BlocksVerifiedAutoAddRecreation(" in repository
    assert "!record.Enabled" in repository
    assert "private static bool HasExplicitlyRemovedKnowledge(" in repository
    assert "stateRecord.SourceId, sourceId" in repository
    assert "suppressedVariants.Any(variants.Contains)" in repository
    assert "exactMatches.All(x =>" in method
    assert "if (similar)" in method
    assert "Aliases = new[] { question }.Concat(normalizedAliases)" in method
    assert "SourceType = \"ai_auto_learned_human_evidence\"" in method
    assert "Type = knowledgeType" in method
    assert "Enabled = true" in method
    assert "Status = \"active\"" in method
    assert "var writesWithAtoms = new List<object> { ToRow(record), revision }" in method
    assert "writesWithAtoms.AddRange(atomRows.Cast<object>())" in method
    assert "SaveRecordsInTransaction(writesWithAtoms)" in method
    assert "PreviousJson = JsonConvert.SerializeObject(tombstone)" in method
    assert "MirrorOneToLegacy" not in method
    assert "BotFeatureStore.SaveKnowledgeBase" not in method
    assert "KnowledgeEngineV2Service.ApplyRecordUpdate(seller, record)" in method
    assert "session_ai_auto_add" in method
    assert "recoveredExisting = true;" in method
    assert 'seller, recoveredExisting ? "session_ai_auto_add_recovered" : "session_ai_auto_add"' in method
    assert "自动发布不会重新启用或覆盖" in method
    assert "AutoLearningPersonalData.IsMatch(value)" in repository
    assert "API密钥|远程控制|下载并运行|执行命令" in repository


def test_ai_auto_published_source_is_not_misclassified_as_human_approved():
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")
    explicit = bridge[
        bridge.index("public static bool IsExplicitHumanConfirmationSource"):
        bridge.index("public static bool IsAutoPublishedHumanEvidenceSource")
    ]
    candidate = bridge[
        bridge.index("public static bool IsCandidate"):
        bridge.index("public static bool IsProductionApproved")
    ]

    assert "human_evidence_auto_learned" not in explicit
    assert "ai_auto_learned_human_evidence" in bridge
    assert "public static bool IsAutoPublishedHumanEvidenceSource" in bridge
    assert "private static bool IsTrustedProductionSource" in bridge
    assert "return IsTrustedProductionSource(record.SourceType);" not in candidate
    assert "string.Equals(record.Status, \"candidate\"" in candidate
    assert "string.Equals(record.Type, \"learning_candidate\"" in candidate
    assert "ApplyAutoPublished(record);" in bridge
    auto_published = bridge[
        bridge.index("private static void ApplyAutoPublished"):
        bridge.index("private static void ApplyHumanConfirmed")
    ]
    assert "record.Authority = Math.Max(record.Authority, 0.90);" not in auto_published
    assert "record.Confidence = Math.Max(record.Confidence, 0.90);" not in bridge
    assert "IsUnapprovedLegacyLearningEntry" not in bridge

def test_generated_content_and_aliases_survive_checkpoint_restart_revalidation():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    analysis = service[
        service.index("private static async Task<KnowledgeCorpusAnalysisResult> AnalyzeKnowledgeCorpusAsync"):
        service.index("private static List<List<KnowledgeV2Record>> BuildKnowledgeCorpusBatches")
    ]
    serializer = service[
        service.index("private static List<Suggestion> ParseSuggestions"):
        service.index("private static IEnumerable<Suggestion> DeduplicateSuggestions")
    ]

    assert 'priorCoverage.Value<int?>("knowledgeCorpusNewCandidatePromptVersion") == KnowledgeCorpusNewCandidatePromptVersion' in analysis
    assert 'priorCoverage["knowledgeCorpusNewCandidateSourceFingerprint"]' in analysis
    assert 'priorCoverage["knowledgeCorpusNewCandidateTranscriptFingerprint"]' in analysis
    assert "ApplyAiGeneratedKnowledgeContent(" in analysis
    assert "savedCandidate.Question" in analysis
    assert "savedCandidate.Answer" in analysis
    assert "savedCandidate.Aliases" in analysis
    assert 'item["aliases"] is JArray' in serializer
    assert '["aliases"] = JArray.FromObject(x.Aliases' in service


def test_new_knowledge_write_mode_is_direct_ai_publish_not_dry_run():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    initial = service[
        service.index("finalCoverage[\"writeMode\"]"):
        service.index("finalCoverage[\"genericSuggestionWriteMode\"]")
    ]
    assert "ai_auto_publish_new_knowledge_and_verified_updates" in initial
    assert '["newKnowledgeWriteMode"] = EnableVerifiedCorpusNewKnowledgeWrites' in initial
    assert "ai_auto_publish_verified_human_evidence" in initial
    assert "dry_run" in initial
def test_new_candidate_checkpoint_requires_matching_source_and_transcript_fingerprints():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    analysis = service[
        service.index("private static async Task<KnowledgeCorpusAnalysisResult> AnalyzeKnowledgeCorpusAsync"):
        service.index("private static List<List<KnowledgeV2Record>> BuildKnowledgeCorpusBatches")
    ]

    assert 'priorCoverage.Value<bool?>("knowledgeCorpusNewCandidateAnalysisComplete") == true' in analysis
    assert 'priorCoverage.Value<int?>("knowledgeCorpusNewCandidatePromptVersion") == KnowledgeCorpusNewCandidatePromptVersion' in analysis
    assert 'coverage["knowledgeCorpusNewCandidateSuggestions"] = JArray.Parse(SerializeSuggestions(result.NewCandidates))' in analysis
    assert "AnalyzeKnowledgeNewCandidatesAsync(" in analysis


def test_new_adds_chain_corpus_fingerprint_before_existing_corrections():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    finalize = service[
        service.index("private static async Task FinalizeAsync"):
        service.index("private static async Task<KnowledgeCorpusAnalysisResult> AnalyzeKnowledgeCorpusAsync")
    ]

    assert "ref expectedCurrentFingerprint, out newKnowledgeSkipped, out newKnowledgeRetryNeeded" in finalize
    assert " ".join("session, corpusAnalysis, turns, cards, ParseCommercePolicyEvidence(report.CommercePolicyEvidenceJson), expectedCurrentFingerprint, out corpusSkipped".split()) in " ".join(finalize.split())
    assert finalize.index("ApplyVerifiedCorpusNewKnowledge(") < finalize.index("ApplyVerifiedCorpusCorrections(")
    assert "expectedCurrentFingerprint = nextFingerprint;" in service
    assert "expectedCurrentFingerprint = string.Empty;" in service


def test_structured_json_recovery_accepts_full_corpus_decisions_and_ai_candidates():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    parser = service[
        service.index("private static bool TrySelectLearningObject"):
        service.index("private static List<string> ExtractBalancedJsonObjects")
    ]

    assert 'obj["decisions"] != null' in parser
    assert 'obj["candidates"] != null' in parser

def test_ai_normalization_cannot_flip_human_answer_polarity_or_invent_known_product_anchors():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    generated = service.split("private static bool ApplyAiGeneratedKnowledgeContent(", 1)[1].split(
        "private static bool TryCreateVerifiedNewKnowledgeCandidate(", 1
    )[0]

    assert 'var negative = @"不支持|未支持|尚不支持|不兼容|不适配|不适用|不适合|不推荐|不建议|不符合' in generated
    assert 'var positive = @"支持|兼容|适配|适用|适合|推荐|建议|符合|可以|能用|可用|允许|提供|包含' in generated
    assert "sourceNegative != generatedNegative" in generated
    assert "sourcePositive != generatedPositive" in generated
    assert "Android|安卓|iOS|苹果|iPhone|iPad|Windows|macOS|Linux|鸿蒙" in generated
    assert "语音|视频|直播|音乐|K歌|唱歌|投屏|下载|离线|缓存|同步" in generated
    assert "return Regex.Matches(generatedText ?? string.Empty, anchors" in generated


def test_unverifiable_ai_rewrite_falls_back_to_the_exact_human_question_and_answer():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    generated = service.split("private static bool ApplyAiGeneratedKnowledgeContent(", 1)[1].split(
        "private static bool TryCreateVerifiedNewKnowledgeCandidate(", 1
    )[0]

    assert "var sourceQuestion = Redact(Clean(evidenceCandidate.Question, 400));" in generated
    assert "var sourceAnswer = StripAi(Redact(Clean(evidenceCandidate.Answer, 1200)));" in generated
    assert "var question = questionGrounded ? candidateQuestion : sourceQuestion;" in generated
    assert "answerGrounded ? candidateAnswer : sourceAnswer;" in generated
    assert 'Regex.IsMatch(sourceAnswer, @"仅当|如果' in generated
    assert "无法充分验证的改写自动回退至人工原文" in generated
    assert "questionGrounded && answerGrounded" in generated
    assert "AI问法改写未达到充分证据门槛" in generated

def test_ai_answer_grounding_checks_all_source_numbers_and_entity_polarity():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    generated = service.split("private static bool ApplyAiGeneratedKnowledgeContent(", 1)[1].split(
        "private static bool TryCreateVerifiedNewKnowledgeCandidate(", 1
    )[0]

    assert "sourceNumbers.Any(x => !generatedNumbers.Contains(x))" in generated
    assert "generatedNumbers.Any(x => !sourceNumbers.Contains(x))" in generated
    assert "sourceNegative != generatedNegative" in generated
    assert "sourcePositive != generatedPositive" in generated
    assert "HasKnowledgeEntityPolarityMismatch(sourceAnswer, candidateAnswer)" in generated
    assert "HasMissingKnowledgeAnchors(sourceAnswer, candidateAnswer)" in generated

def test_operator_disabled_candidates_block_automatic_recreation_but_enabled_dry_run_candidates_do_not():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    helper = repository.split("private static bool BlocksVerifiedAutoAddRecreation(", 1)[1].split(
        "private static bool HasExplicitlyRemovedKnowledge(", 1
    )[0]

    assert "record != null" in helper
    assert "!record.Enabled" in helper
    assert 'record.Status, "disabled"' in helper
    assert 'record.Status, "deleted"' in helper
    assert "!KnowledgeV2AuthorityPolicy.IsCandidate(record)" in helper


def test_operator_delete_is_persisted_as_a_suppression_tombstone_for_future_auto_learning():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    delete = repository.split("public static bool Delete(", 1)[1].split(
        "public static void ReplaceAll(", 1
    )[0]
    suppression = repository.split("private static bool HasExplicitlyRemovedKnowledge(", 1)[1].split(
        "private static bool IsSafeAutomaticNewKnowledge(", 1
    )[0]

    assert 'Action = "delete"' in delete
    assert "PreviousJson = JsonConvert.SerializeObject(deleted)" in delete
    assert "tombstone.Enabled = false;" in delete
    assert 'tombstone.Status = "deleted";' in delete
    assert "CurrentJson = JsonConvert.SerializeObject(tombstone)" in delete
    assert "SaveRecordsInTransaction(new List<object> { ToRow(tombstone), revision });" in delete
    assert "state.Db.Delete(row);" not in delete
    assert 'action, "delete"' in suppression
    assert 'action, "buyer_direct_rollback"' in suppression
    assert "string.IsNullOrWhiteSpace(revision.CurrentJson)" in suppression
    assert "stateRecord.SourceId, sourceId" in suppression
    assert "stateRecord.Title" in suppression
    assert "stateRecord.Aliases" in suppression
    assert "suppressedVariants.Any(variants.Contains)" in suppression

def test_generated_search_aliases_must_be_real_buyer_questions_with_equivalent_human_answers():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    equivalence = service.split("private static bool AreQuestionSemanticsEquivalent(", 1)[1].split(
        "private static List<Tuple<string, string>> FindVerifiedBuyerQuestionAliases(", 1
    )[0]
    discovery = service.split("private static List<Tuple<string, string>> FindVerifiedBuyerQuestionAliases(", 1)[1].split(
        "private static bool ApplyAiGeneratedKnowledgeContent(", 1
    )[0]
    generated = service.split("private static bool ApplyAiGeneratedKnowledgeContent(", 1)[1].split(
        "private static bool TryCreateVerifiedNewKnowledgeCandidate(", 1
    )[0]
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    save = repository.split("public static bool TryCreateVerifiedSessionKnowledge(", 1)[1].split(
        "private static bool IsSafeAutomaticNewKnowledge(", 1
    )[0]

    assert "TryCreateVerifiedNewKnowledgeCandidate(" in discovery
    assert "sourceParsed.ProductEvidenceConflict" in discovery
    assert "sourceParsed.ObjectEvidenceConflict" in discovery
    assert "aliasParsed.ObjectEvidenceConflict" in discovery
    assert "IsBotTurn(x, cards)" in discovery
    assert "TextSimilarity(sourceAnswer, verifiedPair.Answer) < 0.92" in discovery
    assert "KnowledgeEngineV2Service.AnswerFactsCompatible(sourceAnswer, verifiedPair.Answer)" in discovery
    assert "AreQuestionSemanticsEquivalent(sourceQuestion, aliasQuestion" in discovery
    assert "sourceParsed.Intent" in equivalence and "sourceParsed.Predicate" in equivalence
    assert "sourceParsed.Subject, aliasParsed.Subject" in discovery
    assert "sourceProducts.SetEquals(aliasProducts)" in discovery
    assert "sourceEntities.SetEquals(aliasEntities)" in discovery
    assert "sourceObjects.SetEquals(aliasObjects)" in discovery
    assert "aliasParsed.ObjectEvidenceConflict" in discovery
    assert 'var evidenceRef = "alias-evidence:"' in discovery
    assert "verifiedBuyerAliases" in generated
    assert "var proposedAliasHints" in generated
    assert ".Where(x => proposedAliasHints.Count > 0" not in generated
    assert ".OrderByDescending(x => x.HintSimilarity)" in generated
    assert "HasUnverifiedKnowledgeAnchors(sourceText, value)" not in generated
    assert "hasSpecificSemanticLabel" in equivalence
    assert "sameIntent && samePredicate && hasSpecificSemanticLabel" in equivalence
    assert "capabilityIntents.Contains(sourceParsed.Intent" in equivalence
    assert "capabilityPredicates.Contains(sourceParsed.Predicate" in equivalence
    assert "为什么|怎么解决|如何修复" in equivalence
    assert "TextSimilarity(sourceQuestion, aliasQuestion) < 0.45" not in discovery
    assert "GetTurnMessageIds(buyerTurn)" in discovery
    assert "GetTurnMessageIds(humanTurn)" in discovery
    assert "AliasEvidenceRefs" in service
    assert "evidenceCandidate.AliasEvidenceRefs = aliasEvidenceRefs" in generated
    assert "verified.AliasEvidenceRefs" in service
    assert "IEnumerable<string> aliasEvidenceRefs" in save
    assert "normalizedAliasEvidenceRefs.Count > 5" in save
    assert '";alias-evidence:" + string.Join("|", normalizedAliasEvidenceRefs)' in save

def test_rollback_of_new_manual_direct_answer_is_also_an_explicit_auto_learning_suppression():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    rollback = repository.split("public static bool TryRollbackBuyerDirect(", 1)[1].split(
        "public static bool Delete(", 1
    )[0]
    suppression = repository.split("private static bool HasExplicitlyRemovedKnowledge(", 1)[1].split(
        "private static bool IsSafeAutomaticNewKnowledge(", 1
    )[0]

    assert 'Action = "buyer_direct_rollback"' in rollback
    assert 'CurrentJson = delete ? "" : JsonConvert.SerializeObject(restore)' in rollback
    assert "tombstone.Enabled = false;" in rollback
    assert 'tombstone.Status = "deleted";' in rollback
    assert "SaveRecordsInTransaction(new List<object> { ToRow(tombstone), rollback });" in rollback
    assert "state.Db.Delete(row);" not in rollback
    assert 'action, "buyer_direct_rollback"' in suppression
    assert "string.IsNullOrWhiteSpace(revision.CurrentJson)" in suppression


def test_auto_add_fails_closed_when_operator_delete_history_is_corrupt():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    suppression = repository.split("private static bool HasExplicitlyRemovedKnowledge(", 1)[1].split(
        "private static bool IsSafeAutomaticNewKnowledge(", 1
    )[0]

    assert "catch" in suppression
    assert "return true;" in suppression
    assert "if (stateRecord == null) return true;" in suppression
    assert "防止复活" in repository


def test_auto_add_does_not_report_success_when_governance_audit_write_fails():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    method = repository.split("public static bool TryCreateVerifiedSessionKnowledge(", 1)[1].split(
        "private static bool BlocksVerifiedAutoAddRecreation(", 1
    )[0]

    assert "if (!KnowledgeEngineV2GovernanceAuditService.TryAppendAction(" in method
    assert "throw new InvalidOperationException(" in method
    assert "等待幂等恢复重试" in method
    assert 'recoveredExisting ? "session_ai_auto_add_recovered" : "session_ai_auto_add"' in method


def test_auto_published_human_evidence_answers_strongly_similar_questions_without_manual_review():
    public = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    selection = public.split("var manualSimilar =", 1)[1].split("var best =", 1)[0]
    helper = public.split("private static bool IsStrongAutoPublishedHumanEvidenceSimilarMatch(", 1)[1].split(
        "private static bool IsSafeStandaloneLocalDirect(", 1
    )[0]

    production = public.split("var allProductionMatches =", 1)[1].split(
        "// Operator-reviewed", 1
    )[0]
    eligibility = public.split("internal static bool IsEligibleProductionMatch(", 1)[1].split(
        "private static bool IsStrongManualReviewedSimilarMatch(", 1
    )[0]

    assert "Where(x => IsEligibleProductionMatch(x, query))" in production
    assert "IsApprovedProductionMatch(match)" in eligibility
    assert "IsAutoPublishedHumanEvidenceSource(match.Record.SourceType)" in eligibility
    assert "exactAlias || IsIndependentExactMatch(match.Record, query)" in eligibility
    assert "IsStrongAutoPublishedHumanEvidenceSimilarMatch(x, query)" in selection
    assert "IsAutoPublishedHumanEvidenceSource(match.Record.SourceType)" in helper
    assert "match.Score < 0.84" in helper
    assert "match.AliasScore < 0.55" in helper
    assert "match.PredicateScore < 0.99" in helper
    assert "match.IntentScore < 0.99" in helper
    assert "match.ConfidenceScore < 0.90" in helper
    assert "HasSafeResolvedScopeForSimilarDirect(query)" in helper
    assert "private static bool HasSafeResolvedScopeForSimilarDirect" in public
    assert "KnowledgeEngineV2Semantics.IsHighRisk(GetBuyerAuthoredMessage(query, query.Original))" in helper
    assert "match.EntityScore >= 0.80 || subjectSimilarity >= 0.86" in helper


def test_verified_auto_add_persists_native_qianniu_ids_not_synthesized_message_keys():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    candidate = service.split("private static bool TryCreateVerifiedNewKnowledgeCandidate(", 1)[1].split(
        "private static ConversationContextTurn FindUniqueTurnByMessageId(", 1
    )[0]

    assert "questionTurn.NativeAliases" in candidate
    assert "humanReplyTurn.NativeAliases" in candidate
    assert "nativeHumanReplyIds.AddRange(nativeIds)" in candidate
    assert "original_native_message_id_missing" in candidate
    assert "buyerMessageIds.Contains(nativeQuestionId)" in candidate
    assert "humanMessageIds.Contains(nativeAnswerId)" in candidate
    assert "questionMessageId = nativeQuestionId;" in candidate
    assert "answerMessageId = nativeAnswerId;" in candidate



def test_split_human_reply_bubbles_are_merged_and_all_native_ids_are_persisted():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    apply = service[
        service.index("private static int ApplyVerifiedCorpusNewKnowledge"):
        service.index("private static bool CanAutoApplyVerifiedNewKnowledge")
    ]
    candidate = service[
        service.index("private static bool TryCreateVerifiedNewKnowledgeCandidate"):
        service.index("private static ConversationContextTurn FindUniqueTurnByMessageId")
    ]
    save = repository[
        repository.index("public static bool TryCreateVerifiedSessionKnowledge"):
        repository.index("private static bool IsSafeAutomaticNewKnowledge")
    ]

    assert 'string.Join("\\n", humanReplyTurns' in candidate
    assert "EvidenceMessageIds = new List<string> { questionMessageId }.Concat(nativeHumanReplyIds).ToList()" in candidate
    assert "verified.EvidenceMessageIds.Skip(1)" in apply
    assert "IEnumerable<string> answerMessageIds" in save
    assert 'string.Join(",", normalizedAnswerMessageIds)' in save
    assert 'MessageRecordId = "session-human-evidence:" + questionMessageId + ","' in save
    assert 'string.Join(",", normalizedAnswerMessageIds)' in save
    assert '";alias-evidence:" + string.Join("|", normalizedAliasEvidenceRefs)' in save



def test_repository_audit_and_idempotency_keys_include_the_full_reply_bundle():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    method = repository[
        repository.index("public static bool TryCreateVerifiedSessionKnowledge"):
        repository.index("private static bool IsSafeAutomaticNewKnowledge")
    ]
    assert "normalizedAnswerMessageIds.Count > 4" in method
    assert 'string.Join(",", normalizedAnswerMessageIds)' in method
    assert 'questionMessageId + "," + string.Join(",", normalizedAnswerMessageIds)' in method



def test_auto_apply_accepts_one_question_plus_multiple_verified_human_reply_ids():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    method = service[
        service.index("private static bool CanAutoApplyVerifiedNewKnowledge"):
        service.index("private static bool TryCreateVerifiedNewKnowledgeCandidate")
    ]
    assert "candidate.EvidenceMessageIds.Count < 2" in method
    assert "candidate.EvidenceMessageIds.Count > 5" in method
    assert "candidate.EvidenceMessageIds[0]" in method
    assert "candidate.EvidenceMessageIds[1]" in method



def test_reply_bundle_persists_every_native_alias_id_with_a_bounded_limit():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    candidate = service[
        service.index("private static bool TryCreateVerifiedNewKnowledgeCandidate"):
        service.index("private static ConversationContextTurn FindUniqueTurnByMessageId")
    ]
    assert ".Where(x => !string.IsNullOrWhiteSpace(x) && humanMessageIds.Contains(x))" in candidate
    assert "nativeHumanReplyIds.AddRange(nativeIds);" in candidate
    assert "nativeHumanReplyIds.Count > 4" in candidate



def test_bot_turns_are_not_merged_into_human_reply_bundle():
    service = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    candidate = service[
        service.index("private static bool TryCreateVerifiedNewKnowledgeCandidate"):
        service.index("private static ConversationContextTurn FindUniqueTurnByMessageId")
    ]
    assert "&& !IsBotTurn(x, cards)" in candidate
    assert "while (bundleStart > 0 && isHumanReply(replyWindow[bundleStart - 1]))" in candidate
    assert "while (bundleEnd + 1 < replyWindow.Count && isHumanReply(replyWindow[bundleEnd + 1]))" in candidate


def test_auto_learning_persists_product_scope_and_rejects_mixed_fact_bundles():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    method = repository.split("public static bool TryCreateVerifiedSessionKnowledge(", 1)[1].split(
        "private static bool IsSafeAutomaticNewKnowledge(", 1
    )[0]
    assert "var factProductIds = KnowledgeEngineV2Semantics.ExtractEntities(question)" in method
    assert "TryValidateAutomaticFactBundle(question, answer, factProductIds, questionObjectRefs" in method
    assert "ProductIds = factProductIds" in method
    assert "ProductIds = record.ProductIds.ToList()" in method
    assert "Concat(factObjectRefs)" in method
    assert "priorProductIds.Count > 1" in method
    assert "previousScope = FromRow(ToRow(priorEvidence))" in method
    assert ";scope-migration" in method
    assert "migrated.ProductIds" in method
    validator = repository.split("private static bool TryValidateAutomaticFactBundle(", 1)[1].split(
        "public static bool TryCreateVerifiedSessionKnowledge(", 1
    )[0]
    assert "requestedProducts.Count > 1" in validator
    assert "answerProducts.Any(x => !requestedProducts.Contains(x))" in validator
    assert "requestedObjectGroups.Any" in validator
    assert "requestedOfKind.Count == 0" in validator
    assert "!requestedOfKind.Contains(x" in validator
    assert "answerObjectRefs.GroupBy" in validator
    assert "clauseProducts.Any(x => !requestedProducts.Contains(x))" in validator
    assert "polarities.Count > 1" in validator
    assert "assertions.TryGetValue(key, out previous)" in validator
    assert "numericValues" in validator
    assert "numericKinds" in validator
    assert "不同业务类别的数值事实" in validator
    assert "混合售价与退款" in validator
    learning = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    assert "每条候选只能对应一个商品ID和一个型号/规格对象" in learning
    assert "各自独立的买家原始问题及对应真人回复" in learning



def test_commerce_scope_is_frozen_with_report_and_never_rebuilt_from_newer_turns():
    session = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    bridge = read("src/Bot/ChromeNs/CommerceKnowledgeLearningBridge.cs")
    entity = session[
        session.index("class ConversationSessionLearningReportEntity"):
        session.index("class ConversationSessionLearningReportView")
    ]
    view = session[
        session.index("class ConversationSessionLearningReportView"):
        session.index("private static void EnsureSchema")
    ]
    assert "CommercePolicyScopeToken" in entity
    assert "CommercePolicyScopeCapturedAtTicks" in entity
    assert "CommercePolicyScopeToken" in view
    assert "CommercePolicyScopeCapturedAtTicks" in view
    assert "alter table ConversationSessionLearningReportEntity add column CommercePolicyScopeToken text" in session
    assert "alter table ConversationSessionLearningReportEntity add column CommercePolicyScopeCapturedAtTicks" in session
    capture = session[
        session.index("if (report.CommercePolicyScopeCapturedAtTicks <= 0)"):
        session.index("// Reuse the same resolved ShopKey", session.index("if (report.CommercePolicyScopeCapturedAtTicks <= 0)"))
    ]
    assert "ConversationStateService.Build(" in capture
    assert "CommerceContextService.BuildPolicyScopeToken(commerce)" in capture
    assert "SaveReport(report)" in capture
    assert "report.CommercePolicyScopeCapturedAtTicks = DateTime.Now.Ticks" in capture
    assert "report.CommercePolicyScopeToken ?? string.Empty" in bridge
    assert "ConversationContextStore.GetRecentTurns" not in bridge
    assert "CommerceContextService.BuildPolicyScopeToken(commerce)" not in bridge




def test_auto_learning_binds_exact_image_message_and_structured_order_before_publication():
    session = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    recent = read("src/Bot/ChromeNs/RecentVisualContextService.cs")
    visual = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    helper = session[
        session.index("private static bool TryAttachMatchedImageEvidence"):
        session.index("private static int ApplyVerifiedCorpusCorrections")
    ]
    assert "buyerQuestion.HasImage" in helper
    assert "GetMatchedImageObservationForMessageKeys" in helper
    assert "buyer_question_image_has_no_current_curated_image_knowledge_match" in helper
    assert "candidate.ImageKnowledgeId = observation.MatchedImageKnowledgeId" in helper
    assert "BuildEvidenceReference(\"image-message\"" in helper
    lookup = recent[
        recent.index("internal static VisualKnowledgeObservationEntity GetMatchedImageObservationForMessageKeys"):
        recent.index("public static bool TryGetRecentAccountEvidence")
    ]
    assert "VisualKnowledgeLearningService.GetObservationForMessageKeys" in lookup
    assert "IsWithdrawnObservation" in lookup
    assert "VisualImageKnowledgeService.TryMatch" in lookup
    assert "currentMatch.KnowledgeId" in lookup
    source_lookup = visual[
        visual.index("internal static VisualKnowledgeObservationEntity GetObservationForMessageKeys"):
        visual.index("private static bool SameBuyerForWithdrawal")
    ]
    assert "MessageKey in (" in source_lookup
    assert "SameBuyerForWithdrawal(seller, x.Buyer, buyer)" in source_lookup
    assert "OrderByDescending(x => x.ObservedAtTicks)" in source_lookup
    add = repository[
        repository.index("public static bool TryCreateVerifiedSessionKnowledge"):
        repository.index("internal static bool IsSafeHistoryImportForAutoPublish")
    ]
    assert "TryNormalizeVerifiedEvidence" in add
    assert "factProductIds.Add(normalizedCommerceItemId)" in add
    assert "Conditions = string.IsNullOrWhiteSpace(normalizedCommerceScope)" in add
    assert "EvidenceImageKnowledgeIds = normalizedImageKnowledgeId.Length == 0" in add
    assert "HasExplicitlyRemovedKnowledge(state, deletionScope)" in add
    assert "EvidenceImageMessageRefs = normalizedImageMessageRef.Length == 0" in add
    assert "EvidenceOrderRefs = normalizedCommerceOrderRef.Length == 0" in add
    assert "BuildVerifiedEvidenceProvenance(normalizedCommerceScope" in add
    assert "AppendAtomicProjectionWrites" in add
    scope = repository[
        repository.index("private static bool HasOverlappingKnowledgeScope"):
        repository.index("internal static bool IsSafeHistoryImportForAutoPublish")
    ]
    assert "left.EvidenceImageKnowledgeIds" in scope
    assert "right.EvidenceImageKnowledgeIds" in scope

def test_report_freezes_structured_order_reference_and_bridge_refuses_unbound_replay():
    session = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    bridge = read("src/Bot/ChromeNs/CommerceKnowledgeLearningBridge.cs")
    entity = session[
        session.index("class ConversationSessionLearningReportEntity"):
        session.index("class StoreReplyStyleProfileEntity")
    ]
    view = session[
        session.index("class ConversationSessionLearningReportView"):
        session.index("internal static class ConversationSessionLearningService")
    ]
    assert "CommercePolicyEvidenceJson" in entity
    assert "CommercePolicyEvidenceJson" in view
    assert "alter table ConversationSessionLearningReportEntity add column CommercePolicyEvidenceJson text" in session
    capture = session[
        session.index("var hasVerifiedOrder = commerce.HasStructuredOrder"):
        session.index("// Reuse the same resolved ShopKey", session.index("var hasVerifiedOrder = commerce.HasStructuredOrder"))
    ]
    assert "commerce.HasStructuredOrder" in capture
    assert '["order_ref"]' in capture
    assert "BuildEvidenceReference(\"order\"" in capture
    assert "hasVerifiedOrder ? Clean(commerce.ItemId, 80)" in capture
    process = bridge[
        bridge.index("private static bool ProcessReport"):
        bridge.index("private static bool ApplyScenarioScope")
    ]
    assert "JObject.Parse(report.CommercePolicyEvidenceJson" in process
    assert 'orderRef.StartsWith("order-ref:"' in process
    assert 'capturedScope, scopeToken' in process


def test_auto_correction_preserves_old_variant_and_commits_new_evidence_scope_atomically():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    method = repository[
        repository.index("public static bool TryApplyVerifiedSessionCorrection"):
        repository.index("private static string RevisionSyncCheckpointKey")
    ]
    assert "TryNormalizeVerifiedEvidence" in method
    assert "var scopeChanges" in method
    assert 'preserved.SourceType = "commerce_scenario_preserved"' in method
    assert 'preserved.Exclusions = NormalizeList' in method
    assert 'MessageRecordId = "commerce-scenario-preserve:"' in method
    assert "AppendAtomicProjectionWrites(writes, preserved, preservedRevision)" in method
    assert "AppendAtomicProjectionWrites(writes, corrected, revision)" in method
    assert "state.Db.SaveRecordsInTransaction(writes)" in method
    assert "EvidenceImageKnowledgeIds" in method
    assert "EvidenceOrderRefs" in method

def test_withdrawn_image_evidence_cannot_publish_or_reactivate_knowledge_v2():
    visual = read("src/Bot/ChromeNs/VisualKnowledgeLearningService.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    session = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")

    reference = visual.split("internal static string BuildImageMessageEvidenceReference", 1)[1].split(
        "internal static bool IsCurrentMatchedImageEvidence", 1
    )[0]
    current = visual.split("internal static bool IsCurrentMatchedImageEvidence", 1)[1].split(
        "internal static bool IsObservationWithdrawn", 1
    )[0]
    withdrawal = visual.split("internal static bool MarkObservationWithdrawn", 1)[1].split(
        "internal static bool TrySaveManualVisualKnowledge", 1
    )[0]
    guard = repository.split("private static bool HasCurrentImageEvidence", 1)[1].split(
        "internal static int DisableKnowledgeByWithdrawnImageEvidence", 1
    )[0]
    revoke = repository.split("internal static int DisableKnowledgeByWithdrawnImageEvidence", 1)[1].split(
        "internal static bool TrySetEditorRecordsEnabled", 1
    )[0]
    save = repository.split("internal static bool TrySaveEditorRecord", 1)[1].split(
        "internal static string EditorRecordFingerprint", 1
    )[0]
    enable = repository.split("internal static bool TrySetEditorRecordsEnabled", 1)[1].split(
        "public static bool Delete", 1
    )[0]
    create = repository.split("public static bool TryCreateVerifiedSessionKnowledge", 1)[1].split(
        "internal static bool IsSafeHistoryImportForAutoPublish", 1
    )[0]
    rollback = repository.split("public static bool TryRollbackLastBotCorrection", 1)[1].split(
        "internal static bool TryDeleteEditorRecords", 1
    )[0]
    correction = repository.split("public static bool TryApplyVerifiedSessionCorrection", 1)[1].split(
        "private static string RevisionSyncCheckpointKey", 1
    )[0]
    manual = repository.split("public static bool TryCorrectBotAnswer", 1)[1].split(
        "public static bool TryApplyVerifiedSessionCorrection", 1
    )[0]
    reviewed = repository.split(
        "public static bool TrySaveReviewedDirectAnswer(string seller, string question,",
        1
    )[1].split("public static bool TryApplyCommerceScenarioScope", 1)[0]
    buyer_direct = repository.split("public static bool TryApplyBuyerDirect(", 1)[1].split(
        "public static bool TryRollbackBuyerDirect", 1
    )[0]

    assert '"image-message|" + shopKey + "|" + messageKey' in reference
    assert "IsObservationWithdrawn" in current
    assert "VisionImageCacheService.IsMessageKeyWithdrawn" in current
    assert "VisualImageKnowledgeService.TryMatch" in current
    assert "KnowledgeEngineV2Repository.DisableKnowledgeByWithdrawnImageEvidence" in withdrawal
    assert "image-evidence-withdrawn:" in revoke
    assert 'Action = "image_evidence_withdrawn"' in revoke
    suppression = repository.split("private static bool HasExplicitlyRemovedKnowledgeCore", 1)[1].split(
        "private sealed class SuppressedKnowledgeIndex", 1
    )[0]
    assert "image_evidence_withdrawn" not in suppression
    assert "VisualKnowledgeLearningService.IsCurrentMatchedImageEvidence" in guard
    for operation, body, records in (
        ("editor save", save, ("record",)),
        ("re-enable", enable, ("record",)),
        ("rollback", rollback, ("restored",)),
        ("session correction", correction, ("before",)),
        ("manual correction", manual, ("before",)),
        ("reviewed answer", reviewed, ("record",)),
        ("buyer direct answer", buyer_direct, ("evidence", "previous")),
    ):
        locked = " ".join(body.split("lock (state.Sync)", 1)[1].split())
        for record in records:
            call = (
                f"!HasCurrentImageEvidence(state, shop.ShopKey, seller, {record}.Id, "
                f"{record}.EvidenceImageKnowledgeIds, {record}.EvidenceImageMessageRefs)"
            )
            assert call in locked, f"{operation} must validate the exact persisted image evidence for {record}"

    create_locked = " ".join(create.split("lock (state.Sync)", 1)[1].split())
    assert (
        "!HasCurrentImageEvidence(state, shop.ShopKey, seller, null, "
        "string.IsNullOrWhiteSpace(normalizedImageKnowledgeId) "
        "? new List<string>() : new List<string> { normalizedImageKnowledgeId }, "
        "string.IsNullOrWhiteSpace(normalizedImageMessageRef) "
        "? new List<string>() : new List<string> { normalizedImageMessageRef }, normalizedImageSha)"
    ) in create_locked
    reviewed_precheck = " ".join(reviewed.split("lock (state.Sync)", 1)[0].split())
    assert (
        "!HasCurrentImageEvidence(state, shop.ShopKey, seller, exact[0].Id, "
        "exact[0].EvidenceImageKnowledgeIds, exact[0].EvidenceImageMessageRefs)"
    ) in reviewed_precheck
    assert "IsLatestImageEvidenceWithdrawal(state, x.Id)" in reviewed
    assert 'latest.Action, "image_evidence_withdrawn"' in repository
    assert "VisualKnowledgeLearningService.IsCurrentMatchedImageEvidence(" in correction
    conditional = repository.split("private static bool TryPublishVerifiedConditionalOutcomes", 1)[1].split(
        "private static bool HasOverlappingKnowledgeScope", 1
    )[0]
    assert (
        "!HasCurrentImageEvidence(state, shopKey, seller, null, expectedImageIds, expectedImageMessageRefs, imageSha256)"
    ) in conditional.split("lock (state.Sync)", 1)[1]
    assert "expectedImageSha256 = null" in repository
    assert "observation.OcrImageSha256, expectedImageSha256" in visual
    assert "VisualKnowledgeLearningService.BuildImageMessageEvidenceReference(shopKey, value)" in session


def test_image_withdrawal_requires_its_own_trusted_source_timestamp():
    vision = read("src/Bot/ChromeNs/VisionImageCacheService.cs")
    safety = read("src/Bot/ChromeNs/IncomingMessageSafety.cs")
    method = vision.split("public static void MarkLatestBuyerImageWithdrawn", 1)[1].split(
        "public static async Task<VisionImageResult> ResolveAsync", 1
    )[0]
    timestamp = safety.split("internal static bool TryGetMessageTime", 1)[1].split(
        "private static bool TryParseTimeValue", 1
    )[0]
    assert "IncomingMessageSafety.TryGetMessageTime(notice, out noticeAt)" in method
    assert "if (!IncomingMessageSafety.TryGetMessageTime(notice, out noticeAt))" in method
    assert "GetObservedAt(notice)" not in method
    assert "拒绝猜测关联图片" in method
    assert "return TryParseTimeValue(message.sortTimeMicrosecond, out localTime);" in timestamp
