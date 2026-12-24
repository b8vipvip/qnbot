from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_history_scan_captures_attached_shop_id_and_refuses_nickname_only_write():
    page = read("src/Bot/Knowledge/ChatHistoryScanWindow.cs")

    assert "private readonly string _shopId;" in page
    assert "_shopId = KnowledgeCenterV2Context.ResolveShopId(owner, _seller);" in page
    assert "string.IsNullOrWhiteSpace(_seller) || string.IsNullOrWhiteSpace(_shopId)" in page
    assert "options.LearnKnowledge = true" in page
    assert "ScanBuyerMessagesAsync" in page
    assert "ShopContextLocator.ResolveRuntimeByShopId(_shopId)" in page
    assert "shop.ShopId != _shopId" in page
    assert "ShopKey" not in page



def test_history_promotion_uses_exact_shopkey_and_v2_repository_only():
    service = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")
    props = read("src/Bot/Directory.Build.props")
    method = service[
        service.index("public static KnowledgeV2HistoryPromotionResult PromoteHistoryImport("):
        service.index("private static List<string> Clean(")
    ]

    assert "ShopContextLocator.ResolveRuntimeByShopKey(shopKey)" in method
    assert "shop == null || !shop.HasStableSellerId" in method
    assert "string.Equals(shop.ShopKey, shopKey, StringComparison.Ordinal)" in method
    assert "using (ShopSettingsScope.Enter(shop))" in method
    assert method.index("pendingRecords.Add(record)") < method.index(
        "KnowledgeEngineV2Repository.TryAddHistoryImportRecords("
    ) < method.index("AppendAudit(seller, importId, result)")
    assert "KnowledgeEngineV2Repository.LoadAll(seller)" not in method
    assert "KnowledgeEngineV2Repository.TryAddHistoryImportRecord(seller, record)" not in method
    assert "KnowledgeV2HistoryImportService.cs" in props
    assert "KnowledgeV2LegacyDeltaImportService.cs" not in props
    assert not (ROOT / "src/Bot/Knowledge/KnowledgeV2LegacyDeltaImportService.cs").exists()
    assert "BotFeatureStore.SaveKnowledgeBase" not in service

def test_history_import_uses_exact_buyer_and_human_message_ids_and_excludes_bot_echoes():
    source = read("src/Bot/Knowledge/ChatHistoryScanService.cs")
    importer = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")
    ai = read("src/Bot/Knowledge/KnowledgeAiService.cs")
    model = read("src/Bot/Knowledge/KnowledgeEngineV2.Models.cs")

    build_pairs = source[
        source.index("private static List<HistoryEvidencePair> BuildPairs("):
        source.index("private static bool IsBotMarkedSellerReply(")
    ]
    assert "public bool IsBotReply;" in source
    assert "IsBotReply = string.Equals(role, \"seller\"" in source
    assert "IsBotMarkedSellerReply(text)" in source
    assert "turn.IsBotReply || IsBotMarkedSellerReply(turn.Text)" in build_pairs
    assert "questionIds.Count == buyers.Count" in build_pairs
    assert "answerIds.Count == sellers.Count" in build_pairs
    assert "NativeEvidenceKey" in build_pairs
    assert "HasNativeMessageId" in build_pairs
    assert "botAnsweredPendingQuestion && sellers.Count == 0" in build_pairs
    assert "source_evidence_id：" in source
    assert "source_evidence_ids" in ai
    assert "ImportEvidenceTokens = ReadStrings(item, \"source_evidence_ids\")" in ai
    assert "[JsonIgnore]" in model and "ImportEvidenceTokens" in model
    assert "allTokensKnown" in importer
    assert "evidenceValid" in importer
    assert 'record.SourceType = "ai_auto_learned_human_evidence"' in importer
    assert "ai_auto_learned_human_evidence" in importer
    assert "chat_history_unverified_candidate" not in importer
    assert "result.Rejected++" in importer
    assert "question_message_ids" in importer and "answer_message_ids" in importer



