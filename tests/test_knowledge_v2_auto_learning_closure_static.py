from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_manual_takeover_learns_the_actual_human_reply_directly_into_v2():
    source = read("src/Bot/ChromeNs/KnowledgeLearningService.cs")
    method = source.split("private static async Task CompareManualAnswerAsync(", 1)[1].split(
        "private static bool ContainsUnsafeManualLearning(", 1
    )[0]
    assert "confidence < 0.95" in method
    assert "KnowledgeEngineV2Repository.TrySaveReviewedDirectAnswer(" in method
    assert "seller, question, manualAnswer" in method
    assert "ResolveRuntimeByShopKey(shopKey)" in source
    assert "SaveLearned(" not in method


def test_session_corpus_correction_is_exact_id_revision_guarded_and_rollbackable():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    method = repository.split("public static bool TryApplyVerifiedSessionCorrection(", 1)[1].split(
        "public static bool TryRollbackLastBotCorrection(", 1
    )[0]
    assert "confidence < 0.95" in method
    assert "evidenceIds.Count == 0" in method
    assert "expectedQuestion.Length < 5" in method
    assert "before.Title ?? string.Empty).Trim(), expectedQuestion" in method
    assert "ReadOneRecordStrict<KnowledgeV2RecordRow>(x => x.Id == knowledgeId)" in method
    assert "observedAnswer, StringComparison.Ordinal" in method
    assert 'corrected.SourceType = "human_evidence_auto_reviewed";' in method
    assert "var writes = new List<object>()" in method
    assert "KnowledgeV2Record preserved = null" in method
    assert "AppendAtomicProjectionWrites(writes, preserved, preservedRevision)" in method
    assert "AppendAtomicProjectionWrites(writes, corrected, revision)" in method
    assert method.index("AppendAtomicProjectionWrites(writes, corrected, revision)") < method.index("state.Db.SaveRecordsInTransaction(writes)", method.index("AppendAtomicProjectionWrites(writes, corrected, revision)"))
    assert "MirrorOneToLegacy" not in method
    assert "BotFeatureStore.SaveKnowledgeBase" not in method
    assert "KnowledgeEngineV2Service.ApplyRecordUpdate(seller, corrected)" in method


def test_smart_import_defaults_valid_ai_records_to_active_without_forging_verification():
    importer = read("src/Bot/Knowledge/KnowledgeV2SmartImportService.cs")
    parse = importer[
        importer.index("private static KnowledgeV2Record ParseRecord("):
        importer.index("private static string Text(")
    ]
    assert 'Number(obj, "confidence", 0.70)' in parse
    assert 'Number(obj, "authority", 0.70)' in parse
    assert 'type = "business_fact";' in parse
    assert "var candidate = !requestedActive" not in parse
    assert "Enabled = true" in parse
    assert 'Status = "active"' in parse
    assert "LastVerifiedAt = DateTime.MinValue" in parse
    assert "LastVerifiedAt = now" not in parse
    assert 'string.Equals(requestedRisk, "normal"' in parse
    number = importer[
        importer.index("private static double Number("):
        importer.index("private static List<string> Clean(")
    ]
    assert "value >= 0 && value <= 1" in number


def test_ai_auto_learned_source_is_production_approved_without_claiming_human_confirmation():
    bridge = read("src/Bot/ChromeNs/KnowledgeEngineV2LearningBridge.cs")
    explicit = bridge.split(
        "public static bool IsExplicitHumanConfirmationSource", 1
    )[1].split("public static bool IsAutoPublishedHumanEvidenceSource", 1)[0]
    assert 'source.IndexOf("human_evidence_auto_reviewed", StringComparison.OrdinalIgnoreCase) >= 0' in explicit
    assert "human_evidence_auto_learned" not in explicit
    assert "public static bool IsAutoPublishedHumanEvidenceSource" in bridge
    assert "ai_auto_learned_human_evidence" in bridge
    candidate = bridge[
        bridge.index("public static bool IsCandidate(KnowledgeV2Record record)"):
        bridge.index("public static bool IsProductionApproved")
    ]
    assert "string.Equals(record.Status, \"candidate\"" in candidate
    assert "string.Equals(record.Type, \"learning_candidate\"" in candidate
    assert "SourceType" not in candidate
    assert "ApplyAutoPublished(record);" in bridge


