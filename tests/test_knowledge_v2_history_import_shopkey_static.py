from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_history_scan_captures_attached_shopkey_and_refuses_nickname_only_write():
    page = read("src/Bot/Knowledge/ChatHistoryScanWindow.cs")

    assert "private readonly string _shopKey;" in page
    assert "_shopKey = KnowledgeCenterV2Context.ResolveShopKey(owner, _seller);" in page
    assert "string.IsNullOrWhiteSpace(_seller) || string.IsNullOrWhiteSpace(_shopKey)" in page
    assert "options.LearnKnowledge = true" in page
    assert "ScanBuyerMessagesAsync" in page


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
    assert method.index("KnowledgeEngineV2Repository.LoadAll(seller)") < method.index(
        "KnowledgeEngineV2Repository.TryAddHistoryImportRecord(seller, record)"
    ) < method.index("KnowledgeEngineV2Service.Warm(seller)") < method.index(
        "AppendAudit(seller, importId, result)"
    )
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
    assert "record.SourceType = autoPublish" in importer
    assert "ai_auto_learned_human_evidence" in importer
    assert "chat_history_unverified_candidate" in importer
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
    assert "record.ShortAnswer = autoPublish ? answer" in importer
    assert "record.Aliases = autoPublish ? new List<string> { title }" in importer
    assert "record.Enabled = autoPublish" in importer
    assert 'record.Status = autoPublish ? "active" : "candidate"' in importer
    assert "StringComparison.Ordinal" in importer.split("private static bool MatchesSourceText(", 1)[1].split("private static List<string> Clean(", 1)[0]


def test_verified_history_source_identity_is_stable_across_device_scans():
    importer = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")
    cloud = read("src/Bot/Knowledge/KnowledgeV2CloudSyncService.cs")
    assert "? BuildVerifiedHistorySourceId(questionIds, answerIds, contextIds)" in importer
    helper = importer.split("private static string BuildVerifiedHistorySourceId(", 1)[1].split("// Deliberately ignore whitespace only;", 1)[0]
    for name in ("question", "answer", "context"):
        assert name + "_message_ids = " + name + "Ids.OrderBy(x => x, StringComparer.Ordinal).ToArray()" in helper
    assert "importId" not in helper and "tokens" not in helper and "Guid" not in helper
    assert "AutoPublishedEvidenceKey" in cloud
    assert "return (record.SourceId ?? string.Empty).Trim();" in cloud


def test_history_import_atomic_insert_respects_existing_rows_and_deleted_knowledge():
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    importer = read("src/Bot/Knowledge/KnowledgeV2HistoryImportService.cs")
    method = repository.split("internal static bool TryAddHistoryImportRecord(", 1)[1].split("// A knowledge editor", 1)[0]
    assert method.index("lock (state.Sync)") < method.index("HasExplicitlyRemovedKnowledge(state, record)") < method.index("state.Db.SaveRecordsInTransaction")
    assert "existing.SourceId, record.SourceId" in method
    assert "existing.Aliases" in method
    assert "BlocksVerifiedAutoAddRecreation(existing)" in method
    assert "HasOverlappingKnowledgeScope(existing, record)" in method
    assert "HistoryImportIdentityHash(existing), hash, StringComparison.Ordinal" in method
    assert 'MessageRecordId = "history-import:" + hash + ";source:" + sourceReference' in method
    assert 'Action = "apply"' in method
    assert "CurrentJson = JsonConvert.SerializeObject(record)" in method
    assert "AppendAtomicProjectionWrites(writes, record, revision)" in method
    assert "state.Db.SaveRecordsInTransaction(writes)" in method
    assert "state.Db.SaveOneRecord(ToRow(record))" not in method
    helper = repository[repository.index("private static bool HasExplicitlyRemovedKnowledge("):
                        repository.index("internal static bool IsSafeHistoryImportForAutoPublish")]
    assert "HasExplicitlyRemovedKnowledgeCore(state, candidate.SourceId, variants, candidate)" in helper
    assert "HasOverlappingKnowledgeScope(stateRecord, candidateScope)" in helper
    assert "ProductScopesOverlap(left, right)" in helper
    assert "AreConditionScopesProvablyDisjoint(left, right)" in helper
    assert '"delete", "disable", "enable", "rollback", "buyer_direct_rollback"' in helper
    assert "order by CreatedAtTicks desc" in helper
    assert "!seenKnowledgeIds.Add(revision.KnowledgeId)" in helper
    assert '"governance-disable"' in helper
    assert '"knowledge-center-editor"' in helper
    assert '"candidate-promotion:%"' in helper
    assert "order by CreatedAtTicks desc, Id desc" in helper
    assert "var snapshotJson = isDelete ? revision.PreviousJson : revision.CurrentJson" in helper
    assert "state.Db.Select(typeof(KnowledgeV2ManualEditRevisionRow)" in helper
    assert "state.Db.ReadRecords<KnowledgeV2ManualEditRevisionRow>" not in helper
    assert "order by CreatedAtTicks desc" in helper
    assert '"enable"' in helper
    assert '"rollback"' in helper
    assert "seenKnowledgeIds.Add(revision.KnowledgeId)" in helper
    assert "A later explicit" in helper
    assert "KnowledgeEngineV2Service.ApplyRecordUpdate(seller, record)" in method
    assert "if (!KnowledgeEngineV2Repository.TryAddHistoryImportRecord" in importer
    assert "KnowledgeEngineV2Repository.IsSafeHistoryImportForAutoPublish(title, answer)" in importer
    assert "return IsSafeAutomaticNewKnowledge(question, answer);" in repository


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
    add = repository[
        repository.index("internal static bool TryAddHistoryImportRecord"):
        repository.index("// A knowledge editor")
    ]
    assert "BlocksVerifiedAutoAddRecreation(existing)" in add
    assert "HasOverlappingKnowledgeScope(existing, record)" in add
    assert "ProductScopesOverlap(left, right)" in repository
    assert "AreConditionScopesProvablyDisjoint(left, right)" in repository
    assert "if (sameQuestion && BlocksVerifiedAutoAddRecreation(existing)" in add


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
    assert "state.Db.ReadRecords<KnowledgeV2RecordRow>(null)" in batch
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