def test_history_promotion_checks_actual_question_and_answer_not_just_valid_tokens():
    source = read("src/Bot/Knowledge/ChatHistoryScanService.cs")
    importer = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")
    assert "QuestionText = pair.Question" in source
    assert "AnswerText = pair.Answer" in source
    assert "evidence.All(x => MatchesSourceText(title, x.QuestionText)" in importer
    assert "MatchesSourceText(answer, x.AnswerText)" in importer
    assert "var autoPublish = evidenceValid && !risk && !modelCandidate" in importer
    assert "&& !parsed.ContextDependent" in importer
    assert "record.ShortAnswer = answer" in importer
    assert "record.Aliases = new List<string> { title }" in importer
    assert "record.Enabled = true" in importer
    assert 'record.Status = "active"' in importer
    assert "if (!autoPublish)" in importer
    assert "result.Rejected++" in importer
    assert "StringComparison.Ordinal" in importer.split("private static bool MatchesSourceText(", 1)[1].split("private static List<string> Clean(", 1)[0]


def test_verified_history_source_identity_is_stable_across_device_scans():
    importer = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")
    cloud = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    assert "record.SourceId = BuildVerifiedHistorySourceId(questionIds, answerIds, contextIds);" in importer
    helper = importer.split("private static string BuildVerifiedHistorySourceId(", 1)[1].split("// Deliberately ignore whitespace only;", 1)[0]
    for name in ("question", "answer", "context"):
        assert name + "_message_ids = " + name + "Ids.OrderBy(x => x, StringComparer.Ordinal).ToArray()" in helper
    assert "importId" not in helper and "tokens" not in helper and "Guid" not in helper
    assert "AutoPublishedEvidenceKey" in cloud
    assert "return (record.SourceId ?? string.Empty).Trim();" in cloud



def test_history_import_atomic_insert_respects_existing_rows_and_deleted_knowledge():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    importer = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")
    wrapper = repository[
        repository.index("internal static bool TryAddHistoryImportRecord"):
        repository.index("internal static int TryAddHistoryImportRecords")
    ]
    batch = repository[
        repository.index("internal static int TryAddHistoryImportRecords"):
        repository.index("internal static bool TrySaveEditorRecord")
    ]
    assert "TryAddHistoryImportRecords(seller" in wrapper
    assert "KnowledgeEngineV2Service.ApplyRecordUpdate(seller, added[0])" in wrapper
    assert batch.index("lock (state.Sync)") < batch.index("LoadSuppressedKnowledgeRecords(state)") < batch.index("state.Db.SaveRecordsInTransaction(writes)")
    assert "existingRecords.Select(HistoryImportIdentityHash)" in batch
    assert "HistoryImportIdentityHash(record)" in batch
    assert "existingHashes.Contains(hash)" in batch
    assert "existingIds.Contains(record.Id)" in batch
    assert "existingSources.Contains(sourceId)" in batch
    assert "HasOverlappingSuppressedKnowledge(suppressedRecords, record)" in batch
    assert "related.Values.Any(existing => BlocksVerifiedAutoAddRecreation(existing)" in batch
    assert "HasOverlappingKnowledgeScope(existing, record)" in batch
    assert 'MessageRecordId = "history-import:" + hash + ";source:" + sourceReference' in batch
    assert 'Action = "apply"' in batch
    assert "CurrentJson = JsonConvert.SerializeObject(record)" in batch
    assert "AppendAtomicProjectionWrites(writes, record, revision)" in batch
    assert "state.Db.SaveRecordsInTransaction(writes)" in batch
    assert "state.Db.SaveOneRecord(ToRow(record))" not in batch
    suppression = repository[
        repository.index("private static bool HasExplicitlyRemovedKnowledgeCore"):
        repository.index("internal static bool IsSafeHistoryImportForAutoPublish")
    ]
    assert "LoadSuppressedKnowledgeRecords(RepositoryState state)" in suppression
    assert "order by CreatedAtTicks desc, Id desc" in suppression
    assert "!seen.Add(revision.KnowledgeId)" in suppression
    assert '"governance-disable"' in suppression
    assert '"knowledge-center-editor"' in suppression
    assert '"candidate-promotion:%"' in suppression
    assert "index.SourceIds.Add(snapshot.SourceId)" in suppression
    assert "HasOverlappingKnowledgeScope(stateRecord, candidateScope)" in suppression
    assert "ProductScopesOverlap(left, right)" in suppression
    assert "AreConditionScopesProvablyDisjoint(left, right)" in suppression
    assert "return IsSafeAutomaticNewKnowledge(question, answer);" in repository
    assert "TryAddHistoryImportRecords(" in importer
    assert "KnowledgeEngineV2Repository.IsSafeHistoryImportForAutoPublish(title, answer)" in importer