def test_manual_edit_carries_buyer_question_alias_and_retrieval_uses_strict_similarity_gates():
    editor = read("src/Bot/AssistWindow/Widget/Robot/CtlRobot.xaml.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    service = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Public.cs")
    assert "e.MessageRecordId, e.Question, out message" in editor
    assert "buyerQuestionAlias" in repository
    assert "corrected.Aliases" in repository
    assert "IsStrongManualReviewedSimilarMatch(x, query)" in service
    assert "match.PredicateScore < 0.99" in service
    assert "match.IntentScore < 0.99" in service
    assert "match.EntityScore >= 0.66 || subjectSimilarity >= 0.82" in service


def test_human_direct_answer_updates_existing_exact_alias_without_creating_duplicate():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    assert "var compactQuestion = KnowledgeEngineV2Semantics.Compact(question);" in repository
    assert "x.Aliases ?? new List<string>()" in repository
    assert "var matchedByAlias" in repository
    assert "aliasQuery.ContextDependent" in repository
    assert "if (!matchedByAlias)" in repository
    assert "record.CorrectionCount++" in repository
    assert "拒绝覆盖原知识" in repository







def test_import_deduplication_preserves_product_and_condition_scope():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    history = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")
    smart = read("src/Bot/Knowledge/KnowledgeV2SmartImportService.cs")
    ai = read("src/Bot/Knowledge/KnowledgeAiService.cs")
    identity = repository[
        repository.index("internal static string HistoryImportIdentityHash"):
        repository.index("internal static bool TryAddHistoryImportRecord")
    ]
    for field in ('["product_ids"]', '["conditions"]', '["exclusions"]', '["required_context"]', '["entities"]', '["image_knowledge_ids"]'):
        assert field in identity
    assert "KnowledgeAiService.ContentHash(record.Title, record.Answer)" in identity
    batch = repository[
        repository.index("internal static int TryAddHistoryImportRecords"):
        repository.index("internal static bool TrySaveEditorRecord")
    ]
    assert "existingRecords.Select(HistoryImportIdentityHash)" in batch
    assert "HistoryImportIdentityHash(record)" in batch
    assert "existingHashes.Contains(hash)" in batch
    assert "TryAddHistoryImportRecords(" in history
    assert "TryAddHistoryImportRecords(" in smart
    assert "KnowledgeEngineV2Repository.HistoryImportIdentityHash(record)" in smart
    assert "KnowledgeEngineV2Repository.HistoryImportIdentityHash(item)" in ai

def test_governance_mark_disable_and_rollback_use_revisioned_compare_and_swap():
    governance = read("src/Bot/Knowledge/KnowledgeEngineV2GovernanceService.cs")
    mark = governance[governance.index("public static bool MarkVerified"):
                     governance.index("public static bool DisableKnowledge")]
    disable = governance[governance.index("public static bool DisableKnowledge"):
                         governance.index("public static bool RollbackRevision")]
    rollback = governance[governance.index("public static bool RollbackRevision"):
                           governance.index("private static KnowledgeV2GovernanceIssue BuildIssue")]
    for method in (mark, disable, rollback):
        assert "KnowledgeEngineV2Repository.EditorRecordFingerprint(record)" in method
        assert "KnowledgeEngineV2Repository.TrySaveEditorRecord(" in method
        assert "KnowledgeEngineV2Repository.Save(seller, record)" not in method
    assert "KnowledgeV2AuthorityPolicy.IsProductionApproved(record)" in mark
    assert "KnowledgeV2AuthorityPolicy.IsProductionApproved(record)" in disable
    assert "KnowledgeV2AuthorityPolicy.IsProductionApproved(record)" in rollback
    assert "record.ShortAnswer = record.Answer" in rollback
    assert "NormalizeComparable(record.ShortAnswer)" in rollback
    assert '"governance-rollback:" + candidate.Id' in rollback