def test_history_scan_rejects_unbound_or_changed_desk_before_promoting_evidence():
    source = read("src/Bot/Knowledge/ChatHistoryScanService.cs")
    scan = source[source.index("public async Task<ChatHistoryScanResult> ScanAndImportAsync("):]
    assert "ReferenceEquals(QN.CurQN, qn)" in scan
    assert "ReferenceEquals(qn.CDP, scanCdp)" in scan
    assert "!string.IsNullOrWhiteSpace(scanSessionId)" in scan
    assert "string.Equals(scanCdp.SessionId, scanSessionId, StringComparison.Ordinal)" in scan
    assert "string.Equals(scanCdp.ShopKey, shopKey, StringComparison.Ordinal)" in scan
    for operation in ("ReadVisibleChatBuyerListContactsAsync", "TryOpenMessageManagerAsync",
                      "ReadVisibleMessageManagerContactsAsync", "ReadContactsFromApisAsync",
                      "ResolveConversationCodeAsync", "ReadHistoryAsync"):
        call = scan.index("await " + operation)
        assert "requireOriginalSession();" in scan[call:scan.index(";", call)+100]
    assert "if (isOriginalSession() && !string.IsNullOrWhiteSpace(originalBuyer))" in scan
    assert scan.index("requireOriginalSession();", scan.index("finally")) < scan.index("BuildTranscript(histories")


def test_verified_history_does_not_promote_unproven_model_scope_or_retrieval_metadata():
    importer = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")
    for field in ("Conditions", "Exclusions", "RequiredContext", "ProductIds"):
        assert "Clean(record." + field + ").Count > 0" in importer
    assert "&& !hasUnverifiedScope" in importer
    assert '? "business_fact"' in importer
    assert "autoPublish || string.IsNullOrWhiteSpace(record.Intent)" in importer
    assert "autoPublish || string.IsNullOrWhiteSpace(record.Subject)" in importer
    assert "autoPublish || string.IsNullOrWhiteSpace(record.Predicate)" in importer
    assert "autoPublish || record.Entities == null" in importer



def test_history_import_blocks_disabled_or_conflicting_same_scope_but_allows_disjoint_products():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    batch = repository[
        repository.index("internal static int TryAddHistoryImportRecords"):
        repository.index("internal static bool TrySaveEditorRecord")
    ]
    scope = repository[
        repository.index("private static bool HasOverlappingKnowledgeScope"):
        repository.index("internal static bool IsSafeHistoryImportForAutoPublish")
    ]
    assert "LoadSuppressedKnowledgeRecords(state)" in batch
    assert "HasOverlappingSuppressedKnowledge(suppressedRecords, record)" in batch
    assert "related.Values.Any(existing => BlocksVerifiedAutoAddRecreation(existing)" in batch
    assert "HasOverlappingKnowledgeScope(existing, record)" in batch
    assert "ProductScopesOverlap(left, right)" in scope
    assert "AreConditionScopesProvablyDisjoint(left, right)" in scope

def test_manual_disable_is_a_durable_no_resurrection_decision_for_auto_import():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    guard = repository[
        repository.index("private static bool HasExplicitlyRemovedKnowledgeCore"):
        repository.index("private static bool HasOverlappingKnowledgeScope")
    ]
    assert '"delete", "disable", "enable", "rollback", "buyer_direct_rollback"' in guard
    assert "order by CreatedAtTicks desc" in guard
    assert "!seenKnowledgeIds.Add(revision.KnowledgeId)" in guard
    assert '"governance-disable"' in guard
    assert '"knowledge-center-editor"' in guard
    assert "!stateRecord.Enabled" in guard
    assert 'stateRecord.Status, "disabled"' in guard
    assert "HasOverlappingKnowledgeScope(stateRecord, candidateScope)" in guard



def test_verified_session_learning_suppresses_only_overlapping_product_and_condition_scopes():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    session = repository[
        repository.index("public static bool TryCreateVerifiedSessionKnowledge"):
        repository.index("private static bool TryPublishVerifiedConditionalOutcomes")
    ]
    conditional = repository[
        repository.index("private static bool TryPublishVerifiedConditionalOutcomes"):
        repository.index("private static bool BlocksVerifiedAutoAddRecreation")
    ]
    assert "var deletionScope = new KnowledgeV2Record" in session
    assert "ProductIds = factProductIds.ToList()" in session
    assert "RequiredContext = learnedRequiredContext.ToList()" in session
    assert "HasExplicitlyRemovedKnowledge(state, deletionScope)" in session
    assert ".Where(x => HasOverlappingKnowledgeScope(x, deletionScope))" in session
    assert "var candidateScopes = outcomes.Select((outcome, index)" in conditional
    assert "candidateScopes.Any(scope => HasExplicitlyRemovedKnowledge(state, scope))" in conditional
    assert "candidateScopes.Any(scope => HasOverlappingKnowledgeScope(existing, scope)" in conditional



def test_history_and_smart_import_batch_deduplicates_once_and_commits_with_one_index_refresh():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    history = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")
    smart = read("src/Bot/Knowledge/KnowledgeV2SmartImportService.cs")
    batch = repository[
        repository.index("internal static int TryAddHistoryImportRecords"):
        repository.index("internal static bool TrySaveEditorRecord")
    ]
    assert "state.Db.ReadTableStrict<KnowledgeV2RecordRow>()" in batch
    assert "LoadSuppressedKnowledgeRecords(state)" in batch
    assert "existingByVariant" in batch
    assert "existingHashes" in batch
    assert "HasOverlappingSuppressedKnowledge(suppressedRecords, record)" in batch
    assert "AppendAtomicProjectionWrites(writes, record, revision)" in batch
    assert "state.Db.SaveRecordsInTransaction(writes)" in batch
    assert "KnowledgeEngineV2Service.ReplaceSnapshot(seller, null)" in batch
    assert "KnowledgeEngineV2Service.ApplyRecordUpdate(seller, added[0])" in repository
    assert "pendingRecords.Add(record)" in history
    assert "TryAddHistoryImportRecords(" in history
    assert "TryAddHistoryImportRecords(" in smart
    assert "KnowledgeEngineV2Repository.LoadAll(seller)" not in smart
    assert "KnowledgeEngineV2Repository.TryAddHistoryImportRecord(seller, record)" not in smart




def test_distinct_image_knowledge_ids_are_disjoint_import_and_suppression_scopes():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    scope = repository[
        repository.index("private static bool HasOverlappingKnowledgeScope"):
        repository.index("internal static bool IsSafeHistoryImportForAutoPublish")
    ]
    assert "left.EvidenceImageKnowledgeIds" in scope
    assert "right.EvidenceImageKnowledgeIds" in scope
    assert "leftImages.Intersect(rightImages, StringComparer.Ordinal)" in scope
    assert "AreConditionScopesProvablyDisjoint" in scope

def test_history_identity_distinguishes_exact_image_knowledge_evidence():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    identity = repository[
        repository.index("internal static string HistoryImportIdentityHash"):
        repository.index("internal static bool TryAddHistoryImportRecord")
    ]
    assert '["image_knowledge_ids"]' in identity
    assert "Distinct(StringComparer.Ordinal)" in identity
    assert "record.EvidenceImageKnowledgeIds" in identity


def test_history_promotion_fails_closed_when_evidence_references_exceed_bounds():
    importer = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")
    assert "var tokenOverflow = suppliedTokens.Count > 12;" in importer
    assert "var questionIdOverflow = questionIdCandidates.Count > 40;" in importer
    assert "var answerIdOverflow = answerIdCandidates.Count > 40;" in importer
    assert "var contextIdOverflow = contextIdCandidates.Count > 12;" in importer
    assert "var evidenceValid = allTokensKnown" in importer
    assert "&& !questionIdOverflow && !answerIdOverflow && !contextIdOverflow" in importer
    assert "var allTokensKnown = !tokenOverflow" in importer
    assert "questionIdOverflow" in importer
    assert "answerIdOverflow" in importer
    assert "contextIdOverflow" in importer
    assert "if (!autoPublish)" in importer
    assert "result.Rejected++" in importer



def test_deleted_image_knowledge_revocation_suppresses_history_recreation():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    explicit = repository.split("private static bool HasExplicitlyRemovedKnowledgeCore", 1)[1].split("private sealed class SuppressedKnowledgeIndex", 1)[0]
    indexed = repository.split("private static SuppressedKnowledgeIndex LoadSuppressedKnowledgeRecords", 1)[1].split("private static bool HasOverlappingKnowledgeScope", 1)[0]
    assert '"image_knowledge_deleted"' in explicit
    assert '"image_knowledge_deleted"' in indexed
    assert '"image_knowledge_disabled"' in explicit
    assert '"image_knowledge_disabled"' in indexed
    assert '"image-knowledge-deleted:"' in repository
    assert "MessageRecordId = messagePrefix + string.Join(\",\", revokedImageIds)" in repository