def test_session_correction_requires_exact_native_human_reply_bundle_and_never_truncates_evidence():
    learning = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    validator = learning[learning.index("private static bool HasVerifiedCorrectionTranscript("):learning.index("private static bool CanAutoApplyVerifiedCorpusCorrection(")]
    assert "candidate.EvidenceMessageIds.Count > 12" in validator
    assert "var nativeEvidenceIds = new HashSet<string>(evidence" in validator
    assert "nativeEvidenceIds.Contains(id.Trim())" in validator
    assert "var evidenceTurns = evidence.Distinct().ToList();" in validator
    assert "evidenceTurns.Count != bundle.Count" in validator
    method = repository[repository.index("public static bool TryApplyVerifiedSessionCorrection("):repository.index("public static bool TryRollbackLastBotCorrection(")]
    assert ".Distinct(StringComparer.Ordinal)\n                .ToList();" in method
    assert "evidenceIds.Count == 0 || evidenceIds.Count > 12" in method
    assert ".Distinct(StringComparer.Ordinal)\n                .Take(12)" not in method


def test_corpus_transcript_distinguishes_native_message_ids_for_verified_corrections():
    learning = read("src/Bot/ChromeNs/ConversationSessionLearningService.cs")
    transcript = learning[learning.index("private static string BuildCorpusTranscript("):learning.index("private static void CollectEvidenceMessageIds(")]
    assert "[native_message_ids=" in transcript
    assert "var nativeIds = new List<string>();" in transcript
    assert "if (!nativeIds.Contains(promptId, StringComparer.Ordinal)) nativeIds.Add(promptId);" in transcript
    assert "KnowledgeCorpusPromptVersion = 4" in learning
    prompt = learning[learning.index('var system = "你是 Knowledge Center V2 的全量语料对照审计器'):learning.index('var user = "批次："', learning.index('var system = "你是 Knowledge Center V2 的全量语料对照审计器'))]
    assert "native_message_ids只包含可追溯的原始千牛消息ID" in prompt
    assert "禁止引用仅出现在message_ids中的镜像键" in prompt


def test_learning_timeline_clone_preserves_image_attachment_flag():
    bridge = read("src/Bot/ChromeNs/ConversationSessionLearningRuntimeBridge.cs")
    clone = bridge[bridge.index("private static ConversationContextTurn CloneTurn("):bridge.index("private static string ExtractMessageText(")]
    assert "HasImage = source.HasImage" in clone


def test_buyer_direct_rollback_uses_full_record_fingerprint_not_timestamp_only():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    rollback = repository[repository.index("public static bool TryRollbackBuyerDirect("):repository.index("public static bool TryCorrectBotAnswer(")]
    assert "EditorRecordFingerprint(current) != EditorRecordFingerprint(applied)" in rollback
    assert "current.UpdatedAt.Ticks != applied.UpdatedAt.Ticks" not in rollback
    assert "current.Answer != applied.Answer" not in rollback

def test_knowledge_repository_does_not_treat_sqlite_read_errors_as_missing_evidence():
    from pathlib import Path
    root = Path(__file__).resolve().parents[1]
    repository = (root / "src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs").read_text(encoding="utf-8-sig")
    helper = (root / "src/BotLib/Db/Sqlite/SQLiteHelper.cs").read_text(encoding="utf-8-sig")
    strict = helper.split("public T ReadOneRecordStrict<T>", 1)[1].split("public T ReadOneRecord<T>", 1)[0]
    assert "catch" not in strict
    assert "FirstOrDefaultStrict()" in strict
    assert ".ReadOneRecord<" not in repository
    assert ".ReadRecords<" not in repository
    assert ".ReadTableStrict<KnowledgeV2RecordRow>()" in repository
